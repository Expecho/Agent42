using Agent42.Agents;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>AC13: the live-stream hub is subscribe-first exactly-once, bounded, capped and detaches on cancel.</summary>
public sealed class CanvasEventHubTests
{
    private const string Canvas = "u/c1";

    private static CanvasEvent Added(int rev) => new(rev, CanvasEventTypes.WidgetAdded, new CanvasWidgetRecord { Id = "w" + rev });

    private static Func<CancellationToken, Task<CanvasSnapshot>> Snapshot(int rev)
        => _ => Task.FromResult(new CanvasSnapshot { Exists = true, Rev = rev });

    private static async Task<List<CanvasStreamItem>> ReadAllAsync(CanvasSubscription subscription)
    {
        var items = new List<CanvasStreamItem>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var item in subscription.ReadAsync(timeout.Token))
        {
            items.Add(item);
        }

        return items;
    }

    [Fact]
    public async Task EventPublishedWhileTheSnapshotIsBeingTaken_IsDeliveredOnceOrNotAtAll()
    {
        var hub = new CanvasEventHub();
        var snapshotStarted = new TaskCompletionSource();
        var release = new TaskCompletionSource();

        var pending = hub.SubscribeAsync(Canvas, "u", async _ =>
        {
            snapshotStarted.SetResult();
            await release.Task;
            return new CanvasSnapshot { Exists = true, Rev = 5 };
        });
        await snapshotStarted.Task;

        // Rev 5 is already inside the snapshot, rev 6 is not; both arrive after the subscriber was registered.
        hub.Publish(Canvas, Added(5));
        hub.Publish(Canvas, Added(6));
        release.SetResult();
        var result = await pending;
        hub.Publish(Canvas, Added(7));
        hub.Publish(Canvas, new CanvasEvent(8, CanvasEventTypes.CanvasDeleted));

        Assert.True(result.Ok);
        var items = await ReadAllAsync(result.Subscription!);
        Assert.Equal(CanvasStreamItemKind.Snapshot, items[0].Kind);
        Assert.Equal(5, items[0].Snapshot!.Rev);
        Assert.Equal([6, 7, 8], items.Skip(1).Select(i => i.Event!.Rev));
    }

    [Fact]
    public async Task Events_ArriveInPublishOrder_WithTheirPayload()
    {
        var hub = new CanvasEventHub();
        var result = await hub.SubscribeAsync(Canvas, "u", Snapshot(0));
        hub.Publish(Canvas, Added(1));
        hub.Publish(Canvas, new CanvasEvent(2, CanvasEventTypes.WidgetRemoved, WidgetId: "w1"));
        hub.Publish(Canvas, new CanvasEvent(3, CanvasEventTypes.CanvasRenamed, Title: "New"));
        hub.Publish(Canvas, new CanvasEvent(4, CanvasEventTypes.CanvasDeleted));

        var items = await ReadAllAsync(result.Subscription!);

        Assert.Equal(
            [CanvasEventTypes.WidgetAdded, CanvasEventTypes.WidgetRemoved, CanvasEventTypes.CanvasRenamed, CanvasEventTypes.CanvasDeleted],
            items.Skip(1).Select(i => i.Event!.Type));
        Assert.Equal("w1", items[2].Event!.WidgetId);
        Assert.Equal("New", items[3].Event!.Title);
        Assert.Equal(0, hub.SubscriberCount(Canvas));
    }

    [Fact]
    public async Task EventsAreScopedToTheirCanvas()
    {
        var hub = new CanvasEventHub();
        var mine = await hub.SubscribeAsync(Canvas, "u", Snapshot(0));
        var other = await hub.SubscribeAsync("u/c2", "u", Snapshot(0));

        hub.Publish("u/c2", Added(1));
        hub.Publish(Canvas, new CanvasEvent(1, CanvasEventTypes.CanvasDeleted));
        hub.Publish("u/c2", new CanvasEvent(2, CanvasEventTypes.CanvasDeleted));

        Assert.Single((await ReadAllAsync(mine.Subscription!)).Skip(1));
        Assert.Equal(2, (await ReadAllAsync(other.Subscription!)).Skip(1).Count());
    }

    [Fact]
    public async Task SlowSubscriber_IsBoundedAndToldToResnapshot_WhileAFastOneKeepsEverything()
    {
        var hub = new CanvasEventHub(new CanvasEventHubLimits(QueueDepth: 3));
        var slow = (await hub.SubscribeAsync(Canvas, "slow", Snapshot(0))).Subscription!;
        var fast = (await hub.SubscribeAsync(Canvas, "fast", Snapshot(0))).Subscription!;
        var fastItems = new System.Collections.Concurrent.ConcurrentQueue<CanvasStreamItem>();
        var fastReader = Task.Run(async () =>
        {
            await foreach (var item in fast.ReadAsync())
            {
                fastItems.Enqueue(item);
            }
        });

        // The fast reader may lag a little too, so publish in step with it; the slow one never reads.
        for (var rev = 1; rev <= 6; rev++)
        {
            hub.Publish(Canvas, Added(rev));
            await TestWait.WaitUntilAsync(() => fastItems.Count == rev + 1, "the fast reader");
        }

        Assert.True(slow.Overflowed);
        Assert.False(fast.Overflowed);
        Assert.Equal(1, hub.SubscriberCount(Canvas));
        var slowItems = await ReadAllAsync(slow);
        Assert.Equal([1, 2, 3], slowItems.Where(i => i.Kind == CanvasStreamItemKind.Event).Select(i => i.Event!.Rev));
        Assert.Equal(CanvasStreamItemKind.Resnapshot, slowItems[^1].Kind);

        hub.Publish(Canvas, new CanvasEvent(7, CanvasEventTypes.CanvasDeleted));
        await fastReader.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7], fastItems.Skip(1).Select(i => i.Event!.Rev));
    }

    [Fact]
    public async Task Cancelling_Detaches_EvenWhenNobodyReads()
    {
        var hub = new CanvasEventHub();
        using var cts = new CancellationTokenSource();
        var result = await hub.SubscribeAsync(Canvas, "u", Snapshot(0), cts.Token);
        Assert.Equal(1, hub.SubscriberCount(Canvas));
        Assert.Equal(1, hub.SubscriberCountForUser("u"));

        await cts.CancelAsync();

        Assert.Equal(0, hub.SubscriberCount(Canvas));
        Assert.Equal(0, hub.SubscriberCountForUser("u"));
        Assert.NotNull(result.Subscription);
    }

    [Fact]
    public async Task CancellingTheReader_ThrowsAndDetaches()
    {
        var hub = new CanvasEventHub();
        var subscription = (await hub.SubscribeAsync(Canvas, "u", Snapshot(0))).Subscription!;
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var item in subscription.ReadAsync(cts.Token))
            {
                if (item.Kind == CanvasStreamItemKind.Snapshot)
                {
                    await cts.CancelAsync();
                }
            }
        });

        Assert.Equal(0, hub.SubscriberCount(Canvas));
        Assert.Equal(0, hub.SubscriberCountForUser("u"));
    }

    [Fact]
    public async Task Dispose_Detaches_AndFreesTheCap()
    {
        var hub = new CanvasEventHub(new CanvasEventHubLimits(PerCanvas: 1));
        var first = await hub.SubscribeAsync(Canvas, "u", Snapshot(0));
        Assert.Equal(CanvasSubscribeStatus.CanvasLimit, (await hub.SubscribeAsync(Canvas, "v", Snapshot(0))).Status);

        await first.Subscription!.DisposeAsync();
        await first.Subscription.DisposeAsync();

        Assert.True((await hub.SubscribeAsync(Canvas, "v", Snapshot(0))).Ok);
    }

    [Fact]
    public async Task PerCanvasCap_RefusesWithoutAttaching()
    {
        var hub = new CanvasEventHub(new CanvasEventHubLimits(PerCanvas: 2));
        Assert.True((await hub.SubscribeAsync(Canvas, "a", Snapshot(0))).Ok);
        Assert.True((await hub.SubscribeAsync(Canvas, "b", Snapshot(0))).Ok);

        var refused = await hub.SubscribeAsync(Canvas, "c", Snapshot(0));

        Assert.Equal(CanvasSubscribeStatus.CanvasLimit, refused.Status);
        Assert.Null(refused.Subscription);
        Assert.Equal(2, hub.SubscriberCount(Canvas));
        Assert.Equal(0, hub.SubscriberCountForUser("c"));
        Assert.True((await hub.SubscribeAsync("u/c2", "c", Snapshot(0))).Ok);
    }

    [Fact]
    public async Task PerUserCap_CountsAcrossCanvases()
    {
        var hub = new CanvasEventHub(new CanvasEventHubLimits(PerUser: 2));
        Assert.True((await hub.SubscribeAsync("u/a", "me", Snapshot(0))).Ok);
        Assert.True((await hub.SubscribeAsync("u/b", "me", Snapshot(0))).Ok);

        var refused = await hub.SubscribeAsync("u/c", "me", Snapshot(0));

        Assert.Equal(CanvasSubscribeStatus.UserLimit, refused.Status);
        Assert.Equal(0, hub.SubscriberCount("u/c"));
        Assert.True((await hub.SubscribeAsync("u/c", "someone-else", Snapshot(0))).Ok);
    }

    [Fact]
    public async Task ThrowingSnapshotProvider_DetachesAndRethrows()
    {
        var hub = new CanvasEventHub();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => hub.SubscribeAsync(Canvas, "u", _ => throw new InvalidOperationException("boom")));

        Assert.Equal(0, hub.SubscriberCount(Canvas));
        Assert.Equal(0, hub.SubscriberCountForUser("u"));
    }

    [Fact]
    public void DefaultLimits_AreTheCanvasLimits()
    {
        var limits = new CanvasEventHubLimits();

        Assert.Equal(CanvasLimits.MaxSseSubscribersPerCanvas, limits.PerCanvas);
        Assert.Equal(CanvasLimits.MaxSseSubscribersPerUser, limits.PerUser);
        Assert.Equal(CanvasLimits.MaxSseQueueDepth, limits.QueueDepth);
    }
}
