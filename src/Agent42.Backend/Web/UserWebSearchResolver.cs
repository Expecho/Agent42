using System.Collections.Concurrent;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// The real <see cref="IUserWebSearchResolver"/> (ADR 0157). Reads the user's settings grain, builds their chain (their order and
/// keys over the operator fallback) and caches it by <c>(userId, version)</c>: every call polls the cheap version read, so a saved
/// change applies to the next search of a live conversation, never at activation. The <c>UserProviderResolver</c> shape.
///
/// <para>A user who saved nothing (version 0) gets the operator's singleton, so nothing changes for them. A chain that would be
/// the bare SearXNG is the bare SearXNG, not a one-member fallback.</para>
/// </summary>
public sealed class UserWebSearchResolver(
    IGrainFactory grains,
    IProviderSecretProtector protector,
    WebSearchOperatorConfig operatorConfig,
    WebSearchCooldowns cooldowns,
    SearxngWebSearch searxng,
    IHttpClientFactory httpClients,
    IWebSearch operatorSearch,
    ILogger<FallbackWebSearch> logger) : IUserWebSearchResolver
{
    private sealed record Resolved(int Version, IWebSearch Search, bool HostedClaude);

    private readonly ConcurrentDictionary<string, Resolved> _cache = new(StringComparer.Ordinal);

    public async Task<IWebSearch> ResolveAsync(string userId, CancellationToken cancellationToken = default) =>
        (await GetAsync(userId)).Search;

    public async Task<bool> HostedClaudeAllowedAsync(string userId, CancellationToken cancellationToken = default) =>
        (await GetAsync(userId)).HostedClaude;

    private async Task<Resolved> GetAsync(string userId)
    {
        var grain = grains.GetGrain<IUserWebSearchConfigGrain>(userId);
        var version = await grain.GetVersionAsync();
        if (_cache.TryGetValue(userId, out var cached) && cached.Version == version)
        {
            return cached;
        }

        var resolved = Build(await grain.GetAsync());
        _cache[userId] = resolved;
        return resolved;
    }

    private Resolved Build(UserWebSearchConfig config)
    {
        if (config.Version == 0)
        {
            return new Resolved(0, operatorSearch, true);
        }

        var plan = WebSearchPlan.Compute(config, operatorConfig, protector.Unprotect);
        var entries = plan.Entries.ToDictionary(e => e.Provider, e => e);
        var providers = WebSearchChainRegistration.CreateProviders(
            plan.ActiveOrder, name => (entries[name].Key, entries[name].KeyIsUsers), searxng, httpClients);
        IWebSearch search = providers is [SearxngSearchProvider]
            ? searxng
            : new FallbackWebSearch(providers, cooldowns, logger);
        return new Resolved(config.Version, search, plan.HostedClaude);
    }
}
