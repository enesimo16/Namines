using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Namines.AI.Application;
using Namines.Core.Analysis;
using Namines.Core.Interfaces;

namespace Namines.AI.Infrastructure.Providers;

internal static class GroqResponseReader
{
    public static string ReadContentOrThrow(JsonElement root, int maxTokens)
        => ReadContentOrPartial(root, maxTokens, allowPartial: false, out _);

    public static string ReadContentOrPartial(
        JsonElement root,
        int maxTokens,
        bool allowPartial,
        out bool isTruncated)
    {
        if (!root.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("LLM response contained no choices.");
        }

        var first = choices[0];
        var finishReason = first.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String
            ? fr.GetString()
            : null;

        isTruncated = string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase);
        if (isTruncated && !allowPartial)
            throw new AiOutputTruncatedException(maxTokens);

        if (first.TryGetProperty("message", out var msg) &&
            msg.TryGetProperty("content", out var content) &&
            content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() ?? string.Empty;
        }

        return string.Empty;
    }
}

/// <summary>
/// Tek sorumluluklu, OpenAI-uyumlu HTTP tamamlama + 429/5xx yeniden deneme +
/// sağlayıcı failover + token kesilme algılama + Admin AiToolRoutes yönlendirme motoru.
/// </summary>
public sealed class OpenAiCompatibleLlmEngine : ILlmCompletionEngine, IAgentChatClient
{
    private static readonly Regex RetryBodyRegex = new(
        @"(?:try again in|retry after)\s+(?<val>\d+(?:\.\d+)?)\s*(?<unit>ms|s)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> StandardTierFeatureKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "schema_plan",
        "summary",
        "impact_explain",
        "nl_to_sql",
        "clarify",
        "dba_audit",
    };

    private const int MaxTransientRetries = 2;

    private readonly HttpClient _http;
    private readonly IConfiguration _config;
    private readonly IChatCompletionProvider _defaultProvider;
    private readonly ILogger<OpenAiCompatibleLlmEngine> _logger;
    private readonly IAiUsageTracker? _usage;
    private readonly AiRetryBudget _retryBudget;
    private readonly IHttpContextAccessor? _httpContext;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly IAiRouteResolver? _routeResolver;

