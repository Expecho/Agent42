using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agent42.Tests;

/// <summary>The canvas host of <see cref="CanvasShareSseTests"/>: the live flag on, and a keep-alive, age cap and stream cap small enough to hit.</summary>
public sealed class CanvasShareSseFixture : SharedApiFixture
{
    public const int PerToken = 2;
    public static readonly TimeSpan KeepAlive = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan Recheck = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(3);

    public CanvasService Canvases => App.Services.GetRequiredService<CanvasService>();

    protected override void Configure(WebApplicationBuilder builder)
    {
        builder.Configuration[AgentApi.CanvasShareLiveConfigKey] = "true";
        builder.Services.AddSingleton<ICanvasBlobs, InMemoryCanvasBlobs>();
        builder.Services.AddSingleton(new CanvasShareLiveSettings(KeepAlive, Recheck, TimeSpan.Zero, MaxAge, TimeSpan.FromSeconds(5), PerToken, 100));
        builder.Services.AddCanvasService();
    }
}

/// <summary>
/// The public live share stream (ADR 0166 live share amendment, AC6): the flag, the 404s, snapshot-then-live exactly once, the
/// allowlisted shaping, the per-token cap, and that a revoke of any kind ends an open stream within a keep-alive interval.
/// </summary>
public sealed class CanvasShareSseTests(CanvasShareSseFixture fixture) : SharedClusterTests<CanvasShareSseFixture>(fixture)
{
    private const string IdHeader = "X-MS-CLIENT-PRINCIPAL-ID";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/q842iQAAAABJRU5ErkJggg==");

    private HttpClient Client => Fixture.Client;

    private static CanvasAuthor OwnerOf(string user) => new(user, "Owner", CanvasAuthorKind.Owner);

    private async Task<string> NewCanvasAsync(string user)
        => (await Fixture.Canvases.CreateCanvasAsync(user, OwnerOf(user), "Board")).Data!.Id;

    private async Task<string> AddAsync(string user, string canvas, string kind, string? content, string? imageBase64 = null)
    {
        var added = await Fixture.Canvases.AddWidgetAsync(user, OwnerOf(user), canvas, kind, kind + "-w", content, imageBase64: imageBase64);
        Assert.True(added.Ok, added.Message);
        return added.Data!.Widget!.Id;
    }

    private async Task<string> ShareAsync(string user, string canvas, bool include = false)
    {
        var link = (await Fixture.Canvases.EnableShareAsync(user, canvas, include)).Data!;
        return link.Token;
    }

    private async Task<HttpResponseMessage> OpenAsync(string token)
        => await Client.GetAsync($"/api/share/canvas/{token}/events", HttpCompletionOption.ResponseHeadersRead);

