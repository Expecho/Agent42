namespace Agent42.Agents;

/// <summary>One web-search provider in a user's saved order (ADR 0157): its lower-case name and whether it is switched on.</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.WebSearchOrderEntry")]
public sealed record WebSearchOrderEntry(
    [property: Id(0)] string Provider,
    [property: Id(1)] bool Enabled);

/// <summary>
/// A user's web-search settings (ADR 0157): the order and enable toggle of Tavily, Firecrawl and SearXNG, their own
/// Tavily/Firecrawl keys as <b>ciphertext</b> (the API encrypts before the grain; the grain never sees plaintext), whether
/// Claude's hosted search may be used (ADR 0156), and a <see cref="Version"/> bumped on every write. An empty config
/// (the default) means "use the operator configuration", so nothing changes for a user who saved nothing.
/// </summary>
[GenerateSerializer]
[Alias("Agent42.Agents.UserWebSearchConfig")]
public sealed record UserWebSearchConfig(
    [property: Id(0)] IReadOnlyList<WebSearchOrderEntry> Order,
    [property: Id(1)] int Version,
    // Trailing [Id(n)] fields with defaults: an existing state deserializes them with no migration (CLAUDE.md rule 2).
    [property: Id(2)] string? TavilyKeyCiphertext = null,
    [property: Id(3)] string? FirecrawlKeyCiphertext = null,
    // Stored INVERTED: a default-true bool does not survive the serializer (a saved false reads back true), so the
    // field defaults false and "on" is the absence of the switch.
    [property: Id(4)] bool HostedClaudeDisabled = false,
    [property: Id(5)] string? ExaKeyCiphertext = null,
    // ADR 0164: the user switched off the exact-URL fetch allowlist. Default false = strict, so no inversion is needed.
    [property: Id(6)] bool AnyPublicUrlAllowed = false)
{
    /// <summary>Whether Claude's hosted web search may be used for this user (ADR 0156/0157). On unless switched off.</summary>
    public bool HostedClaude => !HostedClaudeDisabled;

    /// <summary>A factory (fresh instance per access), never a cached singleton: Orleans' copier mutates a shared default.</summary>
    public static UserWebSearchConfig Empty => new([], 0);

    /// <summary>The stored key ciphertext of a keyed provider, or null for none (or for a name that has no key).</summary>
    public string? CiphertextFor(string provider) => provider switch
    {
        WebSearchProviders.Tavily => TavilyKeyCiphertext,
        WebSearchProviders.Firecrawl => FirecrawlKeyCiphertext,
        WebSearchProviders.Exa => ExaKeyCiphertext,
        _ => null,
    };
}

/// <summary>The provider names a user can order (ADR 0155/0157). Lower-case, the names used in <c>WebSearch:Providers</c>.</summary>
public static class WebSearchProviders
{
    public const string Tavily = "tavily";
    public const string Firecrawl = "firecrawl";
    public const string Exa = "exa";
    public const string Searxng = "searxng";

    /// <summary>Every orderable provider, in the default order.</summary>
    public static readonly IReadOnlyList<string> All = [Tavily, Firecrawl, Exa, Searxng];

    /// <summary>True for a provider that needs an API key (everything but SearXNG).</summary>
    public static bool IsKeyed(string provider) => provider is Tavily or Firecrawl or Exa;

    public static bool IsKnown(string provider) => All.Contains(provider);
}
