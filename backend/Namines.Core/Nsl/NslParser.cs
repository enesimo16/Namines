using System;
using Namines.Core.Analysis;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Namines.Core.Models;

namespace Namines.Core.Nsl;

/// <summary>Ayrıştırma hatası — satır numarasıyla, çünkü "geçersiz NSL" tek başına işe yaramaz.</summary>
public sealed class NslParseException : Exception
{
    public NslParseException(int line, string message)
        : base($"Line {line}: {message}") => Line = line;

    public int Line { get; }
}

/// <summary>
/// <c>.nsl</c> metnini şemaya çevirir (new-phase/04-NSL-SCHEMA-IR.md §2).
///
/// <b>Satır tabanlı, token tabanlı değil.</b> Tam bir sözcüksel çözümleyici +
/// özyinelemeli iniş ayrıştırıcısı yazmak, biçim bugünkü hâlinde satır başına bir
/// bildirim taşıdığı için karşılığını vermezdi. Biçim iç içe ifadeler kazandığında
/// (view SQL'i, hesaplanmış kolonlar) gerçek bir ayrıştırıcıya geçilmeli — o zaman
/// bu sınıf değişir, çağıranlar değişmez.
///
/// <b>Tanımadığı satırda PATLAR, atlamaz.</b> Sessizce atlamak, yazım hatası
/// içeren bir kısıtın kaybolması ve kullanıcının şemasını eksik geri alması
/// demektir — ve bunu ancak veritabanı reddettiğinde fark eder.
/// </summary>
public static class NslParser
{
    public static DatabaseSchema Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var schema = new DatabaseSchema { Name = string.Empty };
        var pendingRelations = new List<(SchemaTable From, string FromColumn, string ToTable, string ToColumn, string OnDelete, string OnUpdate)>();

        SchemaTable? current = null;
        SchemaEnum? currentEnum = null;
        var lineNumber = 0;

        foreach (var raw in text.Split('\n'))
        {
            lineNumber++;
            var line = StripComment(raw).Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("nsl ", StringComparison.Ordinal)) continue;

            if (line.StartsWith("project ", StringComparison.Ordinal))
            {
                schema.Name = ReadQuoted(line, lineNumber);
                continue;
            }

            // project/table bloklarının içindeki basit ayarlar (engine, naming).
            // Modelde karşılıkları yok; ATLANMASI güvenli çünkü şema anlamını
            // değiştirmiyorlar, yalnızca derleme hedefini bildiriyorlar.
            if (current is null && (line.StartsWith("engine ", StringComparison.Ordinal) ||
                                    line.StartsWith("default_schema ", StringComparison.Ordinal) ||
                                    line.StartsWith("naming ", StringComparison.Ordinal)))
                continue;

            if (line == "}")
            {
                current = null;
                currentEnum = null;
                continue;
            }

            if (line.StartsWith("enum ", StringComparison.Ordinal))
            {
                if (current is not null)
                    throw new NslParseException(lineNumber, $"Table '{current.Name}' was never closed with '}}'.");
                if (currentEnum is not null)
                    throw new NslParseException(lineNumber, $"Enum '{currentEnum.Name}' was never closed before another enum.");

                var openBrace = line.IndexOf('{');
                var closeBrace = line.LastIndexOf('}');
                var rawEnumHeader = openBrace >= 0 ? line[5..openBrace] : line[5..];
                var enumName = Unquote(rawEnumHeader.Trim());
                var parsedEnum = new SchemaEnum
                {
                    Id = Guid.NewGuid().ToString(),
                    Name = enumName,
                    StableUuid = SchemaIdentity.ForTable("enum:" + enumName),
                };
                schema.Enums.Add(parsedEnum);

                // Tek satırlık enum (`enum status_kind { pending paid }`) bloğu hemen kapatır;
                // aksi halde sonraki tablo bildirimleri enum değeri olarak yutulurdu.
                if (openBrace >= 0 && closeBrace > openBrace)
                {
                    var inlineBody = line[(openBrace + 1)..closeBrace];
                    foreach (var val in SplitEnumValues(inlineBody))
                        parsedEnum.Values.Add(Unquote(val));
                    currentEnum = null;
                }
                else
                {
                    currentEnum = parsedEnum;
                }
                continue;
            }

