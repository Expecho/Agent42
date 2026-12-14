using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// What every vendor page reader (Tavily extract, Firecrawl scrape, Exa contents) shares (ADR 0160): the name, the bench
/// identity (identical to the search provider's for the same key, so one bad key benches both), the send/classify/parse flow
/// and the text cap. A provider-level failure throws <see cref="WebSearchProviderException"/> (benches and the chain moves on);
/// a page the vendor answered for but could not read throws <see cref="WebPageReadException"/> <c>Unreadable</c> (no bench).
/// Messages are fixed text: a response body, URL or key must never reach the model through them.
/// </summary>
public abstract class KeyedWebPageReader(HttpClient httpClient, string apiKey, bool perUserKey, string name) : IWebPageReader
{
    public const string TruncationMarker = "\n[truncated]";

    public string Name => name;

    // Same identity as the search provider for this key (ADR 0157), so the shared WebSearchCooldowns bench both.
    public string BenchKey => perUserKey ? WebSearchProviderSupport.KeyIdentity(name, apiKey) : name;

    public async Task<WebPage> ReadAsync(string url, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw Unreadable();
        }

        using var request = BuildRequest(url, apiKey);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (Array.IndexOf(UnreadableStatuses, (int)response.StatusCode) >= 0)
        {
            throw Unreadable();
        }

        try
        {
            WebSearchProviderSupport.ThrowIfFailed(response, ExhaustedStatuses);
        }
        catch (WebSearchProviderException ex) when (ex.Kind == WebSearchFailureKind.Exhausted)
        {
            WebSearchMetrics.Exhausted(name, WebSearchMetrics.Operations.Read, perUserKey);
            throw;
        }

        JsonDocument json;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            throw new WebSearchProviderException(WebSearchFailureKind.Transient);
        }

        using (json)
        {
            var page = Extract(json.RootElement);
            if (page is not { } read || string.IsNullOrWhiteSpace(read.Text))
            {
                throw Unreadable();
            }

            WebSearchMetrics.Consumed(name, WebSearchMetrics.Operations.Read, perUserKey, ReadCredits);
            return Cap(url, read.Title, read.Text);
        }
    }

    /// <summary>The vendor's request for <paramref name="url"/>, carrying <paramref name="key"/> in a header.</summary>
    protected abstract HttpRequestMessage BuildRequest(string url, string key);

    /// <summary>The vendor's own "out of credits" statuses (the shared classifier handles 401/403/429/5xx).</summary>
    protected abstract int[] ExhaustedStatuses { get; }

    /// <summary>
    /// The estimated credits one page actually returned costs (ADR 0170). 0 means the vendor has no credit rule (Exa bills in
    /// dollars): the request is still counted.
    /// </summary>
    protected virtual double ReadCredits => 0;

    /// <summary>Statuses that mean this one URL was rejected (a bad request), not that the provider is unwell.</summary>
    protected virtual int[] UnreadableStatuses => [400];

    /// <summary>
    /// The page in a 2xx response; null (or empty text) when the vendor could not read this URL. Throws a Transient
    /// <see cref="WebSearchProviderException"/> for a response that does not look like the vendor's schema.
    /// </summary>
    protected abstract (string? Title, string? Text)? Extract(JsonElement root);

    private WebPageReadException Unreadable() =>
        new(WebPageReadFailure.Unreadable, $"{name} could not read this page");

    private static WebPage Cap(string url, string? title, string text)
    {
        var trimmed = text.Trim();
        var shownTitle = string.IsNullOrWhiteSpace(title) ? url : title.Trim();
        if (trimmed.Length <= WebToolLimits.MaxPageTextLength)
        {
            return new WebPage(url, shownTitle, trimmed, false);
        }

        var keep = WebToolLimits.MaxPageTextLength - TruncationMarker.Length;
        return new WebPage(url, shownTitle, trimmed[..keep] + TruncationMarker, true);
    }
}
