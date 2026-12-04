using System.Net;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>The vendor page readers (ADR 0160): request shape, key in a header only, text extraction, the cap, and the split between a per-URL failure and a provider failure.</summary>
public sealed class WebPageReaderTests
{
    private const string Key = "page-SECRET";
    private const string Url = "https://example.com/article";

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

    private static HttpResponseMessage Status(int status) => new((HttpStatusCode)status) { Content = new StringContent("secret body") };

    private static string Body(string text) => JsonSerializer.Serialize(text);

    public static TheoryData<string> Vendors => new() { "tavily", "firecrawl", "exa" };

    private static (KeyedWebPageReader Reader, Stub Stub) Make(string vendor, Func<HttpResponseMessage> respond, bool perUser = false)
    {
        var stub = new Stub(respond);
        string baseAddress = vendor switch { "tavily" => "https://api.tavily.com/", "firecrawl" => "https://api.firecrawl.dev/", _ => "https://api.exa.ai/" };
        var http = new HttpClient(stub) { BaseAddress = new Uri(baseAddress) };
        KeyedWebPageReader reader = vendor switch
        {
            "tavily" => new TavilyWebPageReader(http, Key, perUser),
            "firecrawl" => new FirecrawlWebPageReader(http, Key, perUser),
            _ => new ExaWebPageReader(http, Key, perUser),
        };
        return (reader, stub);
    }

    // A 2xx response that carries this page text, in the vendor's own schema.
    private static string Page(string vendor, string text) => vendor switch
    {
        "tavily" => $$"""{ "results": [ { "url": "{{Url}}", "title": "T", "raw_content": {{Body(text)}} } ], "failed_results": [] }""",
        "firecrawl" => $$"""{ "success": true, "data": { "markdown": {{Body(text)}}, "metadata": { "title": "T" } } }""",
        _ => $$"""{ "results": [ { "url": "{{Url}}", "title": "T", "text": {{Body(text)}} } ], "statuses": [ { "id": "{{Url}}", "status": "success" } ] }""",
    };

    private static string Failed(string vendor) => vendor switch
    {
        "tavily" => $$"""{ "results": [], "failed_results": [ { "url": "{{Url}}", "error": "Failed to fetch" } ] }""",
        "firecrawl" => """{ "success": false, "error": "blocked", "code": "SCRAPE_FAILED" }""",
        _ => $$"""{ "results": [], "statuses": [ { "id": "{{Url}}", "status": "error", "error": { "tag": "CRAWL_NOT_FOUND", "httpStatusCode": 404 } } ] }""",
    };

    private static int ExhaustedStatus(string vendor) => vendor == "tavily" ? 432 : 402;

    [Theory]
    [MemberData(nameof(Vendors))]
    public async Task ReadsPageText_KeyInHeaderOnly(string vendor)
    {
        var (reader, stub) = Make(vendor, () => Json(Page(vendor, "  Hello page.  ")));

        var page = await reader.ReadAsync(Url);

        Assert.Equal("Hello page.", page.Text);
        Assert.Equal("T", page.Title);
        Assert.Equal(Url, page.Url);
        Assert.False(page.Truncated);
        Assert.Equal(HttpMethod.Post, stub.Seen!.Method);
        Assert.DoesNotContain(Key, stub.Seen.RequestUri!.ToString());
        Assert.Contains(Url, stub.Body);
        Assert.DoesNotContain(Key, stub.Body);
        if (vendor == "exa")
        {
            Assert.Equal(Key, stub.Seen.Headers.GetValues("x-api-key").Single());
            Assert.Null(stub.Seen.Headers.Authorization);
        }
        else
        {
            Assert.Equal("Bearer", stub.Seen.Headers.Authorization!.Scheme);
            Assert.Equal(Key, stub.Seen.Headers.Authorization.Parameter);
        }
    }

