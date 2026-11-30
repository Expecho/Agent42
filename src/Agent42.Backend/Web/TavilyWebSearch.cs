using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// <see cref="IWebSearchProvider"/> over Tavily <c>POST /search</c> (ADR 0155). Cheapest mode: <c>basic</c> depth, no raw
/// content, no generated answer, which costs 1 credit per call. The key travels as a bearer header. The vendor's
/// out-of-credits signals are 432 (key or plan limit) and 433 (pay-as-you-go limit).
/// </summary>
public sealed class TavilyWebSearch(HttpClient httpClient, string apiKey, bool perUserKey = false) : IWebSearchProvider
{
    public const string HttpClientName = "websearch-tavily";
    public const string Provider = "tavily";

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
        var body = JsonSerializer.Serialize(new
        {
            query,
            search_depth = "basic",
            include_raw_content = false,
            include_answer = false,
            max_results = take,
        });

        using var request = WebSearchProviderSupport.Post("search", apiKey, body);
        // Tavily calls the snippet "content" (a short description, a few chunks joined).
        return await WebSearchProviderSupport.SearchAsync(
            httpClient, request, [432, 433], take, root => WebSearchProviderSupport.ArrayProperty(root, "results"),
            result => WebSearchProviderSupport.Str(result, "content"), cancellationToken);
    }
}