            if (currentEnum is not null)
            {
                if (line.StartsWith("table ", StringComparison.Ordinal))
                    throw new NslParseException(lineNumber, $"Enum '{currentEnum.Name}' was not closed before table declaration.");

                if (line.EndsWith("}", StringComparison.Ordinal))
                {
                    var beforeBrace = line[..^1].Trim();
                    foreach (var val in SplitEnumValues(beforeBrace))
                        currentEnum.Values.Add(Unquote(val));
                    currentEnum = null;
                    continue;
                }

                // Enum bloğu içindeki her satır bir değerdir (virgül/boşluk ayrımını da temizle).
                foreach (var val in SplitEnumValues(line))
                    currentEnum.Values.Add(Unquote(val));
                continue;
            }

            if (line.StartsWith("table ", StringComparison.Ordinal))
            {
                var name = Unquote(line[6..].Replace("{", string.Empty).Trim());
                current = new SchemaTable
                {
                    Id = Guid.NewGuid().ToString(),
                    Name = name,
                    // Kimlik ADDAN türetiliyor, rastgele DEĞİL. Rastgele olsaydı aynı
                    // dosyanın iki ayrıştırması birbirinden farklı görünür ve iki sürümü
                    // karşılaştıran her araç "her şey silinip yeniden yaratıldı" derdi.
                    // Bu, SchemaIdentity'de introspection için düzeltilen hatanın birebir
                    // aynısı; @uuid varsa (ParseTableMember'da) o geçerli olur ve yeniden
                    // adlandırma yine ayırt edilebilir.
                    StableUuid = SchemaIdentity.ForTable(name),
                };
                schema.Tables.Add(current);
                continue;
            }

            if (current is null)
                throw new NslParseException(lineNumber, $"Unexpected statement outside a table: '{line}'.");