    [Theory]
    [InlineData("tavily", "https://api.tavily.com/extract")]
    [InlineData("firecrawl", "https://api.firecrawl.dev/v2/scrape")]
    [InlineData("exa", "https://api.exa.ai/contents")]
    public async Task PostsToTheVendorPath(string vendor, string expected)
    {
        var (reader, stub) = Make(vendor, () => Json(Page(vendor, "x")));

        await reader.ReadAsync(Url);

        Assert.Equal(expected, stub.Seen!.RequestUri!.ToString());
    }

    [Fact]
    public async Task Tavily_AsksForMarkdownBasic()
    {
        var (reader, stub) = Make("tavily", () => Json(Page("tavily", "x")));
        await reader.ReadAsync(Url);
        using var body = JsonDocument.Parse(stub.Body!);
        Assert.Equal(Url, body.RootElement.GetProperty("urls").GetString());
        Assert.Equal("basic", body.RootElement.GetProperty("extract_depth").GetString());
        Assert.Equal("markdown", body.RootElement.GetProperty("format").GetString());
    }

    [Fact]
    public async Task Firecrawl_AsksForMarkdown_AndUsesMetadataTitle()
    {
        var (reader, stub) = Make("firecrawl", () => Json(Page("firecrawl", "x")));
        await reader.ReadAsync(Url);
        using var body = JsonDocument.Parse(stub.Body!);
        Assert.Equal(Url, body.RootElement.GetProperty("url").GetString());
        Assert.Equal("markdown", body.RootElement.GetProperty("formats")[0].GetString());
    }

    [Fact]
    public async Task Exa_AsksForCharactersSlightlyAboveTheCap()
    {
        var (reader, stub) = Make("exa", () => Json(Page("exa", "x")));
        await reader.ReadAsync(Url);
        using var body = JsonDocument.Parse(stub.Body!);
        Assert.Equal(Url, body.RootElement.GetProperty("urls")[0].GetString());
        var max = body.RootElement.GetProperty("text").GetProperty("maxCharacters").GetInt32();
        Assert.True(max > WebToolLimits.MaxPageTextLength);
    }

    [Theory]
    [MemberData(nameof(Vendors))]
    public async Task LongText_IsCappedWithMarker(string vendor)
    {
        var (reader, _) = Make(vendor, () => Json(Page(vendor, new string('a', WebToolLimits.MaxPageTextLength * 3))));

        var page = await reader.ReadAsync(Url);

        Assert.True(page.Truncated);
        Assert.Equal(WebToolLimits.MaxPageTextLength, page.Text.Length);
        Assert.EndsWith(KeyedWebPageReader.TruncationMarker, page.Text);
    }

    [Theory]
    [MemberData(nameof(Vendors))]
    public async Task TextAtTheCap_IsNotTruncated(string vendor)
    {
        var (reader, _) = Make(vendor, () => Json(Page(vendor, new string('a', WebToolLimits.MaxPageTextLength))));

        var page = await reader.ReadAsync(Url);

        Assert.False(page.Truncated);
        Assert.Equal(WebToolLimits.MaxPageTextLength, page.Text.Length);
    }

    [Theory]
    [MemberData(nameof(Vendors))]
    public async Task PerUrlFailure_IsUnreadable_NotAProviderFailure(string vendor)
    {
        var (reader, _) = Make(vendor, () => Json(Failed(vendor)));

        var ex = await Assert.ThrowsAsync<WebPageReadException>(() => reader.ReadAsync(Url));

        Assert.Equal(WebPageReadFailure.Unreadable, ex.Kind);
        Assert.DoesNotContain(Key, ex.Message);
        Assert.DoesNotContain(Url, ex.Message);
    }

    [Fact]
    public async Task Firecrawl_EmptyMarkdown_IsUnreadable()
    {
        var (reader, _) = Make("firecrawl", () => Json(Page("firecrawl", "   ")));

        var ex = await Assert.ThrowsAsync<WebPageReadException>(() => reader.ReadAsync(Url));

        Assert.Equal(WebPageReadFailure.Unreadable, ex.Kind);
    }

