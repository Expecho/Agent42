using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// <see cref="KeyedWebPageReader"/> over Exa <c>POST /contents</c> (ADR 0160). Asks for slightly more than the page cap so Exa does
/// the cut and truncation stays detectable. A URL Exa could not fetch is a <c>statuses[]</c> error on a 200 (no text), which is
/// per-URL (no bench). The key travels in <c>x-api-key</c>. Out of credits is 402.
/// </summary>
public sealed class ExaWebPageReader(HttpClient httpClient, string apiKey, bool perUserKey = false)
    : KeyedWebPageReader(httpClient, apiKey, perUserKey, ExaWebSearch.Provider)
{
    public const string HttpClientName = "webpage-exa";

    internal const int RequestedCharacters = WebToolLimits.MaxPageTextLength + 256;

    protected override int[] ExhaustedStatuses => [402];

    protected override HttpRequestMessage BuildRequest(string url, string key) =>
        WebSearchProviderSupport.Post(
            "contents",
            key,
            JsonSerializer.Serialize(new { urls = new[] { url }, text = new { maxCharacters = RequestedCharacters } }),
            WebSearchProviderSupport.ApiKeyHeader);

    protected override (string? Title, string? Text)? Extract(JsonElement root)
    {
        var results = WebSearchProviderSupport.ArrayProperty(root, "results")
            ?? throw new WebSearchProviderException(WebSearchFailureKind.Transient);
        var first = results.FirstOrDefault(r => !string.IsNullOrWhiteSpace(WebSearchProviderSupport.Str(r, "text")));
        return first.ValueKind == JsonValueKind.Object
            ? (WebSearchProviderSupport.Str(first, "title"), WebSearchProviderSupport.Str(first, "text"))
            : null;
    }
}
