using Namines.Core.Enums;
using Namines.Core.Analysis;
using System.Text;
using Namines.Core.Interfaces;
using Namines.Core.Models;
using System.Linq;

namespace Namines.Infrastructure.Generators.DdlGenerator;

public class PostgresDdlGenerator : IDdlGenerator
{
    public string Generate(DatabaseSchema schema)
    {
        var sb = new StringBuilder();
        var names = new ObjectNameRegistry(DatabaseType.PostgreSQL);

        // Tip tanımları tablolardan ÖNCE: PostgreSQL'de bir tablo, henüz var
        // olmayan bir tipe başvuramaz.
        sb.Append(EnumSql.TypeDefinitions(schema, DatabaseType.PostgreSQL));

        foreach (var table in schema.Tables)
        {
            sb.AppendLine($"CREATE TABLE {Quote(table.Name)} (");

            var pkColumns = table.Columns.Where(c => c.IsPK).ToList();
            
            for (int i = 0; i < table.Columns.Count; i++)
            {
                var col = table.Columns[i];
                var rawType = (col.Type ?? string.Empty).Trim().ToUpperInvariant();

                // SERIAL/BIGSERIAL kısayolu tip eşlemesinden ÖNCE, ham kanonik tip
                // üzerinden karar verilir — böylece yalnızca gerçek PK INT/BIGINT/SMALLINT
                // kolonları otomatik artan olur.
                string type;
                var generated = IdentityPolicy.IsGenerated(col, pkColumns.Count);
                var enumType = EnumSql.ColumnType(col, schema, DatabaseType.PostgreSQL);
                // Enum'a bağlı kolon kendi tipini enum'dan alır; motorun karşılığı
                // yoksa metin tipine + CHECK'e düşer (bkz. EnumSql).
                if (enumType is not null) type = enumType;
                else if (generated && rawType is "INT" or "INTEGER") type = "SERIAL";
                else if (generated && rawType == "SMALLINT") type = "SMALLSERIAL";
                else if (generated && rawType == "BIGINT") type = "BIGSERIAL";
                else type = TypeSql.Map(col.Type ?? string.Empty, col.Length, col.Scale, DatabaseType.PostgreSQL);

                var nullStr = col.IsNullable ? "NULL" : "NOT NULL";
                var defaultValue = DefaultValueSql.Translate(col.DefaultValue, DatabaseType.PostgreSQL);
                var defaultStr = !string.IsNullOrWhiteSpace(defaultValue) ? $" DEFAULT {defaultValue}" : "";

                // Hesaplanan kolon tipini ifadeden alır ve NOT NULL/DEFAULT ile
                // birleşmez; o yüzden satırın tamamı ayrı kuruluyor.
                var generatedDef = ColumnFeatureSql.Generated(col, DatabaseType.PostgreSQL);
                var collate = ColumnFeatureSql.Collate(col, DatabaseType.PostgreSQL);
                type = ColumnFeatureSql.ApplyArray(type, col, DatabaseType.PostgreSQL);

                sb.Append(generatedDef is not null
                    ? $"    {Quote(col.Name)} {(ColumnFeatureSql.TypePrecedesGenerated(DatabaseType.PostgreSQL) ? type + " " : string.Empty)}{generatedDef}"
                    : $"    {Quote(col.Name)} {type}{collate} {nullStr}{defaultStr}");
                
                if (i < table.Columns.Count - 1)
                    sb.AppendLine(",");
                else
                    sb.AppendLine();
            }

            if (pkColumns.Any())
            {
                sb.AppendLine($"    , CONSTRAINT {Quote(names.ClaimConstraint(table.Name, $"PK_{table.Name}", createsIndex: true))} PRIMARY KEY ({string.Join(", ", pkColumns.Select(c => Quote(c.Name)))})");
            }

            foreach (var constraint in ConstraintSql.InlineConstraints(table, DatabaseType.PostgreSQL, Quote, schema, names))
            {
                sb.AppendLine($"    , {constraint.TrimStart()}");
            }

            sb.AppendLine(");");
            sb.AppendLine();

            var indexes = ConstraintSql.CreateIndexes(table, DatabaseType.PostgreSQL, Quote, names);
            if (!string.IsNullOrEmpty(indexes))
            {
                sb.Append(indexes);
                sb.AppendLine();
            }

            var rls = RlsSql.GenerateTableRls(table, DatabaseType.PostgreSQL, Quote);
            if (!string.IsNullOrEmpty(rls))
            {
                sb.Append(rls);
                sb.AppendLine();
            }
        }

        if (schema.Relations != null && schema.Relations.Any())
        {
            foreach (var relation in schema.Relations)
            {
                var sourceTable = schema.Tables.FirstOrDefault(t => t.Id == relation.SourceTableId);
                var targetTable = schema.Tables.FirstOrDefault(t => t.Id == relation.TargetTableId);

                if (sourceTable == null || targetTable == null) continue;

                var sourceCol = sourceTable.Columns.FirstOrDefault(c => c.Id == relation.SourceColumnId);
                var targetCol = targetTable.Columns.FirstOrDefault(c => c.Id == relation.TargetColumnId);

                if (sourceCol == null || targetCol == null) continue;

                var actions = ReferentialActionSql.Clauses(relation.OnDelete, relation.OnUpdate, DatabaseType.PostgreSQL);

                sb.AppendLine($"ALTER TABLE {Quote(sourceTable.Name)} ADD CONSTRAINT {Quote(names.ClaimConstraint(sourceTable.Name, $"FK_{sourceTable.Name}_{targetTable.Name}_{sourceCol.Name}"))} FOREIGN KEY({Quote(sourceCol.Name)})");
                sb.AppendLine($"REFERENCES {Quote(targetTable.Name)} ({Quote(targetCol.Name)}){actions};");
                sb.AppendLine();
            }
        }

        TriggerProcedureSql.Append(sb, schema, DatabaseType.PostgreSQL);
        return sb.ToString();
    }

    private static string Quote(string identifier) => SqlIdentifier.DoubleQuoted(identifier);
}
