using System.Text.Json;

namespace Agent42.Backend;

/// <summary>
/// <see cref="IWebSearchProvider"/> over Exa <c>POST /search</c> (ADR 0159). Cheapest useful mode: one two-sentence highlight per
/// result as the snippet, no full page text and no summary. The key travels in the <c>x-api-key</c> header (never the URL). Out of
/// credits is 402. Page reading stays removed (ADR 0125).
/// </summary>
public sealed class ExaWebSearch(HttpClient httpClient, string apiKey, bool perUserKey = false)
    : KeyedWebSearchProvider(httpClient, apiKey, perUserKey, Provider)
{
    public const string HttpClientName = "websearch-exa";
    public const string Provider = "exa";

    protected override int[] ExhaustedStatuses => [402];

    protected override HttpRequestMessage BuildRequest(string query, int take, string key) =>
        WebSearchProviderSupport.Post(
            "search",
            key,
            JsonSerializer.Serialize(new { query, numResults = take, contents = new { highlights = new { numSentences = 2, highlightsPerUrl = 1 } } }),
            WebSearchProviderSupport.ApiKeyHeader);

    protected override IReadOnlyList<JsonElement>? ResultItems(JsonElement root) => WebSearchProviderSupport.ArrayProperty(root, "results");

    // Exa calls the snippet a "highlight": an array of passages from the page that match the query.
    protected override string? Snippet(JsonElement result) =>
        WebSearchProviderSupport.ArrayProperty(result, "highlights")
            ?.Where(h => h.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(h.GetString()))
            .Select(h => h.GetString())
            .FirstOrDefault();
}
