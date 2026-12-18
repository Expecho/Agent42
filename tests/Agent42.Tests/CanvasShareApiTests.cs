using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Agent42.Tests;

/// <summary>The canvas host of <see cref="CanvasShareApiTests"/>, with a poll limit small enough to hit in a test.</summary>
public sealed class CanvasShareApiFixture : SharedApiFixture
{
    public const int PollLimit = 8;

    public CanvasService Canvases => App.Services.GetRequiredService<CanvasService>();

    protected override void Configure(WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<ICanvasBlobs, InMemoryCanvasBlobs>();
        builder.Services.AddSingleton(new CanvasShareLimiter(limit: PollLimit));
        builder.Services.AddCanvasService();
    }
}

/// <summary>
/// The canvas share link (ADR 0166 MR-D, AC18): the owner routes (a principal header, as behind Easy Auth) and the public ones,
/// called with NO principal like an unauthenticated recipient. The load-bearing properties: every miss is a 404, the link shows
/// only its own canvas, html and images are absent unless the owner ticked the switch, and the owner and canvas come from the
/// directory, never from the caller.
/// </summary>
public sealed class CanvasShareApiTests(CanvasShareApiFixture fixture) : SharedClusterTests<CanvasShareApiFixture>(fixture)
{
    private const string IdHeader = "X-MS-CLIENT-PRINCIPAL-ID";
    private const string Page = "<!DOCTYPE html><html><body><p id=x>secret page</p></body></html>";

    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/q842iQAAAABJRU5ErkJggg==");

    private HttpClient Client => Fixture.Client;

    private static CanvasAuthor OwnerOf(string user) => new(user, "Owner", CanvasAuthorKind.Owner);

    private Task<HttpResponseMessage> Send(HttpMethod method, string uri, string? user = null, object? body = null)
    {
        var request = new HttpRequestMessage(method, uri);
        if (user is not null)
        {
            request.Headers.Add(IdHeader, user);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return Client.SendAsync(request);
    }

    private async Task<string> NewCanvasAsync(string user, string title = "Board")
        => (await Fixture.Canvases.CreateCanvasAsync(user, OwnerOf(user), title)).Data!.Id;

    private async Task<string> AddAsync(string user, string canvas, string kind, string? content, string? imageBase64 = null)
    {
        var added = await Fixture.Canvases.AddWidgetAsync(user, OwnerOf(user), canvas, kind, kind + "-w", content, imageBase64: imageBase64);
        Assert.True(added.Ok, added.Message);
        return added.Data!.Widget!.Id;
    }

    /// <summary>Shares through the owner API and returns the raw token from the returned URL's fragment.</summary>
    private async Task<string> ShareAsync(string user, string canvas, bool include = false)
    {
        var response = await Send(HttpMethod.Put, $"/api/canvases/{canvas}/share", user, new { enabled = true, includeHtmlAndImages = include });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("enabled").GetBoolean());
        Assert.Equal(include, json.GetProperty("includeHtmlAndImages").GetBoolean());
        var url = json.GetProperty("url").GetString()!;
        Assert.Contains("/shared/canvas.html#shr_", url, StringComparison.Ordinal);
        return url[(url.IndexOf('#') + 1)..];
    }

