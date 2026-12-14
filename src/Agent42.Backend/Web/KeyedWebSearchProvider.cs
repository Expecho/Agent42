using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// What every keyed hosted provider (Tavily, Firecrawl, Exa) shares (ADR 0155/0159): the name, the bench identity, the blank-query
/// and result-count handling, and the send/classify/parse/map flow in <see cref="WebSearchProviderSupport"/>. A vendor supplies only
/// its request, its out-of-credits statuses, where the result array sits and which field is the snippet.
/// </summary>
public abstract class KeyedWebSearchProvider(HttpClient httpClient, string apiKey, bool perUserKey, string name) : IWebSearchProvider
{
    public string Name => name;

    // An operator key benches by name (config health reads it); a user key by its own identity (ADR 0157).
    public string BenchKey => perUserKey ? WebSearchProviderSupport.KeyIdentity(name, apiKey) : name;

    public async Task<IReadOnlyList<WebSearchResult>> SearchAsync(
        string query, int maxResults, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var take = Math.Clamp(maxResults, 1, WebToolLimits.MaxSearchResults);
        using var request = BuildRequest(query, take, apiKey);
        try
        {
            var results = await WebSearchProviderSupport.SearchAsync(
                httpClient, request, ExhaustedStatuses, take, ResultItems, Snippet, cancellationToken);
            WebSearchMetrics.Consumed(name, WebSearchMetrics.Operations.Search, perUserKey, SearchCredits(take));
            return results;
        }
        catch (WebSearchProviderException ex) when (ex.Kind == WebSearchFailureKind.Exhausted)
        {
            WebSearchMetrics.Exhausted(name, WebSearchMetrics.Operations.Search, perUserKey);
            throw;
        }
    }

    /// <summary>
    /// The estimated credits one successful search of <paramref name="take"/> results costs (ADR 0170). 0 means the vendor has no
    /// credit rule (Exa bills in dollars): the request is still counted.
    /// </summary>
    protected virtual double SearchCredits(int take) => 0;

    /// <summary>The vendor's search request for <paramref name="query"/>, carrying <paramref name="key"/> in a header.</summary>
    protected abstract HttpRequestMessage BuildRequest(string query, int take, string key);

    /// <summary>The vendor's own "out of credits" statuses (the shared classifier handles 401/403/429/5xx).</summary>
    protected abstract int[] ExhaustedStatuses { get; }

    /// <summary>The result array of a response; null is schema drift (so the chain moves on), empty is a real empty answer.</summary>
    protected abstract IReadOnlyList<JsonElement>? ResultItems(JsonElement root);

    /// <summary>One result's snippet text (capped by the caller), or null.</summary>
    protected abstract string? Snippet(JsonElement result);
}
