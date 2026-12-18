using System.Net;
using System.Text;
using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans.Storage;

namespace Agent42.Tests;

/// <summary>
/// Widget history and undo (ADR 0166 amendment, plan 3 item C, AC5). Real grains and the real service. Part one drives the service
/// with a blob wrapper that can observe or fail deletes (prune order, orphans, quota accounting, restore); part two goes through the
/// owner routes on the API fixture (shapes, nosniff, other users).
/// </summary>
public sealed class CanvasHistoryTests(CanvasMcpFixture fixture) : SharedClusterTests<CanvasMcpFixture>(fixture)
{
    private const string IdHeader = "X-MS-CLIENT-PRINCIPAL-ID";

    private static readonly CanvasAuthor Owner = new("owner", "Owner", CanvasAuthorKind.Owner);

    // A real 1x1 PNG, and a minimal GIF.
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/q842iQAAAABJRU5ErkJggg==");

    private static byte[] Gif => Encoding.ASCII.GetBytes("GIF89a\x01\0\x01\0\0\0\0;");

    private sealed class HookBlobs : ICanvasBlobs
    {
        public InMemoryCanvasBlobs Inner { get; } = new();

        public bool FailDelete { get; set; }

        public Func<string, Task>? OnDelete { get; set; }

        public List<string> Deleted { get; } = [];

        public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default) => Inner.GetAsync(key, cancellationToken);

        public Task PutAsync(string key, byte[] content, CancellationToken cancellationToken = default) => Inner.PutAsync(key, content, cancellationToken);

        public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            if (OnDelete is not null)
            {
                await OnDelete(key);
            }

            if (FailDelete)
            {
                throw new IOException("blob store down");
            }

