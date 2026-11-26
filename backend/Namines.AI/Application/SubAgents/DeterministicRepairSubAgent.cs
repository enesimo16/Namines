using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Namines.AI.Domain;
using Namines.Core.Analysis;
using Namines.Core.Enums;
using Namines.Core.Models;

namespace Namines.AI.Application;

/// <summary>
/// Sıfır LLM token maliyetiyle yapısal, tip, index, cascade, RLS ve motor tutarsızlıklarını
/// şema üzerinde deterministik olarak onaran alt-ajan.
/// </summary>
public sealed class DeterministicRepairSubAgent : ISubAgent<OrchestrationWorkspace, IReadOnlyList<string>>
{
    private static readonly string[] MonetaryHints =
    {
        "price", "amount", "total", "balance", "salary", "cost", "fee", "tutar", "fiyat",
    };

    private static readonly string[] TenantRootTableNames =
    {
        "tenants", "organizations", "workspaces", "companies",
    };

    public AgentKind Kind => AgentKind.SchemaMutator;

    public Task<IReadOnlyList<string>> ExecuteAsync(
        AgentInstance self,
        OrchestrationWorkspace workspace,
        CancellationToken ct = default)
    {
        var schema = workspace.CurrentSchema;
        var engine = workspace.TaskInput.Engine;
        var fixes = new List<string>();
        var idLimit = ResolveNameLimit(engine);

        // 0. NSL001: Aynı ada sahip yinelenen tabloları ve ID'si boş tabloları önce normalize et.
        DeduplicateTables(schema, fixes);

        foreach (var table in schema.Tables)
        {
            if (string.IsNullOrWhiteSpace(table.Id))
                table.Id = SchemaIdConvention.TableId(table.Name);

            if (string.IsNullOrWhiteSpace(table.StableUuid))
                table.StableUuid = SchemaIdentity.ForTable(table.Name);
        }

        // Kimlik normalizasyonundan SONRA güvenli sözlüğü kur.
        var tableById = new Dictionary<string, SchemaTable>(StringComparer.OrdinalIgnoreCase);
        var tableByName = new Dictionary<string, SchemaTable>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in schema.Tables)
        {
            tableById[table.Id] = table;
            tableByName[table.Name] = table;
        }