    [Theory]
    [InlineData("tavily", 400)]
    [InlineData("firecrawl", 400)]
    [InlineData("firecrawl", 408)]
    [InlineData("exa", 400)]
    public async Task RejectedUrlStatus_IsUnreadable(string vendor, int status)
    {
        var (reader, _) = Make(vendor, () => Status(status));

        var ex = await Assert.ThrowsAsync<WebPageReadException>(() => reader.ReadAsync(Url));

        Assert.Equal(WebPageReadFailure.Unreadable, ex.Kind);
    }

    [Theory]
    [MemberData(nameof(Vendors))]
    public async Task BlankUrl_IsUnreadable_WithoutACall(string vendor)
    {
        var (reader, stub) = Make(vendor, () => Json(Page(vendor, "x")));

        await Assert.ThrowsAsync<WebPageReadException>(() => reader.ReadAsync("  "));

        Assert.Null(stub.Seen);
    }

    [Theory]
    [MemberData(nameof(Vendors))]
    public async Task Unauthorized_IsAProviderFailure(string vendor)
    {
        var (reader, _) = Make(vendor, () => Status(401));

        var ex = await Assert.ThrowsAsync<WebSearchProviderException>(() => reader.ReadAsync(Url));

        Assert.Equal(WebSearchFailureKind.Unauthorized, ex.Kind);
        Assert.DoesNotContain("secret body", ex.Message);
    }

    [Theory]
    [MemberData(nameof(Vendors))]
    public async Task ExhaustedStatus_IsExhausted(string vendor)
    {
        var (reader, _) = Make(vendor, () => Status(ExhaustedStatus(vendor)));

        var ex = await Assert.ThrowsAsync<WebSearchProviderException>(() => reader.ReadAsync(Url));

        Assert.Equal(WebSearchFailureKind.Exhausted, ex.Kind);
    }

    [Theory]
    [MemberData(nameof(Vendors))]
    public async Task TooManyRequests_IsRateLimited_WithRetryAfter(string vendor)
    {
        var (reader, _) = Make(vendor, () =>
        {
            var response = Status(429);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
            return response;
        });

        var ex = await Assert.ThrowsAsync<WebSearchProviderException>(() => reader.ReadAsync(Url));

        Assert.Equal(WebSearchFailureKind.RateLimited, ex.Kind);
        Assert.Equal(TimeSpan.FromSeconds(7), ex.RetryAfter);
    }

    [Theory]
    [MemberData(nameof(Vendors))]
    public async Task ServerError_IsTransient(string vendor)
    {
        var (reader, _) = Make(vendor, () => Status(503));

        var ex = await Assert.ThrowsAsync<WebSearchProviderException>(() => reader.ReadAsync(Url));

        Assert.Equal(WebSearchFailureKind.Transient, ex.Kind);
    }

    [Theory]
    [MemberData(nameof(Vendors))]
    public async Task SchemaDriftOrBadJson_IsTransient(string vendor)
    {
        var (reader, _) = Make(vendor, () => Json("not json"));
        var bad = await Assert.ThrowsAsync<WebSearchProviderException>(() => reader.ReadAsync(Url));
        Assert.Equal(WebSearchFailureKind.Transient, bad.Kind);

        var (drift, _) = Make(vendor, () => Json("""{ "unexpected": true }"""));
        var ex = await Assert.ThrowsAsync<WebSearchProviderException>(() => drift.ReadAsync(Url));
        Assert.Equal(WebSearchFailureKind.Transient, ex.Kind);
    }

    [Theory]
    [MemberData(nameof(Vendors))]
    public void BenchKey_MatchesTheSearchProvider(string vendor)
    {
        var http = new HttpClient();
        var (operatorReader, _) = Make(vendor, () => Json("{}"));
        var (userReader, _) = Make(vendor, () => Json("{}"), perUser: true);
        IWebSearchProvider search = vendor switch
        {
            "tavily" => new TavilyWebSearch(http, Key, true),
            "firecrawl" => new FirecrawlWebSearch(http, Key, true),
            _ => new ExaWebSearch(http, Key, true),
        };

        Assert.Equal(vendor, operatorReader.BenchKey);
        Assert.Equal(search.BenchKey, userReader.BenchKey);
        Assert.DoesNotContain(Key, userReader.BenchKey);
    }
}
