using System;
using System.Collections.Generic;
using System.Text;

namespace Namines.Infrastructure.Services;

/// <summary>
/// <c>CREATE TRIGGER ... BEGIN ... END;</c> blokları, PostgreSQL dolar alıntılı (<c>$$...$$</c> / <c>$tag$...$tag$</c>)
/// gövdeler, <c>CASE ... END</c> ifadeleri, PL/pgSQL <c>END IF / END LOOP / END CASE</c> kapanışları,
/// MSSQL <c>GO</c> ayraçları, string literalleri ve yorumlar içindeki noktalı virgülleri bozmadan
/// DDL betiğini çalıştırılabilir ifadelere ayıran yardımcı.
/// </summary>
internal static class SqlScriptSplitter
{
    public static IReadOnlyList<string> SplitStatements(string? script)
    {
        if (string.IsNullOrWhiteSpace(script))
            return Array.Empty<string>();

        var statements = new List<string>();
        var current = new StringBuilder();
        var beginDepth = 0;
        var caseDepth = 0;
        var inSingle = false;
        var inDouble = false;
        var inLineComment = false;
        var inBlockComment = false;
        string? dollarTag = null;

        for (var i = 0; i < script.Length; i++)
        {
            var c = script[i];
            var next = i + 1 < script.Length ? script[i + 1] : '\0';

            if (inLineComment)
            {
                current.Append(c);
                if (c == '\n') inLineComment = false;
                continue;
            }

            if (inBlockComment)
            {
                current.Append(c);
                if (c == '*' && next == '/')
                {
                    current.Append(next);
                    i++;
                    inBlockComment = false;
                }
                continue;
            }

            if (dollarTag is not null)
            {
                if (c == '$' && script.AsSpan(i).StartsWith(dollarTag, StringComparison.Ordinal))
                {
                    current.Append(dollarTag);
                    i += dollarTag.Length - 1;
                    dollarTag = null;
                    continue;
                }

                current.Append(c);
                continue;
            }

            if (inSingle)
            {
                current.Append(c);
                if (c == '\'')
                {
                    if (next == '\'')
                    {
                        current.Append(next);
                        i++;
                    }
                    else
                    {
                        inSingle = false;
                    }
                }
                continue;
            }

            if (inDouble)
            {
                current.Append(c);
                if (c == '"')
                {
                    if (next == '"')
                    {
                        current.Append(next);
                        i++;
                    }
                    else
                    {
                        inDouble = false;
                    }
                }
                continue;
            }

            if (c == '-' && next == '-')
            {
                inLineComment = true;
                current.Append(c).Append(next);
                i++;
                continue;
            }

            if (c == '/' && next == '*')
            {
                inBlockComment = true;
                current.Append(c).Append(next);
                i++;
                continue;
            }

            if (c == '$' && TryReadDollarTag(script, i, out var tag))
            {
                dollarTag = tag;
                current.Append(tag);
                i += tag.Length - 1;
                continue;
            }

            if (c == '\'') { inSingle = true; current.Append(c); continue; }
            if (c == '"') { inDouble = true; current.Append(c); continue; }

            if (IsWordBoundaryBefore(script, i) && IsIdentifierChar(c))
            {
                var wordEnd = i;
                while (wordEnd < script.Length && IsIdentifierChar(script[wordEnd]))
                    wordEnd++;

                var word = script.AsSpan(i, wordEnd - i);

                // MSSQL tek satırlık `GO` yığın ayracı
                if (beginDepth == 0 &&
                    caseDepth == 0 &&
                    word.Equals("GO", StringComparison.OrdinalIgnoreCase) &&
                    IsStandaloneGoLine(script, i, wordEnd))
                {
                    FlushStatement(current, statements);
                    i = wordEnd - 1;
                    continue;
                }

                if (word.Equals("BEGIN", StringComparison.OrdinalIgnoreCase))
                {
                    // `BEGIN;` veya `BEGIN TRANSACTION / WORK / DEFERRED / IMMEDIATE / EXCLUSIVE` blok açmaz.
                    if (!IsTransactionBegin(script, wordEnd))
                        beginDepth++;
                }
                else if (word.Equals("CASE", StringComparison.OrdinalIgnoreCase))
                {
                    caseDepth++;
                }
                else if (word.Equals("END", StringComparison.OrdinalIgnoreCase))
                {
                    var nextWord = PeekNextWord(script, wordEnd);
                    if (nextWord.Equals("IF", StringComparison.OrdinalIgnoreCase) ||
                        nextWord.Equals("LOOP", StringComparison.OrdinalIgnoreCase) ||
                        nextWord.Equals("WHILE", StringComparison.OrdinalIgnoreCase) ||
                        nextWord.Equals("REPEAT", StringComparison.OrdinalIgnoreCase))
                    {
                        // PL/pgSQL & MySQL `IF ... END IF;` / `LOOP ... END LOOP;` kendi `BEGIN`'ini açmaz.
                    }
                    else if (nextWord.Equals("CASE", StringComparison.OrdinalIgnoreCase))
                    {
                        if (caseDepth > 0) caseDepth--;
                    }
                    else if (caseDepth > 0)
                    {
                        caseDepth--;
                    }
                    else if (beginDepth > 0)
                    {
                        beginDepth--;
                    }
                }

                current.Append(word);
                i = wordEnd - 1;
                continue;
            }

            if (c == ';' && beginDepth == 0 && caseDepth == 0)
            {
                FlushStatement(current, statements);
                continue;
            }

            current.Append(c);
        }

        FlushStatement(current, statements);
        return statements;
    }