    private static void AssertArtifactPolicy(HttpResponseMessage response)
    {
        Assert.Equal(AgentApi.ArtifactCsp, string.Join(";", response.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("no-store, private", string.Join(", ", response.Headers.CacheControl!.ToString().Split(", ").Order()));
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response)
        => await response.Content.ReadFromJsonAsync<JsonElement>();

    private async Task<CanvasShareTarget?> DirectoryEntryAsync(string token)
        => await Cluster.GrainFactory.GetGrain<ICanvasShareDirectoryGrain>(ShareToken.Hash(token)).ResolveAsync();

    // ---- owner routes ----

    [Fact]
    public async Task Owner_GetEnableRotateStop_RoundTrip_AndTheSwitchDefaultsOff()
    {
        const string User = "cshare-owner";
        var canvas = await NewCanvasAsync(User);

        var before = await JsonOf(await Send(HttpMethod.Get, $"/api/canvases/{canvas}/share", User));
        Assert.False(before.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, before.GetProperty("url").ValueKind);

        // The body omits the switch: D7, off.
        var enable = await Send(HttpMethod.Put, $"/api/canvases/{canvas}/share", User, new { enabled = true });
        var token = (await JsonOf(enable)).GetProperty("url").GetString()![^47..];
        Assert.StartsWith("shr_", token, StringComparison.Ordinal);
        Assert.False((await JsonOf(await Send(HttpMethod.Get, $"/api/canvases/{canvas}/share", User))).GetProperty("includeHtmlAndImages").GetBoolean());

        // Idempotent: the same token again, with the switch changed in place.
        Assert.Equal(token, await ShareAsync(User, canvas, include: true));

        var rotated = (await JsonOf(await Send(HttpMethod.Post, $"/api/canvases/{canvas}/share/rotate", User))).GetProperty("url").GetString()!;
        Assert.NotEqual(token, rotated[(rotated.IndexOf('#') + 1)..]);

        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/api/canvases/{canvas}/share", User)).StatusCode);
        Assert.False((await JsonOf(await Send(HttpMethod.Get, $"/api/canvases/{canvas}/share", User))).GetProperty("enabled").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/canvases/{canvas}/share/rotate", User)).StatusCode);
    }

    [Fact]
    public async Task Owner_AnotherUsersCanvas_IsA404_AndMintsNothing()
    {
        var canvas = await NewCanvasAsync("cshare-victim");

        foreach (var request in new[]
        {
            Send(HttpMethod.Get, $"/api/canvases/{canvas}/share", "cshare-intruder"),
            Send(HttpMethod.Put, $"/api/canvases/{canvas}/share", "cshare-intruder", new { enabled = true }),
            Send(HttpMethod.Post, $"/api/canvases/{canvas}/share/rotate", "cshare-intruder"),
            Send(HttpMethod.Delete, $"/api/canvases/{canvas}/share", "cshare-intruder"),
        })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await request).StatusCode);
        }

        Assert.Null(await Cluster.GrainFactory.GetGrain<IUserCanvasSharesGrain>("cshare-intruder").GetAsync(canvas));
        Assert.Null(await Cluster.GrainFactory.GetGrain<IUserCanvasSharesGrain>("cshare-victim").GetAsync(canvas));
    }