        // 1. Yinelenen kolonlar (NSL002), eksik PK (NSL003), uzunluk sınırı (NSL009),
        //    yinelenen indeks (NSL011), finansal tip (NSL014), SQLite generated PK (NSL024).
        foreach (var table in schema.Tables)
        {
            if (!string.IsNullOrEmpty(table.Name) && Encoding.UTF8.GetByteCount(table.Name) > idLimit)
            {
                table.Name = TruncateUtf8Identifier(table.Name, idLimit);
                tableByName[table.Name] = table;
                fixes.Add($"{table.Name}: tanımlayıcı adı {engine} sınırı ({idLimit} bayt) içine kısaltıldı.");
            }

            DeduplicateColumns(table, schema.Relations, fixes);

            if (!table.Columns.Any(c => c.IsPK))
            {
                var pkCol = new SchemaColumn
                {
                    Id = $"{table.Id}_id",
                    Name = "id",
                    Type = "UUID",
                    IsPK = true,
                    IsNullable = false,
                };
                table.Columns.Insert(0, pkCol);
                fixes.Add($"{table.Name}: eksik primary key için 'id UUID PK' eklendi.");
            }

            foreach (var col in table.Columns)
            {
                if (string.IsNullOrWhiteSpace(col.Id))
                    col.Id = $"{table.Id}_{SchemaIdConvention.Normalize(col.Name)}";

                if (!string.IsNullOrEmpty(col.Name) && Encoding.UTF8.GetByteCount(col.Name) > idLimit)
                {
                    col.Name = TruncateUtf8Identifier(col.Name, idLimit);
                    fixes.Add($"{table.Name}.{col.Name}: kolon adı {engine} sınırı ({idLimit} bayt) içine kısaltıldı.");
                }

                if (col.IsPK && col.IsNullable)
                {
                    col.IsNullable = false;
                    fixes.Add($"{table.Name}.{col.Name}: PK kolonu NOT NULL yapıldı.");
                }

                if (engine == DatabaseType.SQLite && col.IsPK && !string.IsNullOrWhiteSpace(col.Generated))
                {
                    col.Generated = null;
                    fixes.Add($"{table.Name}.{col.Name}: SQLite generated PK kısıtı nedeniyle generated ifadesi temizlendi.");
                }

                var upperType = (col.Type ?? string.Empty).Trim().ToUpperInvariant();
                if (upperType is "VARCHAR" or "NVARCHAR" or "CHAR" or "NCHAR" && col.Length is null or <= 0)
                {
                    col.Length = col.Name.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                                 col.Name.Contains("token", StringComparison.OrdinalIgnoreCase) ||
                                 col.Name.Contains("email", StringComparison.OrdinalIgnoreCase)
                        ? 255
                        : 150;
                    fixes.Add($"{table.Name}.{col.Name}: boyutsuz {upperType} -> {upperType}({col.Length}) sabitlendi.");
                }

                // Finansal doğruluk (NSL014): para/tutar/bakiye alanlarında kayan nokta yerine DECIMAL(19,4) kullan.
                if (upperType is "FLOAT" or "DOUBLE" or "REAL" &&
                    MonetaryHints.Any(h => col.Name.Contains(h, StringComparison.OrdinalIgnoreCase)))
                {
                    col.Type = "DECIMAL";
                    col.Length = 19;
                    col.Scale = 4;
                    fixes.Add($"{table.Name}.{col.Name}: finansal kayan nokta tipi DECIMAL(19,4)'e yükseltildi.");
                }

                // Güvenlik: düz "password" alanı varsa hash saklandığını netleştir ve uzunluğu garantiye al.
                if (string.Equals(col.Name, "password", StringComparison.OrdinalIgnoreCase))
                {
                    col.Name = "password_hash";
                    col.Length = Math.Max(col.Length ?? 0, 255);
                    if (string.Equals(col.Type, "TEXT", StringComparison.OrdinalIgnoreCase))
                        col.Type = "VARCHAR";
                    fixes.Add($"{table.Name}: ham 'password' kolonu 'password_hash' VARCHAR(255) olarak sertleştirildi.");
                }
            }

            DeduplicateIndexes(table, fixes);
        }

        // 2. FK tip hizalama (NSL004) ve eksik FK index ekleme (NSL010)
        foreach (var rel in schema.Relations)
        {
            if (!tableById.TryGetValue(rel.SourceTableId, out var srcTable) ||
                !tableById.TryGetValue(rel.TargetTableId, out var dstTable))
                continue;

            var srcCol = srcTable.Columns.FirstOrDefault(c => c.Id == rel.SourceColumnId);
            var dstCol = dstTable.Columns.FirstOrDefault(c => c.Id == rel.TargetColumnId);
            if (srcCol is null || dstCol is null)
                continue;

            srcCol.IsFK = true;

            if (SchemaRulePredicates.AlignColumnTypeToTarget(srcCol, dstCol))
                fixes.Add($"{srcTable.Name}.{srcCol.Name}: FK tipi hedef {dstTable.Name}.{dstCol.Name} ile eşitlendi.");

            if (SchemaRulePredicates.EnsureColumnIndex(srcTable, srcCol))
                fixes.Add($"{srcTable.Name}.{srcCol.Name}: eksik FK indeksi eklendi.");
        }

        // 3. Çoklu cascade yolları veya cascade döngülerini MSSQL / motor güvenliği için NO ACTION'a düşür.
        var cascadeIssues = FkCascadeAnalyzer.Analyze(schema, engine);
        if (cascadeIssues.Count > 0)
        {
            var relById = new Dictionary<string, SchemaRelation>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in schema.Relations)
            {
                if (!string.IsNullOrWhiteSpace(r.Id))
                    relById[r.Id] = r;
            }

