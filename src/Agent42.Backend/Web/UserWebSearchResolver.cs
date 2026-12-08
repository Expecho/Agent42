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
    ILogger<FallbackWebSearch> logger,
    IWebPageReader? operatorPageReader = null) : IUserWebSearchResolver
{
    private sealed record Resolved(int Version, IWebSearch Search, bool HostedClaude, IWebPageReader? PageReader, bool AnyPublicUrl = false);

    private readonly ConcurrentDictionary<string, Resolved> _cache = new(StringComparer.Ordinal);

    public async Task<IWebSearch> ResolveAsync(string userId, CancellationToken cancellationToken = default) =>
        (await GetAsync(userId)).Search;

    public async Task<bool> HostedClaudeAllowedAsync(string userId, CancellationToken cancellationToken = default) =>
        (await GetAsync(userId)).HostedClaude;

    public async Task<bool> AnyPublicUrlAllowedAsync(string userId, CancellationToken cancellationToken = default) =>
        (await GetAsync(userId)).AnyPublicUrl;

    public async Task<IWebPageReader?> ResolvePageReaderAsync(string userId, CancellationToken cancellationToken = default) =>
        (await GetAsync(userId)).PageReader;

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
            return new Resolved(0, operatorSearch, true, operatorPageReader);
        }

        var plan = WebSearchPlan.Compute(config, operatorConfig, protector.Unprotect);
        var entries = plan.Entries.ToDictionary(e => e.Provider, e => e);
        var providers = WebSearchChainRegistration.CreateProviders(
            plan.ActiveOrder, name => (entries[name].Key, entries[name].KeyIsUsers), searxng, httpClients);
        IWebSearch search = providers is [SearxngSearchProvider]
            ? searxng
            : new FallbackWebSearch(providers, cooldowns, logger);
        var readers = WebSearchChainRegistration.CreatePageReaders(
            plan.ActiveOrder, name => (entries[name].Key, entries[name].KeyIsUsers), httpClients);
        IWebPageReader? pageReader = readers.Count == 0 ? null : new FallbackWebPageReader(readers, cooldowns, logger);
        return new Resolved(config.Version, search, plan.HostedClaude, pageReader, config.AnyPublicUrlAllowed);
    }
}