    public OpenAiCompatibleLlmEngine(
        HttpClient http,
        IConfiguration config,
        IChatCompletionProvider defaultProvider,
        ILogger<OpenAiCompatibleLlmEngine> logger,
        IAiUsageTracker? usage = null,
        AiRetryBudget? retryBudget = null,
        IHttpContextAccessor? httpContext = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        IAiRouteResolver? routeResolver = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _defaultProvider = defaultProvider ?? throw new ArgumentNullException(nameof(defaultProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _usage = usage;
        _retryBudget = retryBudget ?? new AiRetryBudget(AiRetryPolicy.Disabled);
        _httpContext = httpContext;
        _delay = delay ?? Task.Delay;
        _routeResolver = routeResolver;
    }

    public bool IsConfiguredFor(string? providerHint = null)
        => ResolveProvider(providerHint).IsConfigured;

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var route = await TryResolveRouteAsync(request.FeatureKey, ct).ConfigureAwait(false);
        var effectiveProviderHint = !string.IsNullOrWhiteSpace(request.ProviderHint)
            ? request.ProviderHint
            : route?.Provider;

        var primaryProvider = ResolveProvider(effectiveProviderHint);
        var settings = ReadHeaderSettings();
        var effectiveTemperature = route is { Temperature: >= 0 and <= 2.0 } && Math.Abs(request.Temperature - 0.1) < 0.001
            ? route.Temperature
            : request.Temperature;

        Exception? primaryFailure = null;
        var candidates = BuildProviderCandidates(primaryProvider, request.ProviderHint, route);
        var defaultTier = ResolveDefaultTier(request.FeatureKey);

        foreach (var candidate in candidates)
        {
            if (primaryFailure is not null && !candidate.IsConfigured)
                continue;

            var isPrimaryCandidate = ReferenceEquals(candidate, primaryProvider);
            var model = ResolveModelForRequest(candidate, request, route, isPrimaryCandidate, defaultTier);
            var desiredMaxTokens = request.MaxOutputTokens ?? settings.MaxTokensValue;

            try
            {
                return await SendCandidateWithModelFallbackAsync(
                    candidate, request, model, desiredMaxTokens, effectiveTemperature, defaultTier, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsFailoverEligible(ex, ct))
            {
                primaryFailure ??= ex;
                _logger.LogWarning(
                    ex,
                    "AI provider {Provider} failed for feature {Feature}; checking fallback provider.",
                    candidate.Name,
                    request.FeatureKey ?? "default");
            }
        }

        throw primaryFailure ?? new InvalidOperationException("No AI provider candidates available.");
    }

    private async Task<LlmResponse> SendCandidateWithModelFallbackAsync(
        IChatCompletionProvider candidate,
        LlmRequest request,
        string initialModel,
        int desiredMaxTokens,
        double temperature,
        NaiModel defaultTier,
        CancellationToken ct)
    {
        var model = initialModel;
        var maxTokens = candidate.Models.ClampToModelLimit(model, desiredMaxTokens);
        var payload = BuildCompletionPayload(request, model, temperature, maxTokens);

        JsonDocument doc;
        try
        {
            doc = await SendWithRetryAsync(candidate, payload, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ShouldRetryWithCatalogDefault(ex, candidate, model, defaultTier, request))
        {
            model = candidate.Models.UpstreamModel(defaultTier);
            maxTokens = candidate.Models.ClampToModelLimit(model, desiredMaxTokens);
            payload = BuildCompletionPayload(request, model, temperature, maxTokens);
            _logger.LogWarning(
                ex,
                "Model rejected on provider {Provider}; retrying once with catalog default {Model}.",
                candidate.Name,
                model);
            doc = await SendWithRetryAsync(candidate, payload, ct).ConfigureAwait(false);
        }

        using (doc)
        {
            var root = doc.RootElement;
            // Token maliyeti yanıt kesilmiş olsa bile kaydedilmeli ki kota kaçırmasın.
            var (promptTok, completionTok) = ExtractAndRecordUsage(root);
            _usage?.RecordModel(model);
            var text = GroqResponseReader.ReadContentOrPartial(
                root, maxTokens, request.AllowPartialOnTruncation, out var isTruncated);

            return new LlmResponse(
                Content: text,
                ModelUsed: model,
                PromptTokens: promptTok,
                CompletionTokens: completionTok,
                IsTruncated: isTruncated);
        }
    }

    private static bool ShouldRetryWithCatalogDefault(
        HttpRequestException ex,
        IChatCompletionProvider candidate,
        string attemptedModel,
        NaiModel defaultTier,
        LlmRequest request)
    {
        if (request.ImageBytes is { Length: > 0 })
            return false;

        var fallbackModel = candidate.Models.UpstreamModel(defaultTier);
        if (string.Equals(attemptedModel, fallbackModel, StringComparison.OrdinalIgnoreCase))
            return false;

        if (ex.StatusCode == HttpStatusCode.NotFound)
            return true;

        return ex.StatusCode == HttpStatusCode.BadRequest &&
               (ex.Message.Contains("model_not_found", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("decommissioned", StringComparison.OrdinalIgnoreCase));
    }

    public async Task<AgentChatResponse> CompleteAsync(
        IReadOnlyList<AgentChatMessage> messages,
        IReadOnlyList<AgentToolDefinition> tools,
        double temperature,
        CancellationToken cancellationToken = default,
        int? maxOutputTokens = null)
    {
        var provider = _defaultProvider;
        var model = ResolveModel(provider, null);
        var maxTokens = provider.Models.ClampToModelLimit(
            model,
            maxOutputTokens ?? AiAdvancedSettings.Default.MaxTokensValue);

        var wireMessages = new List<object>(messages.Count);
        foreach (var m in messages)
        {
            var obj = new Dictionary<string, object?> { ["role"] = m.Role };
            if (m.Content is not null) obj["content"] = m.Content;
            if (m.ToolCallId is not null) obj["tool_call_id"] = m.ToolCallId;
            if (m.ToolCalls is { Count: > 0 })
            {
                obj["tool_calls"] = m.ToolCalls.Select(tc => new
                {
                    id = tc.Id,
                    type = "function",
                    function = new { name = tc.Name, arguments = tc.ArgumentsJson },
                }).ToList();
            }
            wireMessages.Add(obj);
        }

        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = wireMessages,
            ["temperature"] = temperature,
            ["max_tokens"] = maxTokens,
        };

        if (tools.Count > 0 && SupportsToolCalling(model))
        {
            payload["tools"] = tools.Select(t => new
            {
                type = "function",
                function = new
                {
                    name = t.Name,
                    description = t.Description,
                    parameters = JsonSerializer.Deserialize<JsonElement>(t.ParametersJsonSchema),
                },
            }).ToList();
        }

        using var doc = await SendWithRetryAsync(provider, payload, cancellationToken).ConfigureAwait(false);
        var root = doc.RootElement;
        ExtractAndRecordUsage(root);
        _usage?.RecordModel(model);

        var content = GroqResponseReader.ReadContentOrThrow(root, maxTokens);
        var toolCalls = new List<AgentToolCall>();

        if (root.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0 &&
            choices[0].TryGetProperty("message", out var msg) &&
            msg.TryGetProperty("tool_calls", out var tcArray) &&
            tcArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in tcArray.EnumerateArray())
            {
                var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                if (item.TryGetProperty("function", out var fn))
                {
                    var name = fn.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                    var args = fn.TryGetProperty("arguments", out var aEl) ? aEl.GetString() ?? "{}" : "{}";
                    toolCalls.Add(new AgentToolCall(id, name, args));
                }
            }
        }

        return new AgentChatResponse(string.IsNullOrEmpty(content) ? null : content, toolCalls);
    }

    public static bool SupportsToolCalling(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return false;
        var lower = model.Trim().ToLowerInvariant();
        if (lower.Contains("whisper", StringComparison.Ordinal) ||
            lower.Contains("embed", StringComparison.Ordinal) ||
            lower.Contains("tts", StringComparison.Ordinal))
        {
            return false;
        }
        return true;
    }

    internal static bool ParseRetryAfter(HttpResponseMessage response, string body, out TimeSpan wait)
    {
        wait = TimeSpan.Zero;

        if (response.Headers.RetryAfter is { } retryHeader)
        {
            if (retryHeader.Delta is { } delta)
            {
                wait = delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
                return true;
            }
            if (retryHeader.Date is { } date)
            {
                var diff = date - DateTimeOffset.UtcNow;
                wait = diff < TimeSpan.Zero ? TimeSpan.Zero : diff;
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(body))
        {
            var match = RetryBodyRegex.Match(body);
            if (match.Success &&
                double.TryParse(match.Groups["val"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var numeric))
            {
                var isMs = string.Equals(match.Groups["unit"].Value, "ms", StringComparison.OrdinalIgnoreCase);
                wait = isMs ? TimeSpan.FromMilliseconds(numeric) : TimeSpan.FromSeconds(numeric);
                return true;
            }
        }

        return false;
    }

    private async Task<JsonDocument> SendWithRetryAsync(
        IChatCompletionProvider provider,
        Dictionary<string, object?> payload,
        CancellationToken ct)
    {
        var jsonBody = JsonSerializer.Serialize(payload);
        var endpoint = new Uri(provider.BaseAddress, "chat/completions");
        var transientAttempt = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
            };

            // Sağlayıcı API anahtarını header'a yazar; yapılandırılmamışsa AiNotConfiguredException fırlatır.
            provider.Authenticate(req);

            HttpResponseMessage resp;
            string body;
            try
            {
                resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is null && transientAttempt < MaxTransientRetries)
            {
                transientAttempt++;
                var backoff = TimeSpan.FromMilliseconds(250 * (1 << (transientAttempt - 1)));
                _logger.LogWarning(
                    ex,
                    "Transient HTTP error calling provider {Provider}; retry {Attempt}/{Max} in {WaitMs}ms.",
                    provider.Name,
                    transientAttempt,
                    MaxTransientRetries,
                    backoff.TotalMilliseconds);
                await _delay(backoff, ct).ConfigureAwait(false);
                continue;
            }

            using (resp)
            {
                if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var hasHint = ParseRetryAfter(resp, body, out var requested);
                    if (!hasHint) requested = TimeSpan.FromMinutes(5);

                    if (_retryBudget.Policy.TryNextDelay(requested, out var granted))
                    {
                        _logger.LogWarning(
                            "Provider {Provider} returned 429; waiting {WaitMs}ms before retry.",
                            provider.Name,
                            granted.TotalMilliseconds);
                        await _delay(granted, ct).ConfigureAwait(false);
                        continue;
                    }

                    var sec = ((int)Math.Ceiling(requested.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                    throw new AiRateLimitException(sec, body);
                }

                var statusInt = (int)resp.StatusCode;
                if ((statusInt >= 500 || resp.StatusCode == HttpStatusCode.RequestTimeout) &&
                    transientAttempt < MaxTransientRetries)
                {
                    transientAttempt++;
                    var backoff = TimeSpan.FromMilliseconds(250 * (1 << (transientAttempt - 1)));
                    _logger.LogWarning(
                        "Provider {Provider} returned transient HTTP {Status}; retry {Attempt}/{Max} in {WaitMs}ms.",
                        provider.Name,
                        statusInt,
                        transientAttempt,
                        MaxTransientRetries,
                        backoff.TotalMilliseconds);
                    await _delay(backoff, ct).ConfigureAwait(false);
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    throw new HttpRequestException(
                        $"AI provider '{provider.Name}' failed with {statusInt}: {Truncate(body, 500)}",
                        null,
                        resp.StatusCode);
                }

                return JsonDocument.Parse(body);
            }
        }
    }

    private (int PromptTokens, int CompletionTokens) ExtractAndRecordUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage))
            return (0, 0);

        var promptTok = usage.TryGetProperty("prompt_tokens", out var p) && p.TryGetInt32(out var pv) ? pv : 0;
        var completionTok = usage.TryGetProperty("completion_tokens", out var c) && c.TryGetInt32(out var cv) ? cv : 0;
        var total = usage.TryGetProperty("total_tokens", out var t) && t.TryGetInt32(out var tv)
            ? tv
            : promptTok + completionTok;

        if (total > 0)
            _usage?.Record(total);

        return (promptTok, completionTok);
    }