    private static void FlushStatement(StringBuilder current, List<string> statements)
    {
        var trimmed = current.ToString().Trim();
        if (trimmed.Length > 0 && !IsCommentOnly(trimmed))
            statements.Add(trimmed);
        current.Clear();
    }

    private static bool TryReadDollarTag(string s, int start, out string tag)
    {
        tag = string.Empty;
        if (start + 1 >= s.Length) return false;

        if (s[start + 1] == '$')
        {
            tag = "$$";
            return true;
        }

        if (!char.IsLetter(s[start + 1]) && s[start + 1] != '_')
            return false;

        var end = start + 2;
        while (end < s.Length && IsIdentifierChar(s[end]))
            end++;

        if (end < s.Length && s[end] == '$')
        {
            tag = s[start..(end + 1)];
            return true;
        }

        return false;
    }

    private static ReadOnlySpan<char> PeekNextWord(string s, int fromIndex)
    {
        var k = fromIndex;
        while (k < s.Length && char.IsWhiteSpace(s[k]))
            k++;

        if (k >= s.Length || !IsIdentifierChar(s[k]))
            return ReadOnlySpan<char>.Empty;

        var end = k;
        while (end < s.Length && IsIdentifierChar(s[end]))
            end++;

        return s.AsSpan(k, end - k);
    }

    private static bool IsTransactionBegin(string s, int afterBeginIndex)
    {
        var k = afterBeginIndex;
        while (k < s.Length && char.IsWhiteSpace(s[k]))
            k++;

        if (k >= s.Length || s[k] == ';')
            return true;

        var next = PeekNextWord(s, afterBeginIndex);
        return next.Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase) ||
               next.Equals("TRAN", StringComparison.OrdinalIgnoreCase) ||
               next.Equals("WORK", StringComparison.OrdinalIgnoreCase) ||
               next.Equals("DEFERRED", StringComparison.OrdinalIgnoreCase) ||
               next.Equals("IMMEDIATE", StringComparison.OrdinalIgnoreCase) ||
               next.Equals("EXCLUSIVE", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStandaloneGoLine(string s, int wordStart, int wordEnd)
    {
        var b = wordStart - 1;
        while (b >= 0 && s[b] is ' ' or '\t')
            b--;
        if (b >= 0 && s[b] is not ('\n' or '\r'))
            return false;

        var a = wordEnd;
        while (a < s.Length && s[a] is ' ' or '\t')
            a++;
        return a >= s.Length || s[a] is '\n' or '\r' || (a + 1 < s.Length && s[a] == '-' && s[a + 1] == '-');
    }

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static bool IsWordBoundaryBefore(string s, int index)
        => index == 0 || !IsIdentifierChar(s[index - 1]);

    private static bool IsCommentOnly(string chunk)
    {
        var i = 0;
        while (i < chunk.Length)
        {
            while (i < chunk.Length && char.IsWhiteSpace(chunk[i])) i++;
            if (i >= chunk.Length) return true;

            if (i + 1 < chunk.Length && chunk[i] == '-' && chunk[i + 1] == '-')
            {
                while (i < chunk.Length && chunk[i] != '\n') i++;
                continue;
            }

            if (i + 1 < chunk.Length && chunk[i] == '/' && chunk[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < chunk.Length && !(chunk[i] == '*' && chunk[i + 1] == '/')) i++;
                i += 2;
                continue;
            }

            return false;
        }

        return true;
    }
}
