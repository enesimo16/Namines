using System;
using System.Threading.Tasks;
using Namines.AI.Domain;
using Namines.Core.Analysis;

namespace Namines.AI.Application;

/// <summary>
/// Alt-ajan yaşam döngüsünü (doğur -> çalıştır -> finally içinde emekliye ayır)
/// orkestratörler genelinde tek noktada toplayan yardımcı uzantılar.
/// </summary>
internal static class AgentSwarmExtensions
{
    public static async Task<T> RunScopedAsync<T>(
        this IAgentSwarmRuntime swarm,
        AgentKind kind,
        string name,
        string purpose,
        Func<AgentInstance, Task<T>> work,
        NaiModel modelTier = NaiModel.Standard)
    {
        ArgumentNullException.ThrowIfNull(swarm);
        ArgumentNullException.ThrowIfNull(work);

        var agent = swarm.SpawnAgent(kind, name, purpose, modelTier);
        try
        {
            return await work(agent).ConfigureAwait(false);
        }
        finally
        {
            swarm.RetireAgent(agent.AgentId);
        }
    }

    public static async Task RunScopedAsync(
        this IAgentSwarmRuntime swarm,
        AgentKind kind,
        string name,
        string purpose,
        Func<AgentInstance, Task> work,
        NaiModel modelTier = NaiModel.Standard)
    {
        await swarm.RunScopedAsync<object?>(
            kind,
            name,
            purpose,
            async agent =>
            {
                await work(agent).ConfigureAwait(false);
                return null;
            },
            modelTier).ConfigureAwait(false);
    }
}
