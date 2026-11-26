using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Namines.AI.Domain;
using Namines.Core.Models;

namespace Namines.AI.Application;

/// <summary>
/// [-] Eleştirel Alt-Orkestratör.
/// Doğrulama, çoklu motor DDL derleme, anlamsal plan kapsamı ve DBA (Performans/FinOps/Güvenlik)
/// eleştirmenlerini paralel/sıralı olarak çalıştırıp Baş Orkestratöre eyleme dönük Eksiler Raporu sunar.
/// </summary>
public sealed class NegativeOrchestrator : INegativeOrchestrator
{
    private readonly IAiWorkspaceToolRegistry _tools;
    private readonly AdversarialDbaSubAgent _dbaCritic;
    private readonly SemanticAndPortabilityCriticSubAgent _semanticPortabilityCritic;
    private readonly NormalizationCriticSubAgent _normalizationCritic;
    private readonly MultiTenancyAndRlsCriticSubAgent _multiTenancyCritic;
    private readonly IndexAndConstraintCriticSubAgent _indexCritic;
    private readonly TriggerAndProcedureCriticSubAgent _programmabilityCritic;

    public NegativeOrchestrator(
        IAiWorkspaceToolRegistry tools,
        AdversarialDbaSubAgent dbaCritic,
        SemanticAndPortabilityCriticSubAgent? semanticPortabilityCritic = null,
        NormalizationCriticSubAgent? normalizationCritic = null,
        MultiTenancyAndRlsCriticSubAgent? multiTenancyCritic = null,
        IndexAndConstraintCriticSubAgent? indexCritic = null,
        TriggerAndProcedureCriticSubAgent? programmabilityCritic = null)
    {
        _tools = tools;
        _dbaCritic = dbaCritic;
        _semanticPortabilityCritic = semanticPortabilityCritic ?? new SemanticAndPortabilityCriticSubAgent();
        _normalizationCritic = normalizationCritic ?? new NormalizationCriticSubAgent();
        _multiTenancyCritic = multiTenancyCritic ?? new MultiTenancyAndRlsCriticSubAgent();
        _indexCritic = indexCritic ?? new IndexAndConstraintCriticSubAgent();
        _programmabilityCritic = programmabilityCritic ?? new TriggerAndProcedureCriticSubAgent();
    }

    public async Task<MinusReport> AuditAsync(
        OrchestrationWorkspace workspace,
        NegativeDirective directive,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(directive);

        var tasks = new List<Task<(IReadOnlyList<MinusFindingItem> Findings, IReadOnlyList<string> Notes)>>();

        // 1. Deterministik NSL + FK Cascade + 6-Motor DDL Derleme Eleştirmeni
        if (directive.RunCrossEngineCompile)
        {
            tasks.Add(workspace.Swarm.RunScopedAsync(
                AgentKind.DeterministicCritic,
                $"det-critic-iter{directive.WaveOrIteration}",
                "NSL kuralları, FkCascadeAnalyzer ve 6-motor DDL derleme denetimi",
                async _ =>
                {
                    var toolRes = await _tools
                        .InvokeAsync("deterministic_validate_compile", workspace, ct: ct)
                        .ConfigureAwait(false);
                    var notes = toolRes.Metadata is null
                        ? Array.Empty<string>()
                        : toolRes.Metadata
                            .OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)
                            .Select(kv => $"{kv.Key}={kv.Value}")
                            .ToArray();
                    return (
                        toolRes.Findings ?? Array.Empty<MinusFindingItem>(),
                        (IReadOnlyList<string>)notes);
                }));
        }

        // 2. Anlamsal Plan Kapsam + Motor Taşınabilirlik Eleştirmeni
        tasks.Add(workspace.Swarm.RunScopedAsync(
            AgentKind.SemanticCoverageCritic,
            $"sem-port-critic-iter{directive.WaveOrIteration}",
            "Plan kapsamı, izole tablo tespiti ve çoklu motor uyumluluk denetimi",
            async agent =>
            {
                var res = await _semanticPortabilityCritic
                    .ExecuteAsync(agent, (workspace, directive.RunSemanticCoverage), ct)
                    .ConfigureAwait(false);
                return (res.Findings, res.PortabilityNotes);
            }));

        // 3. Normalizasyon (1NF/3NF) Eleştirmeni
        tasks.Add(RunSimpleCriticAsync(
            workspace,
            AgentKind.SemanticCoverageCritic,
            $"norm-critic-iter{directive.WaveOrIteration}",
            "1NF tekrarlayan sütunlar ve 3NF geçişli kopya kolon denetimi",
            agent => _normalizationCritic.ExecuteAsync(agent, workspace, ct)));

