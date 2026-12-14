using System.Net;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>Web-search credit metrics (ADR 0170): what is counted per vendor, tagged how, and what is deliberately not counted.</summary>
public sealed class WebSearchMetricsTests
{
    private const string Key = "metric-SECRET";
    private const string Url = "https://example.com/article";

    private sealed class Stub(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond());
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Status(int status) => new((HttpStatusCode)status) { Content = new StringContent("secret body") };

    private static HttpClient Http(string vendor, Func<HttpResponseMessage> respond) => new(new Stub(respond))
    {
        BaseAddress = new Uri(vendor switch { "tavily" => "https://api.tavily.com/", "firecrawl" => "https://api.firecrawl.dev/", _ => "https://api.exa.ai/" }),
    };

    private static KeyedWebSearchProvider Search(string vendor, Func<HttpResponseMessage> respond, bool perUser = false) => vendor switch
    {
        "tavily" => new TavilyWebSearch(Http(vendor, respond), Key, perUser),
        "firecrawl" => new FirecrawlWebSearch(Http(vendor, respond), Key, perUser),
        _ => new ExaWebSearch(Http(vendor, respond), Key, perUser),
    };

    private static KeyedWebPageReader Reader(string vendor, Func<HttpResponseMessage> respond) => vendor switch
    {
        "tavily" => new TavilyWebPageReader(Http(vendor, respond), Key),
        "firecrawl" => new FirecrawlWebPageReader(Http(vendor, respond), Key),
        _ => new ExaWebPageReader(Http(vendor, respond), Key),
    };

    private static string SearchOk(string vendor) => vendor switch
    {
        "tavily" => """{ "results": [ { "title": "T", "url": "https://a.example/", "content": "c" } ] }""",
        "firecrawl" => """{ "data": { "web": [ { "title": "T", "url": "https://a.example/", "description": "d" } ] } }""",
        _ => """{ "results": [ { "title": "T", "url": "https://a.example/", "highlights": ["h"] } ] }""",
    };

    private static string SearchEmpty(string vendor) => vendor switch
    {
        "firecrawl" => """{ "data": { "web": [] } }""",
        _ => """{ "results": [] }""",
    };

    private static string PageOk(string vendor) => vendor switch
    {
        "tavily" => $$"""{ "results": [ { "url": "{{Url}}", "title": "T", "raw_content": "text" } ], "failed_results": [] }""",
        "firecrawl" => """{ "success": true, "data": { "markdown": "text", "metadata": { "title": "T" } } }""",
        _ => $$"""{ "results": [ { "url": "{{Url}}", "title": "T", "text": "text" } ], "statuses": [ { "id": "{{Url}}", "status": "success" } ] }""",
    };

    private static int ExhaustedStatus(string vendor) => vendor == "tavily" ? 432 : 402;

    [Fact]
    public async Task TavilySearch_Success_CountsOneCredit()
    {
        using var capture = new WebSearchMetricCapture();

        await Search("tavily", () => Json(SearchOk("tavily"))).SearchAsync("q", 5);

        Assert.Equal(1, capture.Sum(WebSearchMetrics.RequestsName));
        var credits = Assert.Single(capture.Named(WebSearchMetrics.CreditsName));
        Assert.Equal(1, credits.Value);
        Assert.Equal("tavily", credits.Tags["provider"]);
        Assert.Equal("search", credits.Tags["operation"]);
        Assert.Equal("operator", credits.Tags["key"]);
    }

    [Fact]
    public async Task FirecrawlSearch_Success_CountsTwoCredits()
    {
        using var capture = new WebSearchMetricCapture();

        await Search("firecrawl", () => Json(SearchOk("firecrawl"))).SearchAsync("q", 5);

        Assert.Equal(1, capture.Sum(WebSearchMetrics.RequestsName));
        Assert.Equal(2, capture.Sum(WebSearchMetrics.CreditsName));
    }

    [Fact]
    public async Task ExaSearch_Success_CountsRequestOnly()
    {
        using var capture = new WebSearchMetricCapture();

        await Search("exa", () => Json(SearchOk("exa"))).SearchAsync("q", 5);

        Assert.Equal(1, capture.Sum(WebSearchMetrics.RequestsName));
        Assert.Empty(capture.Named(WebSearchMetrics.CreditsName));
    }

    [Fact]
    public async Task UserKey_TaggedUser_NoIdentityInTags()
    {
        using var capture = new WebSearchMetricCapture();

        await Search("tavily", () => Json(SearchOk("tavily")), perUser: true).SearchAsync("q", 5);

        Assert.NotEmpty(capture.All);
        foreach (var m in capture.All)
        {
            Assert.Equal(["key", "operation", "provider"], m.Tags.Keys.Order().ToArray());
            Assert.Equal("user", m.Tags["key"]);
            Assert.DoesNotContain(Key, m.Tags.Values.Select(v => v?.ToString()));
        }
    }

    [Theory]
    [InlineData("tavily", 401)]
    [InlineData("tavily", 500)]
    [InlineData("tavily", 429)]
    [InlineData("firecrawl", 403)]
    [InlineData("exa", 500)]
    public async Task Failures_CountNothing(string vendor, int status)
    {
        using var capture = new WebSearchMetricCapture();

        await Assert.ThrowsAsync<WebSearchProviderException>(() => Search(vendor, () => Status(status)).SearchAsync("q", 5));

        Assert.Empty(capture.All);
    }

    [Fact]
    public async Task Failures_SchemaDriftAndBlankQuery_CountNothing()
    {
        using var capture = new WebSearchMetricCapture();

        await Assert.ThrowsAsync<WebSearchProviderException>(() => Search("tavily", () => Json("""{ "nope": 1 }""")).SearchAsync("q", 5));
        await Search("tavily", () => Json(SearchOk("tavily"))).SearchAsync("  ", 5);

        Assert.Empty(capture.All);
    }

