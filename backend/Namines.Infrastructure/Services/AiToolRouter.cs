using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Namines.Core.Interfaces;
using Namines.AI.Application;
using Namines.AI.Infrastructure.Providers;
using Namines.Ops.Application;
using Namines.Ops.Domain;

namespace Namines.Infrastructure.Services;

/// <summary>
/// Dinamik AI Yönlendiricisi: kuralları Ops'tan (<see cref="IAiRouteCatalog"/>) okur, sağlayıcıyı adına
/// göre seçer. Tüm sağlayıcılar <see cref="IChatCompletionProvider"/> arayüzünden türer.
/// </summary>
public sealed class AiToolRouter : IAiToolRouter, IAiRouteResolver
{
    private readonly ConcurrentDictionary<string, IChatCompletionProvider> _providers = new(StringComparer.OrdinalIgnoreCase);
    private readonly IAiRouteCatalog _routes;
    private readonly ILogger<AiToolRouter> _logger;
    private readonly IConfiguration _configuration;

    public AiToolRouter(
        IEnumerable<IChatCompletionProvider> providers,
        IAiRouteCatalog routes,
        ILogger<AiToolRouter> logger,
        IConfiguration configuration)
    {
        _routes = routes;
        _logger = logger;
        _configuration = configuration;

        foreach (var p in providers)
        {
            _providers[p.Name] = p;
        }

        // Eğer DI'da olmayan ama config'den dinamik oluşturulabilecek sağlayıcılar varsa ekle
        EnsureBuiltInProviders();
    }

    private void EnsureBuiltInProviders()
    {
        if (!_providers.ContainsKey("groq"))
        {
            _providers["groq"] = new GroqChatCompletionProvider(_configuration);
        }

        if (!_providers.ContainsKey("deepseek"))
        {
            _providers["deepseek"] = new DeepSeekChatCompletionProvider(_configuration);
        }

        if (!_providers.ContainsKey("ollama"))
        {
            _providers["ollama"] = ChatCompletionProviderFactory.CreateForName("ollama", _configuration, _logger);
        }
    }

    public Task<AiToolRoute> GetRouteAsync(string toolKey, CancellationToken ct = default) =>
        _routes.GetRouteAsync(toolKey, ct);

    public Task<IReadOnlyList<AiToolRoute>> GetAllRoutesAsync(CancellationToken ct = default) =>
        _routes.GetAllRoutesAsync(ct);

    public Task UpdateRouteAsync(
        string toolKey,
        string provider,
        string modelName,
        double temperature,
        string? fallbackProvider = null,
        CancellationToken ct = default) =>
        _routes.UpdateRouteAsync(toolKey, provider, modelName, temperature, fallbackProvider, ct);

    public IChatCompletionProvider GetProvider(string providerName)
    {
        if (!string.IsNullOrWhiteSpace(providerName))
        {
            if (_providers.TryGetValue(providerName, out var p))
            {
                return p;
            }

            if (providerName.Equals("openai", StringComparison.OrdinalIgnoreCase) ||
                providerName.Equals("gemini", StringComparison.OrdinalIgnoreCase) ||
                providerName.Equals("ollama", StringComparison.OrdinalIgnoreCase) ||
                providerName.Equals("deepseek", StringComparison.OrdinalIgnoreCase))
            {
                var created = ChatCompletionProviderFactory.CreateForName(providerName, _configuration, _logger);
                _providers[providerName] = created;
                return created;
            }
        }

        _logger.LogWarning("İstenen AI sağlayıcısı bulunamadı: '{ProviderName}'. Varsayılan 'groq' kullanılıyor.", providerName);
        return _providers.GetValueOrDefault("groq") ?? new GroqChatCompletionProvider(_configuration);
    }

    public IReadOnlyList<string> GetAvailableProviders()
    {
        return _providers.Keys.OrderBy(k => k).ToList();
    }

    public async Task<ResolvedAiRoute?> ResolveAsync(string? featureKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(featureKey)) return null;
        var toolKey = MapFeatureKeyToToolKey(featureKey);
        if (toolKey is null) return null;

        try
        {
            var route = await _routes.GetRouteAsync(toolKey, ct).ConfigureAwait(false);
            return new ResolvedAiRoute(route.Provider, route.ModelName, route.Temperature, route.FallbackProvider);
        }
        catch
        {
            return null;
        }
    }

    private static string? MapFeatureKeyToToolKey(string featureKey) => featureKey.Trim().ToLowerInvariant() switch
    {
        "schema_generate" or "schema_revise" or "schema_repair" or "surgical_repair" or
        "programmability" or "schema_plan" or "clarify" or "summary" or "streamlit" or
        "vision_schema" or "schema_generator" => "schema_generator",
        "dba_analyze" or "dba_audit" or "ai_dba" => "ai_dba",
        "smart_seed" or "mock_data" => "smart_seed",
        "impact_explain" or "migration" or "nl_to_sql" or "migration_explainer" => "migration_explainer",
        "code_schema" => "code_schema",
        "flow_automation" => "flow_automation",
        _ => null,
    };
}
