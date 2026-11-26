using System;
using System.Collections.Generic;
using System.Linq;
using Namines.Core.Analysis;
using Namines.Core.Models;

namespace Namines.AI.Application;

/// <summary>
/// Eleştirmen alt-ajanlar ile deterministik onarımcı arasında birebir paylaşılan
/// tek doğru kural kaynağı — böylece eleştirmenin bulduğu her oto-onarılabilir
/// kusuru onarımcının da mutlaka kapatması garanti altına alınır.
/// </summary>
internal static class SchemaRulePredicates
{
    public static readonly string[] TenantFkColumns =
    {
        "tenant_id", "organization_id", "workspace_id", "company_id",
    };

    private static readonly (string Start, string End)[] TemporalColumnPairs =
    {
        ("start_date", "end_date"),
        ("starts_at", "ends_at"),
        ("valid_from", "valid_to"),
        ("effective_from", "effective_to"),
        ("check_in", "check_out"),
    };

    public static SchemaColumn? FindTenantColumn(SchemaTable table)
        => table.Columns.FirstOrDefault(c =>
            TenantFkColumns.Contains(c.Name, StringComparer.OrdinalIgnoreCase));

    public static bool HasLeadingIndex(SchemaTable table, string columnId)
    {
        var firstPk = table.Columns.FirstOrDefault(c => c.IsPK);
        if (firstPk is not null && string.Equals(firstPk.Id, columnId, StringComparison.OrdinalIgnoreCase))
            return true;

        return table.Indexes.Any(ix =>
                   ix.Columns.Count > 0 &&
                   string.Equals(ix.Columns[0].ColumnId, columnId, StringComparison.OrdinalIgnoreCase)) ||
               table.Uniques.Any(u =>
                   u.ColumnIds.Count > 0 &&
                   string.Equals(u.ColumnIds[0], columnId, StringComparison.OrdinalIgnoreCase));
    }

    public static bool EnsureColumnIndex(SchemaTable table, SchemaColumn col, string idPrefix = "idx")
    {
        // Lider PK kolonu zaten HasLeadingIndex ile yakalanır; bileşik PK'nın 2. kolonu ise kendi indeksini alabilmeli.
        if (HasLeadingIndex(table, col.Id))
            return false;

        table.Indexes.Add(new SchemaIndex
        {
            Id = $"{idPrefix}_{SchemaIdConvention.Normalize(table.Name)}_{SchemaIdConvention.Normalize(col.Name)}",
            Name = $"idx_{SchemaIdConvention.Normalize(table.Name)}_{SchemaIdConvention.Normalize(col.Name)}",
            IsUnique = false,
            Columns = new List<SchemaIndexColumn> { new() { ColumnId = col.Id, Descending = false } },
        });
        return true;
    }

    public static bool AlignColumnTypeToTarget(SchemaColumn srcCol, SchemaColumn dstCol)
    {
        if (string.Equals(srcCol.Type, dstCol.Type, StringComparison.OrdinalIgnoreCase) &&
            srcCol.Length == dstCol.Length &&
            srcCol.Scale == dstCol.Scale)
        {
            return false;
        }

        srcCol.Type = dstCol.Type;
        srcCol.Length = dstCol.Length;
        srcCol.Scale = dstCol.Scale;
        return true;
    }

    public static IReadOnlyList<SchemaColumn> FindUncoveredJunctionFks(SchemaTable table)
    {
        var fkCols = table.Columns.Where(c => c.IsFK).ToList();
        var pkCols = table.Columns.Where(c => c.IsPK).ToList();
        if (fkCols.Count < 2 || table.Columns.Count > 6 || pkCols.Count >= 2)
            return Array.Empty<SchemaColumn>();

        var fkIdSet = fkCols.Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var covered =
            table.Uniques.Any(u => fkIdSet.All(id => u.ColumnIds.Contains(id, StringComparer.OrdinalIgnoreCase))) ||
            table.Indexes.Any(ix => ix.IsUnique && fkIdSet.All(id => ix.Columns.Any(c => string.Equals(c.ColumnId, id, StringComparison.OrdinalIgnoreCase))));

        return covered ? Array.Empty<SchemaColumn>() : fkCols;
    }

    public static IEnumerable<(SchemaColumn TypeCol, SchemaColumn IdCol, string Prefix)> FindUnindexedPolymorphicPairs(SchemaTable table)
    {
        foreach (var typeCol in table.Columns.Where(c => c.Name.EndsWith("_type", StringComparison.OrdinalIgnoreCase)))
        {
            var prefix = typeCol.Name[..^5];
            var idCol = table.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, $"{prefix}_id", StringComparison.OrdinalIgnoreCase));
            if (idCol is null) continue;

            var hasComposite = table.Indexes.Any(ix =>
                ix.Columns.Count >= 2 &&
                string.Equals(ix.Columns[0].ColumnId, typeCol.Id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(ix.Columns[1].ColumnId, idCol.Id, StringComparison.OrdinalIgnoreCase));

            if (!hasComposite)
                yield return (typeCol, idCol, prefix);
        }
    }

    public static (SchemaColumn StartCol, SchemaColumn EndCol)? FindMissingTemporalRangeCheck(SchemaTable table)
    {
        foreach (var (startName, endName) in TemporalColumnPairs)
        {
            var startCol = table.Columns.FirstOrDefault(c =>
                c.Name.Equals(startName, StringComparison.OrdinalIgnoreCase));
            var endCol = table.Columns.FirstOrDefault(c =>
                c.Name.Equals(endName, StringComparison.OrdinalIgnoreCase));
            if (startCol is null || endCol is null) continue;

            var hasCheck = table.Checks.Any(ch =>
                ch.Expression.Contains(startCol.Name, StringComparison.OrdinalIgnoreCase) &&
                ch.Expression.Contains(endCol.Name, StringComparison.OrdinalIgnoreCase));
            if (!hasCheck)
                return (startCol, endCol);
        }

        return null;
    }

    public static bool IsValidTriggerTiming(string? timing)
        => string.Equals(timing, "Before", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(timing, "After", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(timing, "InsteadOf", StringComparison.OrdinalIgnoreCase);

    public static bool IsValidTriggerEvent(string? ev)
        => string.Equals(ev, "Insert", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(ev, "Update", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(ev, "Delete", StringComparison.OrdinalIgnoreCase);

    public static string NormalizeTriggerTiming(string? raw) => (raw ?? string.Empty).Trim().ToUpperInvariant() switch
    {
        "BEFORE" => "Before",
        "INSTEADOF" or "INSTEAD OF" or "INSTEAD_OF" => "InsteadOf",
        _ => "After",
    };

    public static string NormalizeTriggerEvent(string? raw) => (raw ?? string.Empty).Trim().ToUpperInvariant() switch
    {
        "UPDATE" => "Update",
        "DELETE" => "Delete",
        _ => "Insert",
    };
}
