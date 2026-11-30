using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// <see cref="IWebSearchProvider"/> over Firecrawl <c>POST /v2/search</c> (ADR 0155). Cheapest mode: no
/// <c>scrapeOptions</c>, so only url, title and description come back (no page is scraped), which costs 2 credits per
/// 10 results. The key travels as a bearer header. Out of credits is 402. Page reading stays removed (ADR 0125).
/// </summary>
public sealed class FirecrawlWebSearch(HttpClient httpClient, string apiKey, bool perUserKey = false) : IWebSearchProvider
{
    public const string HttpClientName = "websearch-firecrawl";
    public const string Provider = "firecrawl";

    public string Name => Provider;

    // An operator key benches by name (config health reads it); a user key by its own identity (ADR 0157).
    public string BenchKey => perUserKey ? WebSearchProviderSupport.KeyIdentity(Provider, apiKey) : Provider;

    public async Task<IReadOnlyList<WebSearchResult>> SearchAsync(
        string query, int maxResults, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var take = Math.Clamp(maxResults, 1, WebToolLimits.MaxSearchResults);
        var body = JsonSerializer.Serialize(new { query, limit = take });

        using var request = WebSearchProviderSupport.Post("v2/search", apiKey, body);
        // Firecrawl calls the snippet "description". A 2xx without the data object (e.g. success:false) is not an empty
        // answer, so it fails and the chain moves on; data present with no web results is empty.
        return await WebSearchProviderSupport.SearchAsync(
            httpClient, request, [402], take, WebResults, result => WebSearchProviderSupport.Str(result, "description"), cancellationToken);
    }

    private static IReadOnlyList<JsonElement>? WebResults(JsonElement root) =>
        root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            ? WebSearchProviderSupport.ArrayProperty(data, "web") ?? []
            : null;
}
