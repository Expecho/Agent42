using System.Text.Json;

namespace Agent42.Backend;

/// <summary>
/// <see cref="IWebSearchProvider"/> over Tavily <c>POST /search</c> (ADR 0155). Cheapest mode: <c>basic</c> depth, no raw
/// content, no generated answer, which costs 1 credit per call. The key travels as a bearer header. The vendor's
/// out-of-credits signals are 432 (key or plan limit) and 433 (pay-as-you-go limit).
/// </summary>
public sealed class TavilyWebSearch(HttpClient httpClient, string apiKey, bool perUserKey = false)
    : KeyedWebSearchProvider(httpClient, apiKey, perUserKey, Provider)
{
    public const string HttpClientName = "websearch-tavily";
    public const string Provider = "tavily";

    protected override int[] ExhaustedStatuses => [432, 433];

    protected override double SearchCredits(int take) => 1;

    protected override HttpRequestMessage BuildRequest(string query, int take, string key) =>
        WebSearchProviderSupport.Post("search", key, JsonSerializer.Serialize(new
        {
            query,
            search_depth = "basic",
            include_raw_content = false,
            include_answer = false,
            max_results = take,
        }));

    protected override IReadOnlyList<JsonElement>? ResultItems(JsonElement root) => WebSearchProviderSupport.ArrayProperty(root, "results");

    // Tavily calls the snippet "content" (a short description, a few chunks joined).
    protected override string? Snippet(JsonElement result) => WebSearchProviderSupport.Str(result, "content");
}
