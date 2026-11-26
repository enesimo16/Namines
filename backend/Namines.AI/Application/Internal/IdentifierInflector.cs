using System;
using Namines.Core.Analysis;

namespace Namines.AI.Application;

/// <summary>
/// Tablo/sütun adlarını eşleştirmek için tüm yapıcı ve eleştirmen alt-ajanların
/// paylaştığı tekil tekilleştirme (singularize) ve normalizasyon kuralları.
/// </summary>
internal static class IdentifierInflector
{
    public static string NormalizeKey(string value)
        => SchemaIdConvention.Normalize(value).Replace("_", string.Empty, StringComparison.Ordinal);

    public static string Singularize(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var norm = name.Trim();

        if (norm.EndsWith("ies", StringComparison.OrdinalIgnoreCase) && norm.Length > 4)
            return norm[..^3] + "y";
        if (norm.EndsWith("ses", StringComparison.OrdinalIgnoreCase) && norm.Length > 4)
            return norm[..^2];
        if (norm.EndsWith("s", StringComparison.OrdinalIgnoreCase) &&
            !norm.EndsWith("ss", StringComparison.OrdinalIgnoreCase) &&
            norm.Length > 2)
            return norm[..^1];

        return norm;
    }
}