    [Theory]
    [InlineData("tavily")]
    [InlineData("firecrawl")]
    [InlineData("exa")]
    public async Task EmptyResults_StillCounted(string vendor)
    {
        using var capture = new WebSearchMetricCapture();

        var results = await Search(vendor, () => Json(SearchEmpty(vendor))).SearchAsync("q", 5);

        Assert.Empty(results);
        Assert.Equal(1, capture.Sum(WebSearchMetrics.RequestsName));
    }

    [Theory]
    [InlineData("tavily", 432)]
    [InlineData("tavily", 433)]
    [InlineData("firecrawl", 402)]
    [InlineData("exa", 402)]
    public async Task ExhaustedStatus_CountsExhausted_AndRethrows(string vendor, int status)
    {
        using var capture = new WebSearchMetricCapture();

        var ex = await Assert.ThrowsAsync<WebSearchProviderException>(() => Search(vendor, () => Status(status)).SearchAsync("q", 5));

        Assert.Equal(WebSearchFailureKind.Exhausted, ex.Kind);
        var counted = Assert.Single(capture.All);
        Assert.Equal(WebSearchMetrics.ExhaustedName, counted.Name);
        Assert.Equal(vendor, counted.Tags["provider"]);
        Assert.Empty(capture.Named(WebSearchMetrics.RequestsName));
        Assert.Empty(capture.Named(WebSearchMetrics.CreditsName));
    }

    [Theory]
    [InlineData("tavily", 0.2)]
    [InlineData("firecrawl", 1.0)]
    [InlineData("exa", 0.0)]
    public async Task PageRead_Success_CountsPerVendor(string vendor, double credits)
    {
        using var capture = new WebSearchMetricCapture();

        await Reader(vendor, () => Json(PageOk(vendor))).ReadAsync(Url);

        var request = Assert.Single(capture.Named(WebSearchMetrics.RequestsName));
        Assert.Equal("read", request.Tags["operation"]);
        Assert.Equal(credits, capture.Sum(WebSearchMetrics.CreditsName), 5);
        Assert.Equal(credits == 0, capture.Named(WebSearchMetrics.CreditsName).Count == 0);
    }

    [Theory]
    [InlineData("tavily", 0)]
    [InlineData("firecrawl", 400)]
    [InlineData("firecrawl", 408)]
    [InlineData("exa", 400)]
    public async Task PageRead_Unreadable_CountsNothing(string vendor, int status)
    {
        using var capture = new WebSearchMetricCapture();
        Func<HttpResponseMessage> respond = status == 0
            ? () => Json("""{ "results": [], "failed_results": [ { "url": "u", "error": "x" } ] }""")
            : () => Status(status);

        await Assert.ThrowsAsync<WebPageReadException>(() => Reader(vendor, respond).ReadAsync(Url));

        Assert.Empty(capture.All);
    }

    [Theory]
    [InlineData("tavily")]
    [InlineData("firecrawl")]
    [InlineData("exa")]
    public async Task PageRead_Exhausted_CountsExhausted_AndRethrows(string vendor)
    {
        using var capture = new WebSearchMetricCapture();

        var ex = await Assert.ThrowsAsync<WebSearchProviderException>(
            () => Reader(vendor, () => Status(ExhaustedStatus(vendor))).ReadAsync(Url));

        Assert.Equal(WebSearchFailureKind.Exhausted, ex.Kind);
        var counted = Assert.Single(capture.All);
        Assert.Equal(WebSearchMetrics.ExhaustedName, counted.Name);
        Assert.Equal("read", counted.Tags["operation"]);
    }

    [Fact]
    public void EveryKeyedVendor_DeclaresItsCreditRule()
    {
        // Dollar-billed vendors have no credit rule on purpose (ADR 0170); a new keyed vendor must override or be listed here.
        HashSet<Type> dollarBilled = [typeof(ExaWebSearch), typeof(ExaWebPageReader)];
        var assembly = typeof(KeyedWebSearchProvider).Assembly;

        foreach (var (baseType, ruleName) in new[] { (typeof(KeyedWebSearchProvider), "SearchCredits"), (typeof(KeyedWebPageReader), "ReadCredits") })
        {
            var vendors = assembly.GetTypes().Where(t => !t.IsAbstract && t.IsSubclassOf(baseType)).ToList();
            Assert.NotEmpty(vendors);
            foreach (var vendor in vendors)
            {
                var overrides = vendor.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly)
                    .Any(m => m.Name == ruleName || m.Name == "get_" + ruleName);
                Assert.True(overrides || dollarBilled.Contains(vendor), $"{vendor.Name} neither overrides {ruleName} nor is dollar-billed");
            }
        }
    }

    [Fact]
    public void Instruments_AreOnTheAppMeter()
    {
        var seen = new Dictionary<string, string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(WebSearchMetrics).TypeHandle);
        listener.InstrumentPublished = (instrument, _) =>
        {
            if (instrument.Name.StartsWith("websearch.", StringComparison.Ordinal))
            {
                lock (seen)
                {
                    seen[instrument.Name] = instrument.Meter.Name;
                }
            }
        };
        listener.Start();

        Assert.Equal(LiveTelemetryCaptureExtensions.OtelSourceName, seen[WebSearchMetrics.CreditsName]);
        Assert.Equal(LiveTelemetryCaptureExtensions.OtelSourceName, seen[WebSearchMetrics.RequestsName]);
        Assert.Equal(LiveTelemetryCaptureExtensions.OtelSourceName, seen[WebSearchMetrics.ExhaustedName]);
    }
}