            ParseTableMember(schema, current, line, lineNumber, pendingRelations);
        }

        // Kapanmayan blok, dosyanın YARIM olduğu anlamına gelir (kesilmiş bir
        // kopyala-yapıştır, eksik indirme). Sessizce kabul etmek, eksik bir şemayı
        // tam sanmak demek — ve iki sürümü karşılaştıran bir araç bunu "kalan her
        // şey silinmiş" diye raporlar.
        if (current is not null)
            throw new NslParseException(lineNumber,
                $"Table '{current.Name}' was never closed with '}}'. The file looks truncated.");

        if (currentEnum is not null)
            throw new NslParseException(lineNumber,
                $"Enum '{currentEnum.Name}' was never closed with '}}'. The file looks truncated.");

        ResolveRelations(schema, pendingRelations);
        return schema;
    }

    private static void ParseTableMember(
        DatabaseSchema schema, SchemaTable table, string line, int lineNumber,
        List<(SchemaTable, string, string, string, string, string)> pendingRelations)
    {
        if (line.StartsWith("@uuid(", StringComparison.Ordinal))
        {
            table.StableUuid = ReadQuoted(line, lineNumber);
            return;
        }

        if (line.StartsWith("primary key ", StringComparison.Ordinal))
        {
            foreach (var name in ReadList(line, lineNumber))
            {
                var column = FindColumn(table, name, lineNumber);
                column.IsPK = true;
                // Bileşik anahtarın parçası nullable olamaz; NSL016.
                column.IsNullable = false;
            }
            return;
        }

        if (line.StartsWith("unique (", StringComparison.Ordinal))
        {
            table.Uniques.Add(new SchemaUnique
            {
                Id = Guid.NewGuid().ToString(),
                Name = ReadName(line),
                ColumnIds = ReadList(line, lineNumber).Select(n => FindColumn(table, n, lineNumber).Id).ToList(),
            });
            return;
        }

        if (line.StartsWith("index (", StringComparison.Ordinal))
        {
            var index = new SchemaIndex
            {
                Id = Guid.NewGuid().ToString(),
                Name = ReadName(line),
                IsUnique = ContainsKeyword(line, "unique"),
                Where = ReadWhere(line),
            };

            foreach (var entry in ReadList(line, lineNumber))
            {
                var descending = entry.EndsWith(" desc", StringComparison.OrdinalIgnoreCase);
                var name = descending ? entry[..^5].Trim() : entry;
                index.Columns.Add(new SchemaIndexColumn
                {
                    ColumnId = FindColumn(table, name, lineNumber).Id,
                    Descending = descending,
                });
            }

            table.Indexes.Add(index);
            return;
        }

        if (line.StartsWith("check ", StringComparison.Ordinal))
        {
            table.Checks.Add(new SchemaCheck
            {
                Id = Guid.NewGuid().ToString(),
                Name = ReadName(line),
                Expression = ReadQuoted(line, lineNumber),
            });
            return;
        }

        if (line.StartsWith("fk (", StringComparison.Ordinal))
        {
            pendingRelations.Add(ParseForeignKey(table, line, lineNumber));
            return;
        }

        // Buraya düşen her satır bir kolon bildirimi olmalı.
        ParseColumnIntoTable(schema, table, line, lineNumber, pendingRelations);
    }

    private static void ParseColumnIntoTable(
        DatabaseSchema schema,
        SchemaTable table,
        string line,
        int lineNumber,
        List<(SchemaTable, string, string, string, string, string)> pendingRelations)
    {
        var uuid = line.Contains("@uuid(", StringComparison.Ordinal) ? ReadQuoted(line, lineNumber, "@uuid(") : null;
        var defaultValue = ReadDefault(line);

        // Nitelik gövdelerini yalnızca kendi dengeli parantezi kadar kes — aksi hâlde
        // `default('x') not null` gibi sıralamalarda sondaki `not null` sessizce düşerdi.
        var stripped = StripAttributeSpans(line, "@uuid(", "default(", "generated(", "collate(");

        // Eğer kullanıcı `default 'active'` şeklinde parantezsiz varsayılan yazdıysa yakala.
        if (defaultValue is null)
            defaultValue = ReadBareDefault(stripped, out stripped);

        // Satır içi FK (`fk -> users(id)` / `fk -> users.id` / `references users(id)`) bildirimi varsa ayır.
        var inlineFk = ExtractInlineForeignKey(stripped, lineNumber, out stripped);

        var parts = stripped.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            throw new NslParseException(lineNumber, $"Could not read a column declaration from '{line}'.");

        // Tip belirteci HARFLE başlamalı. Bu kontrol olmadan yazım hatası içeren
        // bir kısıt ("uniqe (id)") sessizce "uniqe" adlı, tipi "(id)" olan bir
        // HAYALET KOLONA dönüşüyordu — kısıt kayboluyor, şema eksik geri geliyor
        // ve kullanıcı bunu ancak veritabanı reddedince fark ediyordu.
        if (!char.IsLetter(parts[1][0]))
            throw new NslParseException(lineNumber,
                $"'{parts[0]}' is not a known statement, and '{line}' is not a valid column declaration.");

        var name = Unquote(parts[0]);

        var typeToken = parts[1];
        // Önce dizi sonekini ayır (`enum(order_status)[]` da dahil).
        var isArray = typeToken.EndsWith("[]", StringComparison.Ordinal);
        if (isArray) typeToken = typeToken[..^2];

        string? enumRef = null;
        if (typeToken.StartsWith("enum(", StringComparison.OrdinalIgnoreCase))
        {
            var close = typeToken.IndexOf(')');
            if (close < 0)
                throw new NslParseException(lineNumber, $"'{typeToken}' is missing a closing ')'.");

            enumRef = Unquote(typeToken[5..close]);
            typeToken = "text";
        }
        else
        {
            // Model `enum(x)` yerine doğrudan tanımlı enum adını yazdıysa yine bağla.
            var unquotedType = Unquote(typeToken);
            if (schema.Enums.Any(e => string.Equals(e.Name, unquotedType, StringComparison.OrdinalIgnoreCase)))
            {
                enumRef = schema.Enums.First(e => string.Equals(e.Name, unquotedType, StringComparison.OrdinalIgnoreCase)).Name;
                typeToken = "text";
            }
        }

        var (type, length, scale) = ParseType(typeToken);
        var isPk = ContainsKeyword(stripped, "pk");
        var isInlineUnique = ContainsKeyword(stripped, "unique");

        // "no identity" ÖNCE aranıyor: "identity" araması ona da eşleşir ve sıra
        // ters olsaydı "no identity" sessizce "identity" olarak okunurdu.
        bool? identity = ContainsKeyword(stripped, "no identity") ? false
            : ContainsKeyword(stripped, "identity") ? true
            : null;

        var colId = Guid.NewGuid().ToString();
        table.Columns.Add(new SchemaColumn
        {
            Id = colId,
            Name = name,
            Type = type,
            Length = length,
            Scale = scale,
            IsPK = isPk,
            IsFK = inlineFk is not null,
            // Yazıcı PK için "not null" yazmıyor (gereksiz gürültü); okuyucu da
            // PK'yı her zaman NOT NULL saymalı, yoksa round-trip bozulur.
            IsNullable = !isPk && !ContainsKeyword(stripped, "not null"),
            DefaultValue = defaultValue,
            Identity = identity,
            EnumRef = enumRef,
            IsArray = isArray,
            Generated = ReadParenthesised(line, "generated"),
            Collation = ReadParenthesised(line, "collate"),
            StableUuid = uuid ?? SchemaIdentity.ForColumn(table.Name, name),
        });

        if (inlineFk is var (targetTable, targetColumn, onDelete, onUpdate))
        {
            pendingRelations.Add((table, name, targetTable, targetColumn, onDelete, onUpdate));
        }

        if (isInlineUnique && !isPk &&
            !table.Uniques.Any(u => u.ColumnIds.Count == 1 && u.ColumnIds[0] == colId))
        {
            table.Uniques.Add(new SchemaUnique
            {
                Id = Guid.NewGuid().ToString(),
                Name = $"uq_{table.Name}_{name}",
                ColumnIds = new List<string> { colId },
            });
        }
    }

    private static (string Type, int? Length, int? Scale) ParseType(string token)
    {
        var open = token.IndexOf('(');
        if (open < 0) return (token.ToUpperInvariant(), null, null);

        var close = token.IndexOf(')', open);
        if (close < 0) return (token[..open].ToUpperInvariant(), null, null);

        var typeName = token[..open].ToUpperInvariant();
        var inner = token[(open + 1)..close];
        var comma = inner.IndexOf(',');
        if (comma >= 0)
        {
            var leftOk = int.TryParse(inner[..comma].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p);
            var rightOk = int.TryParse(inner[(comma + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s);
            return leftOk && rightOk && p > 0 && s >= 0
                ? (typeName, p, s)
                : (typeName, null, null);
        }

        return int.TryParse(inner.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var length)
            ? (typeName, length, null)
            : (typeName, null, null);
    }

    private static (SchemaTable, string, string, string, string, string) ParseForeignKey(
        SchemaTable table, string line, int lineNumber)
    {
        var arrow = line.IndexOf("->", StringComparison.Ordinal);
        if (arrow < 0) throw new NslParseException(lineNumber, "A foreign key needs '->'.");

        var sourceColumn = ReadList(line[..arrow], lineNumber).FirstOrDefault()
            ?? throw new NslParseException(lineNumber, "A foreign key needs a source column.");

        var target = line[(arrow + 2)..].Trim();
        var (targetTable, targetColumn) = ParseFkTarget(target, lineNumber);

        return (table, sourceColumn, targetTable, targetColumn,
            ReadAction(line, "on delete"), ReadAction(line, "on update"));
    }

    private static (string Table, string Column) ParseFkTarget(string targetText, int lineNumber)
    {
        var open = targetText.IndexOf('(');
        var close = targetText.IndexOf(')');
        if (open >= 0 && close > open)
        {
            return (
                Unquote(targetText[..open].Trim()),
                Unquote(targetText[(open + 1)..close].Trim()));
        }

        // LLM'ler zaman zaman `orders.id` noktalı sözdizimi üretebilir.
        var spaceIdx = targetText.IndexOf(' ');
        var head = (spaceIdx >= 0 ? targetText[..spaceIdx] : targetText).Trim();
        var dot = head.IndexOf('.');
        if (dot > 0 && dot < head.Length - 1)
        {
            return (Unquote(head[..dot].Trim()), Unquote(head[(dot + 1)..].Trim()));
        }

        throw new NslParseException(lineNumber, "A foreign key target must look like table(column) or table.column.");
    }

    private static (string TargetTable, string TargetColumn, string OnDelete, string OnUpdate)? ExtractInlineForeignKey(
        string stripped,
        int lineNumber,
        out string remainder)
    {
        remainder = stripped;
        var fkIdx = IndexOfWordOutsideQuotes(stripped, "fk");
        var refIdx = IndexOfWordOutsideQuotes(stripped, "references");

        int clauseStart;
        string targetPart;
        if (fkIdx >= 0)
        {
            var arrow = stripped.IndexOf("->", fkIdx + 2, StringComparison.Ordinal);
            if (arrow < 0)
                return null;

            clauseStart = fkIdx;
            targetPart = stripped[(arrow + 2)..].Trim();
        }
        else if (refIdx >= 0)
        {
            clauseStart = refIdx;
            targetPart = stripped[(refIdx + "references".Length)..].Trim();
        }
        else
        {
            return null;
        }

        var (targetTable, targetColumn) = ParseFkTarget(targetPart, lineNumber);
        remainder = stripped[..clauseStart].TrimEnd();
        return (targetTable, targetColumn, ReadAction(targetPart, "on delete"), ReadAction(targetPart, "on update"));
    }

    private static IEnumerable<string> SplitEnumValues(string text)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        char? quote = null;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\' && quote is not null && i + 1 < text.Length)
            {
                sb.Append(c).Append(text[++i]);
                continue;
            }

            if (c is '"' or '\'' && (quote is null || quote == c))
            {
                quote = quote is null ? c : null;
                sb.Append(c);
                continue;
            }

            if (quote is null && (char.IsWhiteSpace(c) || c == ','))
            {
                if (sb.Length > 0)
                {
                    list.Add(sb.ToString());
                    sb.Clear();
                }
                continue;
            }

            sb.Append(c);
        }

        if (sb.Length > 0)
            list.Add(sb.ToString());

        return list;
    }

    private static void ResolveRelations(
        DatabaseSchema schema,
        List<(SchemaTable From, string FromColumn, string ToTable, string ToColumn, string OnDelete, string OnUpdate)> pending)
    {
        foreach (var (from, fromColumn, toTable, toColumn, onDelete, onUpdate) in pending)
        {
            var target = schema.Tables.FirstOrDefault(t =>
                string.Equals(t.Name, toTable, StringComparison.OrdinalIgnoreCase));

            // İleriye referans mümkün olsun diye ilişkiler SONDA çözülüyor: bir tablo
            // kendisinden sonra tanımlanan bir tabloya referans verebilmeli.
            if (target is null)
                throw new NslParseException(0, $"Foreign key targets unknown table '{toTable}'.");

            var source = from.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, fromColumn, StringComparison.OrdinalIgnoreCase))
                ?? throw new NslParseException(0, $"Foreign key source column '{fromColumn}' does not exist.");

            var targetCol = target.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, toColumn, StringComparison.OrdinalIgnoreCase))
                ?? throw new NslParseException(0, $"Foreign key target column '{toColumn}' does not exist.");

            source.IsFK = true;

            schema.Relations.Add(new SchemaRelation
            {
                Id = Guid.NewGuid().ToString(),
                Type = "many-to-one",
                SourceTableId = from.Id,
                SourceColumnId = source.Id,
                TargetTableId = target.Id,
                TargetColumnId = targetCol.Id,
                OnDelete = ParseAction(onDelete),
                OnUpdate = ParseAction(onUpdate),
            });
        }
    }

    // ── Küçük yardımcılar ────────────────────────────────────────────────────

    /// <summary>
    /// Yorumu atar ama TIRNAK İÇİNDEKİ '//' dizisini korur — bir CHECK ifadesi ya
    /// da URL varsayılanı '//' içerebilir ve onu yorum sanmak ifadeyi keser.
    /// </summary>
    internal static string StripComment(string line)
    {
        char? quote = null;
        for (var i = 0; i < line.Length - 1; i++)
        {
            if (line[i] == '\\' && quote is not null) { i++; continue; }
            if (line[i] is '"' or '\'' && (quote is null || quote == line[i]))
                quote = quote is null ? line[i] : null;
            else if (quote is null && line[i] == '/' && line[i + 1] == '/')
                return line[..i];
        }
        return line;
    }

    private static string StripAttributeSpans(string line, params string[] markers)
    {
        var sb = new StringBuilder(line.Length);
        var i = 0;
        while (i < line.Length)
        {
            var matched = false;
            foreach (var marker in markers)
            {
                if (!line.AsSpan(i).StartsWith(marker, StringComparison.OrdinalIgnoreCase)) continue;
                var openIdx = i + marker.Length - 1;
                var endIdx = FindClosingParen(line, openIdx);
                i = endIdx >= 0 ? endIdx + 1 : line.Length;
                sb.Append(' ');
                matched = true;
                break;
            }
            if (!matched)
            {
                sb.Append(line[i]);
                i++;
            }
        }
        return sb.ToString();
    }

    private static int FindClosingParen(string line, int openIndex)
    {
        var depth = 0;
        char? quote = null;
        for (var i = openIndex; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '\\' && quote is not null && i + 1 < line.Length) { i++; continue; }
            if (ch is '"' or '\'' && (quote is null || quote == ch))
            {
                quote = quote is null ? ch : null;
                continue;
            }
            if (quote is not null) continue;
            if (ch == '(') depth++;
            else if (ch == ')' && --depth == 0) return i;
        }
        return -1;
    }

    private static string? ReadBareDefault(string line, out string strippedLine)
    {
        strippedLine = line;
        var idx = IndexOfWordOutsideQuotes(line, "default");
        if (idx < 0) return null;

        var afterIdx = idx + "default".Length;
        while (afterIdx < line.Length && char.IsWhiteSpace(line[afterIdx])) afterIdx++;
        if (afterIdx >= line.Length) return null;

        // Parantezli biçim `default(...)` zaten ReadDefault'ta işlendi.
        if (line[afterIdx] == '(') return null;

        int endIdx;
        if (line[afterIdx] is '\'' or '"')
        {
            var q = line[afterIdx];
            endIdx = afterIdx + 1;
            while (endIdx < line.Length)
            {
                if (line[endIdx] == '\\' && endIdx + 1 < line.Length) { endIdx += 2; continue; }
                if (line[endIdx] == q) { endIdx++; break; }
                endIdx++;
            }
        }
        else
        {
            endIdx = afterIdx;
            while (endIdx < line.Length && !char.IsWhiteSpace(line[endIdx])) endIdx++;
        }

        var val = line[afterIdx..endIdx].Trim();
        strippedLine = string.Concat(line[..idx], " ", line[endIdx..]);
        return val;
    }

    private static int IndexOfWordOutsideQuotes(string text, string word)
    {
        var stripped = RemoveQuoted(text);
        var idx = stripped.IndexOf(word, StringComparison.OrdinalIgnoreCase);
        while (idx >= 0)
        {
            var before = idx == 0 || !char.IsLetterOrDigit(stripped[idx - 1]) && stripped[idx - 1] != '_';
            var afterIdx = idx + word.Length;
            var after = afterIdx >= stripped.Length || (!char.IsLetterOrDigit(stripped[afterIdx]) && stripped[afterIdx] != '_');
            if (before && after) return idx;
            idx = stripped.IndexOf(word, idx + 1, StringComparison.OrdinalIgnoreCase);
        }
        return -1;
    }

    private static SchemaColumn FindColumn(SchemaTable table, string name, int lineNumber) =>
        table.Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? throw new NslParseException(lineNumber, $"Column '{name}' is not declared in table '{table.Name}'.");

    private static List<string> ReadList(string line, int lineNumber)
    {
        var open = line.IndexOf('(');
        var close = line.IndexOf(')', open + 1);
        if (open < 0 || close < 0)
            throw new NslParseException(lineNumber, $"Expected a parenthesised column list in '{line}'.");

        return line[(open + 1)..close]
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => Unquote(part.Trim()))
            .ToList();
    }

    private static string? ReadName(string line)
    {
        var marker = line.IndexOf("name:", StringComparison.Ordinal);
        if (marker < 0) return null;

        var value = line[(marker + 5)..].Trim();
        var end = value.IndexOf(' ');
        return Unquote(end < 0 ? value : value[..end]);
    }

    private static string? ReadWhere(string line)
    {
        var marker = line.IndexOf("where ", StringComparison.Ordinal);
        if (marker < 0) return null;

        var rest = line[(marker + 6)..].Trim();
        return rest.StartsWith('"') ? ReadQuotedFrom(rest) : null;
    }

    private static string? ReadDefault(string line) => ReadParenthesised(line, "default");

    /// <summary>
    /// <c>keyword(...)</c> biçimindeki bir niteliğin içeriğini okur.
    ///
    /// İç içe parantezler sayılıyor: <c>generated(round(a * b, 2))</c> ifadesinde
    /// ilk <c>)</c>'de durmak ifadeyi ortasından keser ve ortaya çalışmayan bir
    /// DDL çıkarır — üstelik hata, ifade geçerli göründüğü için ancak veritabanı
    /// reddedince anlaşılır.
    /// </summary>
    private static string? ReadParenthesised(string line, string keyword)
    {
        var marker = line.IndexOf(keyword + "(", StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return null;

        var openIdx = marker + keyword.Length;
        var closeIdx = FindClosingParen(line, openIdx);
        return closeIdx > openIdx ? line[(openIdx + 1)..closeIdx] : null;
    }

    private static string ReadAction(string line, string keyword)
    {
        var marker = line.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return "no action";

        var rest = line[(marker + keyword.Length)..].Trim();
        foreach (var candidate in new[] { "no action", "set null", "set default", "cascade", "restrict" })
            if (rest.StartsWith(candidate, StringComparison.OrdinalIgnoreCase)) return candidate;

        return "no action";
    }

    private static Enums.ReferentialAction ParseAction(string value) => value.ToLowerInvariant() switch
    {
        "cascade" => Enums.ReferentialAction.Cascade,
        "restrict" => Enums.ReferentialAction.Restrict,
        "set null" => Enums.ReferentialAction.SetNull,
        "set default" => Enums.ReferentialAction.SetDefault,
        _ => Enums.ReferentialAction.NoAction,
    };

    /// <summary>Anahtar kelimeyi tırnak dışında ve tam sözcük olarak arar.</summary>
    private static bool ContainsKeyword(string line, string keyword)
    {
        var stripped = RemoveQuoted(line);
        var index = stripped.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
        while (index >= 0)
        {
            var before = index == 0 || !char.IsLetterOrDigit(stripped[index - 1]);
            var afterIndex = index + keyword.Length;
            var after = afterIndex >= stripped.Length || !char.IsLetterOrDigit(stripped[afterIndex]);
            if (before && after) return true;
            index = stripped.IndexOf(keyword, index + 1, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    /// <summary>Tırnaklı bölümleri boşlukla değiştirir — anahtar kelime araması
    /// bir CHECK ifadesinin içindeki "not null" metnine takılmasın.</summary>
    private static string RemoveQuoted(string line)
    {
        var sb = new StringBuilder(line.Length);
        char? quote = null;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '\\' && quote is not null) { i++; continue; }
            if (line[i] is '"' or '\'' && (quote is null || quote == line[i]))
            {
                quote = quote is null ? line[i] : null;
                sb.Append(' ');
                continue;
            }
            sb.Append(quote is not null ? ' ' : line[i]);
        }
        return sb.ToString();
    }

    private static string ReadQuoted(string line, int lineNumber, string? after = null)
    {
        var start = after is null ? 0 : line.IndexOf(after, StringComparison.Ordinal);
        if (start < 0) throw new NslParseException(lineNumber, $"Expected '{after}' in '{line}'.");

        var quote = line.IndexOf('"', start);
        if (quote < 0) throw new NslParseException(lineNumber, $"Expected a quoted value in '{line}'.");

        return ReadQuotedFrom(line[quote..])
               ?? throw new NslParseException(lineNumber, $"Unterminated quoted value in '{line}'.");
    }

    private static string? ReadQuotedFrom(string text)
    {
        if (text.Length == 0 || text[0] != '"') return null;

        var sb = new StringBuilder();
        for (var i = 1; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length) { sb.Append(text[++i]); continue; }
            if (text[i] == '"') return sb.ToString();
            sb.Append(text[i]);
        }
        return null;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            return value[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
            return value[1..^1].Replace("\\'", "'").Replace("\\\\", "\\");
        return value;
    }
}
