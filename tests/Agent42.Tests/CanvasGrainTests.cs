using Agent42.Agents;
using Orleans.Core.Internal;

namespace Agent42.Tests;

/// <summary>The canvas grain and the per-user index (AC3, K5): metadata only, a revision on every write, caps enforced.</summary>
public sealed class CanvasGrainTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private ICanvasGrain Canvas(string user, string id) => Cluster.GrainFactory.GetGrain<ICanvasGrain>(CanvasKeys.GrainKey(user, id));

    private static CanvasWidgetRecord Widget(string id, int bytes = 10, CanvasAuthor? author = null)
    {
        var w = new CanvasWidgetRecord
        {
            Id = id,
            Kind = "markdown",
            Title = "t",
            W = 4,
            H = 3,
            Rev = 1,
            ContentBlobKey = CanvasKeys.BlobKey("u", "c", id, 1),
            ContentBytes = bytes,
        };
        w.SetAuthor(author ?? new CanvasAuthor("agent-1", "Scout", CanvasAuthorKind.Agent));
        return w;
    }

    [Fact]
    public async Task AMetricWidget_RoundTripsThroughTheGrain_AndAnUnparseableKindStillReads()
    {
        var grain = Canvas("cg-metric", "c1");
        await grain.CreateAsync("Board");
        var metric = Widget("w1");
        metric.Kind = "metric";
        var odd = Widget("w2");
        odd.Kind = "hologram";
        await grain.AddWidgetAsync(metric);
        await grain.AddWidgetAsync(odd);

        var snapshot = await grain.GetAsync();

        Assert.Equal(["metric", "hologram"], snapshot.Widgets.Select(w => w.Kind));
        Assert.True(CanvasWidgetKinds.TryParse(snapshot.Widgets[0].Kind, out var kind) && kind == CanvasWidgetKind.Metric);
        Assert.False(CanvasWidgetKinds.TryParse(snapshot.Widgets[1].Kind, out _));
    }

    [Fact]
    public async Task Unknown_IsNotExists_AndEveryWriteRefusesNotFound()
    {
        var grain = Canvas("cg-none", "c1");

        Assert.False((await grain.GetAsync()).Exists);
        Assert.Equal(CanvasWriteStatus.NotFound, (await grain.AddWidgetAsync(Widget("w1"))).Status);
        Assert.Equal(CanvasWriteStatus.NotFound, (await grain.UpdateWidgetAsync("w1", new CanvasWidgetUpdate { Title = "x" })).Status);
        Assert.Equal(CanvasWriteStatus.NotFound, (await grain.MoveWidgetAsync("w1", new CanvasPlacement { X = 1 })).Status);
        Assert.Equal(CanvasWriteStatus.NotFound, (await grain.RemoveWidgetAsync("w1")).Status);
        Assert.Equal(CanvasWriteStatus.NotFound, (await grain.RenameAsync("x")).Status);
    }

    [Fact]
    public async Task Create_IsIdempotent_AndEveryWriteBumpsRev()
    {
        var grain = Canvas("cg-rev", "c1");

        var created = await grain.CreateAsync("Board");
        Assert.True(created.Exists);
        Assert.Equal("Board", created.Title);
        Assert.NotEqual(default, created.Created);
        Assert.Equal(1, created.Rev);
        Assert.Equal(1, (await grain.CreateAsync("Other")).Rev);
        Assert.Equal("Board", (await grain.GetAsync()).Title);

        Assert.Equal(2, (await grain.AddWidgetAsync(Widget("w1"))).CanvasRev);
        Assert.Equal(3, (await grain.UpdateWidgetAsync("w1", new CanvasWidgetUpdate { Title = "new" })).CanvasRev);
        Assert.Equal(4, (await grain.MoveWidgetAsync("w1", new CanvasPlacement { X = 2, Z = 5 })).CanvasRev);
        Assert.Equal(5, (await grain.RenameAsync("Renamed")).CanvasRev);
        Assert.Equal(6, (await grain.RemoveWidgetAsync("w1")).CanvasRev);
        Assert.Equal(6, (await grain.GetAsync()).Rev);
    }

    [Fact]
    public async Task AddWidget_KeepsOrderAndAuthor_AndSurvivesReactivation()
    {
        var grain = Canvas("cg-add", "c1");
        await grain.CreateAsync("Board");
        await grain.AddWidgetAsync(Widget("w1"));
        await grain.AddWidgetAsync(Widget("w2", author: new CanvasAuthor("owner-1", "Me", CanvasAuthorKind.Owner)));

        await grain.AsReference<IGrainManagementExtension>().DeactivateOnIdle();

        var snapshot = await Canvas("cg-add", "c1").GetAsync();
        Assert.Equal(["w1", "w2"], snapshot.Widgets.Select(w => w.Id));
        Assert.Equal(new CanvasAuthor("agent-1", "Scout", CanvasAuthorKind.Agent), snapshot.Widgets[0].Author);
        Assert.Equal(new CanvasAuthor("owner-1", "Me", CanvasAuthorKind.Owner), snapshot.Widgets[1].Author);
        Assert.Equal(1, snapshot.Widgets[0].Rev);
    }

    [Fact]
    public async Task AddWidget_RefusesDuplicateId_WidgetCap_AndBytesCap_WithoutBumpingRev()
    {
        var grain = Canvas("cg-caps", "c1");
        await grain.CreateAsync("Board");
        await grain.AddWidgetAsync(Widget("w1", bytes: (int)CanvasLimits.MaxTotalBlobBytesPerCanvas - 5));
        var rev = (await grain.GetAsync()).Rev;

        Assert.Equal(CanvasWriteStatus.Conflict, (await grain.AddWidgetAsync(Widget("w1"))).Status);
        Assert.Equal(CanvasWriteStatus.BytesLimit, (await grain.AddWidgetAsync(Widget("w2", bytes: 6))).Status);
        Assert.Equal(rev, (await grain.GetAsync()).Rev);

        var full = Canvas("cg-caps", "c2");
        await full.CreateAsync("Full");
        for (var i = 0; i < CanvasLimits.MaxWidgetsPerCanvas; i++)
        {
            Assert.True((await full.AddWidgetAsync(Widget($"w{i}"))).Ok);
        }

        Assert.Equal(CanvasWriteStatus.WidgetLimit, (await full.AddWidgetAsync(Widget("extra"))).Status);
        Assert.Equal(CanvasLimits.MaxWidgetsPerCanvas, (await full.GetAsync()).Widgets.Count);
    }

    [Fact]
    public async Task UpdateWidget_Content_BumpsWidgetRev_AndRetainsTheOldBlobAsARevision()
    {
        var grain = Canvas("cg-upd", "c1");
        await grain.CreateAsync("Board");
        var original = Widget("w1");
        await grain.AddWidgetAsync(original);
        var newKey = CanvasKeys.BlobKey("u", "c", "w1", 2);

        var result = await grain.UpdateWidgetAsync("w1", new CanvasWidgetUpdate { ExpectedRev = 1, ContentBlobKey = newKey, ContentBytes = 99, Title = "v2" });

        Assert.True(result.Ok);
        Assert.Equal(2, result.Widget!.Rev);
        Assert.Equal(newKey, result.Widget.ContentBlobKey);
        Assert.Equal(99, result.Widget.ContentBytes);
        Assert.Equal("v2", result.Widget.Title);
        // The superseded blob is history now, not an orphan (it is orphaned only when pruned).
        Assert.Empty(result.OrphanedBlobKeys);
        var revision = Assert.Single(result.Widget.Revisions);
        Assert.Equal(1, revision.Rev);
        Assert.Equal(original.ContentBlobKey, revision.ContentBlobKey);
        Assert.Equal(10, revision.ContentBytes);
        Assert.Equal(99, result.BytesDelta);
    }

    [Fact]
    public async Task UpdateWidget_TitleOnly_KeepsRevAndBlob_AndStaleRevConflicts()
    {
        var grain = Canvas("cg-upd2", "c1");
        await grain.CreateAsync("Board");
        await grain.AddWidgetAsync(Widget("w1"));

        var titled = await grain.UpdateWidgetAsync("w1", new CanvasWidgetUpdate { Title = "only" });
        Assert.Equal(1, titled.Widget!.Rev);
        Assert.Empty(titled.OrphanedBlobKeys);

        var stale = await grain.UpdateWidgetAsync("w1", new CanvasWidgetUpdate { ExpectedRev = 7, ContentBlobKey = "k", ContentBytes = 1 });
        Assert.Equal(CanvasWriteStatus.Conflict, stale.Status);
        Assert.Equal("only", (await grain.GetAsync()).Widgets[0].Title);
        Assert.Equal(1, (await grain.GetAsync()).Widgets[0].Rev);
    }

    [Fact]
    public async Task UpdateWidget_RefusesWhenTheBytesCapWouldBeExceeded()
    {
        var grain = Canvas("cg-upd3", "c1");
        await grain.CreateAsync("Board");
        await grain.AddWidgetAsync(Widget("w1", bytes: 10));

        var result = await grain.UpdateWidgetAsync("w1", new CanvasWidgetUpdate { ContentBlobKey = "k", ContentBytes = (int)CanvasLimits.MaxTotalBlobBytesPerCanvas + 1 });

        Assert.Equal(CanvasWriteStatus.BytesLimit, result.Status);
        Assert.Equal(10, (await grain.GetAsync()).Widgets[0].ContentBytes);
    }

    [Fact]
    public async Task MoveWidget_AppliesPartialPlacement_AndRefusesOffGrid()
    {
        var grain = Canvas("cg-move", "c1");
        await grain.CreateAsync("Board");
        await grain.AddWidgetAsync(Widget("w1"));

        var moved = await grain.MoveWidgetAsync("w1", new CanvasPlacement { X = 3, Y = 5, Z = 9 });
        Assert.Equal((3, 5, 4, 3, 9), (moved.Widget!.X, moved.Widget.Y, moved.Widget.W, moved.Widget.H, moved.Widget.Z));

        var resized = await grain.MoveWidgetAsync("w1", new CanvasPlacement { W = 6, H = 8 });
        Assert.Equal((3, 5, 6, 8, 9), (resized.Widget!.X, resized.Widget.Y, resized.Widget.W, resized.Widget.H, resized.Widget.Z));

        var rev = (await grain.GetAsync()).Rev;
        foreach (var bad in new[]
        {
            new CanvasPlacement { X = -CanvasLimits.MaxCoordinate - 1 },
            new CanvasPlacement { X = CanvasLimits.MaxCoordinate + 1 },
            new CanvasPlacement { W = 0 },
            new CanvasPlacement { W = CanvasLimits.MaxWidgetWidth + 1 },
            new CanvasPlacement { H = CanvasLimits.MaxWidgetHeight + 1 },
            new CanvasPlacement { Y = CanvasLimits.MaxCoordinate + 1 },
            new CanvasPlacement { Y = -CanvasLimits.MaxCoordinate - 1 },
        })
        {
            Assert.Equal(CanvasWriteStatus.Invalid, (await grain.MoveWidgetAsync("w1", bad)).Status);
        }

        Assert.Equal(rev, (await grain.GetAsync()).Rev);
    }

    [Fact]
    public async Task Move_AllowsNegativeAndWideCoordinates()
    {
        var grain = Canvas("cg-neg", "c1");
        await grain.CreateAsync("Board");
        await grain.AddWidgetAsync(Widget("w1"));

        var moved = await grain.MoveWidgetAsync("w1", new CanvasPlacement { X = -25, Y = -300, W = CanvasLimits.MaxWidgetWidth, H = CanvasLimits.MaxWidgetHeight });

        Assert.True(moved.Ok);
        Assert.Equal((-25, -300, CanvasLimits.MaxWidgetWidth, CanvasLimits.MaxWidgetHeight), (moved.Widget!.X, moved.Widget.Y, moved.Widget.W, moved.Widget.H));
        var far = await grain.MoveWidgetAsync("w1", new CanvasPlacement { X = CanvasLimits.MaxCoordinate, Y = CanvasLimits.MaxCoordinate });
        Assert.True(far.Ok);
    }

    [Fact]
    public async Task RemoveWidget_ReturnsItsBlob_AndUnknownIsNotFound()
    {
        var grain = Canvas("cg-rm", "c1");
        await grain.CreateAsync("Board");
        var widget = Widget("w1");
        await grain.AddWidgetAsync(widget);

        var removed = await grain.RemoveWidgetAsync("w1");

        Assert.True(removed.Ok);
        Assert.Equal([widget.ContentBlobKey], removed.OrphanedBlobKeys);
        Assert.Empty((await grain.GetAsync()).Widgets);
        Assert.Equal(CanvasWriteStatus.NotFound, (await grain.RemoveWidgetAsync("w1")).Status);
    }

    [Fact]
    public async Task DeleteAll_ClearsTheCanvas_ReturnsEveryBlob_AndIsIdempotent()
    {
        var grain = Canvas("cg-del", "c1");
        await grain.CreateAsync("Board");
        await grain.AddWidgetAsync(Widget("w1"));
        await grain.AddWidgetAsync(Widget("w2"));

        var deleted = await grain.DeleteAllAsync();

        Assert.True(deleted.Ok);
        Assert.Equal(2, deleted.OrphanedBlobKeys.Count);
        Assert.False((await grain.GetAsync()).Exists);
        Assert.Empty((await grain.GetAsync()).Widgets);
        Assert.Empty((await grain.DeleteAllAsync()).OrphanedBlobKeys);
    }

    [Fact]
    public void Keys_AreEscaped_SoNoSegmentAddsALevel_AndPrefixesDoNotCollide()
    {
        Assert.Equal("u/c", CanvasKeys.GrainKey("u", "c"));
        Assert.Equal("a%2Fb/c", CanvasKeys.GrainKey("a/b", "c"));
        Assert.Equal("u/c/w/3", CanvasKeys.BlobKey("u", "c", "w", 3));
        Assert.StartsWith(CanvasKeys.BlobPrefix("u", "c"), CanvasKeys.BlobKey("u", "c", "w", 3), StringComparison.Ordinal);
        Assert.False(CanvasKeys.BlobKey("u", "cc", "w", 1).StartsWith(CanvasKeys.BlobPrefix("u", "c"), StringComparison.Ordinal));
    }

    [Fact]
    public async Task InMemoryBlobs_PutGetDelete_AndDeleteByPrefixOnlyTouchesThatCanvas()
    {
        var blobs = new InMemoryCanvasBlobs();
        await blobs.PutAsync(CanvasKeys.BlobKey("u", "c", "w1", 1), [1]);
        await blobs.PutAsync(CanvasKeys.BlobKey("u", "c", "w2", 1), [2]);
        await blobs.PutAsync(CanvasKeys.BlobKey("u", "cc", "w1", 1), [3]);

        Assert.Equal([1], await blobs.GetAsync("u/c/w1/1"));
        await blobs.DeleteAsync("u/c/w1/1");
        Assert.Null(await blobs.GetAsync("u/c/w1/1"));

        await blobs.DeleteByPrefixAsync(CanvasKeys.BlobPrefix("u", "c"));
        Assert.Equal(["u/cc/w1/1"], blobs.Keys);
    }

    [Fact]
    public async Task Index_AddsRenamesRemoves_AndCapsPerUser()
    {
        var index = Cluster.GrainFactory.GetGrain<ICanvasIndexGrain>("cg-index");

        var first = (await index.AddAsync("One"))!;
        Assert.False(string.IsNullOrEmpty(first.Id));
        Assert.NotEqual(default, first.Created);
        Assert.True(await index.RenameAsync(first.Id, "Uno"));
        Assert.False(await index.RenameAsync("nope", "x"));
        Assert.Equal("Uno", (await index.GetAsync(first.Id))!.Title);
        Assert.Null(await index.GetAsync("nope"));

        for (var i = 1; i < CanvasLimits.MaxCanvasesPerUser; i++)
        {
            Assert.NotNull(await index.AddAsync($"c{i}"));
        }

        Assert.Null(await index.AddAsync("over the cap"));
        Assert.Equal(CanvasLimits.MaxCanvasesPerUser, (await index.ListAsync()).Count);

        Assert.True(await index.RemoveAsync(first.Id));
        Assert.False(await index.RemoveAsync(first.Id));
        Assert.NotNull(await index.AddAsync("room again"));
    }

    [Fact]
    public async Task Times_Add_Stamps_Created_And_Updated_ContentMovesUpdated_TitleMoveAndTagsDoNot()
    {
        var grain = Canvas("cg-times", "c1");
        await grain.CreateAsync("Board");
        var added = (await grain.AddWidgetAsync(Widget("w1"))).Widget!;
        Assert.NotEqual(default, added.CreatedUtc);
        Assert.Equal(added.CreatedUtc, added.ContentWhenUtc);

        Fixture.AdvanceClock(TimeSpan.FromMinutes(5));
        await grain.UpdateWidgetAsync("w1", new CanvasWidgetUpdate { Title = "renamed" });
        await grain.MoveWidgetAsync("w1", new CanvasPlacement { X = 1 });
        await grain.SetWidgetTagsAsync("w1", ["ops"], byOwner: false);
        var untouched = (await grain.GetAsync()).Widgets.Single();
        Assert.Equal(added.ContentWhenUtc, untouched.ContentWhenUtc);

        await grain.UpdateWidgetAsync("w1", new CanvasWidgetUpdate { ContentBlobKey = CanvasKeys.BlobKey("u", "c", "w1", 2), ContentBytes = 11 });
        var updated = (await grain.GetAsync()).Widgets.Single();
        Assert.Equal(added.CreatedUtc, updated.CreatedUtc);
        Assert.True(updated.ContentWhenUtc > added.ContentWhenUtc);
    }

    [Fact]
    public async Task SetTags_Sets_Clears_NotFound_AndMovesTheRev()
    {
        var grain = Canvas("cg-tags", "c1");
        await grain.CreateAsync("Board");
        await grain.AddWidgetAsync(Widget("w1"));
        var before = (await grain.GetAsync()).Rev;

        var set = await grain.SetWidgetTagsAsync("w1", ["ops", "ci"], byOwner: false);

        Assert.Equal(CanvasWriteStatus.Ok, set.Status);
        Assert.Equal(["ops", "ci"], (await grain.GetAsync()).Widgets.Single().Tags);
        Assert.True(set.CanvasRev > before);

        Assert.Equal(CanvasWriteStatus.Ok, (await grain.SetWidgetTagsAsync("w1", [], byOwner: false)).Status);
        Assert.Empty((await grain.GetAsync()).Widgets.Single().Tags);
        Assert.Equal(CanvasWriteStatus.NotFound, (await grain.SetWidgetTagsAsync("nope", ["x"], byOwner: true)).Status);
    }

    [Fact]
    public async Task OwnerSet_Locks_Agents_Out_Until_TheOwnerClearsEveryTag()
    {
        var grain = Canvas("cg-tags-owner", "c1");
        await grain.CreateAsync("Board");
        await grain.AddWidgetAsync(Widget("w1"));

        await grain.SetWidgetTagsAsync("w1", ["agent"], byOwner: false);
        Assert.Equal(CanvasWriteStatus.Ok, (await grain.SetWidgetTagsAsync("w1", ["mine"], byOwner: true)).Status);
        Assert.True((await grain.GetAsync()).Widgets.Single().TagsOwnerSet);

        var refused = await grain.SetWidgetTagsAsync("w1", ["agent"], byOwner: false);
        Assert.Equal(CanvasWriteStatus.TagsLocked, refused.Status);
        Assert.Equal(["mine"], (await grain.GetAsync()).Widgets.Single().Tags);

        await grain.SetWidgetTagsAsync("w1", [], byOwner: true);
        Assert.False((await grain.GetAsync()).Widgets.Single().TagsOwnerSet);
        Assert.Equal(CanvasWriteStatus.Ok, (await grain.SetWidgetTagsAsync("w1", ["agent"], byOwner: false)).Status);
    }

    [Fact]
    public async Task Index_SurvivesReactivation_AndIsPerUser()
    {
        var index = Cluster.GrainFactory.GetGrain<ICanvasIndexGrain>("cg-index-persist");
        var entry = (await index.AddAsync("Kept"))!;

        await index.AsReference<IGrainManagementExtension>().DeactivateOnIdle();

        var again = Assert.Single(await Cluster.GrainFactory.GetGrain<ICanvasIndexGrain>("cg-index-persist").ListAsync());
        Assert.Equal((entry.Id, "Kept", entry.Created), (again.Id, again.Title, again.Created));
        Assert.Empty(await Cluster.GrainFactory.GetGrain<ICanvasIndexGrain>("cg-index-other").ListAsync());
    }
}