            Deleted.Add(key);
            await Inner.DeleteAsync(key, cancellationToken);
        }

        public Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default) => Inner.DeleteByPrefixAsync(prefix, cancellationToken);
    }

    private sealed record Harness(string User, CanvasService Service, HookBlobs Blobs, IGrainFactory Factory)
    {
        public ICanvasIndexGrain Index => Factory.GetGrain<ICanvasIndexGrain>(User);

        public async Task<string> NewCanvasAsync() => (await Service.CreateCanvasAsync(User, Owner, "Board")).Data!.Id;

        public ICanvasGrain Grain(string canvas) => Factory.GetGrain<ICanvasGrain>(CanvasKeys.GrainKey(User, canvas));

        public async Task<string> AddAsync(string canvas, string content, CanvasAuthor? author = null, string kind = "markdown")
        {
            var added = await Service.AddWidgetAsync(User, author ?? Owner, canvas, kind, "w", content);
            Assert.True(added.Ok, added.Message);
            return added.Data!.Widget!.Id;
        }

        public async Task<CanvasResult<CanvasChange>> UpdateAsync(string canvas, string widget, string content, CanvasAuthor? author = null)
            => await Service.UpdateWidgetAsync(User, author ?? Owner, canvas, widget, null, content);

        public async Task<CanvasWidgetRecord> WidgetAsync(string canvas, string widget)
            => (await Grain(canvas).GetAsync()).Widgets.Single(w => w.Id == widget);

        public async Task<IReadOnlyList<CanvasRevisionInfo>> HistoryAsync(string canvas, string widget)
            => (await Service.ListHistoryAsync(User, Owner, canvas, widget)).Data!;

        public async Task<long> StoredBytesAsync(string canvas)
            => (await Grain(canvas).GetAsync()).Widgets.Sum(w => w.StoredBytes());

        public async Task<CanvasAuthor> NewAgentAsync(string name)
        {
            var saved = await Factory.GetGrain<ICanvasAgentRegistryGrain>(User).MintAsync(new CanvasAgentSpec { Name = name, AllCanvases = true });
            return new CanvasAuthor(saved.Agent!.Id, name, CanvasAuthorKind.Agent);
        }
    }

    private Harness NewHarness(long? userByteCap = null)
    {
        var blobs = new HookBlobs();
        var service = new CanvasService(
            new CanvasGrains(Cluster.GrainFactory), blobs, new CanvasEventHub(), new CanvasWriteLimiter(),
            NullLogger<CanvasService>.Instance, new CanvasUserWriteBudget(), userByteCap);
        return new Harness("ch-" + Guid.NewGuid().ToString("N"), service, blobs, Cluster.GrainFactory);
    }

    // ---- the bound and the prune order ----

    [Fact]
    public async Task Update_KeepsAtMostNRevisions_PrunesTheOldestManifestFirstThenTheBlob()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var widget = await h.AddAsync(canvas, "v1");
        var manifestStillNamedTheBlob = new List<string>();
        h.Blobs.OnDelete = async key =>
        {
            var w = await h.WidgetAsync(canvas, widget);
            if (w.Revisions.Any(r => r.ContentBlobKey == key) || w.ContentBlobKey == key)
            {
                manifestStillNamedTheBlob.Add(key);
            }
        };

        for (var i = 2; i <= 13; i++)
        {
            Assert.True((await h.UpdateAsync(canvas, widget, "v" + i)).Ok);
        }

        var history = await h.HistoryAsync(canvas, widget);
        Assert.Equal(CanvasLimits.MaxRevisionsPerWidget - 1, history.Count);
        Assert.Equal(Enumerable.Range(4, 9).Reverse(), history.Select(r => r.Rev));
        // Revisions 1 to 3 were pruned: their blobs are deleted, and by then the manifest no longer named them.
        Assert.Equal(
            new[] { 1, 2, 3 }.Select(r => CanvasKeys.BlobKey(h.User, canvas, widget, r)).Order(StringComparer.Ordinal),
            h.Blobs.Deleted.Order(StringComparer.Ordinal));
        Assert.Empty(manifestStillNamedTheBlob);
        Assert.Equal(CanvasLimits.MaxRevisionsPerWidget, h.Blobs.Inner.Keys.Count);
        Assert.Equal("v13", (await h.Service.ReadWidgetContentAsync(h.User, Owner, canvas, widget)).Data!.Content);
    }

    [Fact]
    public async Task AFailedDeleteOfAPrunedBlob_IsAToleratedOrphan_AndTheManifestStaysBounded()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var widget = await h.AddAsync(canvas, "v1");
        h.Blobs.FailDelete = true;

        for (var i = 2; i <= 13; i++)
        {
            Assert.True((await h.UpdateAsync(canvas, widget, "v" + i)).Ok);
        }

        Assert.Equal(CanvasLimits.MaxRevisionsPerWidget - 1, (await h.HistoryAsync(canvas, widget)).Count);
        Assert.Equal(13, h.Blobs.Inner.Keys.Count);
        // The orphans are unreachable through history and still counted nowhere: the counter follows the manifest.
        Assert.Equal(await h.Service.ReconcileBytesAsync(h.User), await h.Index.GetTotalBytesAsync());
    }

    [Fact]
    public async Task ATitleOnlyUpdate_AddsNoRevision()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var widget = await h.AddAsync(canvas, "v1");

        Assert.True((await h.Service.UpdateWidgetAsync(h.User, Owner, canvas, widget, "renamed", null)).Ok);

        Assert.Empty(await h.HistoryAsync(canvas, widget));
    }

    // ---- restore ----

    [Fact]
    public async Task Restore_IsANewOwnerWrite_ThatKeepsTheContentItReplaced()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var scout = await h.NewAgentAsync("Scout");
        var widget = await h.AddAsync(canvas, "first", scout);
        Assert.True((await h.UpdateAsync(canvas, widget, "second", scout)).Ok);
        var history = await h.HistoryAsync(canvas, widget);
        var only = Assert.Single(history);
        Assert.Equal((1, "Scout", "Agent"), (only.Rev, only.AuthorName, only.AuthorKind));

        var restored = await h.Service.RestoreRevisionAsync(h.User, Owner, canvas, widget, 1);

        Assert.True(restored.Ok, restored.Message);
        var current = restored.Data!.Widget!;
        // A new revision, not a rewind: rev 3 now carries the old text, written by the owner.
        Assert.Equal(3, current.Rev);
        Assert.Equal(("Owner", "Owner"), (current.AuthorName, current.AuthorKind));
        Assert.Equal("first", (await h.Service.ReadWidgetContentAsync(h.User, Owner, canvas, widget)).Data!.Content);
        // The restored revision stays in history, and so does the content it replaced (with its own author).
        var after = await h.HistoryAsync(canvas, widget);
        Assert.Equal([2, 1], after.Select(r => r.Rev));
        Assert.All(after, r => Assert.Equal("Agent", r.AuthorKind));
        Assert.Equal(await h.Service.ReconcileBytesAsync(h.User), await h.Index.GetTotalBytesAsync());
        // The owner took the widget over: the agent that wrote it no longer may change it (D9).
        Assert.Equal(CanvasOutcome.Forbidden, (await h.UpdateAsync(canvas, widget, "again", scout)).Status);
    }

    [Fact]
    public async Task Restore_ClearsTheStoredActor_BecauseTheOwnerBecomesTheAuthor()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var scout = await h.NewAgentAsync("Scout");
        var widget = await h.AddAsync(canvas, "first", scout with { Actor = "planner" });
        Assert.True((await h.UpdateAsync(canvas, widget, "second", scout)).Ok);
        Assert.Equal("planner", (await h.WidgetAsync(canvas, widget)).Actor);

        Assert.True((await h.Service.RestoreRevisionAsync(h.User, Owner, canvas, widget, 1)).Ok);

        Assert.Equal("", (await h.WidgetAsync(canvas, widget)).Actor);
    }

    [Fact]
    public async Task Restore_OfAChecklist_BringsTheEarlierListBack()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        const string first = "{\"items\":[{\"text\":\"Run tests\",\"state\":\"doing\"}]}";
        const string second = "{\"items\":[{\"text\":\"Run tests\",\"state\":\"done\"}],\"progress\":1}";
        var widget = await h.AddAsync(canvas, first, kind: "checklist");
        Assert.True((await h.UpdateAsync(canvas, widget, second)).Ok);

        var restored = await h.Service.RestoreRevisionAsync(h.User, Owner, canvas, widget, 1);

        Assert.True(restored.Ok, restored.Message);
        Assert.Equal(first, (await h.Service.ReadWidgetContentAsync(h.User, Owner, canvas, widget)).Data!.Content);
    }

    // ---- the log kind keeps no history (ADR 0166 amendment) ----

    [Fact]
    public async Task ALog_UpdatedManyTimes_KeepsNoRevisionsAndExactlyOneBlob()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var widget = await h.AddAsync(canvas, "v1", kind: "log");

        for (var i = 2; i <= 12; i++)
        {
            Assert.True((await h.UpdateAsync(canvas, widget, "v" + i)).Ok);
        }

        var record = await h.WidgetAsync(canvas, widget);
        Assert.Empty(record.Revisions);
        Assert.Empty(await h.HistoryAsync(canvas, widget));
        Assert.Equal(record.ContentBytes, record.StoredBytes());
        // The assertion that catches the leak: every superseded blob was orphaned and deleted, one blob stays.
        Assert.Equal([record.ContentBlobKey], h.Blobs.Inner.Keys);
        Assert.Equal("v12", (await h.Service.ReadWidgetContentAsync(h.User, Owner, canvas, widget)).Data!.Content);
        Assert.Equal(await h.Service.ReconcileBytesAsync(h.User), await h.Index.GetTotalBytesAsync());
        Assert.Equal(CanvasOutcome.NotFound, (await h.Service.RestoreRevisionAsync(h.User, Owner, canvas, widget, 1)).Status);
    }

    [Fact]
    public async Task ALog_NormalizesLineEndings_BeforeCountingAndStoring()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        // A 500-character line with a CRLF is fine: the CR never counts toward the line cap.
        var line = new string('x', CanvasLimits.MaxLogLineChars);
        var widget = await h.AddAsync(canvas, line + "\r\nsecond\rthird", kind: "log");

        Assert.Equal(line + "\nsecond\nthird", (await h.Service.ReadWidgetContentAsync(h.User, Owner, canvas, widget)).Data!.Content);
        var updated = await h.UpdateAsync(canvas, widget, "a\r\nb");
        Assert.True(updated.Ok, updated.Message);
        Assert.Equal("a\nb", (await h.Service.ReadWidgetContentAsync(h.User, Owner, canvas, widget)).Data!.Content);
        Assert.Equal(3, (await h.WidgetAsync(canvas, widget)).ContentBytes);
    }

    [Fact]
    public async Task ALog_OverACap_IsRefusedAndChangesNothing()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var widget = await h.AddAsync(canvas, "keep", kind: "log");

        var refused = await h.UpdateAsync(canvas, widget, string.Join('\n', Enumerable.Repeat("x", CanvasLimits.MaxLogLines + 1)));

        Assert.Equal(CanvasOutcome.Invalid, refused.Status);
        Assert.Equal("keep", (await h.Service.ReadWidgetContentAsync(h.User, Owner, canvas, widget)).Data!.Content);
        Assert.Single(h.Blobs.Inner.Keys);
    }

    [Fact]
    public async Task Restore_RevalidatesTheContent_AndRefusesAnUnknownOrMissingRevision()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var widget = await h.AddAsync(canvas, "{\"type\":\"bar\",\"data\":{\"labels\":[\"a\"],\"datasets\":[{\"data\":[1]}]}}", kind: "chart");
        Assert.True((await h.UpdateAsync(canvas, widget, "{\"type\":\"bar\",\"data\":{\"labels\":[\"b\"],\"datasets\":[{\"data\":[2]}]}}")).Ok);

        Assert.Equal(CanvasOutcome.NotFound, (await h.Service.RestoreRevisionAsync(h.User, Owner, canvas, widget, 99)).Status);

        // A retained blob that no longer validates for the widget's kind is refused, not written.
        await h.Blobs.PutAsync(CanvasKeys.BlobKey(h.User, canvas, widget, 1), Encoding.UTF8.GetBytes("not json"));
        var invalid = await h.Service.RestoreRevisionAsync(h.User, Owner, canvas, widget, 1);
        Assert.Equal(CanvasOutcome.Invalid, invalid.Status);
        Assert.Equal(2, (await h.WidgetAsync(canvas, widget)).Rev);

        await h.Blobs.DeleteAsync(CanvasKeys.BlobKey(h.User, canvas, widget, 1));
        Assert.Equal(CanvasOutcome.NotFound, (await h.Service.RestoreRevisionAsync(h.User, Owner, canvas, widget, 1)).Status);
    }

    [Fact]
    public async Task Restore_ChecksTheUserQuotaLikeAnyWrite()
    {
        var h = NewHarness(userByteCap: 100_000);
        var canvas = await h.NewCanvasAsync();
        var widget = await h.AddAsync(canvas, new string('a', 40_000));
        Assert.True((await h.UpdateAsync(canvas, widget, new string('b', 10_000))).Ok);
        await h.AddAsync(canvas, new string('c', 40_000));
        Assert.Equal(90_000, await h.Index.GetTotalBytesAsync());

        var refused = await h.Service.RestoreRevisionAsync(h.User, Owner, canvas, widget, 1);

        Assert.Equal(CanvasOutcome.LimitReached, refused.Status);
        Assert.Equal(90_000, await h.Index.GetTotalBytesAsync());
        Assert.Equal(2, (await h.WidgetAsync(canvas, widget)).Rev);
    }

    [Fact]
    public async Task Restore_CountsTheMetric()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var widget = await h.AddAsync(canvas, "one");
        Assert.True((await h.UpdateAsync(canvas, widget, "two")).Ok);
        long restores = 0;
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == CanvasMetrics.HistoryRestoredName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref restores, value));
        listener.Start();

        Assert.True((await h.Service.RestoreRevisionAsync(h.User, Owner, canvas, widget, 1)).Ok);

        Assert.Equal(1, Interlocked.Read(ref restores));
    }

    // ---- quota accounting ----

    [Fact]
    public async Task TheCounter_CountsRevisions_FollowsPrunes_AndEqualsTheReconcile()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var widget = await h.AddAsync(canvas, new string('x', 1_000));
        Assert.Equal(1_000, await h.Index.GetTotalBytesAsync());

        Assert.True((await h.UpdateAsync(canvas, widget, new string('y', 1_000))).Ok);
        Assert.Equal(2_000, await h.Index.GetTotalBytesAsync());

        for (var i = 0; i < 15; i++)
        {
            Assert.True((await h.UpdateAsync(canvas, widget, new string((char)('a' + i), 1_000))).Ok);
        }

        // 10 contents of 1 KB are kept; the pruned ones were taken off the counter.
        Assert.Equal(10_000, await h.Index.GetTotalBytesAsync());
        Assert.Equal(10_000, await h.StoredBytesAsync(canvas));
        Assert.Equal(10_000, await h.Service.ReconcileBytesAsync(h.User));
    }

    [Fact]
    public async Task RemovingAWidget_OrDeletingTheCanvas_FreesEveryRevision()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var kept = await h.AddAsync(canvas, new string('k', 500));
        var removed = await h.AddAsync(canvas, new string('r', 1_000));
        for (var i = 0; i < 3; i++)
        {
            Assert.True((await h.UpdateAsync(canvas, removed, new string((char)('a' + i), 1_000))).Ok);
        }

        Assert.Equal(500 + 4_000, await h.Index.GetTotalBytesAsync());

        Assert.True((await h.Service.RemoveWidgetAsync(h.User, Owner, canvas, removed)).Ok);

        Assert.Equal(500, await h.Index.GetTotalBytesAsync());
        Assert.Equal(1, h.Blobs.Inner.Keys.Count);
        Assert.Equal(kept, (await h.Grain(canvas).GetAsync()).Widgets.Single().Id);

        var other = await h.AddAsync(canvas, "x");
        Assert.True((await h.UpdateAsync(canvas, other, "y")).Ok);
        Assert.True((await h.Service.DeleteCanvasAsync(h.User, Owner, canvas)).Ok);

        Assert.Equal(0, await h.Index.GetTotalBytesAsync());
        Assert.Empty(h.Blobs.Inner.Keys);
    }

    [Fact]
    public async Task ADriftedCounter_IsHealedByTheReconcile_SummingTheRetainedRevisionsToo()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var widget = await h.AddAsync(canvas, new string('x', 2_000));
        Assert.True((await h.UpdateAsync(canvas, widget, new string('y', 3_000))).Ok);
        await h.Index.SetTotalBytesAsync(0);

        Assert.Equal(5_000, await h.Service.ReconcileBytesAsync(h.User));
        Assert.Equal(5_000, await h.Index.GetTotalBytesAsync());
    }

    [Fact]
    public async Task HistoryYieldsToThePerCanvasByteCap_InsteadOfRefusingTheWrite()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var widgets = new List<string>();
        for (var w = 0; w < 7; w++)
        {
            widgets.Add(await h.AddAsync(canvas, new string((char)('a' + w), 60_000)));
        }

        // 7 widgets x 10 contents x 60 KB is 4.2 MB: over the 4 MB canvas cap, so some history has to go and no write is refused.
        for (var round = 1; round <= 9; round++)
        {
            foreach (var widget in widgets)
            {
                var update = await h.UpdateAsync(canvas, widget, new string((char)('A' + round), 60_000));
                Assert.True(update.Ok, update.Message);
            }
        }

        Assert.True(await h.StoredBytesAsync(canvas) <= CanvasLimits.MaxTotalBlobBytesPerCanvas);
        Assert.Equal(await h.StoredBytesAsync(canvas), await h.Service.ReconcileBytesAsync(h.User));
        foreach (var widget in widgets)
        {
            Assert.Equal(10, (await h.WidgetAsync(canvas, widget)).Rev);
        }
    }

    // ---- who can see it ----

    [Fact]
    public async Task AgentsAndChat_CannotReadOrRestoreHistory_AndTheMcpSurfaceHasNoHistoryTool()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var scout = await h.NewAgentAsync("Scout");
        var widget = await h.AddAsync(canvas, "one", scout);
        Assert.True((await h.UpdateAsync(canvas, widget, "two", scout)).Ok);
        var unknown = await h.Service.ListHistoryAsync(h.User, Owner, "no-such-canvas", widget);

        foreach (var who in new[] { scout, new CanvasAuthor(h.User, "Chat", CanvasAuthorKind.Chat) })
        {
            var list = await h.Service.ListHistoryAsync(h.User, who, canvas, widget);
            Assert.Equal((unknown.Status, unknown.Message), (list.Status, list.Message));
            Assert.Equal(CanvasOutcome.NotFound, (await h.Service.ReadRevisionContentAsync(h.User, who, canvas, widget, 1)).Status);
            Assert.Equal(CanvasOutcome.NotFound, (await h.Service.RestoreRevisionAsync(h.User, who, canvas, widget, 1)).Status);
        }

        Assert.Equal("two", (await h.Service.ReadWidgetContentAsync(h.User, Owner, canvas, widget)).Data!.Content);
        Assert.DoesNotContain(
            McpSurfaceScope.AllowedFor("/api/canvas-mcp"),
            t => t.Contains("history", StringComparison.OrdinalIgnoreCase) || t.Contains("restore", StringComparison.OrdinalIgnoreCase));
    }

    // ---- images ----

    [Fact]
    public async Task AnUploadedImageRevision_IsRetainedCounted_AndRestorable()
    {
        var h = NewHarness();
        var canvas = await h.NewCanvasAsync();
        var added = await h.Service.AddWidgetAsync(h.User, Owner, canvas, "image", "pic", null, imageBase64: Convert.ToBase64String(Png));
        var widget = added.Data!.Widget!.Id;
        var gif = Gif;
        Assert.True((await h.Service.UpdateWidgetAsync(h.User, Owner, canvas, widget, null, null, imageBase64: Convert.ToBase64String(gif))).Ok);

        var history = Assert.Single(await h.HistoryAsync(canvas, widget));
        Assert.Equal((1, Png.Length), (history.Rev, history.Bytes));
        Assert.Equal(CanvasOutcome.NotFound, (await h.Service.ReadRevisionContentAsync(h.User, Owner, canvas, widget, 1)).Status);
        Assert.Equal(Png.Length + gif.Length, await h.Index.GetTotalBytesAsync());

        var restored = await h.Service.RestoreRevisionAsync(h.User, Owner, canvas, widget, 1);

        Assert.True(restored.Ok, restored.Message);
        var image = (await h.Service.ReadWidgetImageAsync(h.User, Owner, canvas, widget)).Data!;
        Assert.Equal("image/png", image.ContentType);
        Assert.Equal(Png, image.Bytes);
        Assert.Equal(2 * Png.Length + gif.Length, await h.Index.GetTotalBytesAsync());
        Assert.Equal(await h.Service.ReconcileBytesAsync(h.User), await h.Index.GetTotalBytesAsync());
    }

    // ---- the grain item stays small ----

    [Fact]
    public void TheCanvasState_AtMaxWidgetsTimesMaxRevisions_StaysFarUnderTheCosmosItemLimit()
    {
        var serializer = Cluster.GetSiloServiceProvider(Cluster.Primary.SiloAddress).GetRequiredService<IGrainStorageSerializer>();
        var user = Guid.NewGuid().ToString();
        var canvas = Guid.NewGuid().ToString("N");
        var state = new CanvasState { Title = new string('t', 100), Created = DateTimeOffset.UtcNow, Rev = 999, LastWriteUtc = DateTimeOffset.UtcNow };
        for (var w = 0; w < CanvasLimits.MaxWidgetsPerCanvas; w++)
        {
            var id = Guid.NewGuid().ToString("N");
            var widget = new CanvasWidgetRecord
            {
                Id = id,
                Kind = "markdown",
                Title = new string('w', 100),
                AuthorId = Guid.NewGuid().ToString(),
                AuthorName = new string('n', 100),
                AuthorKind = "Agent",
                X = 1,
                Y = 2,
                W = 4,
                H = 3,
                Z = 5,
                Rev = 50,
                ContentBlobKey = CanvasKeys.BlobKey(user, canvas, id, 50) + ".img",
                ContentBytes = 64 * 1024,
                ContentWhenUtc = DateTimeOffset.UtcNow,
            };
            for (var r = 0; r < CanvasLimits.MaxRevisionsPerWidget - 1; r++)
            {
                widget.Revisions.Add(new CanvasRevisionRecord
                {
                    Rev = 41 + r,
                    ContentBlobKey = CanvasKeys.BlobKey(user, canvas, id, 41 + r) + ".img",
                    ContentBytes = 64 * 1024,
                    AuthorId = Guid.NewGuid().ToString(),
                    AuthorName = new string('n', 100),
                    AuthorKind = "Agent",
                    WhenUtc = DateTimeOffset.UtcNow,
                });
            }

            state.Widgets.Add(widget);
        }

        var json = serializer.Serialize(state).ToString();
        var withoutHistory = serializer.Serialize(new CanvasState { Widgets = [.. state.Widgets.Select(w => new CanvasWidgetRecord { Id = w.Id, Kind = w.Kind, Title = w.Title, AuthorId = w.AuthorId, AuthorName = w.AuthorName, AuthorKind = w.AuthorKind, ContentBlobKey = w.ContentBlobKey })] }).ToString();
        var perRevision = (json.Length - withoutHistory.Length) / (CanvasLimits.MaxWidgetsPerCanvas * (CanvasLimits.MaxRevisionsPerWidget - 1));

        // The worst case (every field at its limit) is under 1 MB: half the 2 MB item, with room for the widgets themselves.
        Assert.True(json.Length < 1024 * 1024, $"The serialised canvas was {json.Length} bytes.");
        Assert.True(perRevision < 550, $"A retained revision serialised to about {perRevision} bytes.");
        var restored = serializer.Deserialize<CanvasState>(new BinaryData(json));
        Assert.Equal(CanvasLimits.MaxRevisionsPerWidget - 1, restored.Widgets[0].Revisions.Count);
    }

    // ---- the owner API ----

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string uri, string user)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Add(IdHeader, user);
        return Fixture.Client.SendAsync(request);
    }

    private async Task<(string User, string Canvas, string Widget)> SeedApiAsync()
    {
        var user = "chapi-" + Guid.NewGuid().ToString("N");
        var author = new CanvasAuthor(user, "Owner", CanvasAuthorKind.Owner);
        var canvas = (await Fixture.Canvases.CreateCanvasAsync(user, author, "Board")).Data!.Id;
        var widget = (await Fixture.Canvases.AddWidgetAsync(user, author, canvas, "html", "page", "<p>one</p>")).Data!.Widget!.Id;
        Assert.True((await Fixture.Canvases.UpdateWidgetAsync(user, author, canvas, widget, null, "<p>two</p>")).Ok);
        return (user, canvas, widget);
    }

    [Fact]
    public async Task TheOwnerRoutes_ListContentAndRestore_WithoutBlobKeys_AndWithNosniff()
    {
        var (user, canvas, widget) = await SeedApiAsync();
        var route = $"/api/canvases/{canvas}/widgets/{widget}/history";

        var list = await SendAsync(HttpMethod.Get, route, user);
        var body = await list.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.DoesNotContain("blob", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(user, body, StringComparison.Ordinal);
        var row = Assert.Single(JsonDocument.Parse(body).RootElement.EnumerateArray());
        Assert.Equal(
            ["authorKind", "authorName", "bytes", "rev", "whenUtc"],
            row.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(("Owner", 1, "<p>one</p>".Length), (row.GetProperty("authorKind").GetString(), row.GetProperty("rev").GetInt32(), row.GetProperty("bytes").GetInt32()));

        var content = await SendAsync(HttpMethod.Get, route + "/1/content", user);
        Assert.Equal("<p>one</p>", await content.Content.ReadAsStringAsync());
        Assert.Equal("text/plain; charset=utf-8", content.Content.Headers.ContentType!.ToString());
        Assert.Equal("nosniff", Assert.Single(content.Headers.GetValues("X-Content-Type-Options")));

        var restore = await SendAsync(HttpMethod.Post, route + "/1/restore", user);
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);
        var change = JsonDocument.Parse(await restore.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(3, change.GetProperty("widget").GetProperty("rev").GetInt32());
        Assert.Equal("<p>one</p>", await (await SendAsync(HttpMethod.Get, $"/api/canvases/{canvas}/widgets/{widget}/content", user)).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task TheOwnerRoutes_AnswerNotFoundForAnotherUser_AndForAnUnknownRevision()
    {
        var (user, canvas, widget) = await SeedApiAsync();
        var route = $"/api/canvases/{canvas}/widgets/{widget}/history";

        foreach (var (method, uri) in new[] { (HttpMethod.Get, route), (HttpMethod.Get, route + "/1/content"), (HttpMethod.Post, route + "/1/restore") })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(method, uri, "chapi-intruder")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, route + "/9/content", user)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Post, route + "/9/restore", user)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/api/canvases/{canvas}/widgets/nope/history", user)).StatusCode);
    }

    [Fact]
    public async Task AnImageRevision_IsListedButHasNoTextContentRoute_AndRestoresThroughTheRoute()
    {
        var user = "chapi-" + Guid.NewGuid().ToString("N");
        var author = new CanvasAuthor(user, "Owner", CanvasAuthorKind.Owner);
        var canvas = (await Fixture.Canvases.CreateCanvasAsync(user, author, "Board")).Data!.Id;
        var widget = (await Fixture.Canvases.AddWidgetAsync(user, author, canvas, "image", "pic", null, imageBase64: Convert.ToBase64String(Png))).Data!.Widget!.Id;
        Assert.True((await Fixture.Canvases.UpdateWidgetAsync(user, author, canvas, widget, null, null, imageBase64: Convert.ToBase64String(Gif))).Ok);
        var route = $"/api/canvases/{canvas}/widgets/{widget}/history";

        Assert.Single(JsonDocument.Parse(await (await SendAsync(HttpMethod.Get, route, user)).Content.ReadAsStringAsync()).RootElement.EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, route + "/1/content", user)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, route + "/1/restore", user)).StatusCode);

        var image = await SendAsync(HttpMethod.Get, $"/api/canvases/{canvas}/widgets/{widget}/image", user);
        Assert.Equal("image/png", image.Content.Headers.ContentType!.MediaType);
    }
}
