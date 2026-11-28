using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// One provider of a user's effective web-search plan (ADR 0157). <see cref="Enabled"/> is the user's own toggle;
/// <see cref="Active"/> is whether the provider actually runs: switched on and, for a keyed one, with an effective key.
/// <see cref="Key"/> is the plaintext key (the user's, else the operator's) and never leaves the Backend.
/// </summary>
public sealed record WebSearchPlanEntry(
    string Provider, bool Enabled, bool HasUserKey, bool HasOperatorKey, string? Key, bool KeyIsUsers, bool Active);

/// <summary>A user's effective plan: the entries in order, the hosted-Claude switch, and whether SearXNG was forced on.</summary>
public sealed record WebSearchPlan(IReadOnlyList<WebSearchPlanEntry> Entries, bool HostedClaude, bool SearxngForcedOn)
{
    /// <summary>The names of the providers that run, in order.</summary>
    public IEnumerable<string> ActiveOrder => Entries.Where(e => e.Active).Select(e => e.Provider);

    /// <summary>
    /// The plan for <paramref name="config"/> over the operator fallback (ADR 0157). Order: the user's saved order, else the
    /// operator's; unknown and duplicate entries are dropped and missing providers appended (switched on), so a provider added
    /// later shows up. A key is the user's, else the operator's. SearXNG may be off only while an enabled keyed provider has a
    /// key, otherwise it is forced on (the keyless safety net, ADR 0155 d5).
    /// </summary>
    public static WebSearchPlan Compute(
        UserWebSearchConfig config, WebSearchOperatorConfig operatorConfig, Func<string?, string?> unprotect)
    {
        var ordered = OrderedProviders(config, operatorConfig);
        var keyed = ordered.Select(o => Entry(o.Provider, o.Enabled, config, operatorConfig, unprotect)).ToList();
        var anyKeyed = keyed.Any(e => e.Active && WebSearchProviders.IsKeyed(e.Provider));
        var forced = !anyKeyed && keyed.Any(e => e is { Provider: WebSearchProviders.Searxng, Enabled: false });

        var entries = keyed
            .Select(e => e.Provider == WebSearchProviders.Searxng ? e with { Active = e.Enabled || !anyKeyed } : e)
            .ToList();
        return new WebSearchPlan(entries, config.HostedClaude, forced);
    }

    private static List<(string Provider, bool Enabled)> OrderedProviders(UserWebSearchConfig config, WebSearchOperatorConfig operatorConfig)
    {
        IEnumerable<(string Provider, bool Enabled)> order = config.Order.Count > 0
            ? config.Order.Select(e => (Normalize(e.Provider), e.Enabled))
            : operatorConfig.Order.Select(p => (p, true));

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<(string Provider, bool Enabled)>();
        foreach (var (provider, enabled) in order.Concat(WebSearchProviders.All.Select(p => (p, true))))
        {
            if (WebSearchProviders.IsKnown(provider) && seen.Add(provider))
            {
                ordered.Add((provider, enabled));
            }
        }

        return ordered;
    }

    private static string Normalize(string? provider) => (provider ?? string.Empty).Trim().ToLowerInvariant();

    private static WebSearchPlanEntry Entry(
        string provider, bool enabled, UserWebSearchConfig config, WebSearchOperatorConfig operatorConfig,
        Func<string?, string?> unprotect)
    {
        if (!WebSearchProviders.IsKeyed(provider))
        {
            return new WebSearchPlanEntry(provider, enabled, false, false, null, false, enabled);
        }

        var userKey = unprotect(config.CiphertextFor(provider));
        var hasUserKey = !string.IsNullOrWhiteSpace(userKey);
        var operatorKey = operatorConfig.Keys.GetValueOrDefault(provider);
        var key = hasUserKey ? userKey!.Trim() : operatorKey;
        return new WebSearchPlanEntry(provider, enabled, hasUserKey, operatorKey is not null, key, hasUserKey, enabled && key is not null);
    }
}