            foreach (var issue in cascadeIssues)
            {
                if (!string.IsNullOrWhiteSpace(issue.RelationId) &&
                    relById.TryGetValue(issue.RelationId, out var rel))
                {
                    rel.OnDelete = ReferentialAction.NoAction;
                    rel.OnUpdate = ReferentialAction.NoAction;
                    fixes.Add($"{issue.FromTable}->{issue.ToTable}: cascade ({issue.Kind}) veri güvenliği için NO ACTION'a çevrildi.");
                }
            }

            // İlişki Id eşleşmezse ilgili kaynak/hedef eşleşmesini düşür.
            foreach (var issue in cascadeIssues.Where(i => string.IsNullOrWhiteSpace(i.RelationId)))
            {
                foreach (var rel in schema.Relations)
                {
                    if (tableById.TryGetValue(rel.SourceTableId, out var s) &&
                        tableById.TryGetValue(rel.TargetTableId, out var d) &&
                        string.Equals(s.Name, issue.FromTable, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(d.Name, issue.ToTable, StringComparison.OrdinalIgnoreCase))
                    {
                        rel.OnDelete = ReferentialAction.NoAction;
                        rel.OnUpdate = ReferentialAction.NoAction;
                        fixes.Add($"{s.Name}->{d.Name}: cascade NO ACTION'a çekildi.");
                    }
                }
            }
        }

        // 4. Köprü tablo tekil kısıt, polimorfik indeks, zaman aralığı CHECK, kiracı indeks ve PG RLS onarımı.
        RepairCompositeIndexesChecksAndTenantRls(schema, workspace.TaskInput.Prompt, engine, fixes);

        // 5. Trigger TableId eşleme / yetim temizliği ve Timing/Event normalizasyonu.
        //    ÖNEMLİ: TargetEngine körlemesine üzerine YAZILMAZ; uyumsuz motorlar NSL024/PROG üzerinden
        //    ProgrammabilityArchitectSubAgent tarafından hedef SQL lehçesine çevrilir.
        for (var i = schema.Triggers.Count - 1; i >= 0; i--)
        {
            var trig = schema.Triggers[i];
            if (!tableById.ContainsKey(trig.TableId))
            {
                if (!string.IsNullOrWhiteSpace(trig.TableId) &&
                    tableByName.TryGetValue(trig.TableId, out var matchedTable))
                {
                    trig.TableId = matchedTable.Id;
                    fixes.Add($"Trigger {trig.Id}: TableId '{matchedTable.Name}' -> '{matchedTable.Id}' olarak hizalandı.");
                }
                else
                {
                    fixes.Add($"Trigger {trig.Id}: var olmayan tablo ('{trig.TableId}') referansı temizlendi.");
                    schema.Triggers.RemoveAt(i);
                    continue;
                }
            }

            if (!SchemaRulePredicates.IsValidTriggerTiming(trig.Timing))
            {
                trig.Timing = SchemaRulePredicates.NormalizeTriggerTiming(trig.Timing);
                fixes.Add($"Trigger {trig.Id}: Timing '{trig.Timing}' olarak normalize edildi.");
            }

            if (!SchemaRulePredicates.IsValidTriggerEvent(trig.Event))
            {
                trig.Event = SchemaRulePredicates.NormalizeTriggerEvent(trig.Event);
                fixes.Add($"Trigger {trig.Id}: Event '{trig.Event}' olarak normalize edildi.");
            }
        }

        if (fixes.Count > 0)
        {
            workspace.Swarm.SendMessage(
                self.AgentId,
                workspace.MasterAgentId,
                "repair.deterministic",
                $"0-token onarımcı {fixes.Count} iyileştirme uyguladı.");
        }

