using Namines.Core.Enums;
using Namines.Core.Analysis;
using System.Text;
using System.Linq;
using Namines.Core.Interfaces;
using Namines.Core.Models;

namespace Namines.Infrastructure.Generators.DdlGenerator;

/// <summary>
/// Oracle DDL generator.
/// - INT → NUMBER(10), BIGINT → NUMBER(19), VARCHAR/NVARCHAR → NVARCHAR2
/// - Auto-increment: Oracle 12c+ GENERATED ALWAYS AS IDENTITY
/// - Foreign keys via ALTER TABLE (ayrı blok)
/// - Her statement sonrasında noktalı virgül; PL/SQL bloğu gerekmez.
/// </summary>
public class OracleDdlGenerator : IDdlGenerator
{
    public string Generate(DatabaseSchema schema)
    {
        var sb = new StringBuilder();
        var names = new ObjectNameRegistry(DatabaseType.Oracle);

        foreach (var table in schema.Tables)
        {
            sb.AppendLine($"CREATE TABLE {Quote(table.Name)} (");

            var pkColumns = table.Columns.Where(c => c.IsPK).ToList();
            var lines = new List<string>();

            for (int i = 0; i < table.Columns.Count; i++)
            {
                var col = table.Columns[i];
                // Enum'a bağlı kolon kendi tipini enum'dan alır; motorun karşılığı
                // yoksa metin tipine + CHECK'e düşer (bkz. EnumSql).
                var oracleType = EnumSql.ColumnType(col, schema, DatabaseType.Oracle)
                              ?? MapToOracleType(col.Type, col.Length, col.Scale);
                var nullStr = col.IsNullable ? "NULL" : "NOT NULL";
                var defaultValue = DefaultValueSql.Translate(col.DefaultValue, DatabaseType.Oracle);
                var defaultStr = !string.IsNullOrWhiteSpace(defaultValue)
                    ? $" DEFAULT {defaultValue}"
                    : "";

                // Oracle 12c+ IDENTITY (auto-increment) — yalnızca TEK KOLONLU PK için.
                // Oracle bir tabloda yalnızca bir IDENTITY kolonuna izin verir (ORA-30673);
                // bileşik PK'nın iki kolonuna birden vermek geçersiz DDL üretir.
                var identityStr = IdentityPolicy.IsGenerated(col, pkColumns.Count)
                    ? " GENERATED ALWAYS AS IDENTITY"
                    : "";

                // Hesaplanan kolon tipini ifadeden alır ve NOT NULL/DEFAULT ile
                // birleşmez; o yüzden satırın tamamı ayrı kuruluyor.
                var generatedDef = ColumnFeatureSql.Generated(col, DatabaseType.Oracle);
                var collate = ColumnFeatureSql.Collate(col, DatabaseType.Oracle);
                oracleType = ColumnFeatureSql.ApplyArray(oracleType, col, DatabaseType.Oracle);

                lines.Add(generatedDef is not null
                    ? $"    {Quote(col.Name)} {(ColumnFeatureSql.TypePrecedesGenerated(DatabaseType.Oracle) ? oracleType + " " : string.Empty)}{generatedDef}"
                    // Oracle'da sıra bağlayıcı: tip DEFAULT ifade NOT NULL.
                    // Ters sıra ORA-00907 ile reddedilir; diğer beş motorda ise
                    // "NOT NULL DEFAULT" geçerli, o yüzden yalnızca burası farklı.
                    // Bkz. TypeMappingTests.Oracle_puts_default_before_not_null.
                    : $"    {Quote(col.Name)} {oracleType}{identityStr}{collate}{defaultStr} {nullStr}");
            }

            // Inline PK constraint
            if (pkColumns.Any())
            {
                var pkCols = string.Join(", ", pkColumns.Select(c => Quote(c.Name)));
                lines.Add($"    CONSTRAINT {Quote(names.ClaimConstraint(table.Name, $"PK_{table.Name}", createsIndex: true))} PRIMARY KEY ({pkCols})");
            }

            lines.AddRange(ConstraintSql.InlineConstraints(table, DatabaseType.Oracle, Quote, schema, names));

            sb.AppendLine(string.Join(",\n", lines));
            sb.AppendLine(");");
            sb.AppendLine();

            var indexes = ConstraintSql.CreateIndexes(table, DatabaseType.Oracle, Quote, names);
            if (!string.IsNullOrEmpty(indexes))
            {
                sb.Append(indexes);
                sb.AppendLine();
            }
        }

        // Foreign key constraints (ayrı ALTER TABLE blokları)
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

                // FK adı motor sınırına (Oracle 12c- uyumluluğu için 30) kayıt defteri üzerinden sığdırılır.
                var fkName = names.ClaimConstraint(sourceTable.Name, $"FK_{sourceTable.Name}_{targetTable.Name}_{sourceCol.Name}");

                var actions = ReferentialActionSql.Clauses(relation.OnDelete, relation.OnUpdate, DatabaseType.Oracle);

                sb.AppendLine($"ALTER TABLE {Quote(sourceTable.Name)}");
                sb.AppendLine($"    ADD CONSTRAINT {Quote(fkName)}");
                sb.AppendLine($"    FOREIGN KEY ({Quote(sourceCol.Name)})");
                sb.AppendLine($"    REFERENCES {Quote(targetTable.Name)} ({Quote(targetCol.Name)}){actions};");
                sb.AppendLine();
            }
        }

        TriggerProcedureSql.Append(sb, schema, DatabaseType.Oracle);
        return sb.ToString();
    }

    private static string MapToOracleType(string? type, int? length, int? scale = null)
    {
        return (type ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "INT" or "INTEGER" or "SMALLINT" or "TINYINT" => "NUMBER(10)",
            "BIGINT"                                        => "NUMBER(19)",
            "DECIMAL" or "NUMERIC"                          => (length, scale) switch
            {
                (int p, int s) => $"NUMBER({p},{s})",
                (int p, null)  => $"NUMBER({p})",
                _              => "NUMBER(18,4)"
            },
            "FLOAT" or "REAL"                               => "BINARY_FLOAT",
            "DOUBLE"                                        => "BINARY_DOUBLE",
            "VARCHAR"                                       => $"VARCHAR2({(length is > 0 ? length.Value : 255)})",
            "NVARCHAR"                                      => $"NVARCHAR2({(length is > 0 ? length.Value : 255)})",
            "CHAR"                                          => $"CHAR({(length is > 0 ? length.Value : 1)})",
            "TEXT" or "NTEXT"                               => "CLOB",
            // DATETIME2 buraya eklenmeden önce listede olmadığı için son satırdaki
            // NVARCHAR2(255)'e düşüyordu: tarih kolonu sessizce METİN oluyordu.
            "DATETIME" or "DATETIME2" or "TIMESTAMP"        => "TIMESTAMP",
            "TIMESTAMPTZ"                                   => "TIMESTAMP WITH TIME ZONE",
            "DATE"                                          => "DATE",
            "TIME"                                          => "INTERVAL DAY TO SECOND",
            "BIT" or "BOOLEAN"                              => "NUMBER(1)",
            "UNIQUEIDENTIFIER" or "UUID"                    => "RAW(16)",
            "BLOB" or "BINARY" or "VARBINARY"               => "BLOB",
            "JSON" or "JSONB"                               => "CLOB",
            _                                               => "NVARCHAR2(255)"
        };
    }

    private static string Quote(string identifier) => SqlIdentifier.DoubleQuoted(identifier);
}
