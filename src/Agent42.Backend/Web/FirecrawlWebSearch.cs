using System.Text.Json;

namespace Agent42.Backend;

/// <summary>
/// <see cref="IWebSearchProvider"/> over Firecrawl <c>POST /v2/search</c> (ADR 0155). Cheapest mode: no
/// <c>scrapeOptions</c>, so only url, title and description come back (no page is scraped), which costs 2 credits per
/// 10 results. The key travels as a bearer header. Out of credits is 402. Page reading stays removed (ADR 0125).
/// </summary>
public sealed class FirecrawlWebSearch(HttpClient httpClient, string apiKey, bool perUserKey = false)
    : KeyedWebSearchProvider(httpClient, apiKey, perUserKey, Provider)
{
    public const string HttpClientName = "websearch-firecrawl";
    public const string Provider = "firecrawl";

    protected override int[] ExhaustedStatuses => [402];

    // 2 credits per started block of 10 results; take is clamped to WebToolLimits.MaxSearchResults, so today this is always 2.
    protected override double SearchCredits(int take) => 2 * Math.Ceiling(take / 10.0);

    protected override HttpRequestMessage BuildRequest(string query, int take, string key) =>
        WebSearchProviderSupport.Post("v2/search", key, JsonSerializer.Serialize(new { query, limit = take }));

    // A 2xx without the data object (e.g. success:false) is not an empty answer, so it fails and the chain moves on;
    // data present with no web results is empty.
    protected override IReadOnlyList<JsonElement>? ResultItems(JsonElement root) =>
        root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            ? WebSearchProviderSupport.ArrayProperty(data, "web") ?? []
            : null;

    // Firecrawl calls the snippet "description".
    protected override string? Snippet(JsonElement result) => WebSearchProviderSupport.Str(result, "description");
}
