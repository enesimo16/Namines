using System;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Namines.AI.Application;

/// <summary>
/// LLM çıktılarındaki markdown kod bloklarını ve gömülü JSON nesne/dizilerini
/// tüm alt-ajanlar arasında tek standartla ayıklayan dahili yardımcı.
/// </summary>
internal static class LlmPayloadParser
{
    private static readonly Regex CodeFenceRegex = new(
        @"^```[a-zA-Z0-9_-]*\s*|\s*```$",
        RegexOptions.Compiled | RegexOptions.Multiline);

    public static string StripCodeFences(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? string.Empty
            : CodeFenceRegex.Replace(raw, string.Empty).Trim();

    public static string ExtractJsonObject(string? raw)
        => ExtractDelimited(raw, '{', '}');

    public static string ExtractJsonArray(string? raw)
        => ExtractDelimited(raw, '[', ']');

    public static string ReadString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString() ?? string.Empty
            : string.Empty;

    private static string ExtractDelimited(string? raw, char open, char close)
    {
        var cleaned = StripCodeFences(raw);
        if (cleaned.Length == 0) return string.Empty;

        var start = cleaned.IndexOf(open);
        var end = cleaned.LastIndexOf(close);
        if (start < 0 || end <= start) return cleaned;

        return JsonSanitizerPreprocessor.Sanitize(cleaned[start..(end + 1)]);
    }
}