    private async Task<SseReader> ConnectAsync(string token)
    {
        var response = await OpenAsync(token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return new SseReader(response, await response.Content.ReadAsStreamAsync());
    }

    /// <summary>Reads a stream's frames (events only; keep-alive comments are skipped).</summary>
    private sealed class SseReader(HttpResponseMessage response, Stream body) : IDisposable
    {
        private readonly StreamReader _reader = new(body);
        public HttpResponseMessage Response => response;
        public string Raw { get; private set; } = "";

        /// <summary>The next event (heartbeat pings are skipped unless asked for), or null when the stream ended. Throws on a timeout.</summary>
        public async Task<(string Name, JsonElement Data)?> NextAsync(bool pings = false)
        {
            using var cts = new CancellationTokenSource(Patience);
            string? name = null;
            while (await _reader.ReadLineAsync(cts.Token) is { } line)
            {
                Raw += line + "\n";
                if (line.StartsWith("event: ", StringComparison.Ordinal))
                {
                    name = line[7..];
                }
                else if (line.StartsWith("data: ", StringComparison.Ordinal) && name is not null)
                {
                    if (name == "ping" && !pings)
                    {
                        name = null;
                        continue;
                    }

                    return (name, JsonDocument.Parse(line[6..]).RootElement.Clone());
                }
            }

            return null;
        }

        public void Dispose()
        {
            _reader.Dispose();
            response.Dispose();
        }
    }

    // ---- refusals ----

    [Fact]
    public async Task FlagOff_IsABare404_IdenticalToAnUnknownToken_AndTheSnapshotSaysNothing()
    {
        const string User = "sse-flagoff";
        var token = await ShareAsync(User, await NewCanvasAsync(User));
        var config = Fixture.App.Configuration;
        try
        {
            config[AgentApi.CanvasShareLiveConfigKey] = "false";
            var real = await OpenAsync(token);
            var unknown = await OpenAsync("shr_" + new string('x', 43));

            Assert.Equal(HttpStatusCode.NotFound, real.StatusCode);
            Assert.Equal(unknown.StatusCode, real.StatusCode);
            Assert.Equal(await unknown.Content.ReadAsStringAsync(), await real.Content.ReadAsStringAsync());
            Assert.Equal(unknown.Content.Headers.ContentType, real.Content.Headers.ContentType);
            Assert.Equal(unknown.Headers.CacheControl?.ToString(), real.Headers.CacheControl?.ToString());

            var snapshot = await Client.GetStringAsync($"/api/share/canvas/{token}");
            Assert.DoesNotContain("live", snapshot, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            config[AgentApi.CanvasShareLiveConfigKey] = "true";
        }
    }

    [Fact]
    public async Task FlagOn_TheSnapshotAdvertisesLive()
    {
        const string User = "sse-advert";
        var token = await ShareAsync(User, await NewCanvasAsync(User));

        var json = await Client.GetFromJsonAsync<JsonElement>($"/api/share/canvas/{token}");

        Assert.True(json.GetProperty("live").GetBoolean());
    }

    [Fact]
    public async Task UnknownAndRevokedTokens_AreABare404()
    {
        const string User = "sse-404";
        var canvas = await NewCanvasAsync(User);
        var token = await ShareAsync(User, canvas);
        await Fixture.Canvases.StopShareAsync(User, canvas);

        foreach (var t in new[] { token, "shr_" + new string('y', 43), "nope", new string('z', 300) })
        {
            using var response = await OpenAsync(t);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("", await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task OverThePerTokenCap_Is429_AndAFreedSlotWorksAgain()
    {
        const string User = "sse-cap";
        var token = await ShareAsync(User, await NewCanvasAsync(User));

        var first = await ConnectAsync(token);
        using var second = await ConnectAsync(token);
        using var refused = await OpenAsync(token);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.True(refused.Headers.Contains("Retry-After"));

        first.Dispose();
        var gate = Fixture.App.Services.GetRequiredService<CanvasShareLiveGate>();
        await TestWait.WaitUntilAsync(() => gate.Total <= 1, "the closed stream to release its slot");
        using var again = await ConnectAsync(token);
        Assert.Equal("snapshot", (await again.NextAsync())!.Value.Name);
    }

    // ADR 0166 amendment (tags and times): a tag write is a widget-updated on the live share stream, carrying the tags.
    [Fact]
    public async Task Stream_TagWrite_IsAWidgetUpdated_CarryingTheTags()
    {
        const string User = "sse-tags";
        var canvas = await NewCanvasAsync(User);
        var widget = await AddAsync(User, canvas, "text", "first");
        var token = await ShareAsync(User, canvas);
        using var stream = await ConnectAsync(token);
        Assert.Equal("snapshot", (await stream.NextAsync())!.Value.Name);

        await Fixture.Canvases.SetWidgetTagsAsync(User, OwnerOf(User), canvas, widget, ["ops"]);

        var updated = (await stream.NextAsync())!.Value;
        Assert.Equal("widget-updated", updated.Name);
        Assert.Equal(["ops"], updated.Data.GetProperty("widget").GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ToArray());
        Assert.True(updated.Data.GetProperty("widget").TryGetProperty("createdUtc", out _));
    }

    // ---- snapshot then live ----

    [Fact]
    public async Task Stream_IsSnapshotThenEachDeltaExactlyOnce_WithTheRightHeaders()
    {
        const string User = "sse-flow";
        var canvas = await NewCanvasAsync(User);
        await AddAsync(User, canvas, "text", "first");
        var token = await ShareAsync(User, canvas);

        using var stream = await ConnectAsync(token);
        Assert.Equal("text/event-stream", stream.Response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("no-cache", stream.Response.Headers.CacheControl!.ToString());
        Assert.Equal("no", stream.Response.Headers.GetValues("X-Accel-Buffering").Single());

        var snapshot = (await stream.NextAsync())!.Value;
        Assert.Equal("snapshot", snapshot.Name);
        Assert.Single(snapshot.Data.GetProperty("widgets").EnumerateArray());
        var rev = snapshot.Data.GetProperty("rev").GetInt32();

        var second = await AddAsync(User, canvas, "text", "second");
        var third = await AddAsync(User, canvas, "text", "third");

        var a = (await stream.NextAsync())!.Value;
        var b = (await stream.NextAsync())!.Value;
        Assert.Equal(("widget-added", second), (a.Name, a.Data.GetProperty("widget").GetProperty("id").GetString()));
        Assert.Equal(("widget-added", third), (b.Name, b.Data.GetProperty("widget").GetProperty("id").GetString()));
        Assert.True(a.Data.GetProperty("rev").GetInt32() > rev);
        Assert.True(b.Data.GetProperty("rev").GetInt32() > a.Data.GetProperty("rev").GetInt32());

        await Fixture.Canvases.RemoveWidgetAsync(User, OwnerOf(User), canvas, second);
        var removed = (await stream.NextAsync())!.Value;
        Assert.Equal(("widget-removed", second), (removed.Name, removed.Data.GetProperty("widgetId").GetString()));
    }

    [Fact]
    public async Task Frames_CarryAnAllowlistOnly_NoAuthorIdNoKeysNoByteCounts()
    {
        const string User = "sse-secret-owner-id";
        var canvas = await NewCanvasAsync(User);
        await AddAsync(User, canvas, "text", "one");
        var token = await ShareAsync(User, canvas);

        using var stream = await ConnectAsync(token);
        await stream.NextAsync();
        await AddAsync(User, canvas, "text", "two");
        await stream.NextAsync();

        foreach (var forbidden in new[] { "authorId", "AuthorId", "blob", "contentBytes", User })
        {
            Assert.DoesNotContain(forbidden, stream.Raw, StringComparison.Ordinal);
        }

        Assert.Contains("authorName", stream.Raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HtmlAndImageDeltas_AreDropped_WhenTheSwitchIsOff()
    {
        const string User = "sse-switch-off";
        var canvas = await NewCanvasAsync(User);
        var token = await ShareAsync(User, canvas, include: false);
        using var stream = await ConnectAsync(token);
        await stream.NextAsync();

        var html = await AddAsync(User, canvas, "html", "<p>secret</p>");
        await AddAsync(User, canvas, "image", null, Convert.ToBase64String(Png));
        var visible = await AddAsync(User, canvas, "text", "visible");
        await Fixture.Canvases.RemoveWidgetAsync(User, OwnerOf(User), canvas, html);

        // The next frame is the text widget: neither the html nor the image add, nor the html's removal, was sent.
        var next = (await stream.NextAsync())!.Value;
        Assert.Equal(("widget-added", visible), (next.Name, next.Data.GetProperty("widget").GetProperty("id").GetString()));
        await Fixture.Canvases.UpdateWidgetAsync(User, OwnerOf(User), canvas, visible, "visible 2", null);
        Assert.Equal("widget-updated", (await stream.NextAsync())!.Value.Name);
        Assert.DoesNotContain(html, stream.Raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HtmlAndImageDeltas_AreDelivered_WhenTheSwitchIsOn()
    {
        const string User = "sse-switch-on";
        var canvas = await NewCanvasAsync(User);
        var token = await ShareAsync(User, canvas, include: true);
        using var stream = await ConnectAsync(token);
        await stream.NextAsync();

        var html = await AddAsync(User, canvas, "html", "<p>shown</p>");
        var added = (await stream.NextAsync())!.Value;

        Assert.Equal(("widget-added", html), (added.Name, added.Data.GetProperty("widget").GetProperty("id").GetString()));
    }

    // ---- revoke and lifetime ----

    [Fact]
    public async Task StopSharing_Rotate_Delete_EndAnOpenStreamWithinAKeepAlive()
    {
        const string User = "sse-revoke";
        var revokers = new Dictionary<string, Func<string, Task>>
        {
            ["stop"] = canvas => Fixture.Canvases.StopShareAsync(User, canvas),
            ["rotate"] = canvas => Fixture.Canvases.RotateShareAsync(User, canvas),
            ["delete"] = canvas => Fixture.Canvases.DeleteCanvasAsync(User, OwnerOf(User), canvas),
        };

        foreach (var (name, revoke) in revokers)
        {
            var canvas = await NewCanvasAsync(User);
            var token = await ShareAsync(User, canvas);
            using var stream = await ConnectAsync(token);
            await stream.NextAsync();

            await revoke(canvas);

            Assert.True(await EndsWithinAsync(stream), $"{name} did not close the stream");
        }
    }

    [Fact]
    public async Task NarrowingTheSwitch_EndsTheStream_WithAResnapshot()
    {
        const string User = "sse-narrow";
        var canvas = await NewCanvasAsync(User);
        var token = await ShareAsync(User, canvas, include: true);
        using var stream = await ConnectAsync(token);
        await stream.NextAsync();

        await ShareAsync(User, canvas, include: false);

        Assert.Equal("resnapshot", (await stream.NextAsync())!.Value.Name);
        Assert.Null(await stream.NextAsync());
    }

    [Fact]
    public async Task AStreamPastItsMaxAge_EndsWithAResnapshot()
    {
        const string User = "sse-age";
        var token = await ShareAsync(User, await NewCanvasAsync(User));
        using var stream = await ConnectAsync(token);
        Assert.Equal("snapshot", (await stream.NextAsync())!.Value.Name);

        var frame = await stream.NextAsync();

        Assert.Equal("resnapshot", frame!.Value.Name);
        Assert.Null(await stream.NextAsync());
        var gate = Fixture.App.Services.GetRequiredService<CanvasShareLiveGate>();
        await TestWait.WaitUntilAsync(() => gate.Total == 0, "the aged-out stream to release its slot");
    }

    // ---- no frame after a revoke; hidden kinds; teardown ----

    private static async Task<List<string>> DrainNamesAsync(SseReader stream)
    {
        var names = new List<string>();
        while (await stream.NextAsync() is { } frame)
        {
            names.Add(frame.Name);
        }

        return names;
    }

    [Fact]
    public async Task AWriteRightAfterStopSharingOrRotate_IsNeverDeliveredToTheOpenStream()
    {
        const string User = "sse-noframe";
        foreach (var revoke in new Func<string, Task>[]
        {
            c => Fixture.Canvases.StopShareAsync(User, c),
            c => Fixture.Canvases.RotateShareAsync(User, c),
        })
        {
            var canvas = await NewCanvasAsync(User);
            var token = await ShareAsync(User, canvas);
            using var stream = await ConnectAsync(token);
            await stream.NextAsync();

            await revoke(canvas);
            await AddAsync(User, canvas, "text", "after the revoke");

            var names = await DrainNamesAsync(stream);
            Assert.DoesNotContain("widget-added", names);
            Assert.DoesNotContain("after the revoke", stream.Raw, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AWriteRightAfterUntickingTheSwitch_IsNotDelivered_ThePageGetsAResnapshot()
    {
        const string User = "sse-unticked";
        var canvas = await NewCanvasAsync(User);
        var token = await ShareAsync(User, canvas, include: true);
        using var stream = await ConnectAsync(token);
        await stream.NextAsync();

        await ShareAsync(User, canvas, include: false);
        await AddAsync(User, canvas, "html", "<p>now hidden</p>");

        var names = await DrainNamesAsync(stream);
        Assert.DoesNotContain("widget-added", names);
        Assert.Contains("resnapshot", names);
        Assert.DoesNotContain("now hidden", stream.Raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABacklogOfWrites_DoesNotKeepARevokedStreamAlive()
    {
        const string User = "sse-backlog";
        var canvas = await NewCanvasAsync(User);
        var token = await ShareAsync(User, canvas);
        using var stream = await ConnectAsync(token);
        await stream.NextAsync();

        for (var i = 0; i < 30; i++)
        {
            await AddAsync(User, canvas, "text", "n" + i);
        }

        await Fixture.Canvases.StopShareAsync(User, canvas);

        var started = DateTime.UtcNow;
        await DrainNamesAsync(stream);
        Assert.True(DateTime.UtcNow - started < CanvasShareSseFixture.MaxAge, "the stream outlived the revoke");
    }

    [Fact]
    public async Task HiddenKinds_UpdatedAndMovedWithTheSwitchOff_AreSuppressed()
    {
        const string User = "sse-hidden-kind";
        var canvas = await NewCanvasAsync(User);
        var token = await ShareAsync(User, canvas, include: false);
        using var stream = await ConnectAsync(token);
        await stream.NextAsync();

        var html = await AddAsync(User, canvas, "html", "<p>x</p>");
        await Fixture.Canvases.UpdateWidgetAsync(User, OwnerOf(User), canvas, html, "renamed", "<p>y</p>");
        await Fixture.Canvases.MoveWidgetAsync(User, OwnerOf(User), canvas, html, new CanvasPlacement { X = 2 });
        await Fixture.Canvases.RemoveWidgetAsync(User, OwnerOf(User), canvas, html);
        var visible = await AddAsync(User, canvas, "text", "marker");

        var next = (await stream.NextAsync())!.Value;
        Assert.Equal(("widget-added", visible), (next.Name, next.Data.GetProperty("widget").GetProperty("id").GetString()));
        Assert.DoesNotContain(html, stream.Raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CanvasDeleted_EndsTheStreamWithoutAFrame_AndTheHubSubscriberIsGone()
    {
        const string User = "sse-deleted";
        var canvas = await NewCanvasAsync(User);
        var token = await ShareAsync(User, canvas);
        var hub = Fixture.App.Services.GetRequiredService<CanvasEventHub>();
        using var stream = await ConnectAsync(token);
        await stream.NextAsync();
        Assert.Equal(1, hub.SubscriberCount(CanvasService.StreamKey(User, canvas)));

        await Fixture.Canvases.DeleteCanvasAsync(User, OwnerOf(User), canvas);

        Assert.DoesNotContain("widget-added", await DrainNamesAsync(stream));
        await TestWait.WaitUntilAsync(() => hub.SubscriberCount(CanvasService.StreamKey(User, canvas)) == 0, "the hub subscriber to detach");
    }

    [Fact]
    public async Task AfterAStreamEnds_TheHubSubscriberAndTheGateSlotAreReleased()
    {
        const string User = "sse-release";
        var canvas = await NewCanvasAsync(User);
        var token = await ShareAsync(User, canvas);
        var hub = Fixture.App.Services.GetRequiredService<CanvasEventHub>();
        var gate = Fixture.App.Services.GetRequiredService<CanvasShareLiveGate>();
        using var stream = await ConnectAsync(token);
        await stream.NextAsync();

        await Fixture.Canvases.StopShareAsync(User, canvas);
        await DrainNamesAsync(stream);

        await TestWait.WaitUntilAsync(() => hub.SubscriberCount(CanvasService.StreamKey(User, canvas)) == 0, "the hub subscriber to detach");
        await TestWait.WaitUntilAsync(() => gate.Total == 0, "the gate slot to be released");
    }

    [Fact]
    public async Task AQuietStream_SendsANamedPing_WithNoDataBeyondAnEmptyObject()
    {
        const string User = "sse-ping";
        var token = await ShareAsync(User, await NewCanvasAsync(User));
        using var stream = await ConnectAsync(token);
        await stream.NextAsync();

        var ping = (await stream.NextAsync(pings: true))!.Value;

        Assert.Equal("ping", ping.Name);
        Assert.Equal("{}", ping.Data.GetRawText());
    }

    // The stream must end (EOF) well inside the patience window: it is a few keep-alive ticks, not the 3 s max age.
    private static async Task<bool> EndsWithinAsync(SseReader stream)
    {
        var started = DateTime.UtcNow;
        while (await stream.NextAsync() is not null)
        {
        }

        return DateTime.UtcNow - started < CanvasShareSseFixture.MaxAge - TimeSpan.FromMilliseconds(500);
    }
}

/// <summary>A host whose process-wide live stream cap is 1 (the per-token cap stays out of the way).</summary>
public sealed class CanvasShareSseGlobalCapFixture : SharedApiFixture
{
    public CanvasService Canvases => App.Services.GetRequiredService<CanvasService>();

    protected override void Configure(WebApplicationBuilder builder)
    {
        builder.Configuration[AgentApi.CanvasShareLiveConfigKey] = "true";
        builder.Services.AddSingleton<ICanvasBlobs, InMemoryCanvasBlobs>();
        builder.Services.AddSingleton(new CanvasShareLiveSettings(
            TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(5), TimeSpan.Zero, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(10), 5, 1));
        builder.Services.AddCanvasService();
    }
}

public sealed class CanvasShareSseGlobalCapTests(CanvasShareSseGlobalCapFixture fixture) : SharedClusterTests<CanvasShareSseGlobalCapFixture>(fixture)
{
    [Fact]
    public async Task OverTheGlobalCap_AnotherTokenGets429()
    {
        var owner = new CanvasAuthor("sse-global", "Owner", CanvasAuthorKind.Owner);
        var tokens = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            var canvas = (await Fixture.Canvases.CreateCanvasAsync("sse-global", owner, "B" + i)).Data!.Id;
            tokens.Add((await Fixture.Canvases.EnableShareAsync("sse-global", canvas, false)).Data!.Token);
        }

        using var first = await Fixture.Client.GetAsync($"/api/share/canvas/{tokens[0]}/events", HttpCompletionOption.ResponseHeadersRead);
        using var second = await Fixture.Client.GetAsync($"/api/share/canvas/{tokens[1]}/events", HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
    }
}