        // 4. Çok Kiracılık (Multi-Tenancy) ve RLS İzolasyon Eleştirmeni
        tasks.Add(RunSimpleCriticAsync(
            workspace,
            AgentKind.DbaFinOpsSecurityCritic,
            $"mt-critic-iter{directive.WaveOrIteration}",
            "Multi-tenant tenant_id izolasyonu ve RLS indeks denetimi",
            agent => _multiTenancyCritic.ExecuteAsync(agent, workspace, ct)));

        // 5. Bileşik İndeks & CHECK Kısıtı Eleştirmeni
        tasks.Add(RunSimpleCriticAsync(
            workspace,
            AgentKind.DbaFinOpsSecurityCritic,
            $"idx-critic-iter{directive.WaveOrIteration}",
            "Köprü tablo tekil kısıt, polimorfik indeks ve tarih aralığı CHECK denetimi",
            agent => _indexCritic.ExecuteAsync(agent, workspace, ct)));

        // 6. Trigger & Stored Procedure Bütünlük Eleştirmeni
        tasks.Add(RunSimpleCriticAsync(
            workspace,
            AgentKind.TriggerAndProcedureCritic,
            $"prog-critic-iter{directive.WaveOrIteration}",
            "Trigger TableId bütünlüğü ve Stored Procedure güvenlik/gövde denetimi",
            agent => _programmabilityCritic.ExecuteAsync(agent, workspace, ct)));

        // 7. DBA (Performans / FinOps / Güvenlik) Eleştirmeni
        tasks.Add(workspace.Swarm.RunScopedAsync(
            AgentKind.DbaFinOpsSecurityCritic,
            $"dba-critic-iter{directive.WaveOrIteration}",
            "DBA Performans, FinOps ve Güvenlik/PII denetimi",
            async agent =>
            {
                var useAiDba = directive.RunDbaAudit && workspace.TaskInput.DeepDbaAudit;
                var dbaOut = await _dbaCritic.ExecuteAsync(
                    agent,
                    new DbaAuditInput(
                        workspace.CurrentSchema,
                        workspace.TaskInput.Engine,
                        useAiDba,
                        workspace.TaskInput.ModelHint,
                        workspace.TaskInput.ProviderHint),
                    ct).ConfigureAwait(false);
                return (dbaOut.MinusFindings, (IReadOnlyList<string>)Array.Empty<string>());
            }));

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);

        var findings = new List<MinusFindingItem>();
        var portabilityNotes = new List<string>();
        foreach (var (chunkFindings, chunkNotes) in results)
        {
            findings.AddRange(chunkFindings);
            portabilityNotes.AddRange(chunkNotes);
        }

        // Aynı kural + tablo + kolon üzerindeki tekrarlayan bulguları tekilleştir.
        var deduped = findings
            .GroupBy(f => $"{f.Code}|{f.TableName}|{f.ColumnName}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(f => f.Severity)
            .ToList();

        var blockerCount = deduped.Count(f => f.Severity == MinusSeverity.Blocker);
        var semCount = deduped.Count(f => f.Severity == MinusSeverity.SemanticGap);
        var dbaCount = deduped.Count(f => f.Severity is MinusSeverity.DbaOptimization or MinusSeverity.Structural);

        var report = new MinusReport(
            WaveOrIteration: directive.WaveOrIteration,
            Findings: deduped,
            PortabilityNotes: portabilityNotes,
            IsCleanOfBlockers: blockerCount == 0,
            DeterministicErrorCount: blockerCount,
            SemanticGapCount: semCount,
            DbaWarningCount: dbaCount);

        workspace.LastMinusReport = report;

        workspace.Swarm.SendMessage(
            workspace.NegativeAgentId,
            workspace.MasterAgentId,
            "minus.report",
            $"[-] İterasyon {directive.WaveOrIteration}: {blockerCount} blocker, {semCount} kapsam boşluğu, {dbaCount} yapısal/DBA bulgusu.");

        workspace.RecordStep(AgentStep.Negative(
            $"Eleştirel denetim {directive.WaveOrIteration}: {blockerCount} blocker, {semCount} kapsam boşluğu, {dbaCount} DBA/yapısal öneri bulundu."));

        return report;
    }

    private static Task<(IReadOnlyList<MinusFindingItem> Findings, IReadOnlyList<string> Notes)> RunSimpleCriticAsync(
        OrchestrationWorkspace workspace,
        AgentKind kind,
        string name,
        string purpose,
        Func<AgentInstance, Task<IReadOnlyList<MinusFindingItem>>> action)
        => workspace.Swarm.RunScopedAsync(
            kind,
            name,
            purpose,
            async agent =>
            {
                var list = await action(agent).ConfigureAwait(false);
                return (list, (IReadOnlyList<string>)Array.Empty<string>());
            });
}
