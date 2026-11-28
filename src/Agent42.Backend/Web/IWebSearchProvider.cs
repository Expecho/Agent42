using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// One member of the web-search chain (ADR 0155): a named <see cref="IWebSearch"/>. A keyed provider throws
/// <see cref="WebSearchProviderException"/> to say how it failed; any other exception counts as transient.
/// </summary>
public interface IWebSearchProvider : IWebSearch
{
    /// <summary>The lower-case name used in <c>WebSearch:Providers</c>, logs and config health.</summary>
    string Name { get; }

    /// <summary>
    /// False for the keyless last resort (SearXNG): it is never benched, so the chain always has somewhere to end,
    /// and it runs under its own client timeout rather than the hosted budget.
    /// </summary>
    bool CanBeBenched => true;

    /// <summary>
    /// What the cooldown map is keyed by (ADR 0157). The name for an operator-keyed provider, so config health sees it; a
    /// per-user keyed provider is <c>name|&lt;12 hex of SHA-256 of the key&gt;</c>, so one user's rejected key never benches
    /// another user's. Never logged, tagged or shown.
    /// </summary>
    string BenchKey => Name;
}
