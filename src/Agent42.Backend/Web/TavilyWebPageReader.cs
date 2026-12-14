using System.Text.Json;

namespace Agent42.Backend;

/// <summary>
/// <see cref="KeyedWebPageReader"/> over Tavily <c>POST /extract</c> (ADR 0160): basic depth, markdown. A URL Tavily could not read
/// comes back as a <c>failed_results</c> entry on a 200, which is per-URL (no bench). Out of credits is 432/433 as for search.
/// </summary>
public sealed class TavilyWebPageReader(HttpClient httpClient, string apiKey, bool perUserKey = false)
    : KeyedWebPageReader(httpClient, apiKey, perUserKey, TavilyWebSearch.Provider)
{
    public const string HttpClientName = "webpage-tavily";

    protected override int[] ExhaustedStatuses => [432, 433];

    // Basic extract: 1 credit per 5 successful URLs, so one page is 0.2.
    protected override double ReadCredits => 0.2;

    protected override HttpRequestMessage BuildRequest(string url, string key) =>
        WebSearchProviderSupport.Post(
            "extract", key, JsonSerializer.Serialize(new { urls = url, extract_depth = "basic", format = "markdown" }));

    protected override (string? Title, string? Text)? Extract(JsonElement root)
    {
        var results = WebSearchProviderSupport.ArrayProperty(root, "results")
            ?? throw new WebSearchProviderException(WebSearchFailureKind.Transient);
        var first = results.FirstOrDefault(r => !string.IsNullOrWhiteSpace(WebSearchProviderSupport.Str(r, "raw_content")));
        return first.ValueKind == JsonValueKind.Object
            ? (WebSearchProviderSupport.Str(first, "title"), WebSearchProviderSupport.Str(first, "raw_content"))
            : null;
    }
}
