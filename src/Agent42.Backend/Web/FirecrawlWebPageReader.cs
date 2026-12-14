using System.Text.Json;

namespace Agent42.Backend;

/// <summary>
/// <see cref="KeyedWebPageReader"/> over Firecrawl <c>POST /v2/scrape</c> (ADR 0160): markdown of the main content. A scrape the
/// vendor failed (<c>success:false</c>, 400/408) or that came back empty is per-URL (no bench). Out of credits is 402.
/// </summary>
public sealed class FirecrawlWebPageReader(HttpClient httpClient, string apiKey, bool perUserKey = false)
    : KeyedWebPageReader(httpClient, apiKey, perUserKey, FirecrawlWebSearch.Provider)
{
    public const string HttpClientName = "webpage-firecrawl";

    protected override int[] ExhaustedStatuses => [402];

    protected override double ReadCredits => 1;

    // 408 is Firecrawl's scrape timeout for this page.
    protected override int[] UnreadableStatuses => [400, 408];

    protected override HttpRequestMessage BuildRequest(string url, string key) =>
        WebSearchProviderSupport.Post("v2/scrape", key, JsonSerializer.Serialize(new { url, formats = new[] { "markdown" } }));

    protected override (string? Title, string? Text)? Extract(JsonElement root)
    {
        if (root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
        {
            return null;
        }

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            throw new WebSearchProviderException(WebSearchFailureKind.Transient);
        }

        var title = data.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object
            ? WebSearchProviderSupport.Str(metadata, "title")
            : null;
        return (title, WebSearchProviderSupport.Str(data, "markdown"));
    }
}