        return Task.FromResult<IReadOnlyList<string>>(fixes);
    }

    private static void RepairCompositeIndexesChecksAndTenantRls(
        DatabaseSchema schema,
        string? prompt,
        DatabaseType engine,
        List<string> fixes)
    {
        var hasTenantRoot = schema.Tables.Any(t =>
            TenantRootTableNames.Contains(t.Name, StringComparer.OrdinalIgnoreCase));
        var scopedCount = schema.Tables.Count(t => SchemaRulePredicates.FindTenantColumn(t) is not null);
        var isMultiTenant = hasTenantRoot ||
                            scopedCount >= 2 ||
                            (prompt?.Contains("multi-tenant", StringComparison.OrdinalIgnoreCase) ?? false) ||
                            (prompt?.Contains("multitenant", StringComparison.OrdinalIgnoreCase) ?? false) ||
                            (prompt?.Contains("çok kiracılı", StringComparison.OrdinalIgnoreCase) ?? false);

        foreach (var table in schema.Tables)
        {
            var uncoveredFks = SchemaRulePredicates.FindUncoveredJunctionFks(table);
            if (uncoveredFks.Count > 0)
            {
                table.Indexes.Add(new SchemaIndex
                {
                    Id = $"uq_{SchemaIdConvention.Normalize(table.Name)}_pair",
                    Name = $"uq_{SchemaIdConvention.Normalize(table.Name)}_pair",
                    IsUnique = true,
                    Columns = uncoveredFks.Select(c => new SchemaIndexColumn { ColumnId = c.Id }).ToList(),
                });
                fixes.Add($"{table.Name}: köprü tablo için bileşik UNIQUE indeks eklendi.");
            }

            foreach (var (typeCol, idCol, prefix) in SchemaRulePredicates.FindUnindexedPolymorphicPairs(table))
            {
                table.Indexes.Add(new SchemaIndex
                {
                    Id = $"idx_{SchemaIdConvention.Normalize(table.Name)}_{SchemaIdConvention.Normalize(prefix)}_poly",
                    Name = $"idx_{SchemaIdConvention.Normalize(table.Name)}_{SchemaIdConvention.Normalize(prefix)}_poly",
                    Columns = new List<SchemaIndexColumn>
                    {
                        new() { ColumnId = typeCol.Id },
                        new() { ColumnId = idCol.Id },
                    },
                });
                fixes.Add($"{table.Name}: polimorfik ({typeCol.Name}, {idCol.Name}) bileşik indeksi eklendi.");
            }

            var temporalPair = SchemaRulePredicates.FindMissingTemporalRangeCheck(table);
            if (temporalPair is { } pair)
            {
                table.Checks.Add(new SchemaCheck
                {
                    Id = $"chk_{SchemaIdConvention.Normalize(table.Name)}_date_order",
                    Name = $"chk_{SchemaIdConvention.Normalize(table.Name)}_date_order",
                    Expression = $"{pair.EndCol.Name} >= {pair.StartCol.Name}",
                });
                fixes.Add($"{table.Name}: CHECK ({pair.EndCol.Name} >= {pair.StartCol.Name}) eklendi.");
            }

            var tenantCol = SchemaRulePredicates.FindTenantColumn(table);
            if (tenantCol is not null)
            {
                if (SchemaRulePredicates.EnsureColumnIndex(table, tenantCol))
                    fixes.Add($"{table.Name}.{tenantCol.Name}: çok kiracılı kiracı indeksi eklendi.");

                if (engine == DatabaseType.PostgreSQL &&
                    isMultiTenant &&
                    !TenantRootTableNames.Contains(table.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (!table.EnableRls)
                    {
                        table.EnableRls = true;
                        fixes.Add($"{table.Name}: PostgreSQL çok kiracılı EnableRls etkinleştirildi.");
                    }

                    if (table.RlsPolicies.Count == 0)
                    {
                        var isUuid = string.Equals(tenantCol.Type?.Trim(), "UUID", StringComparison.OrdinalIgnoreCase);
                        var settingExpr = isUuid
                            ? "NULLIF(current_setting('app.current_tenant', true), '')::uuid"
                            : "current_setting('app.current_tenant', true)";
                        var pred = $"{tenantCol.Name} = {settingExpr}";

                        table.RlsPolicies.Add(new SchemaRlsPolicy
                        {
                            Id = $"rls_{SchemaIdConvention.Normalize(table.Name)}_tenant",
                            Name = $"tenant_isolation_{SchemaIdConvention.Normalize(table.Name)}",
                            Command = "ALL",
                            Role = "PUBLIC",
                            Using = pred,
                            WithCheck = pred,
                        });
                        fixes.Add($"{table.Name}: kiracı RLS politikası ({tenantCol.Name}) sentezlendi.");
                    }
                }
            }
        }
    }

    private static void DeduplicateTables(DatabaseSchema schema, List<string> fixes)
    {
        var seen = new Dictionary<string, SchemaTable>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < schema.Tables.Count;)
        {
            var table = schema.Tables[i];
            if (seen.TryGetValue(table.Name, out var primary))
            {
                var existingColNames = primary.Columns.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var col in table.Columns)
                {
                    if (existingColNames.Add(col.Name))
                        primary.Columns.Add(col);
                }

                foreach (var rel in schema.Relations)
                {
                    if (string.Equals(rel.SourceTableId, table.Id, StringComparison.OrdinalIgnoreCase))
                        rel.SourceTableId = primary.Id;
                    if (string.Equals(rel.TargetTableId, table.Id, StringComparison.OrdinalIgnoreCase))
                        rel.TargetTableId = primary.Id;
                }

                schema.Tables.RemoveAt(i);
                fixes.Add($"{table.Name}: yinelenen tablo tanımı birleştirildi.");
                continue;
            }

            seen[table.Name] = table;
            i++;
        }
    }

    private static void DeduplicateColumns(SchemaTable table, List<SchemaRelation> relations, List<string> fixes)
    {
        var seen = new Dictionary<string, SchemaColumn>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < table.Columns.Count;)
        {
            var col = table.Columns[i];
            if (seen.TryGetValue(col.Name, out var primary))
            {
                primary.IsPK = primary.IsPK || col.IsPK;
                primary.IsFK = primary.IsFK || col.IsFK;

                foreach (var rel in relations)
                {
                    if (string.Equals(rel.SourceColumnId, col.Id, StringComparison.OrdinalIgnoreCase))
                        rel.SourceColumnId = primary.Id;
                    if (string.Equals(rel.TargetColumnId, col.Id, StringComparison.OrdinalIgnoreCase))
                        rel.TargetColumnId = primary.Id;
                }

                table.Columns.RemoveAt(i);
                fixes.Add($"{table.Name}.{col.Name}: yinelenen kolon tekilleştirildi.");
                continue;
            }

            seen[col.Name] = col;
            i++;
        }
    }

    private static void DeduplicateIndexes(SchemaTable table, List<string> fixes)
    {
        var signatures = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < table.Indexes.Count;)
        {
            var ix = table.Indexes[i];
            var colsSig = string.Join(",", ix.Columns.Select(c => $"{c.ColumnId}:{(c.Descending ? "d" : "a")}"));
            var whereSig = (ix.Where ?? string.Empty).Trim();
            var sig = $"{colsSig}|u:{ix.IsUnique}|w:{whereSig}";
            if (ix.Columns.Count > 0 && !signatures.Add(sig))
            {
                table.Indexes.RemoveAt(i);
                fixes.Add($"{table.Name}: yinelenen indeks '{ix.Name}' kaldırıldı.");
                continue;
            }
            i++;
        }
    }

    private static int ResolveNameLimit(DatabaseType engine) => engine switch
    {
        DatabaseType.PostgreSQL => 63,
        DatabaseType.Oracle => 128,
        DatabaseType.MSSQL => 128,
        _ => 64,
    };

    private static string TruncateUtf8Identifier(string name, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(name) <= maxBytes) return name;

        var hash = Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(name)) % 10000;
        var suffix = $"_{hash:D4}";
        var budget = Math.Max(4, maxBytes - Encoding.UTF8.GetByteCount(suffix));
        var sb = new StringBuilder();
        var used = 0;

        foreach (var rune in name.EnumerateRunes())
        {
            var len = rune.Utf8SequenceLength;
            if (used + len > budget) break;
            sb.Append(rune.ToString());
            used += len;
        }

        return sb + suffix;
    }
}
