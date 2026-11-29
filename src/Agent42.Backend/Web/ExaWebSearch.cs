using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// <see cref="IWebSearchProvider"/> over Exa <c>POST /search</c> (ADR 0159). Cheapest useful mode: the default search type
/// with a single two-sentence highlight per result as the snippet, no full page text and no summary. The key travels in the
/// <c>x-api-key</c> header (never the URL). Out of credits is 402. Page reading stays removed (ADR 0125).
/// </summary>
public sealed class ExaWebSearch(HttpClient httpClient, string apiKey, bool perUserKey = false) : IWebSearchProvider
{
    public const string HttpClientName = "websearch-exa";
    public const string Provider = "exa";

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
            numResults = take,
            contents = new { highlights = new { numSentences = 2, highlightsPerUrl = 1 } },
        });

        using var request = WebSearchProviderSupport.Post("search", apiKey, body, WebSearchProviderSupport.ApiKeyHeader);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        WebSearchProviderSupport.ThrowIfFailed(response, 402);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!json.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
        {
            // A 2xx without the results container is schema drift, not an empty answer: fail so the chain moves on.
            throw new WebSearchProviderException(WebSearchFailureKind.Transient);
        }

        var mapped = new List<WebSearchResult>(take);
        foreach (var result in results.EnumerateArray())
        {
            if (mapped.Count == take)
            {
                break;
            }

            var url = Str(result, "url");
            if (string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            mapped.Add(new WebSearchResult(Str(result, "title") ?? url, url, WebSearchProviderSupport.Snippet(FirstHighlight(result))));
        }

        return mapped;
    }

    // Exa calls the snippet a "highlight": an array of passages from the page that match the query.
    private static string? FirstHighlight(JsonElement result)
    {
        if (!result.TryGetProperty("highlights", out var highlights) || highlights.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var highlight in highlights.EnumerateArray())
        {
            if (highlight.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(highlight.GetString()))
            {
                return highlight.GetString();
            }
        }

        return null;
    }

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