    [Fact]
    public async Task Owner_Route_WithoutTheOwnersPrincipal_IsA404()
    {
        // No principal on an owner route is the local-dev user here; the route still never serves a public token's canvas.
        var canvas = await NewCanvasAsync("cshare-gate");
        var response = await Send(HttpMethod.Get, $"/api/canvases/{canvas}/share");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---- public routes ----

    [Fact]
    public async Task UnknownToken_IsA404_OnEveryPublicRoute()
    {
        foreach (var route in new[]
        {
            "/api/share/canvas/shr_nope",
            "/api/share/canvas/shr_nope/widgets/w1/content",
            "/api/share/canvas/shr_nope/widgets/w1/frame",
            "/api/share/canvas/shr_nope/widgets/w1/image",
            "/api/share/canvas/" + new string('x', 5000),
        })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, route)).StatusCode);
        }
    }

    [Fact]
    public async Task Snapshot_ExposesOnlyThatCanvas_AndOnlyAllowlistedFields()
    {
        const string User = "cshare-scope";
        var shared = await NewCanvasAsync(User, "Shared board");
        var other = await NewCanvasAsync(User, "Private board");
        var agent = (await Cluster.GrainFactory.GetGrain<ICanvasAgentRegistryGrain>(User)
            .MintAsync(new CanvasAgentSpec { Name = "Scout", AllCanvases = true })).Agent!;
        var rawKey = (await Cluster.GrainFactory.GetGrain<ICanvasAgentRegistryGrain>(User)
            .RegenerateKeyAsync(agent.Id)).RawKey!;
        await Fixture.Canvases.AddWidgetAsync(User, new CanvasAuthor(agent.Id, "Scout", CanvasAuthorKind.Agent), shared, "text", "note", "hello world");
        await AddAsync(User, other, "text", "TOP SECRET");
        var token = await ShareAsync(User, shared);

        var response = await Send(HttpMethod.Get, $"/api/share/canvas/{token}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        var raw = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(raw).RootElement;
        Assert.Equal("Shared board", json.GetProperty("title").GetString());
        Assert.False(json.GetProperty("includesHtmlAndImages").GetBoolean());
        Assert.Equal(["includesHtmlAndImages", "rev", "title", "widgets"], json.EnumerateObject().Select(p => p.Name).Order().ToArray());
        var widget = Assert.Single(json.GetProperty("widgets").EnumerateArray());
        Assert.Equal(
            ["authorKind", "authorName", "createdUtc", "h", "id", "kind", "rev", "title", "updatedUtc", "w", "x", "y", "z"],
            widget.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal(("Scout", "Agent"), (widget.GetProperty("authorName").GetString(), widget.GetProperty("authorKind").GetString()));

        // No other canvas, no agent id, no key, no key hash, no canvas id.
        foreach (var forbidden in new[] { "TOP SECRET", "Private board", agent.Id, rawKey, ApiKey.Hash(rawKey), other, shared, "blob" })
        {
            Assert.DoesNotContain(forbidden, raw, StringComparison.Ordinal);
        }
    }

    // Widget expiry (ADR 0166 amendment): neither expiry field reaches a share link, and a widget the sweep removes is gone from the next poll.
    [Fact]
    public async Task Removal_Publishes_Event_And_Share_Has_No_Fields()
    {
        const string User = "cshare-expiry";
        var canvas = await NewCanvasAsync(User);
        var keep = await AddAsync(User, canvas, "text", "stays");
        var added = await Fixture.Canvases.AddWidgetAsync(User, OwnerOf(User), canvas, "text", "temp", "goes", expireAfterHours: 1);
        Assert.True(added.Ok, added.Message);
        var token = await ShareAsync(User, canvas);

        var before = await JsonOf(await Send(HttpMethod.Get, $"/api/share/canvas/{token}"));

        Assert.Equal(2, before.GetProperty("widgets").GetArrayLength());
        foreach (var widget in before.GetProperty("widgets").EnumerateArray())
        {
            Assert.DoesNotContain(widget.EnumerateObject(), p => p.Name.Contains("xpire", StringComparison.Ordinal) || p.Name.Contains("removeAfter", StringComparison.OrdinalIgnoreCase));
        }

        var swept = await Cluster.GrainFactory.GetGrain<ICanvasGrain>(CanvasKeys.GrainKey(User, canvas)).ExpireWidgetsAsync(DateTimeOffset.UtcNow.AddDays(2));
        Assert.Equal([added.Data!.Widget!.Id], swept.RemovedWidgetIds);

        var after = await JsonOf(await Send(HttpMethod.Get, $"/api/share/canvas/{token}"));
        Assert.Equal([keep], after.GetProperty("widgets").EnumerateArray().Select(w => w.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task HtmlAndImages_AreOmittedByDefault_AndTheirRoutes404()
    {
        const string User = "cshare-default";
        var canvas = await NewCanvasAsync(User);
        var text = await AddAsync(User, canvas, "text", "visible");
        var html = await AddAsync(User, canvas, "html", Page);
        var urlImage = await AddAsync(User, canvas, "image", "{\"url\":\"https://example.com/a.png\"}");
        var upload = await AddAsync(User, canvas, "image", null, Convert.ToBase64String(Png));
        var token = await ShareAsync(User, canvas);

        var snapshot = await JsonOf(await Send(HttpMethod.Get, $"/api/share/canvas/{token}"));
        Assert.Equal([text], snapshot.GetProperty("widgets").EnumerateArray().Select(w => w.GetProperty("id").GetString()).ToArray());

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/api/share/canvas/{token}/widgets/{text}/content")).StatusCode);
        foreach (var widget in new[] { html, urlImage, upload })
        {
            foreach (var tail in new[] { "content", "frame", "image" })
            {
                var response = await Send(HttpMethod.Get, $"/api/share/canvas/{token}/widgets/{widget}/{tail}");
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                Assert.DoesNotContain("secret page", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
        }
    }

    // ADR 0166 amendment (infinite board): the hide decision is by kind, so unusual geometry cannot smuggle an html widget into a snapshot.
    [Fact]
    public async Task Share_HidesHtml_AtUnusualGeometry()
    {
        const string User = "cshare-geometry";
        var canvas = await NewCanvasAsync(User);
        var html = await Fixture.Canvases.AddWidgetAsync(User, OwnerOf(User), canvas, "html", "far", Page, new CanvasPlacement { X = -5, Y = -9_000, W = 60, H = 60 });
        Assert.True(html.Ok);
        var text = await Fixture.Canvases.AddWidgetAsync(User, OwnerOf(User), canvas, "text", "near", "visible", new CanvasPlacement { X = -5, Y = 3 });
        var token = await ShareAsync(User, canvas);

        var snapshot = await JsonOf(await Send(HttpMethod.Get, $"/api/share/canvas/{token}"));

        var widgets = snapshot.GetProperty("widgets").EnumerateArray().ToArray();
        Assert.Equal([text.Data!.Widget!.Id], widgets.Select(w => w.GetProperty("id").GetString()).ToArray());
        Assert.Equal(-5, widgets[0].GetProperty("x").GetInt32());
    }

    [Fact]
    public async Task WithTheSwitchOn_HtmlAndImagesAreServed_UnderTheOwnerPolicy()
    {
        const string User = "cshare-on";
        var canvas = await NewCanvasAsync(User);
        var other = await NewCanvasAsync(User, "Other");
        var html = await AddAsync(User, canvas, "html", Page);
        var upload = await AddAsync(User, canvas, "image", null, Convert.ToBase64String(Png));
        var foreignHtml = await AddAsync(User, other, "html", Page);
        var token = await ShareAsync(User, canvas, include: true);

        var snapshot = await JsonOf(await Send(HttpMethod.Get, $"/api/share/canvas/{token}"));
        Assert.True(snapshot.GetProperty("includesHtmlAndImages").GetBoolean());
        Assert.Equal(2, snapshot.GetProperty("widgets").GetArrayLength());

        var frame = await Send(HttpMethod.Get, $"/api/share/canvas/{token}/widgets/{html}/frame");
        Assert.Equal(HttpStatusCode.OK, frame.StatusCode);
        AssertArtifactPolicy(frame);
        Assert.Contains("secret page", await frame.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var image = await Send(HttpMethod.Get, $"/api/share/canvas/{token}/widgets/{upload}/image");
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal("image/png", image.Content.Headers.ContentType!.MediaType);
        Assert.Equal("nosniff", Assert.Single(image.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("sandbox; default-src 'none'", Assert.Single(image.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal(Png, await image.Content.ReadAsByteArrayAsync());

        // The html SOURCE is never served as text, and another canvas's widget is not reachable through this token.
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/share/canvas/{token}/widgets/{html}/content")).StatusCode);
        var foreign = await Send(HttpMethod.Get, $"/api/share/canvas/{token}/widgets/{foreignHtml}/frame");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        AssertArtifactPolicy(foreign);
    }

    [Fact]
    public async Task TurningTheSwitchOff_StopsServingHtmlAtOnce()
    {
        const string User = "cshare-off";
        var canvas = await NewCanvasAsync(User);
        var html = await AddAsync(User, canvas, "html", Page);
        var token = await ShareAsync(User, canvas, include: true);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/api/share/canvas/{token}/widgets/{html}/frame")).StatusCode);

        Assert.Equal(token, await ShareAsync(User, canvas, include: false));

        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/share/canvas/{token}/widgets/{html}/frame")).StatusCode);
        Assert.Equal(0, (await JsonOf(await Send(HttpMethod.Get, $"/api/share/canvas/{token}"))).GetProperty("widgets").GetArrayLength());
    }

    [Fact]
    public async Task Revoke_And_Rotate_KillTheOldToken_AndLeaveNoDirectoryResidue()
    {
        const string User = "cshare-revoke";
        var canvas = await NewCanvasAsync(User);
        await AddAsync(User, canvas, "text", "hi");
        var token = await ShareAsync(User, canvas);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/api/share/canvas/{token}")).StatusCode);

        var rotated = (await JsonOf(await Send(HttpMethod.Post, $"/api/canvases/{canvas}/share/rotate", User))).GetProperty("url").GetString()!;
        var fresh = rotated[(rotated.IndexOf('#') + 1)..];
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/share/canvas/{token}")).StatusCode);
        Assert.Null(await DirectoryEntryAsync(token));
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/api/share/canvas/{fresh}")).StatusCode);

        // PUT enabled=false and DELETE both stop sharing.
        await Send(HttpMethod.Put, $"/api/canvases/{canvas}/share", User, new { enabled = false });
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/share/canvas/{fresh}")).StatusCode);
        Assert.Null(await DirectoryEntryAsync(fresh));
        Assert.Null(await Cluster.GrainFactory.GetGrain<IUserCanvasSharesGrain>(User).GetAsync(canvas));

        var again = await ShareAsync(User, canvas);
        await Send(HttpMethod.Delete, $"/api/canvases/{canvas}/share", User);
        Assert.Null(await DirectoryEntryAsync(again));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/share/canvas/{again}")).StatusCode);
    }

    [Fact]
    public async Task DeletingTheCanvas_RevokesItsToken()
    {
        const string User = "cshare-delete";
        var canvas = await NewCanvasAsync(User);
        var token = await ShareAsync(User, canvas);

        Assert.True((await Fixture.Canvases.DeleteCanvasAsync(User, OwnerOf(User), canvas)).Ok);

        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/share/canvas/{token}")).StatusCode);
        Assert.Null(await DirectoryEntryAsync(token));
        Assert.Null(await Cluster.GrainFactory.GetGrain<IUserCanvasSharesGrain>(User).GetAsync(canvas));
    }

    // AC18: the two token namespaces never cross, in either direction, and the literal "canvas" segment shadows nothing.
    [Fact]
    public async Task ConversationAndCanvasTokens_NeverOpenEachOthersRoutes()
    {
        const string User = "cshare-namespaces";
        var canvas = await NewCanvasAsync(User);
        await AddAsync(User, canvas, "text", "hi");
        var canvasToken = await ShareAsync(User, canvas);

        var conversation = await Send(HttpMethod.Post, "/api/conversations/conv-1/share", User);
        var url = (await JsonOf(conversation)).GetProperty("url").GetString()!;
        var conversationToken = url[(url.IndexOf('#') + 1)..];
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/api/share/{conversationToken}")).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/share/canvas/{conversationToken}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/share/canvas/{conversationToken}/widgets/x/content")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/share/{canvasToken}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/share/{canvasToken}/artifacts")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/share/fleet/{canvasToken}")).StatusCode);
    }

    // The owner and canvas come from the directory: a signed-in stranger sees exactly what an anonymous caller sees, and is
    // not turned into the owner of anything.
    [Fact]
    public async Task PublicRoutes_IgnoreTheCallersIdentity()
    {
        const string User = "cshare-identity";
        var canvas = await NewCanvasAsync(User, "Mine");
        await AddAsync(User, canvas, "text", "mine");
        var token = await ShareAsync(User, canvas);
        await NewCanvasAsync("cshare-stranger", "Stranger board");

        var anonymous = await Send(HttpMethod.Get, $"/api/share/canvas/{token}");
        var stranger = await Send(HttpMethod.Get, $"/api/share/canvas/{token}", "cshare-stranger");

        Assert.Equal(await anonymous.Content.ReadAsStringAsync(), await stranger.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/api/share/canvas/shr_nope", "cshare-stranger")).StatusCode);
    }

    // ADR 0166 amendment (tags and times): the snapshot allowlist now carries the tags; absent while there are none.
    [Fact]
    public async Task Share_Snapshot_CarriesTags_OnlyWhenSet()
    {
        const string User = "share-tags";
        var canvas = await NewCanvasAsync(User);
        var widget = await AddAsync(User, canvas, "text", "hello");
        var token = await ShareAsync(User, canvas);

        var before = (await JsonOf(await Send(HttpMethod.Get, $"/api/share/canvas/{token}"))).GetProperty("widgets")[0];
        Assert.False(before.TryGetProperty("tags", out _));

        await Fixture.Canvases.SetWidgetTagsAsync(User, OwnerOf(User), canvas, widget, ["ops", "ci"]);

        var after = (await JsonOf(await Send(HttpMethod.Get, $"/api/share/canvas/{token}"))).GetProperty("widgets")[0];
        Assert.Equal(["ops", "ci"], after.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ToArray());
    }

    [Fact]
    public async Task Polls_AreRateLimitedPerToken_AndCounted()
    {
        const string User = "cshare-limit";
        var canvas = await NewCanvasAsync(User);
        var token = await ShareAsync(User, canvas);
        var quiet = await ShareAsync(User, await NewCanvasAsync(User, "Quiet"));
        using var metrics = new SharePollCounter();

        for (var i = 0; i < CanvasShareApiFixture.PollLimit; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/api/share/canvas/{token}")).StatusCode);
        }

        var limited = await Send(HttpMethod.Get, $"/api/share/canvas/{token}");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.Contains("Retry-After"));

        // Another token has its own window, and an unknown token is never counted or limited into existence.
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, $"/api/share/canvas/{quiet}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/api/share/canvas/shr_nope")).StatusCode);
        Assert.Equal(CanvasShareApiFixture.PollLimit + 2, metrics.Total);
    }

    // ---- the limiter itself ----

    [Fact]
    public void ShareLimiter_SlidesPerToken_AndDropsEmptyWindows()
    {
        var clock = new ManualTime();
        var limiter = new CanvasShareLimiter(clock, limit: 2);

        Assert.True(limiter.TryAcquire("a"));
        Assert.True(limiter.TryAcquire("a"));
        Assert.False(limiter.TryAcquire("a"));
        Assert.True(limiter.TryAcquire("b"));

        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True(limiter.TryAcquire("a"));
        Assert.True(limiter.TryAcquire("a"));
        Assert.False(limiter.TryAcquire("a"));
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    // The share filter is default-deny (ADR 0166 amendment): adding a CanvasWidgetKind member fails this table until it is classified.
    private static readonly Dictionary<CanvasWidgetKind, (bool SwitchOff, bool SwitchOn, bool SwitchOnNoHtml)> ShareDecisions = new()
    {
        [CanvasWidgetKind.Markdown] = (true, true, true),
        [CanvasWidgetKind.Text] = (true, true, true),
        [CanvasWidgetKind.Status] = (true, true, true),
        [CanvasWidgetKind.Url] = (true, true, true),
        [CanvasWidgetKind.Table] = (true, true, true),
        [CanvasWidgetKind.Chart] = (true, true, true),
        [CanvasWidgetKind.Diagram] = (true, true, true),
        [CanvasWidgetKind.Image] = (false, true, true),
        [CanvasWidgetKind.Html] = (false, true, false),
        [CanvasWidgetKind.Metric] = (true, true, true),
        [CanvasWidgetKind.Checklist] = (true, true, true),
        [CanvasWidgetKind.Code] = (true, true, true),
        [CanvasWidgetKind.Log] = (true, true, true),
        // A map is third-party content drawn on the key of the owner: the same switch as an image (ADR 0167).
        [CanvasWidgetKind.Map] = (false, true, true),
        // A question is for the owner only: hidden on every setting (ADR 0168).
        [CanvasWidgetKind.Question] = (false, false, false),
    };

    [Fact]
    public void Every_Kind_Has_An_Explicit_Share_Decision()
    {
        Assert.Equal(CanvasWidgetKinds.All.Order(), ShareDecisions.Keys.Order());
        foreach (var kind in CanvasWidgetKinds.All)
        {
            var d = ShareDecisions[kind];
            Assert.True(d.SwitchOff == AgentApi.IsShown(kind, false), $"{kind} switch off");
            Assert.True(d.SwitchOn == AgentApi.IsShown(kind, true), $"{kind} switch on");
            Assert.True(d.SwitchOnNoHtml == AgentApi.IsShown(kind, true, allowHtml: false), $"{kind} switch on, allowHtml false");
        }
    }

    [Fact]
    public void An_Unclassified_Kind_Is_Hidden()
        => Assert.False(AgentApi.IsShown((CanvasWidgetKind)999, true, true));

    /// <summary>Counts <see cref="CanvasMetrics.SharePollName"/> while alive (a MeterListener on the app's own meter).</summary>
    private sealed class SharePollCounter : IDisposable
    {
        private readonly MeterListener _listener = new();
        private long _total;

        public SharePollCounter()
        {
            RuntimeHelpers.RunClassConstructor(typeof(CanvasMetrics).TypeHandle);
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name == CanvasMetrics.SharePollName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _total, value));
            _listener.Start();
        }

        public long Total => Interlocked.Read(ref _total);

        public void Dispose() => _listener.Dispose();
    }
}
