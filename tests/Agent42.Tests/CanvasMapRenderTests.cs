using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace Agent42.Tests;

/// <summary>
/// The canvas host of <see cref="CanvasMapRenderTests"/>: the PRODUCTION map registration (named client, no resilience handlers) pointed
/// at a real loopback server through <c>Maps:BaseAddress</c>, with tiny budgets so they can be hit, and a log capture on the host.
/// </summary>
public sealed class CanvasMapRenderFixture : SharedApiFixture
{
    public const int OwnerLimit = 3;
    public const int ShareLimit = 2;
    public const int PollLimit = 3;

    // The smallest valid PNG: it only has to sniff as one.
    public static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/q842iQAAAABJRU5ErkJggg==");

    private TestHttpServer _server = null!;

    /// <summary>What the fake Google answers; replaced per test. The argument is the request start line (it carries the key, by design).</summary>
    public Func<string, TestHttpServer.HttpReply> Reply { get; set; } = _ => Ok();

    public ConcurrentQueue<string> Requests { get; } = new();

    public CapturingLoggerProvider Logs { get; } = new();

    public CanvasService Canvases => App.Services.GetRequiredService<CanvasService>();

    public static TestHttpServer.HttpReply Ok() => new(200, "image/png", "", BodyBytes: Png);

    public override async Task InitializeAsync()
    {
        _server = TestHttpServer.Start(line =>
        {
            Requests.Enqueue(line);
            return Reply(line);
        });
        await base.InitializeAsync();
    }

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _server.DisposeAsync();
    }

    protected override void Configure(WebApplicationBuilder builder)
    {
        builder.Configuration["Maps:BaseAddress"] = _server.BaseUrl;
        builder.Logging.AddProvider(Logs);
        builder.Services.AddSingleton<ICanvasBlobs, InMemoryCanvasBlobs>();
        builder.Services.AddSingleton(new CanvasShareLimiter(limit: PollLimit));
        builder.Services.AddSingleton(new CanvasMapBudget(ownerLimit: OwnerLimit, shareLimit: ShareLimit));
        builder.Services.AddCanvasService();
        builder.Services.AddCanvasMaps(builder.Configuration);
    }
}

/// <summary>
/// The map render routes (ADR 0167): owner-only and share-gated, the user's own key and no other, error mapping, the separate owner and
/// share budgets, and the share route's explicit per-token window.
/// </summary>
public sealed class CanvasMapRenderTests(CanvasMapRenderFixture fixture) : SharedClusterTests<CanvasMapRenderFixture>(fixture)
{
    internal const string Key = "AIza-user-key-SHOULD-NEVER-LEAK";
    internal const string Content = "{\"center\":{\"lat\":52.37,\"lng\":4.89},\"zoom\":12,\"markers\":[{\"lat\":52.37,\"lng\":4.89,\"label\":\"A\"}]}";

    private const string IdHeader = "X-MS-CLIENT-PRINCIPAL-ID";

    private static CanvasAuthor OwnerOf(string user) => new(user, "Owner", CanvasAuthorKind.Owner);

    private async Task<(string Canvas, string Widget)> NewMapAsync(string user, string kind = "map", string content = Content)
    {
        var canvas = (await Fixture.Canvases.CreateCanvasAsync(user, OwnerOf(user), "Board")).Data!.Id;
        var added = await Fixture.Canvases.AddWidgetAsync(user, OwnerOf(user), canvas, kind, "w", content);
        Assert.True(added.Ok, added.Message);
        return (canvas, added.Data!.Widget!.Id);
    }

    private async Task SetKeyAsync(string user, string key = Key)
        => await Cluster.GrainFactory.GetGrain<IUserMapsConfigGrain>(user)
            .SetKeyAsync(Fixture.App.Services.GetRequiredService<IProviderSecretProtector>().Protect(key));

