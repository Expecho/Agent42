using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// What every keyed web-search provider shares (ADR 0155): status classification, the snippet cap, and a request that
/// carries the key in a header (never in the URL). Failures become a <see cref="WebSearchProviderException"/> whose
/// message is fixed text: a response body, URL or key must never reach the model through it.
/// </summary>
internal static class WebSearchProviderSupport
{
    /// <summary>Throws the classified failure for a non-success response; returns normally for a 2xx.</summary>
    /// <param name="exhaustedStatuses">The vendor's own "out of credits" statuses (e.g. Tavily 432, Firecrawl 402).</param>
    public static void ThrowIfFailed(HttpResponseMessage response, params int[] exhaustedStatuses)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var status = (int)response.StatusCode;
        if (Array.IndexOf(exhaustedStatuses, status) >= 0)
        {
            throw new WebSearchProviderException(WebSearchFailureKind.Exhausted);
        }

        throw status switch
        {
            401 or 403 => new WebSearchProviderException(WebSearchFailureKind.Unauthorized),
            429 => new WebSearchProviderException(WebSearchFailureKind.RateLimited, RetryAfter(response)),
            _ => new WebSearchProviderException(WebSearchFailureKind.Transient),
        };
    }

    /// <summary>A <c>Retry-After</c> in seconds, or null. A date form or garbage is ignored: the default cooldown applies.</summary>
    public static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var delta = response.Headers.RetryAfter?.Delta;
        return delta is { } wait && wait > TimeSpan.Zero ? wait : null;
    }

    /// <summary>
    /// The flow every keyed provider shares: send, classify a failure, parse, and map at most <paramref name="take"/> results.
    /// <paramref name="items"/> picks the result array out of the response (null is schema drift, so the chain moves on; an
    /// empty list is a real empty answer) and <paramref name="snippet"/> reads one item's snippet. A result without a url is skipped.
    /// </summary>
    public static async Task<IReadOnlyList<WebSearchResult>> SearchAsync(
        HttpClient httpClient, HttpRequestMessage request, int[] exhaustedStatuses, int take,
        Func<JsonElement, IReadOnlyList<JsonElement>?> items, Func<JsonElement, string?> snippet, CancellationToken cancellationToken)
    {
        using var response = await httpClient.SendAsync(request, cancellationToken);
        ThrowIfFailed(response, exhaustedStatuses);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var results = items(json.RootElement) ?? throw new WebSearchProviderException(WebSearchFailureKind.Transient);

        var mapped = new List<WebSearchResult>(take);
        foreach (var result in results)
        {
            if (mapped.Count == take)
            {
                break;
            }

            if (Str(result, "url") is { } url && !string.IsNullOrWhiteSpace(url))
            {
                mapped.Add(new WebSearchResult(Str(result, "title") ?? url, url, Snippet(snippet(result))));
            }
        }

        return mapped;
    }

    /// <summary>A string property, or null when it is absent or not a string.</summary>
    public static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The elements of an array property, or null when it is absent or not an array.</summary>
    public static IReadOnlyList<JsonElement>? ArrayProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray()] : null;

    /// <summary>The per-key bench identity (ADR 0157): <c>name|</c> plus 12 hex of the key's SHA-256. The hash never leaves the process.</summary>
    internal static string KeyIdentity(string name, string apiKey) =>
        $"{name}|{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(apiKey)))[..12]}";

    /// <summary>The header a vendor that does not use a bearer token takes its key in (Exa).</summary>
    public const string ApiKeyHeader = "x-api-key";

    /// <summary>A JSON POST carrying the key as a bearer token, or in <paramref name="keyHeader"/> when the vendor wants that.</summary>
    public static HttpRequestMessage Post(string path, string apiKey, string json, string? keyHeader = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
        if (keyHeader is null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
        else
        {
            request.Headers.Add(keyHeader, apiKey);
        }

        return request;
    }

    // Snippets are persisted into the session and re-sent every turn (WebToolLimits), so they are capped here.
    public static string Snippet(string? content)
    {
        var text = (content ?? string.Empty).Trim();
        return text.Length <= WebToolLimits.MaxSnippetLength ? text : text[..WebToolLimits.MaxSnippetLength];
    }
}
