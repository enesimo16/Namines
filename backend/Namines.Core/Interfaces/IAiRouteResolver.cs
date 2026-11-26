using System.Threading;
using System.Threading.Tasks;

namespace Namines.Core.Interfaces;

/// <summary>
/// Yönetim panelindeki araç yönlendirme kuralının modül sınırını bozmadan okunan salt-okunur görünümü.
/// </summary>
public sealed record ResolvedAiRoute(
    string Provider,
    string ModelName,
    double Temperature,
    string? FallbackProvider);

/// <summary>
/// <c>FeatureKey</c> değerini Admin Panel yönlendirme tablosundan (<c>AiToolRoutes</c>) çözer.
/// </summary>
public interface IAiRouteResolver
{
    Task<ResolvedAiRoute?> ResolveAsync(string? featureKey, CancellationToken ct = default);
}
