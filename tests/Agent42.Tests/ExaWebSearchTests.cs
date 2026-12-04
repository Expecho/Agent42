using System.Net;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>The Exa provider (ADR 0159): request shape, key in the x-api-key header only, result mapping, failure classes.</summary>
public sealed class ExaWebSearchTests
{
    private const string Key = "exa-SECRET";

    private sealed class Stub(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Seen;
        public string? Body;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return respond();
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private const string Ok = """
        { "requestId": "r1", "results": [
          { "title": "Orleans overview", "url": "https://learn.microsoft.com/orleans", "highlights": ["A framework.", "More."] },
          { "title": null, "url": "https://github.com/dotnet/orleans", "highlights": [] },
          { "title": "No url" } ] }
        """;

    private static (ExaWebSearch Search, Stub Stub) Exa(Func<HttpResponseMessage> respond, bool perUser = false)
    {
        var stub = new Stub(respond);
        return (new ExaWebSearch(new HttpClient(stub) { BaseAddress = new Uri("https://api.exa.ai/") }, Key, perUser), stub);
    }

    [Fact]
    public async Task SendsOneHighlightPerResult_KeyInHeaderOnly()
    {
        var (search, stub) = Exa(() => Json(Ok));

        await search.SearchAsync("orleans", 5);

        Assert.Equal("https://api.exa.ai/search", stub.Seen!.RequestUri!.ToString());
        Assert.Equal(Key, stub.Seen.Headers.GetValues("x-api-key").Single());
        Assert.Null(stub.Seen.Headers.Authorization);
        Assert.DoesNotContain(Key, stub.Seen.RequestUri.ToString());
        using var body = JsonDocument.Parse(stub.Body!);
        Assert.Equal(5, body.RootElement.GetProperty("numResults").GetInt32());
        var contents = body.RootElement.GetProperty("contents");
        Assert.False(contents.TryGetProperty("text", out _));
        Assert.Equal(1, contents.GetProperty("highlights").GetProperty("highlightsPerUrl").GetInt32());
    }

    [Fact]
    public async Task MapsFirstHighlightToSnippet_SkipsResultsWithoutUrl_FallsBackToUrlAsTitle()
    {
        var (search, _) = Exa(() => Json(Ok));

        var results = await search.SearchAsync("orleans", 5);

        Assert.Equal(2, results.Count);
        Assert.Equal(new WebSearchResult("Orleans overview", "https://learn.microsoft.com/orleans", "A framework."), results[0]);
        Assert.Equal(new WebSearchResult("https://github.com/dotnet/orleans", "https://github.com/dotnet/orleans", ""), results[1]);
    }

    [Fact]
    public async Task CapsResultsAndSnippets()
    {
        var long_ = new string('x', WebToolLimits.MaxSnippetLength * 3);
        var items = string.Join(",", Enumerable.Range(0, 20).Select(i =>
            $$"""{ "title": "t{{i}}", "url": "https://example.com/{{i}}", "highlights": ["{{long_}}"] }"""));
        var (search, _) = Exa(() => Json($$"""{ "results": [{{items}}] }"""));

        var results = await search.SearchAsync("q", 50);

        Assert.Equal(WebToolLimits.MaxSearchResults, results.Count);
        Assert.All(results, r => Assert.Equal(WebToolLimits.MaxSnippetLength, r.Snippet.Length));
    }

    [Fact]
    public async Task AnEmptyResultList_IsEmptyNotAFailure()
    {
        var (search, _) = Exa(() => Json("""{ "results": [] }"""));

        Assert.Empty(await search.SearchAsync("q", 5));
    }

    [Fact]
    public async Task ABlankQuery_MakesNoCall()
    {
        var (search, stub) = Exa(() => Json(Ok));

        Assert.Empty(await search.SearchAsync("  ", 5));
        Assert.Null(stub.Seen);
    }

    [Fact]
    public async Task A2xxWithoutResults_IsTransientSchemaDrift()
    {
        var (search, _) = Exa(() => Json("""{ "error": "x" }"""));

        var ex = await Assert.ThrowsAsync<WebSearchProviderException>(() => search.SearchAsync("q", 5));
        Assert.Equal(WebSearchFailureKind.Transient, ex.Kind);
    }

    [Theory]
    [InlineData(401, WebSearchFailureKind.Unauthorized)]
    [InlineData(403, WebSearchFailureKind.Unauthorized)]
    [InlineData(402, WebSearchFailureKind.Exhausted)]
    [InlineData(429, WebSearchFailureKind.RateLimited)]
    [InlineData(500, WebSearchFailureKind.Transient)]
    public async Task FailureStatuses_AreClassified_WithoutLeakingTheBodyOrKey(int status, WebSearchFailureKind expected)
    {
        var (search, _) = Exa(() => Json($"{{\"error\":\"{Key}\"}}", (HttpStatusCode)status));

        var ex = await Assert.ThrowsAsync<WebSearchProviderException>(() => search.SearchAsync("q", 5));

        Assert.Equal(expected, ex.Kind);
        Assert.DoesNotContain(Key, ex.Message);
    }

    [Fact]
    public void BenchKey_IsTheNameForAnOperatorKey_AndAHashedIdentityForAUserKey()
    {
        Assert.Equal("exa", Exa(() => Json(Ok)).Search.BenchKey);

        var userKey = Exa(() => Json(Ok), perUser: true).Search.BenchKey;
        Assert.StartsWith("exa|", userKey);
        Assert.DoesNotContain(Key, userKey);
    }
}
