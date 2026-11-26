using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Namines.AI.Domain;
using Namines.Core.Models;

namespace Namines.AI.Application;

/// <summary>
/// Çok kiracılı (Multi-Tenant) şemalarda izole edilmemiş domain tablolarını, eksik <c>tenant_id</c>
/// kompozit indekslerini ve PostgreSQL RLS politika açıklarını 0-token ile tespit eden güvenlik eleştirmeni.
/// </summary>
public sealed class MultiTenancyAndRlsCriticSubAgent
    : ISubAgent<OrchestrationWorkspace, IReadOnlyList<MinusFindingItem>>
{
    private static readonly string[] TenantRootTableNames =
    {
        "tenants", "organizations", "workspaces", "companies",
    };

    private static readonly string[] GlobalSystemTables =
    {
        "migrations", "schema_migrations", "plans", "roles", "permissions",
        "currencies", "countries", "languages", "feature_flags",
    };

    public AgentKind Kind => AgentKind.DbaFinOpsSecurityCritic;

    public Task<IReadOnlyList<MinusFindingItem>> ExecuteAsync(
        AgentInstance self,
        OrchestrationWorkspace workspace,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var schema = workspace.CurrentSchema;
        var engine = workspace.TaskInput.Engine;
        var findings = new List<MinusFindingItem>();
        if (schema.Tables.Count < 2)
            return Task.FromResult<IReadOnlyList<MinusFindingItem>>(findings);

        var tenantColMatches = schema.Tables
            .Select(t => new { Table = t, TenantCol = SchemaRulePredicates.FindTenantColumn(t) })
            .ToList();

        var hasTenantRoot = schema.Tables.Any(t =>
            TenantRootTableNames.Contains(t.Name, StringComparer.OrdinalIgnoreCase));
        var scopedCount = tenantColMatches.Count(x => x.TenantCol is not null);
        var promptMentionsMultiTenant =
            (workspace.TaskInput.Prompt?.Contains("multi-tenant", StringComparison.OrdinalIgnoreCase) ?? false) ||
            (workspace.TaskInput.Prompt?.Contains("multitenant", StringComparison.OrdinalIgnoreCase) ?? false) ||
            (workspace.TaskInput.Prompt?.Contains("çok kiracılı", StringComparison.OrdinalIgnoreCase) ?? false);

        if (!hasTenantRoot && scopedCount < 2 && !promptMentionsMultiTenant)
            return Task.FromResult<IReadOnlyList<MinusFindingItem>>(findings);

        // Geçişli (transitive) BFS: Doğrudan tenant kolonu taşıyan veya kök kiracı tablolarından
        // başlayarak child->parent FK yönünde tüm erişilebilir çocuk tabloları işaretle.
        var reachableScopedIds = new HashSet<string>(
            tenantColMatches
                .Where(x => x.TenantCol is not null || TenantRootTableNames.Contains(x.Table.Name, StringComparer.OrdinalIgnoreCase))
                .Select(x => x.Table.Id),
            StringComparer.OrdinalIgnoreCase);

        var childrenByParentId = schema.Relations
            .GroupBy(r => r.TargetTableId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(r => r.SourceTableId).ToList(), StringComparer.OrdinalIgnoreCase);

        var queue = new Queue<string>(reachableScopedIds);
        while (queue.Count > 0)
        {
            var parentId = queue.Dequeue();
            if (!childrenByParentId.TryGetValue(parentId, out var children)) continue;
            foreach (var childId in children)
            {
                if (reachableScopedIds.Add(childId))
                    queue.Enqueue(childId);
            }
        }

        foreach (var entry in tenantColMatches)
        {
            var table = entry.Table;
            if (TenantRootTableNames.Contains(table.Name, StringComparer.OrdinalIgnoreCase) ||
                GlobalSystemTables.Contains(table.Name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (entry.TenantCol is not null)
            {
                if (!SchemaRulePredicates.HasLeadingIndex(table, entry.TenantCol.Id))
                {
                    findings.Add(new MinusFindingItem(
                        Id: $"mt-idx-{table.Name}",
                        Code: "MT-INDEX-GAP",
                        Severity: MinusSeverity.DbaOptimization,
                        TableName: table.Name,
                        ColumnName: entry.TenantCol.Name,
                        ProblemDescription: $"Çok kiracılı {table.Name}.{entry.TenantCol.Name} kolonu indeksle başlamıyor; kiracı sorguları yavaşlar.",
                        ActionableDirective: $"{table.Name} üzerinde ({entry.TenantCol.Name}, ...) öncelikli bileşik indeks ekle.",
                        SourceSubAgent: nameof(MultiTenancyAndRlsCriticSubAgent),
                        IsDeterministicAutoFixable: true));
                }

                if (engine == Namines.Core.Enums.DatabaseType.PostgreSQL &&
                    (!table.EnableRls || table.RlsPolicies.Count == 0))
                {
                    findings.Add(new MinusFindingItem(
                        Id: $"mt-rls-{table.Name}",
                        Code: "MT-RLS-MISSING",
                        Severity: MinusSeverity.Structural,
                        TableName: table.Name,
                        ColumnName: entry.TenantCol.Name,
                        ProblemDescription: $"PostgreSQL çok kiracılı '{table.Name}' tablosunda EnableRls veya kiracı izolasyon politikası eksik.",
                        ActionableDirective: $"{table.Name} üzerinde EnableRls=true ve {entry.TenantCol.Name} izolasyon RLS politikası tanımla.",
                        SourceSubAgent: nameof(MultiTenancyAndRlsCriticSubAgent),
                        IsDeterministicAutoFixable: true));
                }

                continue;
            }

            if (!reachableScopedIds.Contains(table.Id))
            {
                findings.Add(new MinusFindingItem(
                    Id: $"mt-gap-{table.Name}",
                    Code: "MT-ISOLATION-GAP",
                    Severity: MinusSeverity.Structural,
                    TableName: table.Name,
                    ColumnName: null,
                    ProblemDescription: $"Çok kiracılı şemada '{table.Name}' tablosunda kiracı izolasyonu (tenant_id / geçişli parent FK) yok.",
                    ActionableDirective: $"{table.Name} tablosuna tenant_id FK kolonu ekle veya kiracı kapsamlı bir üst tabloya bağla.",
                    SourceSubAgent: nameof(MultiTenancyAndRlsCriticSubAgent)));
            }
        }

        if (findings.Count > 0)
        {
            workspace.Swarm.SendMessage(
                self.AgentId,
                workspace.NegativeAgentId,
                "critic.multitenancy",
                $"{findings.Count} çok kiracılık/RLS izolasyon bulgusu tespit edildi.");
        }

        return Task.FromResult<IReadOnlyList<MinusFindingItem>>(findings);
    }
}
