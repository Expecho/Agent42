using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>
/// The canvas service (plan-canvas S5, AC6/7/10/11/12/23): the only writer. Real grains on the shared cluster, in-memory blobs
/// wrapped so a test can make the blob store or a grain fail, and the real event hub so "nothing published" is observed, not assumed.
/// </summary>
public sealed class CanvasServiceTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private static readonly CanvasAuthor Owner = new("owner", "Owner", CanvasAuthorKind.Owner);

    private sealed class Harness
    {
        public required string User { get; init; }
        public required CanvasService Service { get; init; }
        public required FlakyBlobs Blobs { get; init; }
        public required FlakyGrains Grains { get; init; }
        public required CanvasEventHub Hub { get; init; }
        public required ManualTime Clock { get; init; }
        public required IGrainFactory Factory { get; init; }

        public ICanvasAgentRegistryGrain Registry => Factory.GetGrain<ICanvasAgentRegistryGrain>(User);

        public async Task<string> NewCanvasAsync(string title = "Board")
            => (await Service.CreateCanvasAsync(User, Owner, title)).Data!.Id;

        public async Task<CanvasAuthor> NewAgentAsync(string name, bool all = false, bool canCreate = false, params string[] canvases)
        {
            var saved = await Registry.MintAsync(new CanvasAgentSpec { Name = name, AllCanvases = all, CanCreate = canCreate, CanvasIds = [.. canvases] });
            return new CanvasAuthor(saved.Agent!.Id, name, CanvasAuthorKind.Agent);
        }

        public async Task<string> AddAsync(string canvas, CanvasAuthor? author = null, string content = "hello", string kind = "markdown")
        {
            var added = await Service.AddWidgetAsync(User, author ?? Owner, canvas, kind, "w", content);
            Assert.True(added.Ok, added.Message);
            return added.Data!.Widget!.Id;
        }

        public async Task<List<CanvasEvent>> EventsAsync(string canvas, Func<Task> act)
        {
            var key = CanvasService.StreamKey(User, canvas);
            var sub = (await Hub.SubscribeAsync(key, User, _ => Factory.GetGrain<ICanvasGrain>(key).GetAsync())).Subscription!;
            await act();
            await sub.DisposeAsync();
            var events = new List<CanvasEvent>();
            await foreach (var item in sub.ReadAsync())
            {
                if (item.Event is { } e)
                {
                    events.Add(e);
                }
            }

            return events;
        }
    }

    private Harness NewHarness(CanvasEventHubLimits? hubLimits = null)
    {
        var user = "cs-" + Guid.NewGuid().ToString("N");
        var blobs = new FlakyBlobs();
        var grains = new FlakyGrains(new CanvasGrains(Cluster.GrainFactory));
        var hub = new CanvasEventHub(hubLimits);
        var clock = new ManualTime();
        var service = new CanvasService(grains, blobs, hub, new CanvasWriteLimiter(clock), NullLogger<CanvasService>.Instance);
        return new Harness { User = user, Service = service, Blobs = blobs, Grains = grains, Hub = hub, Clock = clock, Factory = Cluster.GrainFactory };
    }

    // ---- canvases ----

    [Fact]
    public async Task Owner_CreatesListsGetsRenamesAndDeletes()
    {
        var h = NewHarness();
        var created = await h.Service.CreateCanvasAsync(h.User, Owner, "  Board  ");
        Assert.True(created.Ok);
        Assert.Equal("Board", created.Data!.Title);
        var id = created.Data.Id;

        Assert.Equal([id], (await h.Service.ListCanvasesAsync(h.User, Owner)).Data!.Select(c => c.Id));
        Assert.Equal("Board", (await h.Service.GetCanvasAsync(h.User, Owner, id)).Data!.Title);

        var renamed = await h.Service.RenameCanvasAsync(h.User, Owner, id, "Renamed");
        Assert.True(renamed.Ok);
        Assert.Equal("Renamed", (await h.Service.GetCanvasAsync(h.User, Owner, id)).Data!.Title);
        Assert.Equal("Renamed", (await h.Service.ListCanvasesAsync(h.User, Owner)).Data![0].Title);

        Assert.True((await h.Service.DeleteCanvasAsync(h.User, Owner, id)).Ok);
        Assert.Equal(CanvasOutcome.NotFound, (await h.Service.GetCanvasAsync(h.User, Owner, id)).Status);
        Assert.Empty((await h.Service.ListCanvasesAsync(h.User, Owner)).Data!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task CreateAndRename_RefuseABlankTitle(string? title)
    {
        var h = NewHarness();
        Assert.Equal(CanvasOutcome.Invalid, (await h.Service.CreateCanvasAsync(h.User, Owner, title)).Status);
        var id = await h.NewCanvasAsync();
        Assert.Equal(CanvasOutcome.Invalid, (await h.Service.RenameCanvasAsync(h.User, Owner, id, title)).Status);
        Assert.Equal(CanvasOutcome.Invalid, (await h.Service.CreateCanvasAsync(h.User, Owner, new string('x', CanvasLimits.MaxCanvasTitleLength + 1))).Status);
    }

    [Fact]
    public async Task CreateCanvas_RefusesPastThePerUserCap_AndCountsIt()
    {
        var h = NewHarness();
        for (var i = 0; i < CanvasLimits.MaxCanvasesPerUser; i++)
        {
            Assert.True((await h.Service.CreateCanvasAsync(h.User, Owner, "c" + i)).Ok);
        }

        using var metrics = new MetricCapture();
        var over = await h.Service.CreateCanvasAsync(h.User, Owner, "one too many");

        Assert.Equal(CanvasOutcome.LimitReached, over.Status);
        Assert.Equal(CanvasLimits.MaxCanvasesPerUser, (await h.Service.ListCanvasesAsync(h.User, Owner)).Data!.Count);
        Assert.True(metrics.Sum(CanvasMetrics.CapRefusedName, "cap", CanvasMetrics.Caps.Canvases) >= 1);
    }

    [Fact]
    public async Task AgentCreate_NeedsCanCreate_AndTheAgentGetsAccessToWhatItMade()
    {
        var h = NewHarness();
        var plain = await h.NewAgentAsync("plain");
        var maker = await h.NewAgentAsync("maker", canCreate: true);

        Assert.Equal(CanvasOutcome.Forbidden, (await h.Service.CreateCanvasAsync(h.User, plain, "nope")).Status);
        Assert.Empty((await h.Service.ListCanvasesAsync(h.User, Owner)).Data!);

        var made = await h.Service.CreateCanvasAsync(h.User, maker, "mine");
        Assert.True(made.Ok);
        Assert.Equal([made.Data!.Id], (await h.Service.ListCanvasesAsync(h.User, maker)).Data!.Select(c => c.Id));
        await h.AddAsync(made.Data.Id, maker);
    }

    [Fact]
    public async Task OnlyTheOwnerRenamesAndDeletes()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var agent = await h.NewAgentAsync("a", all: true);
        var chat = new CanvasAuthor("chat-1", "Chat", CanvasAuthorKind.Chat);

        Assert.Equal(CanvasOutcome.Forbidden, (await h.Service.RenameCanvasAsync(h.User, agent, id, "x")).Status);
        Assert.Equal(CanvasOutcome.Forbidden, (await h.Service.DeleteCanvasAsync(h.User, agent, id)).Status);
        Assert.Equal(CanvasOutcome.Forbidden, (await h.Service.DeleteCanvasAsync(h.User, chat, id)).Status);
        Assert.True((await h.Service.RenameCanvasAsync(h.User, chat, id, "by chat")).Ok);
        Assert.Equal("by chat", (await h.Service.GetCanvasAsync(h.User, Owner, id)).Data!.Title);
    }

    // ---- authorization ----

    [Fact]
    public async Task Agent_IsRefusedIdentically_ForAnUnknownCanvasAndOneWithoutAccess()
    {
        var h = NewHarness();
        var allowed = await h.NewCanvasAsync("allowed");
        var secret = await h.NewCanvasAsync("secret");
        var widget = await h.AddAsync(secret);
        var agent = await h.NewAgentAsync("scout", canvases: allowed);
        const string unknown = "00000000000000000000000000000000";

        AssertSame(await h.Service.GetCanvasAsync(h.User, agent, secret), await h.Service.GetCanvasAsync(h.User, agent, unknown));
        AssertSame(await h.Service.AddWidgetAsync(h.User, agent, secret, "text", "t", "c"), await h.Service.AddWidgetAsync(h.User, agent, unknown, "text", "t", "c"));
        AssertSame(await h.Service.UpdateWidgetAsync(h.User, agent, secret, widget, "t", "c"), await h.Service.UpdateWidgetAsync(h.User, agent, unknown, widget, "t", "c"));
        AssertSame(await h.Service.MoveWidgetAsync(h.User, agent, secret, widget, new CanvasPlacement { X = 1 }), await h.Service.MoveWidgetAsync(h.User, agent, unknown, widget, new CanvasPlacement { X = 1 }));
        AssertSame(await h.Service.RemoveWidgetAsync(h.User, agent, secret, widget), await h.Service.RemoveWidgetAsync(h.User, agent, unknown, widget));
        AssertSame(await h.Service.ReadWidgetContentAsync(h.User, agent, secret, widget), await h.Service.ReadWidgetContentAsync(h.User, agent, unknown, widget));
        AssertSame(await h.Service.RenameCanvasAsync(h.User, agent, secret, "x"), await h.Service.RenameCanvasAsync(h.User, agent, unknown, "x"));
        AssertSame(await h.Service.DeleteCanvasAsync(h.User, agent, secret), await h.Service.DeleteCanvasAsync(h.User, agent, unknown));
        AssertSame(await h.Service.SubscribeAsync(h.User, agent, secret), await h.Service.SubscribeAsync(h.User, agent, unknown));

        Assert.Equal([allowed], (await h.Service.ListCanvasesAsync(h.User, agent)).Data!.Select(c => c.Id));
        Assert.Single((await h.Service.GetCanvasAsync(h.User, Owner, secret)).Data!.Widgets);
    }

    private static void AssertSame<TA, TB>(CanvasResult<TA> a, CanvasResult<TB> b)
    {
        Assert.Equal(CanvasOutcome.NotFound, a.Status);
        Assert.Equal(a.Status, b.Status);
        Assert.Equal(a.Message, b.Message);
    }

    [Fact]
    public async Task ADeletedAgent_LosesAccessImmediately()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var agent = await h.NewAgentAsync("gone", all: true);
        await h.AddAsync(id, agent);

        await h.Registry.DeleteAsync(agent.Id);

        Assert.Equal(CanvasOutcome.NotFound, (await h.Service.AddWidgetAsync(h.User, agent, id, "text", "t", "c")).Status);
        Assert.Empty((await h.Service.ListCanvasesAsync(h.User, agent)).Data!);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData("a\nb")]
    public async Task UnsafeIds_AreRefusedBeforeTheyReachAStore(string id)
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();

        Assert.Equal(CanvasOutcome.NotFound, (await h.Service.GetCanvasAsync(h.User, Owner, id)).Status);
        Assert.Equal(CanvasOutcome.NotFound, (await h.Service.AddWidgetAsync(h.User, Owner, id, "text", "t", "c")).Status);
        Assert.Equal(CanvasOutcome.NotFound, (await h.Service.GetCanvasAsync(id, Owner, canvas)).Status);
        Assert.Equal(CanvasOutcome.NotFound, (await h.Service.RemoveWidgetAsync(h.User, Owner, canvas, id)).Status);
        Assert.Equal(CanvasOutcome.Invalid, (await h.Service.CreateCanvasAsync(id, Owner, "x")).Status);
        Assert.Empty(h.Blobs.Keys);
    }

    // ---- widgets: add ----

    [Fact]
    public async Task AddWidget_AutoPlaces_StampsTheAuthor_StoresContentAndPublishesTheGrainRev()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var agent = await h.NewAgentAsync("scout", canvases: id);
        // The author is the caller's identity; the widget carries it whatever the model wrote in the content.
        CanvasResult<CanvasChange>? added = null;

        var events = await h.EventsAsync(id, async () => added = await h.Service.AddWidgetAsync(h.User, agent, id, "Markdown", " Notes ", "# hi"));

        Assert.True(added!.Ok, added.Message);
        var widget = added.Data!.Widget!;
        Assert.Equal("Notes", widget.Title);
        Assert.Equal("markdown", widget.Kind);
        Assert.Equal((agent.Id, "scout", "Agent"), (widget.AuthorId, widget.AuthorName, widget.AuthorKind));
        Assert.Equal((0, 0), (widget.X, widget.Y));
        Assert.Equal(1, widget.Rev);
        Assert.Equal(CanvasKeys.BlobKey(h.User, id, widget.Id, 1), widget.ContentBlobKey);
        Assert.Equal("# hi", (await h.Service.ReadWidgetContentAsync(h.User, agent, id, widget.Id)).Data!.Content);

        var published = Assert.Single(events);
        Assert.Equal(CanvasEventTypes.WidgetAdded, published.Type);
        Assert.Equal(added.Data.Rev, published.Rev);
        Assert.Equal((await h.Service.GetCanvasAsync(h.User, Owner, id)).Data!.Rev, published.Rev);
    }

    [Fact]
    public async Task AddWidget_SecondWidget_DoesNotOverlapTheFirst_AndAnExplicitPositionIsHonoured()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var first = (await h.Service.AddWidgetAsync(h.User, Owner, id, "text", "a", "x")).Data!.Widget!;
        var second = (await h.Service.AddWidgetAsync(h.User, Owner, id, "text", "b", "x")).Data!.Widget!;
        var placed = (await h.Service.AddWidgetAsync(h.User, Owner, id, "text", "c", "x", new CanvasPlacement { X = 2, Y = 50, W = 3, H = 2 })).Data!.Widget!;

        Assert.False(new CanvasRect(first.X, first.Y, first.W, first.H).Overlaps(new CanvasRect(second.X, second.Y, second.W, second.H)));
        Assert.Equal((2, 50, 3, 2), (placed.X, placed.Y, placed.W, placed.H));
        Assert.True(placed.Z > second.Z);
    }

    [Fact]
    public async Task AddWidget_RefusesEveryInvalidInput_StoringNothingAndPublishingNothing()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        (string Kind, string? Title, string? Content, CanvasPlacement? Placement)[] cases =
        [
            ("nonsense", "t", "c", null),
            ("markdown", null, "c", null),
            ("markdown", " ", "c", null),
            ("markdown", new string('t', CanvasLimits.MaxTitleLength + 1), "c", null),
            ("markdown", "t", null, null),
            ("text", "t", new string('x', CanvasLimits.MaxTextBytes + 1), null),
            ("url", "t", "javascript:alert(1)", null),
            ("table", "t", "not json", null),
            ("image", "t", "{\"url\":\"http://insecure.example/x.png\"}", null),
            ("image", "t", "{\"blobId\":\"abcdefgh12345678\"}", null),
            ("text", "t", "c", new CanvasPlacement { X = CanvasLimits.MaxCoordinate + 1, Y = 0 }),
            ("text", "t", "c", new CanvasPlacement { X = -CanvasLimits.MaxCoordinate - 1, Y = 0 }),
            ("text", "t", "c", new CanvasPlacement { X = 0, Y = 0, W = CanvasLimits.MaxWidgetWidth + 1 }),
            ("text", "t", "c", new CanvasPlacement { X = 0, Y = 0, H = CanvasLimits.MaxWidgetHeight + 1 }),
        ];

        var events = await h.EventsAsync(id, async () =>
        {
            foreach (var (kind, title, content, placement) in cases)
            {
                var result = await h.Service.AddWidgetAsync(h.User, Owner, id, kind, title, content, placement);
                Assert.Equal(CanvasOutcome.Invalid, result.Status);
                Assert.False(string.IsNullOrEmpty(result.Message));
            }
        });

        Assert.Empty(events);
        Assert.Empty(h.Blobs.Keys);
        Assert.Empty((await h.Service.GetCanvasAsync(h.User, Owner, id)).Data!.Widgets);
    }

    [Fact]
    public async Task AddWidget_ExplicitNegativePosition_IsStored()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();

        var result = await h.Service.AddWidgetAsync(h.User, Owner, id, "text", "t", "c", new CanvasPlacement { X = -5, Y = -8, W = 40 });

        Assert.True(result.Ok);
        Assert.Equal((-5, -8, 40), (result.Data!.Widget!.X, result.Data.Widget.Y, result.Data.Widget.W));
    }

    [Fact]
    public async Task AddWidget_AutoPlaceOutOfRange_IsRefused()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        Assert.True((await h.Service.AddWidgetAsync(h.User, Owner, id, "text", "t", "c", new CanvasPlacement { X = 0, Y = CanvasLimits.MaxCoordinate, H = 4 })).Ok);

        // Wider than the flow strip, so the fallback lands below the lowest widget: past the coordinate limit.
        var result = await h.Service.AddWidgetAsync(h.User, Owner, id, "text", "t", "c", new CanvasPlacement { W = 40 });

        Assert.Equal(CanvasOutcome.Invalid, result.Status);
        Assert.Single((await h.Service.GetCanvasAsync(h.User, Owner, id)).Data!.Widgets);
    }

    [Fact]
    public async Task AddWidget_ImageNamedByBlobId_IsRefused_ButAnHttpsUrlWorks()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();

        var blob = await h.Service.AddWidgetAsync(h.User, Owner, id, "image", "t", "{\"blobId\":\"abcdefgh12345678\"}");
        Assert.Equal(CanvasOutcome.Invalid, blob.Status);
        Assert.Contains("imageBase64", blob.Message);

        Assert.True((await h.Service.AddWidgetAsync(h.User, Owner, id, "image", "t", "{\"url\":\"https://example.com/a.png\"}")).Ok);
        Assert.True((await h.Service.AddWidgetAsync(h.User, Owner, id, "html", "t", "<p>hi</p>")).Ok);
    }

    [Fact]
    public async Task AddWidget_PastTheWidgetCap_IsRefused_LeavesNoBlob_AndIsCounted()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        for (var i = 0; i < CanvasLimits.MaxWidgetsPerCanvas; i++)
        {
            await h.AddAsync(id, content: "x");
        }

        using var metrics = new MetricCapture();
        var over = await h.Service.AddWidgetAsync(h.User, Owner, id, "text", "t", "x");

        Assert.Equal(CanvasOutcome.LimitReached, over.Status);
        Assert.Equal(CanvasLimits.MaxWidgetsPerCanvas, h.Blobs.Keys.Count);
        Assert.True(metrics.Sum(CanvasMetrics.CapRefusedName, "cap", CanvasMetrics.Caps.Widgets) >= 1);
    }

    [Fact]
    public async Task AddWidget_PastTheBytesCap_IsRefused_AndTheNewBlobIsDiscarded()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var big = new string('a', CanvasLimits.MaxContentBytes);
        var fit = (int)(CanvasLimits.MaxTotalBlobBytesPerCanvas / CanvasLimits.MaxContentBytes);
        for (var i = 0; i < fit; i++)
        {
            await h.AddAsync(id, content: big);
        }

        using var metrics = new MetricCapture();
        var over = await h.Service.AddWidgetAsync(h.User, Owner, id, "markdown", "t", big);

        Assert.Equal(CanvasOutcome.LimitReached, over.Status);
        Assert.Equal(fit, h.Blobs.Keys.Count);
        Assert.True(metrics.Sum(CanvasMetrics.CapRefusedName, "cap", CanvasMetrics.Caps.Bytes) >= 1);
    }

    // ---- widgets: update, move, remove, D9 ----

    [Fact]
    public async Task UpdateWidget_ReplacesContent_UnderANewKey_RetainsTheOldBlobAsHistory_AndPublishesTheNewRev()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var widget = await h.AddAsync(id, content: "v1");
        CanvasResult<CanvasChange>? updated = null;

        var events = await h.EventsAsync(id, async () => updated = await h.Service.UpdateWidgetAsync(h.User, Owner, id, widget, "New title", "v2"));

        Assert.True(updated!.Ok, updated.Message);
        Assert.Equal(2, updated.Data!.Widget!.Rev);
        Assert.Equal("New title", updated.Data.Widget.Title);
        // The superseded blob is history now; it is deleted only when pruned (CanvasHistoryTests).
        Assert.Equal([CanvasKeys.BlobKey(h.User, id, widget, 1), CanvasKeys.BlobKey(h.User, id, widget, 2)], h.Blobs.Keys);
        Assert.Equal("v2", (await h.Service.ReadWidgetContentAsync(h.User, Owner, id, widget)).Data!.Content);
        var published = Assert.Single(events);
        Assert.Equal((CanvasEventTypes.WidgetUpdated, updated.Data.Rev), (published.Type, published.Rev));
    }

    [Fact]
    public async Task UpdateWidget_TitleOnly_WritesNoBlob_AndNothingToUpdateIsRefused()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var widget = await h.AddAsync(id, content: "v1");
        var before = h.Blobs.PutCount;

        var titled = await h.Service.UpdateWidgetAsync(h.User, Owner, id, widget, "Only title", null);

        Assert.True(titled.Ok);
        Assert.Equal(1, titled.Data!.Widget!.Rev);
        Assert.Equal(before, h.Blobs.PutCount);
        Assert.Equal(CanvasOutcome.Invalid, (await h.Service.UpdateWidgetAsync(h.User, Owner, id, widget, null, null)).Status);
        Assert.Equal(CanvasOutcome.Invalid, (await h.Service.UpdateWidgetAsync(h.User, Owner, id, widget, " ", null)).Status);
        Assert.Equal(CanvasOutcome.NotFound, (await h.Service.UpdateWidgetAsync(h.User, Owner, id, "missing", "t", null)).Status);
    }

    [Fact]
    public async Task UpdateWidget_ValidatesAgainstTheWidgetsKind_AndHonoursExpectedRev()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var url = (await h.Service.AddWidgetAsync(h.User, Owner, id, "url", "t", "https://example.com")).Data!.Widget!.Id;

        Assert.Equal(CanvasOutcome.Invalid, (await h.Service.UpdateWidgetAsync(h.User, Owner, id, url, null, "javascript:alert(1)")).Status);

        var events = await h.EventsAsync(id, async () =>
        {
            var stale = await h.Service.UpdateWidgetAsync(h.User, Owner, id, url, null, "https://other.example", expectedRev: 7);
            Assert.Equal(CanvasOutcome.Conflict, stale.Status);
        });

        Assert.Empty(events);
        Assert.Equal("https://example.com", (await h.Service.ReadWidgetContentAsync(h.User, Owner, id, url)).Data!.Content);
        Assert.True((await h.Service.UpdateWidgetAsync(h.User, Owner, id, url, null, "https://other.example", expectedRev: 1)).Ok);
    }

    [Fact]
    public async Task D9_AnAgentChangesOnlyItsOwnWidgets_TheOwnerAndChatChangeAny()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var a = await h.NewAgentAsync("a", all: true);
        var b = await h.NewAgentAsync("b", all: true);
        var chat = new CanvasAuthor("chat-1", "Chat", CanvasAuthorKind.Chat);
        var aWidget = await h.AddAsync(id, a);
        var bWidget = await h.AddAsync(id, b);

        Assert.Equal(2, (await h.Service.GetCanvasAsync(h.User, a, id)).Data!.Widgets.Count);
        Assert.Equal(CanvasOutcome.Forbidden, (await h.Service.UpdateWidgetAsync(h.User, a, id, bWidget, "x", "y")).Status);
        Assert.Equal(CanvasOutcome.Forbidden, (await h.Service.RemoveWidgetAsync(h.User, a, id, bWidget)).Status);
        Assert.Equal(CanvasOutcome.Forbidden, (await h.Service.MoveWidgetAsync(h.User, a, id, bWidget, new CanvasPlacement { X = 1 })).Status);
        Assert.Equal("hello", (await h.Service.ReadWidgetContentAsync(h.User, a, id, bWidget)).Data!.Content);

        Assert.True((await h.Service.UpdateWidgetAsync(h.User, a, id, aWidget, "mine", "changed")).Ok);
        Assert.True((await h.Service.UpdateWidgetAsync(h.User, Owner, id, aWidget, "owner edit", null)).Ok);
        Assert.True((await h.Service.UpdateWidgetAsync(h.User, chat, id, aWidget, "chat edit", null)).Ok);
        Assert.True((await h.Service.MoveWidgetAsync(h.User, Owner, id, bWidget, new CanvasPlacement { X = 6, Y = 20 })).Ok);
        Assert.True((await h.Service.RemoveWidgetAsync(h.User, Owner, id, bWidget)).Ok);
        Assert.True((await h.Service.RemoveWidgetAsync(h.User, a, id, aWidget)).Ok);
    }

    [Fact]
    public async Task TwoAgents_CanWriteToOneCanvas_EachStampedWithItsOwnIdentity()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var a = await h.NewAgentAsync("alpha", canvases: id);
        var b = await h.NewAgentAsync("beta", canvases: id);
        await h.AddAsync(id, a);
        await h.AddAsync(id, b);

        var widgets = (await h.Service.GetCanvasAsync(h.User, Owner, id)).Data!.Widgets;

        Assert.Equal(["alpha", "beta"], widgets.Select(w => w.AuthorName));
        Assert.Equal([a.Id, b.Id], widgets.Select(w => w.AuthorId));
    }

    [Fact]
    public async Task MoveWidget_MovesPublishesAndRefusesAPositionOffTheGrid()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var widget = await h.AddAsync(id);
        CanvasResult<CanvasChange>? moved = null;

        var events = await h.EventsAsync(id, async () => moved = await h.Service.MoveWidgetAsync(h.User, Owner, id, widget, new CanvasPlacement { X = 3, Y = 4, Z = 9 }));

        Assert.Equal((3, 4, 9), (moved!.Data!.Widget!.X, moved.Data.Widget.Y, moved.Data.Widget.Z));
        Assert.Equal(CanvasEventTypes.WidgetMoved, Assert.Single(events).Type);
        Assert.Equal(CanvasOutcome.Invalid, (await h.Service.MoveWidgetAsync(h.User, Owner, id, widget, new CanvasPlacement { X = CanvasLimits.MaxCoordinate + 1 })).Status);
        Assert.True((await h.Service.MoveWidgetAsync(h.User, Owner, id, widget, new CanvasPlacement { X = -40, Y = -9 })).Ok);
        Assert.Equal(CanvasOutcome.NotFound, (await h.Service.MoveWidgetAsync(h.User, Owner, id, "missing", new CanvasPlacement { X = 1 })).Status);
    }

    [Fact]
    public async Task RemoveWidget_DeletesItsBlob_AndPublishesTheRemoval()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var widget = await h.AddAsync(id);

        var events = await h.EventsAsync(id, async () => Assert.True((await h.Service.RemoveWidgetAsync(h.User, Owner, id, widget)).Ok));

        var removed = Assert.Single(events);
        Assert.Equal((CanvasEventTypes.WidgetRemoved, widget), (removed.Type, removed.WidgetId));
        Assert.Empty(h.Blobs.Keys);
        Assert.Equal(CanvasOutcome.NotFound, (await h.Service.RemoveWidgetAsync(h.User, Owner, id, widget)).Status);
    }

    // ---- AC10: partial failures ----

    [Fact]
    public async Task FailedBlobPutOnAdd_ChangesNothing_AndPublishesNothing()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        h.Blobs.FailPut = true;
        CanvasResult<CanvasChange>? result = null;

        var events = await h.EventsAsync(id, async () => result = await h.Service.AddWidgetAsync(h.User, Owner, id, "text", "t", "c"));

        Assert.Equal(CanvasOutcome.Unavailable, result!.Status);
        Assert.Empty(events);
        Assert.Empty((await h.Service.GetCanvasAsync(h.User, Owner, id)).Data!.Widgets);
        Assert.Empty(h.Blobs.Keys);
    }

    [Fact]
    public async Task FailedGrainWriteOnAdd_DiscardsTheNewBlob_AndPublishesNothing()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        h.Grains.FailWrites = true;
        CanvasResult<CanvasChange>? result = null;

        var events = await h.EventsAsync(id, async () => result = await h.Service.AddWidgetAsync(h.User, Owner, id, "text", "t", "c"));

        Assert.Equal(CanvasOutcome.Unavailable, result!.Status);
        Assert.Empty(events);
        Assert.Empty(h.Blobs.Keys);
        h.Grains.FailWrites = false;
        Assert.Empty((await h.Service.GetCanvasAsync(h.User, Owner, id)).Data!.Widgets);
    }

    [Fact]
    public async Task FailedBlobPutOnUpdate_LeavesThePreviousContentServed()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var widget = await h.AddAsync(id, content: "v1");
        h.Blobs.FailPut = true;
        CanvasResult<CanvasChange>? result = null;

        var events = await h.EventsAsync(id, async () => result = await h.Service.UpdateWidgetAsync(h.User, Owner, id, widget, null, "v2"));

        Assert.Equal(CanvasOutcome.Unavailable, result!.Status);
        Assert.Empty(events);
        h.Blobs.FailPut = false;
        var served = (await h.Service.ReadWidgetContentAsync(h.User, Owner, id, widget)).Data!;
        Assert.Equal(("v1", 1), (served.Content, served.Widget.Rev));
    }

    [Fact]
    public async Task FailedGrainWriteOnUpdate_LeavesThePreviousContentServed_EvenWhenTheOrphanCannotBeDeleted()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var widget = await h.AddAsync(id, content: "v1");
        h.Grains.FailWrites = true;
        h.Blobs.FailDelete = true;
        CanvasResult<CanvasChange>? result = null;

        var events = await h.EventsAsync(id, async () => result = await h.Service.UpdateWidgetAsync(h.User, Owner, id, widget, null, "v2"));

        Assert.Equal(CanvasOutcome.Unavailable, result!.Status);
        Assert.Empty(events);
        h.Grains.FailWrites = false;
        h.Blobs.FailDelete = false;
        var served = (await h.Service.ReadWidgetContentAsync(h.User, Owner, id, widget)).Data!;
        Assert.Equal(("v1", 1), (served.Content, served.Widget.Rev));
        // The orphan is tolerated: it sits under a key nothing points at, and the next write to the same rev replaces it.
        Assert.Contains(CanvasKeys.BlobKey(h.User, id, widget, 2), h.Blobs.Keys);
        Assert.True((await h.Service.UpdateWidgetAsync(h.User, Owner, id, widget, null, "v3")).Ok);
        Assert.Equal([CanvasKeys.BlobKey(h.User, id, widget, 1), CanvasKeys.BlobKey(h.User, id, widget, 2)], h.Blobs.Keys);
        Assert.Equal("v3", (await h.Service.ReadWidgetContentAsync(h.User, Owner, id, widget)).Data!.Content);
    }

    [Fact]
    public async Task FailedDeleteOfTheSupersededBlob_IsToleratedAsAnOrphan()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var widget = await h.AddAsync(id, content: "v1");
        h.Blobs.FailDelete = true;

        var updated = await h.Service.UpdateWidgetAsync(h.User, Owner, id, widget, null, "v2");

        Assert.True(updated.Ok);
        Assert.Equal("v2", (await h.Service.ReadWidgetContentAsync(h.User, Owner, id, widget)).Data!.Content);
        Assert.Equal(2, h.Blobs.Keys.Count);
    }

    [Fact]
    public async Task ConcurrentUpdates_PublishInRevOrder_AndKeepOnlyTheBoundedHistory()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var widget = await h.AddAsync(id, content: "v0");
        const int Writers = 20;
        CanvasResult<CanvasChange>[] results = [];

        var events = await h.EventsAsync(id, async () =>
            results = await Task.WhenAll(Enumerable.Range(1, Writers).Select(i => h.Service.UpdateWidgetAsync(h.User, Owner, id, widget, null, "v" + i))));

        Assert.All(results, r => Assert.True(r.Ok, r.Message));
        Assert.Equal(Writers, events.Count);
        var revs = events.Select(e => e.Rev).ToList();
        Assert.Equal(revs.Order(), revs);
        Assert.Equal(Writers, revs.Distinct().Count());
        // 21 contents were written; the current one plus the last MaxRevisionsPerWidget - 1 revisions remain.
        Assert.Equal(CanvasLimits.MaxRevisionsPerWidget, h.Blobs.Keys.Count);
        var final = (await h.Service.ReadWidgetContentAsync(h.User, Owner, id, widget)).Data!;
        Assert.Equal(Writers + 1, final.Widget.Rev);
        // The last event published carries the content that is served.
        Assert.Equal(events[^1].Widget!.ContentBlobKey, final.Widget.ContentBlobKey);
    }

    // ---- delete (AC12) ----

    [Fact]
    public async Task DeleteCanvas_RemovesEveryBlobIncludingStrays_TheIndexRow_AndEndsLiveStreams()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var other = await h.NewCanvasAsync("other");
        await h.AddAsync(id);
        var updated = await h.AddAsync(id);
        await h.Service.UpdateWidgetAsync(h.User, Owner, id, updated, null, "v2");
        await h.AddAsync(other);
        await h.Blobs.PutAsync(CanvasKeys.BlobKey(h.User, id, "stray", 4), [1]);
        Assert.Equal(4, h.Blobs.Keys.Count(k => k.StartsWith(CanvasKeys.BlobPrefix(h.User, id), StringComparison.Ordinal)));

        var events = await h.EventsAsync(id, async () => Assert.True((await h.Service.DeleteCanvasAsync(h.User, Owner, id)).Ok));

        Assert.Equal(CanvasEventTypes.CanvasDeleted, Assert.Single(events).Type);
        Assert.DoesNotContain(h.Blobs.Keys, k => k.StartsWith(CanvasKeys.BlobPrefix(h.User, id), StringComparison.Ordinal));
        Assert.Single(h.Blobs.Keys);
        Assert.Equal([other], (await h.Service.ListCanvasesAsync(h.User, Owner)).Data!.Select(c => c.Id));
        Assert.Equal(CanvasOutcome.NotFound, (await h.Service.DeleteCanvasAsync(h.User, Owner, id)).Status);
    }

    // ---- limits: rate, subscribers ----

    [Fact]
    public async Task WriteRateLimit_StopsAnAgentLoop_ReopensAfterTheWindow_AndNeverLimitsTheOwner()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var agent = await h.NewAgentAsync("loop", all: true);
        for (var i = 0; i < CanvasLimits.MaxWritesPerMinutePerKey; i++)
        {
            Assert.True((await h.Service.AddWidgetAsync(h.User, agent, id, "text", "t", "x")).Ok, "write " + i);
        }

        using var metrics = new MetricCapture();
        var limited = await h.Service.AddWidgetAsync(h.User, agent, id, "text", "t", "x");

        Assert.Equal(CanvasOutcome.RateLimited, limited.Status);
        Assert.True(metrics.Sum(CanvasMetrics.RateLimitedName) >= 1);
        Assert.True((await h.Service.AddWidgetAsync(h.User, Owner, id, "text", "t", "x")).Ok);

        h.Clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True((await h.Service.AddWidgetAsync(h.User, agent, id, "text", "t", "x")).Ok);
    }

    [Fact]
    public void LimiterWindow_IsPerAuthor_AndSlides()
    {
        var clock = new ManualTime();
        var limiter = new CanvasWriteLimiter(clock, limit: 2);

        Assert.True(limiter.TryAcquire("a"));
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(limiter.TryAcquire("a"));
        Assert.False(limiter.TryAcquire("a"));
        Assert.True(limiter.TryAcquire("b"));
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.True(limiter.TryAcquire("a"));
        Assert.False(limiter.TryAcquire("a"));
    }

    [Fact]
    public async Task Subscribe_RefusesPastTheCap_AndCountsIt()
    {
        var h = NewHarness(new CanvasEventHubLimits(PerCanvas: 1, PerUser: 5));
        var id = await h.NewCanvasAsync();
        var first = await h.Service.SubscribeAsync(h.User, Owner, id);
        Assert.True(first.Ok);
        using var metrics = new MetricCapture();

        var second = await h.Service.SubscribeAsync(h.User, Owner, id);

        Assert.Equal(CanvasOutcome.LimitReached, second.Status);
        Assert.True(metrics.Sum(CanvasMetrics.CapRefusedName, "cap", CanvasMetrics.Caps.SseCanvas) >= 1);
        await first.Data!.DisposeAsync();
        Assert.True((await h.Service.SubscribeAsync(h.User, Owner, id)).Ok);
    }

    // ---- AC23 ----

    [Fact]
    public void SharePoll_IsCounted()
    {
        using var metrics = new MetricCapture();

        CanvasMetrics.SharePoll();
        CanvasMetrics.SharePoll();

        Assert.True(metrics.Sum(CanvasMetrics.SharePollName) >= 2);
    }

    // ---- doubles ----

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class FlakyBlobs : ICanvasBlobs
    {
        private readonly InMemoryCanvasBlobs _inner = new();

        public bool FailPut { get; set; }

        public bool FailDelete { get; set; }

        public int PutCount { get; private set; }

        public IReadOnlyList<string> Keys => _inner.Keys;

        public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default) => _inner.GetAsync(key, cancellationToken);

        public Task PutAsync(string key, byte[] content, CancellationToken cancellationToken = default)
        {
            if (FailPut)
            {
                throw new IOException("blob put failed");
            }

            PutCount++;
            return _inner.PutAsync(key, content, cancellationToken);
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
            => FailDelete ? throw new IOException("blob delete failed") : _inner.DeleteAsync(key, cancellationToken);

        public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
            => FailDelete ? throw new IOException("blob delete failed") : _inner.DeleteByPrefixAsync(prefix, cancellationToken);
    }

    private sealed class FlakyGrains(ICanvasGrains inner) : ICanvasGrains
    {
        public bool FailWrites { get; set; }

        public ICanvasGrain Canvas(string userId, string canvasId) => new FlakyCanvas(inner.Canvas(userId, canvasId), this);

        public ICanvasIndexGrain Index(string userId) => inner.Index(userId);

        public ICanvasAgentRegistryGrain Agents(string userId) => inner.Agents(userId);

        public IUserCanvasSharesGrain Shares(string userId) => inner.Shares(userId);

        public ICanvasShareDirectoryGrain ShareDirectory(string tokenHash) => inner.ShareDirectory(tokenHash);
    }

    private sealed class FlakyCanvas(ICanvasGrain inner, FlakyGrains owner) : ICanvasGrain
    {
        private Task<T> Write<T>(Func<Task<T>> call)
            => owner.FailWrites ? Task.FromException<T>(new IOException("grain write failed")) : call();

        public Task<CanvasSnapshot> GetAsync() => inner.GetAsync();

        public Task<CanvasSnapshot> CreateAsync(string title) => inner.CreateAsync(title);

        public Task<CanvasWriteResult> RenameAsync(string title) => Write(() => inner.RenameAsync(title));

        public Task<CanvasWriteResult> AddWidgetAsync(CanvasWidgetRecord widget) => Write(() => inner.AddWidgetAsync(widget));

        public Task<CanvasWriteResult> UpdateWidgetAsync(string widgetId, CanvasWidgetUpdate update) => Write(() => inner.UpdateWidgetAsync(widgetId, update));

        public Task<CanvasWriteResult> AnswerAsync(string widgetId, int rev, string answer, bool declined) => Write(() => inner.AnswerAsync(widgetId, rev, answer, declined));

        public Task<CanvasWriteResult> MoveWidgetAsync(string widgetId, CanvasPlacement placement) => Write(() => inner.MoveWidgetAsync(widgetId, placement));

        public Task<CanvasWriteResult> RemoveWidgetAsync(string widgetId) => Write(() => inner.RemoveWidgetAsync(widgetId));

        public Task<CanvasWriteResult> DeleteAllAsync() => Write(() => inner.DeleteAllAsync());

        public Task<CanvasWriteResult> SetWidgetExpiryAsync(string widgetId, int hours) => Write(() => inner.SetWidgetExpiryAsync(widgetId, hours));

        public Task<CanvasWriteResult> SetWidgetTagsAsync(string widgetId, List<string> tags, bool byOwner) => Write(() => inner.SetWidgetTagsAsync(widgetId, tags, byOwner));

        public Task<CanvasWriteResult> ExpireWidgetsAsync(DateTimeOffset now) => Write(() => inner.ExpireWidgetsAsync(now));
    }

    /// <summary>Records the canvas counters while alive (a MeterListener on the app's own meter).</summary>
    private sealed class MetricCapture : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<(string Name, long Value, Dictionary<string, object?> Tags)> _measurements = [];

        public MetricCapture()
        {
            RuntimeHelpers.RunClassConstructor(typeof(CanvasMetrics).TypeHandle);
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name.StartsWith("canvas.", StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                lock (_measurements)
                {
                    _measurements.Add((instrument.Name, value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value)));
                }
            });
            _listener.Start();
        }

        public long Sum(string name, string? tag = null, string? tagValue = null)
        {
            lock (_measurements)
            {
                return _measurements
                    .Where(m => m.Name == name && (tag is null || Equals(m.Tags.GetValueOrDefault(tag), tagValue)))
                    .Sum(m => m.Value);
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