    private Task<HttpResponseMessage> OwnerGet(string user, string canvas, string widget)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/canvases/{canvas}/widgets/{widget}/map");
        request.Headers.Add(IdHeader, user);
        return Fixture.Client.SendAsync(request);
    }

    private Task<HttpResponseMessage> ShareGet(string token, string widget)
        => Fixture.Client.GetAsync($"/api/share/canvas/{token}/widgets/{widget}/map");

    private async Task<string> ShareAsync(string user, string canvas, bool include)
    {
        var result = await Fixture.Canvases.EnableShareAsync(user, canvas, include);
        Assert.True(result.Ok);
        return result.Data!.Token;
    }

    private void ReplyWith(Func<string, TestHttpServer.HttpReply> reply) => Fixture.Reply = reply;

    private void ResetReply() => Fixture.Reply = _ => CanvasMapRenderFixture.Ok();

    [Fact]
    public async Task Owner_DrawsWithTheUsersKey_AndSendsOnlyWhitelistedParameters()
    {
        const string user = "map-owner";
        await SetKeyAsync(user);
        var (canvas, widget) = await NewMapAsync(user);

        var response = await OwnerGet(user, canvas, widget);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(CanvasMapRenderFixture.Png, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        Assert.Contains("private", response.Headers.CacheControl.ToString(), StringComparison.Ordinal);
        var line = Fixture.Requests.Last(r => r.Contains(Key, StringComparison.Ordinal));
        Assert.StartsWith("GET /maps/api/staticmap?size=640x640&scale=2&maptype=roadmap&center=52.37%2C4.89&zoom=12&markers=label%3AA%7C52.37%2C4.89&key=", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoUserKey_IsRefusedBeforeAnyCall_AndNotCounted_EvenWithAnOperatorKeyConfigured()
    {
        const string user = "map-nokey";
        var (canvas, widget) = await NewMapAsync(user);
        var before = Fixture.Requests.Count;

        // The operator's geocoding key may be configured; it must never be used for a map (AC6).
        Fixture.App.Configuration["Geocoding:GoogleApiKey"] = "operator-key-must-not-be-used";
        for (var i = 0; i < CanvasMapRenderFixture.OwnerLimit + 2; i++)
        {
            var response = await OwnerGet(user, canvas, widget);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("no-key", await response.Content.ReadAsStringAsync());
        }

        Assert.Equal(before, Fixture.Requests.Count);

        // Refusals did not use the budget: once a key exists the first draw still works.
        await SetKeyAsync(user);
        Assert.Equal(HttpStatusCode.OK, (await OwnerGet(user, canvas, widget)).StatusCode);
        Assert.DoesNotContain(Fixture.Requests, r => r.Contains("operator-key", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GoogleRefusal_Is502_AndNothingLeaksIntoTheLog()
    {
        const string user = "map-403";
        await SetKeyAsync(user, "AIza-403-key-SHOULD-NEVER-LEAK");
        var (canvas, widget) = await NewMapAsync(user);
        ReplyWith(_ => new TestHttpServer.HttpReply(403, "text/plain", "REQUEST_DENIED"));
        try
        {
            var response = await OwnerGet(user, canvas, widget);

            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            Assert.Equal("google-403", await response.Content.ReadAsStringAsync());
            Assert.DoesNotContain(Fixture.Logs.Lines, l => l.Contains("403-key", StringComparison.Ordinal));
            Assert.Contains(Fixture.Logs.Lines, l => l.Contains("HTTP 403", StringComparison.Ordinal));
        }
        finally
        {
            ResetReply();
        }
    }

    [Fact]
    public async Task NonImageBody_IsRefused()
    {
        const string user = "map-html";
        await SetKeyAsync(user);
        var (canvas, widget) = await NewMapAsync(user);
        ReplyWith(_ => new TestHttpServer.HttpReply(200, "image/png", "<html>not an image</html>"));
        try
        {
            var response = await OwnerGet(user, canvas, widget);

            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            Assert.Equal("not-image", await response.Content.ReadAsStringAsync());
        }
        finally
        {
            ResetReply();
        }
    }

    [Fact]
    public async Task OversizeBody_IsRefused()
    {
        const string user = "map-big";
        await SetKeyAsync(user);
        var (canvas, widget) = await NewMapAsync(user);
        var big = new byte[CanvasMapRenderer.MaxImageBytes + 1];
        CanvasMapRenderFixture.Png.CopyTo(big, 0);
        ReplyWith(_ => new TestHttpServer.HttpReply(200, "image/png", "", BodyBytes: big));
        try
        {
            var response = await OwnerGet(user, canvas, widget);

            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            Assert.Equal("oversize", await response.Content.ReadAsStringAsync());
        }
        finally
        {
            ResetReply();
        }
    }

    [Fact]
    public async Task AnotherUsersWidget_IsA404_AndANonMapWidgetToo()
    {
        await SetKeyAsync("map-victim");
        await SetKeyAsync("map-intruder");
        var (canvas, widget) = await NewMapAsync("map-victim");
        var (textCanvas, textWidget) = await NewMapAsync("map-victim", "text", "hello");

        Assert.Equal(HttpStatusCode.NotFound, (await OwnerGet("map-intruder", canvas, widget)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await OwnerGet("map-victim", textCanvas, textWidget)).StatusCode);
    }

    [Fact]
    public async Task Share_Is404UnlessTheSwitchIsOn_AndDrawsWithTheOwnersKeyWhenOn()
    {
        const string user = "map-share";
        await SetKeyAsync(user);
        var (canvas, widget) = await NewMapAsync(user);

        var off = await ShareAsync(user, canvas, include: false);
        Assert.Equal(HttpStatusCode.NotFound, (await ShareGet(off, widget)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ShareGet("shr_" + new string('x', 43), widget)).StatusCode);

        var on = await ShareAsync(user, canvas, include: true);
        var response = await ShareGet(on, widget);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task ShareBudget_IsSeparate_SoALinkHolderCannotStarveTheOwner()
    {
        const string user = "map-budgets";
        await SetKeyAsync(user);
        var (canvas, widget) = await NewMapAsync(user);
        var token = await ShareAsync(user, canvas, include: true);

        for (var i = 0; i < CanvasMapRenderFixture.ShareLimit; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await ShareGet(token, widget)).StatusCode);
        }

        var exhausted = await ShareGet(token, widget);
        Assert.Equal(HttpStatusCode.TooManyRequests, exhausted.StatusCode);
        Assert.Equal("budget", await exhausted.Content.ReadAsStringAsync());

        // The owner's own maps are untouched by the share holder's requests.
        for (var i = 0; i < CanvasMapRenderFixture.OwnerLimit; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await OwnerGet(user, canvas, widget)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await OwnerGet(user, canvas, widget)).StatusCode);
    }

    [Fact]
    public async Task ShareRoute_TakesAnExplicitSlotOfThePerTokenWindow()
    {
        const string user = "map-window";
        await SetKeyAsync(user);
        var (canvas, widget) = await NewMapAsync(user);
        var token = await ShareAsync(user, canvas, include: true);

        // Every request takes a slot of the window (3), whether or not the share budget (2) lets it reach Google: the 4th is the WINDOW.
        for (var i = 0; i < CanvasMapRenderFixture.PollLimit; i++)
        {
            await ShareGet(token, widget);
        }

        var limited = await ShareGet(token, widget);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task KeyTest_DrawsOneMap_AndReportsNoKeyWithoutACall()
    {
        const string user = "map-keytest";

        async Task<JsonElement> Test()
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/maps-key/test");
            request.Headers.Add(IdHeader, user);
            return await (await Fixture.Client.SendAsync(request)).Content.ReadFromJsonAsync<JsonElement>();
        }

        var before = Fixture.Requests.Count;
        var none = await Test();
        Assert.False(none.GetProperty("ok").GetBoolean());
        Assert.Equal("no-key", none.GetProperty("reason").GetString());
        Assert.Equal(before, Fixture.Requests.Count);

        await SetKeyAsync(user);
        Assert.True((await Test()).GetProperty("ok").GetBoolean());
        Assert.Equal(before + 1, Fixture.Requests.Count);
    }

    [Fact]
    public void Sniff_RecognisesPngJpegGif_AndNothingElse()
    {
        Assert.Equal("image/png", CanvasMapRenderer.SniffImage(CanvasMapRenderFixture.Png));
        Assert.Equal("image/jpeg", CanvasMapRenderer.SniffImage([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.Equal("image/gif", CanvasMapRenderer.SniffImage("GIF89a"u8.ToArray()));
        Assert.Null(CanvasMapRenderer.SniffImage("<svg"u8.ToArray()));
        Assert.Null(CanvasMapRenderer.SniffImage([]));
    }

    [Fact]
    public async Task ExceptionText_NeverCarriesTheKey_OnlyTheType()
    {
        const string secret = "AIza-exception-key-SHOULD-NEVER-LEAK";
        const string user = "map-throws";
        await SetKeyAsync(user, secret);
        var logs = new CapturingLoggerProvider();
        using var loggers = LoggerFactory.Create(b => b.AddProvider(logs));
        var renderer = new CanvasMapRenderer(
            new ThrowingFactory(), Fixture.App.Services.GetRequiredService<IProviderSecretProtector>(), Cluster.GrainFactory,
            new CanvasMapBudget(), loggers.CreateLogger<CanvasMapRenderer>());

        var result = await renderer.RenderAsync(user, Content, CanvasMapSource.Owner, CancellationToken.None);

        Assert.Equal(502, result.Status);
        Assert.Equal("exception", result.Reason);
        Assert.DoesNotContain(logs.Lines, l => l.Contains(secret, StringComparison.Ordinal));
        Assert.Contains(logs.Lines, l => l.Contains(nameof(HttpRequestException), StringComparison.Ordinal));
    }

    // The exception text carries the whole request URI, the way some HttpRequestException paths do.
    private sealed class ThrowingFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Throwing()) { BaseAddress = new Uri("https://maps.googleapis.com") };

        private sealed class Throwing : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => throw new HttpRequestException("connection failed for " + request.RequestUri);
        }
    }
}

/// <summary>Runs alone: an <c>ActivityListener</c> is process-global (see <see cref="TelegramTokenLeakCollection"/>).</summary>
[CollectionDefinition(nameof(CanvasMapKeyLeakCollection), DisableParallelization = true)]
public sealed class CanvasMapKeyLeakCollection;

/// <summary>
/// AC1 and AC9 (ADR 0167): the user's key appears in the OUTGOING request only, never in a log record, a span tag or a response, through
/// the production client pipeline and the real OpenTelemetry HTTP client instrumentation. A fake handler cannot show this, it bypasses
/// both logging and instrumentation, so this talks to a real loopback server.
/// </summary>
[Collection(nameof(CanvasMapKeyLeakCollection))]
public sealed class CanvasMapKeyLeakTests(CanvasMapRenderFixture fixture) : SharedClusterTests<CanvasMapRenderFixture>(fixture)
{
    [Fact]
    public async Task TheKey_IsInTheOutgoingRequestOnly_AndTheQueryIsRedactedOnTheSpan()
    {
        const string user = "map-leak";
        var secret = CanvasMapRenderTests.Key + "-pipeline";
        var owner = new CanvasAuthor(user, "Owner", CanvasAuthorKind.Owner);
        await Cluster.GrainFactory.GetGrain<IUserMapsConfigGrain>(user)
            .SetKeyAsync(Fixture.App.Services.GetRequiredService<IProviderSecretProtector>().Protect(secret));
        var canvas = (await Fixture.Canvases.CreateCanvasAsync(user, owner, "Board")).Data!.Id;
        var widget = (await Fixture.Canvases.AddWidgetAsync(user, owner, canvas, "map", "w", CanvasMapRenderTests.Content)).Data!.Widget!.Id;

        // AlwaysOn: the default ParentBased sampler would drop a child of the (unsampled) server span and the probe would see nothing.
        var spans = new ConcurrentQueue<Activity>();
        using var tracer = Sdk.CreateTracerProviderBuilder().SetSampler(new AlwaysOnSampler()).AddHttpClientInstrumentation().AddProcessor(new Capture(spans)).Build();
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/canvases/{canvas}/widgets/{widget}/map");
        request.Headers.Add("X-MS-CLIENT-PRINCIPAL-ID", user);
        var response = await Fixture.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        tracer.ForceFlush();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(Fixture.Requests, r => r.Contains(secret, StringComparison.Ordinal));   // it WAS sent
        Assert.Contains(spans, s => s.TagObjects.Any(t => t.Key == "url.full"));                // the probe is not vacuous
        Assert.DoesNotContain(spans, s => s.DisplayName.Contains(secret, StringComparison.Ordinal)
            || s.TagObjects.Any(t => t.Value?.ToString()?.Contains(secret, StringComparison.Ordinal) == true));
        Assert.DoesNotContain(Fixture.Logs.Lines, l => l.Contains(secret, StringComparison.Ordinal));
        Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
        Assert.DoesNotContain(response.Headers.Concat<KeyValuePair<string, IEnumerable<string>>>(response.Content.Headers),
            h => h.Value.Any(v => v.Contains(secret, StringComparison.Ordinal)));
    }

    private sealed class Capture(ConcurrentQueue<Activity> spans) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity data) => spans.Enqueue(data);
    }
}
