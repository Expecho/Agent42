using System.Net;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>The page-reader chain (ADR 0160): order, one bench shared with search, unreadable vs provider failure, curated message.</summary>
public sealed class FallbackWebPageReaderTests
{
    private const string Url = "https://example.com/article?token=URLSECRET";

    private sealed class Stub(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Calls++;
            return Task.FromResult(respond());
        }
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Status(int status) =>
        new((HttpStatusCode)status) { Content = new StringContent("BODYSECRET") };

    private static HttpResponseMessage TavilyPage(string text) => Json($$"""{ "results": [ { "url": "u", "title": "T", "raw_content": "{{text}}" } ] }""");

    private static HttpResponseMessage TavilyUnreadable() => Json("""{ "results": [], "failed_results": [ { "url": "u", "error": "x" } ] }""");

    private static HttpResponseMessage FirecrawlPage(string text) => Json($$"""{ "success": true, "data": { "markdown": "{{text}}", "metadata": { "title": "F" } } }""");

    private static (TavilyWebPageReader, Stub) Tavily(Func<HttpResponseMessage> respond, bool perUser = false, string key = "tk")
    {
        var stub = new Stub(respond);
        return (new TavilyWebPageReader(new HttpClient(stub) { BaseAddress = new Uri("https://api.tavily.com/") }, key, perUser), stub);
    }

    private static (FirecrawlWebPageReader, Stub) Firecrawl(Func<HttpResponseMessage> respond)
    {
        var stub = new Stub(respond);
        return (new FirecrawlWebPageReader(new HttpClient(stub) { BaseAddress = new Uri("https://api.firecrawl.dev/") }, "fk", false), stub);
    }

    private static FallbackWebPageReader Chain(WebSearchCooldowns cooldowns, params KeyedWebPageReader[] readers) =>
        new(readers, cooldowns, NullLogger.Instance);

    [Fact]
    public async Task FirstSuccessWins_InOrder()
    {
        var (tavily, tStub) = Tavily(() => TavilyPage("from tavily"));
        var (firecrawl, fStub) = Firecrawl(() => FirecrawlPage("from firecrawl"));

        var page = await Chain(new WebSearchCooldowns(), firecrawl, tavily).ReadAsync(Url);

        Assert.Equal("from firecrawl", page.Text);
        Assert.Equal(1, fStub.Calls);
        Assert.Equal(0, tStub.Calls);
    }

    [Fact]
    public async Task ProviderFailure_BenchesAndMovesOn()
    {
        var cooldowns = new WebSearchCooldowns();
        var (tavily, _) = Tavily(() => Status(401));
        var (firecrawl, _) = Firecrawl(() => FirecrawlPage("ok"));

        var page = await Chain(cooldowns, tavily, firecrawl).ReadAsync(Url);

        Assert.Equal("ok", page.Text);
        Assert.True(cooldowns.TryGetBenched(tavily.BenchKey, out var benched));
        Assert.Equal(WebSearchFailureKind.Unauthorized, benched.Kind);
    }

    [Fact]
    public async Task ASearchFailureOnTheSameKey_BenchesTheReaderToo()
    {
        var cooldowns = new WebSearchCooldowns();
        var searchStub = new Stub(() => Status(401));
        var search = new TavilyWebSearch(new HttpClient(searchStub) { BaseAddress = new Uri("https://api.tavily.com/") }, "tk", false);
        await Assert.ThrowsAnyAsync<Exception>(() =>
            new FallbackWebSearch([search], cooldowns, NullLogger<FallbackWebSearch>.Instance).SearchAsync("q", 3));
        var (tavily, tStub) = Tavily(() => TavilyPage("never"));
        var (firecrawl, _) = Firecrawl(() => FirecrawlPage("fc"));

        var page = await Chain(cooldowns, tavily, firecrawl).ReadAsync(Url);

        Assert.Equal(search.BenchKey, tavily.BenchKey);
        Assert.Equal("fc", page.Text);
        Assert.Equal(0, tStub.Calls);
    }

    [Fact]
    public async Task UnreadablePage_IsNotBenched_AndTheNextProviderIsTried()
    {
        var cooldowns = new WebSearchCooldowns();
        var (tavily, _) = Tavily(TavilyUnreadable);
        var (firecrawl, _) = Firecrawl(() => FirecrawlPage("second"));

        var page = await Chain(cooldowns, tavily, firecrawl).ReadAsync(Url);

        Assert.Equal("second", page.Text);
        Assert.False(cooldowns.TryGetBenched(tavily.BenchKey, out _));
    }

    [Fact]
    public async Task ABenchedProvider_IsSkippedWithoutACall()
    {
        var cooldowns = new WebSearchCooldowns();
        var (tavily, tStub) = Tavily(() => TavilyPage("never"));
        var (firecrawl, _) = Firecrawl(() => FirecrawlPage("fc"));
        cooldowns.Bench(tavily.BenchKey, WebSearchFailureKind.Exhausted);

        var page = await Chain(cooldowns, tavily, firecrawl).ReadAsync(Url);

        Assert.Equal("fc", page.Text);
        Assert.Equal(0, tStub.Calls);
    }

    [Fact]
    public async Task AllFailed_ProviderFailures_MessageIsCurated_NoBodyNoUrl()
    {
        var (tavily, _) = Tavily(() => Status(500));
        var (firecrawl, _) = Firecrawl(() => Status(402));

        var ex = await Assert.ThrowsAsync<WebPageReadException>(() => Chain(new WebSearchCooldowns(), tavily, firecrawl).ReadAsync(Url));

        Assert.Equal(WebPageReadFailure.ProviderFailed, ex.Kind);
        Assert.Contains("tavily", ex.Message);
        Assert.Contains("firecrawl", ex.Message);
        Assert.DoesNotContain("BODYSECRET", ex.Message);
        Assert.DoesNotContain("URLSECRET", ex.Message);
        Assert.DoesNotContain("example.com", ex.Message);
    }

    [Fact]
    public async Task AllFailed_WhenAnyAnsweredUnreadable_TheKindIsUnreadable()
    {
        var (tavily, _) = Tavily(TavilyUnreadable);
        var (firecrawl, _) = Firecrawl(() => Status(500));

        var ex = await Assert.ThrowsAsync<WebPageReadException>(() => Chain(new WebSearchCooldowns(), tavily, firecrawl).ReadAsync(Url));

        Assert.Equal(WebPageReadFailure.Unreadable, ex.Kind);
    }

    [Fact]
    public async Task ACancelledCaller_Propagates_AndBenchesNothing()
    {
        var cooldowns = new WebSearchCooldowns();
        var (tavily, _) = Tavily(() => TavilyPage("x"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Chain(cooldowns, tavily).ReadAsync(Url, cts.Token));

        Assert.False(cooldowns.TryGetBenched(tavily.BenchKey, out _));
    }
}