    private async Task<ResolvedAiRoute?> TryResolveRouteAsync(string? featureKey, CancellationToken ct)
    {
        if (_routeResolver is null || string.IsNullOrWhiteSpace(featureKey))
            return null;

        try
        {
            return await _routeResolver.ResolveAsync(featureKey, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "AiToolRoute lookup failed for feature {Feature}; using default routing.", featureKey);
            return null;
        }
    }

    private IReadOnlyList<IChatCompletionProvider> BuildProviderCandidates(
        IChatCompletionProvider primary,
        string? explicitProviderHint,
        ResolvedAiRoute? route)
    {
        var list = new List<IChatCompletionProvider> { primary };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { primary.Name };

        void TryAddByName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name) || seen.Contains(name)) return;
            var resolved = ResolveProvider(name);
            if (seen.Add(resolved.Name) && resolved.IsConfigured)
                list.Add(resolved);
        }

        if (!string.IsNullOrWhiteSpace(route?.FallbackProvider))
            TryAddByName(route.FallbackProvider);

        // Kullanıcı tek bir sağlayıcıyı zorlamadıysa diğer yapılandırılmış yerleşik sağlayıcılara düşebiliriz.
        if (string.IsNullOrWhiteSpace(explicitProviderHint))
        {
            TryAddByName("deepseek");
            TryAddByName("groq");
            TryAddByName("ollama");
        }

        return list;
    }

    private static bool IsFailoverEligible(Exception ex, CancellationToken ct)
    {
        if (ex is OperationCanceledException && ct.IsCancellationRequested)
            return false;

        if (ex is AiRateLimitException || ex is TimeoutException)
            return true;

        if (ex is HttpRequestException httpEx)
        {
            return httpEx.StatusCode is null
                or HttpStatusCode.TooManyRequests
                or HttpStatusCode.RequestTimeout
                or HttpStatusCode.NotFound
                || (int)httpEx.StatusCode >= 500;
        }

        return false;
    }

    private static Dictionary<string, object?> BuildCompletionPayload(
        LlmRequest request,
        string model,
        double temperature,
        int maxTokens)
    {
        object userContent;
        if (request.ImageBytes is { Length: > 0 })
        {
            var mime = string.IsNullOrWhiteSpace(request.ImageMimeType) ? "image/png" : request.ImageMimeType;
            var dataUrl = $"data:{mime};base64,{Convert.ToBase64String(request.ImageBytes)}";
            userContent = new object[]
            {
                new { type = "text", text = request.UserPrompt },
                new { type = "image_url", image_url = new { url = dataUrl } },
            };
        }
        else
        {
            userContent = request.UserPrompt;
        }

        var messages = new List<object>
        {
            new { role = "system", content = request.SystemPrompt },
            new { role = "user", content = userContent },
        };

        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = messages,
            ["temperature"] = temperature,
            ["max_tokens"] = maxTokens,
        };

        if (request.JsonResponse)
            payload["response_format"] = new { type = "json_object" };

        return payload;
    }

    private static NaiModel ResolveDefaultTier(string? featureKey)
        => !string.IsNullOrWhiteSpace(featureKey) && StandardTierFeatureKeys.Contains(featureKey)
            ? NaiModel.Standard
            : NaiModel.Pro;

    private string ResolveModelForRequest(
        IChatCompletionProvider provider,
        LlmRequest request,
        ResolvedAiRoute? route,
        bool isPrimaryCandidate,
        NaiModel defaultTier)
    {
        var routeMatchesProvider = route is not null &&
                                   string.Equals(provider.Name, route.Provider, StringComparison.OrdinalIgnoreCase);

        // Yedek (failover) sağlayıcıya birincil sağlayıcının ham upstream model adı sızdırılmaz.
        string? effectiveHint = null;
        if (!string.IsNullOrWhiteSpace(request.ModelHint))
        {
            if (IsTierName(request.ModelHint) || isPrimaryCandidate)
                effectiveHint = request.ModelHint;
        }
        else if (routeMatchesProvider && !string.IsNullOrWhiteSpace(route?.ModelName))
        {
            effectiveHint = route.ModelName;
        }

        if (request.ImageBytes is { Length: > 0 })
        {
            if (!string.IsNullOrWhiteSpace(effectiveHint) && !IsTierName(effectiveHint))
                return effectiveHint.Trim();

            var configuredVision = _config["Ai:VisionModel"]?.Trim();
            if (!string.IsNullOrWhiteSpace(configuredVision))
                return configuredVision;

            if (string.Equals(provider.Name, "groq", StringComparison.OrdinalIgnoreCase))
                return "meta-llama/llama-4-scout-17b-16e-instruct";

            return provider.Models.UpstreamModel(NaiModel.Pro);
        }

        if (!string.IsNullOrWhiteSpace(effectiveHint))
            return ResolveModel(provider, effectiveHint);

        return provider.Models.UpstreamModel(defaultTier);
    }

    private IChatCompletionProvider ResolveProvider(string? providerHint)
    {
        if (string.IsNullOrWhiteSpace(providerHint))
            return _defaultProvider;

        var hint = providerHint.Trim();
        if (string.Equals(hint, _defaultProvider.Name, StringComparison.OrdinalIgnoreCase))
            return _defaultProvider;

        return ChatCompletionProviderFactory.CreateForName(hint, _config, _logger);
    }

    private static bool IsTierName(string hint)
    {
        var trimmed = hint.Trim();
        return trimmed.StartsWith("nai", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "flash", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "standard", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "pro", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveModel(IChatCompletionProvider provider, string? modelHint)
    {
        if (string.IsNullOrWhiteSpace(modelHint))
            return provider.Models.UpstreamModel(NaiModel.Pro);

        var trimmed = modelHint.Trim();
        if (IsTierName(trimmed))
        {
            var tier = NaiCatalog.Resolve(trimmed);
            return provider.Models.UpstreamModel(tier);
        }

        return trimmed;
    }

    private AiAdvancedSettings ReadHeaderSettings()
    {
        var rawHeader = _httpContext?.HttpContext?.Request.Headers["X-Ai-Settings"].FirstOrDefault();
        return string.IsNullOrWhiteSpace(rawHeader)
            ? AiAdvancedSettings.Default
            : AiAdvancedSettings.Parse(rawHeader);
    }

    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max] + "...";
}
