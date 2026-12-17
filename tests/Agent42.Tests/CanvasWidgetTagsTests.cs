using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>
/// Widget tags through the service (ADR 0166 amendment): authorization per author kind, owner wins and its hand-back, add-time tags,
/// the rate limit that spares the owner, and the <c>widget-updated</c> event.
/// </summary>
public sealed class CanvasWidgetTagsTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private static readonly CanvasAuthor Owner = new("owner", "Owner", CanvasAuthorKind.Owner);

    private sealed record Harness(string User, CanvasService Service, CanvasEventHub Hub, IGrainFactory Factory)
    {
        public async Task<string> NewCanvasAsync() => (await Service.CreateCanvasAsync(User, Owner, "Board")).Data!.Id;

        public async Task<string> AddAsync(string canvasId, CanvasAuthor author, IEnumerable<string>? tags = null)
        {
            var added = await Service.AddWidgetAsync(User, author, canvasId, "markdown", "w", "hello", tags: tags);
            Assert.True(added.Ok, added.Message);
            return added.Data!.Widget!.Id;
        }

        public async Task<CanvasWidgetRecord> WidgetAsync(string canvasId, string widgetId)
            => (await Factory.GetGrain<ICanvasGrain>(CanvasKeys.GrainKey(User, canvasId)).GetAsync()).Widgets.Single(w => w.Id == widgetId);
    }

    private Harness NewHarness(CanvasWriteLimiter? limiter = null)
    {
        var hub = new CanvasEventHub();
        var clock = Cluster.GetSiloServiceProvider(Cluster.Silos[0].SiloAddress).GetRequiredService<TimeProvider>();
        var service = new CanvasService(
            new CanvasGrains(Cluster.GrainFactory), new InMemoryCanvasBlobs(), hub, limiter ?? new CanvasWriteLimiter(), NullLogger<CanvasService>.Instance, clock: clock);
        return new Harness("wt-" + Guid.NewGuid().ToString("N"), service, hub, Cluster.GrainFactory);
    }

    private async Task<CanvasAuthor> MintAgentAsync(Harness h, string name)
    {
        var saved = await Cluster.GrainFactory.GetGrain<ICanvasAgentRegistryGrain>(h.User).MintAsync(new CanvasAgentSpec { Name = name, AllCanvases = true });
        return new CanvasAuthor(saved.Agent!.Id, name, CanvasAuthorKind.Agent);
    }

    [Fact]
    public async Task Add_NormalisesTags_AndRefusesBadOnes()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();

        var widgetId = await h.AddAsync(id, Owner, [" Ops ", "build:CI", "ops"]);
        Assert.Equal(["ops", "build:ci"], (await h.WidgetAsync(id, widgetId)).Tags);

        var bad = await h.Service.AddWidgetAsync(h.User, Owner, id, "markdown", "w", "x", tags: ["<b>"]);
        Assert.Equal(CanvasOutcome.Invalid, bad.Status);
        Assert.Single((await h.Factory.GetGrain<ICanvasGrain>(CanvasKeys.GrainKey(h.User, id)).GetAsync()).Widgets);
    }

    [Fact]
    public async Task SetTags_Authorization()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var scout = await MintAgentAsync(h, "scout");
        var clerk = await MintAgentAsync(h, "clerk");
        var mine = await h.AddAsync(id, scout);
        var theirs = await h.AddAsync(id, clerk);

        Assert.True((await h.Service.SetWidgetTagsAsync(h.User, scout, id, mine, ["a"])).Ok);
        Assert.Equal(CanvasOutcome.Forbidden, (await h.Service.SetWidgetTagsAsync(h.User, scout, id, theirs, ["a"])).Status);
        Assert.Empty((await h.WidgetAsync(id, theirs)).Tags);

        var chat = new CanvasAuthor("chat:c1", "Chat", CanvasAuthorKind.Chat);
        Assert.True((await h.Service.SetWidgetTagsAsync(h.User, chat, id, theirs, ["b"])).Ok);
        Assert.True((await h.Service.SetWidgetTagsAsync(h.User, Owner, id, mine, ["c"])).Ok);
        Assert.Equal(CanvasOutcome.NotFound, (await h.Service.SetWidgetTagsAsync(h.User, Owner, id, "nope", ["c"])).Status);
    }

    [Fact]
    public async Task OwnerSet_Refuses_Agent_And_Chat_UntilTheOwnerClears()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var scout = await MintAgentAsync(h, "scout");
        var chat = new CanvasAuthor("chat:c1", "Chat", CanvasAuthorKind.Chat);
        var widgetId = await h.AddAsync(id, scout, ["agent"]);

        Assert.True((await h.Service.SetWidgetTagsAsync(h.User, Owner, id, widgetId, ["mine"])).Ok);
        var refused = await h.Service.SetWidgetTagsAsync(h.User, scout, id, widgetId, ["agent"]);
        Assert.Equal(CanvasOutcome.Forbidden, refused.Status);
        Assert.Equal(CanvasService.TagsLockedMessage, refused.Message);
        Assert.Equal(CanvasOutcome.Forbidden, (await h.Service.SetWidgetTagsAsync(h.User, chat, id, widgetId, ["x"])).Status);
        Assert.Equal(["mine"], (await h.WidgetAsync(id, widgetId)).Tags);

        Assert.True((await h.Service.SetWidgetTagsAsync(h.User, Owner, id, widgetId, [])).Ok);
        Assert.True((await h.Service.SetWidgetTagsAsync(h.User, scout, id, widgetId, ["agent"])).Ok);
    }

    [Fact]
    public async Task Owner_Tag_Write_Not_Rate_Limited()
    {
        var h = NewHarness(new CanvasWriteLimiter(limit: 2));
        var id = await h.NewCanvasAsync();
        var scout = await MintAgentAsync(h, "scout");
        var widgetId = await h.AddAsync(id, scout);

        Assert.True((await h.Service.SetWidgetTagsAsync(h.User, scout, id, widgetId, ["a"])).Ok);
        Assert.Equal(CanvasOutcome.RateLimited, (await h.Service.SetWidgetTagsAsync(h.User, scout, id, widgetId, ["b"])).Status);
        for (var i = 0; i < 6; i++)
        {
            Assert.True((await h.Service.SetWidgetTagsAsync(h.User, Owner, id, widgetId, [$"o{i}"])).Ok);
        }
    }

    [Fact]
    public async Task SetTags_Publishes_WidgetUpdated_AndMovesLastWrite()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var widgetId = await h.AddAsync(id, Owner);
        var before = (await h.Factory.GetGrain<ICanvasGrain>(CanvasKeys.GrainKey(h.User, id)).GetAsync()).Rev;

        var set = await h.Service.SetWidgetTagsAsync(h.User, Owner, id, widgetId, ["ops"]);

        Assert.True(set.Ok);
        Assert.True(set.Data!.Rev > before);
        Assert.Equal(["ops"], set.Data.Widget!.Tags);
    }

    [Fact]
    public async Task SetTags_Refuses_Invalid_BeforeWriting()
    {
        var h = NewHarness();
        var id = await h.NewCanvasAsync();
        var widgetId = await h.AddAsync(id, Owner, ["keep"]);

        var tooMany = Enumerable.Range(0, 9).Select(i => $"t{i}");
        Assert.Equal(CanvasOutcome.Invalid, (await h.Service.SetWidgetTagsAsync(h.User, Owner, id, widgetId, tooMany)).Status);
        Assert.Equal(["keep"], (await h.WidgetAsync(id, widgetId)).Tags);
    }
}
