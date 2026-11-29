using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Namines.AI.Domain;
using Namines.Core.Analysis;
using Namines.Core.Models;

namespace Namines.AI.Application;

/// <summary>
/// <see cref="GenerateRequest"/> üzerindeki çoklu-kaynak alanlarını (kod dosyaları,
/// gözlemlenen JSON yanıtları, GitHub deposu, OpenAPI) tek merkezden ayrıştırır;
/// böylece <see cref="UnifiedAiService"/> ile API denetleyicisi aynı sınırları uygular.
/// </summary>
public static class GenerateRequestSourceParser
{
    public const string DefaultMultiSourcePrompt =
        "Analyze the provided source artifacts and produce a normalized relational database schema.";

    private const int MaxCodeFiles = 25;
    private const int MaxCodeFileChars = 64_000;
    private const int MaxObservedResponses = 20;
    private const int MaxObservedBodyChars = 64_000;

    private static readonly JsonSerializerOptions CaseInsensitiveJson = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private sealed class ObservedResponseDto
    {
        public string? Endpoint { get; set; }
        public string? Body { get; set; }

        [JsonPropertyName("bodyJson")]
        public string? BodyJson { get; set; }
    }

    public static IReadOnlyDictionary<string, string>? ParseCodeFiles(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(json, CaseInsensitiveJson);
            if (raw is null || raw.Count == 0)
                return null;

            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, content) in raw)
            {
                if (result.Count >= MaxCodeFiles)
                    break;
                if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(content))
                    continue;

                var trimmedContent = content.Length > MaxCodeFileChars
                    ? content[..MaxCodeFileChars]
                    : content;
                result[path.Trim()] = trimmedContent;
            }

            return result.Count > 0 ? result : null;
        }
        catch (JsonException)
        {
            // Hatalı JSON ek alanı tüm şema üretimini düşürmemeli; yalnızca kaynak atlanır.
            return null;
        }
    }

    public static IReadOnlyList<ObservedResponse>? ParseObservedResponses(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            var raw = JsonSerializer.Deserialize<List<ObservedResponseDto>>(json, CaseInsensitiveJson);
            if (raw is null || raw.Count == 0)
                return null;

            var result = new List<ObservedResponse>();
            foreach (var item in raw)
            {
                if (result.Count >= MaxObservedResponses)
                    break;

                var body = !string.IsNullOrWhiteSpace(item.Body) ? item.Body : item.BodyJson;
                if (string.IsNullOrWhiteSpace(item.Endpoint) || string.IsNullOrWhiteSpace(body))
                    continue;

                var boundedBody = body.Length > MaxObservedBodyChars
                    ? body[..MaxObservedBodyChars]
                    : body;
                result.Add(new ObservedResponse(item.Endpoint.Trim(), boundedBody));
            }

            return result.Count > 0 ? result : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static SchemaInputSourceKind DetermineSourceKind(
        bool hasImage,
        string? githubRepoUrl,
        IReadOnlyDictionary<string, string>? codeFiles,
        IReadOnlyList<ObservedResponse>? observedResponses,
        string? apiSpecUrl)
    {
        if (hasImage)
            return SchemaInputSourceKind.WhiteboardImage;
        if (!string.IsNullOrWhiteSpace(githubRepoUrl))
            return SchemaInputSourceKind.GithubRepository;
        if (codeFiles is { Count: > 0 })
            return SchemaInputSourceKind.CodeFiles;
        if (observedResponses is { Count: > 0 })
            return SchemaInputSourceKind.SampleJsonShapes;
        if (!string.IsNullOrWhiteSpace(apiSpecUrl))
            return SchemaInputSourceKind.OpenApiOrGraphQl;
        return SchemaInputSourceKind.PromptOnly;
    }
}
