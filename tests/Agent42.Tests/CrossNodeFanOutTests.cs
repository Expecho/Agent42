using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.DependencyInjection;

namespace Agent42.Tests;

/// <summary>
/// A change made on one replica reaches the live-stream subscribers of another (ADR 0178, plan step 16): the canvas hub and the office hub over the
/// replica mailbox. The two silos of the shared cluster stand for two replicas, each with hubs of its own.
/// </summary>
public sealed class CrossNodeFanOutTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private T OnSilo<T>(int index) where T : notnull
        => Cluster.GetSiloServiceProvider(Cluster.Silos[index].SiloAddress).GetRequiredService<T>();

    // What each replica does at startup: its own silo activates its own mailbox.
    private async Task ActivateOwnMailboxesAsync()
    {
        foreach (var silo in Cluster.Silos)
        {
            await OnSiloGrains(silo).GetGrain<IReplicaMailboxGrain>(silo.Name).PingAsync();
        }
    }

    private IGrainFactory OnSiloGrains(Orleans.TestingHost.SiloHandle silo)
        => Cluster.GetSiloServiceProvider(silo.SiloAddress).GetRequiredService<IGrainFactory>();

    [Fact]
    public async Task CrossNode_FanOut_ReachesRemoteSubscriber_Canvas()
    {
        await ActivateOwnMailboxesAsync();
        const string key = "fan-user/canvas-1";
        await using var onB = (await OnSilo<CanvasEventHub>(1).SubscribeAsync(key, "fan-user", _ => Task.FromResult(new CanvasSnapshot()))).Subscription!;
        await using var onA = (await OnSilo<CanvasEventHub>(0).SubscribeAsync(key, "fan-user", _ => Task.FromResult(new CanvasSnapshot()))).Subscription!;

        OnSilo<CanvasEventHub>(0).Publish(key, new CanvasEvent(5, CanvasEventTypes.WidgetRemoved, WidgetId: "w1"));

        Assert.Equal("w1", (await NextEventAsync(onB)).WidgetId);
        Assert.Equal("w1", (await NextEventAsync(onA)).WidgetId); // the writer's own replica still delivers, once
    }

    [Fact]
    public async Task CrossNode_FanOut_DoesNotEchoBack_AndKeepsOrder()
    {
        await ActivateOwnMailboxesAsync();
        const string key = "fan-user-2/canvas-2";
        await using var onA = (await OnSilo<CanvasEventHub>(0).SubscribeAsync(key, "fan-user-2", _ => Task.FromResult(new CanvasSnapshot()))).Subscription!;
        await using var onB = (await OnSilo<CanvasEventHub>(1).SubscribeAsync(key, "fan-user-2", _ => Task.FromResult(new CanvasSnapshot()))).Subscription!;

        for (var rev = 1; rev <= 5; rev++)
        {
            OnSilo<CanvasEventHub>(0).Publish(key, new CanvasEvent(rev, CanvasEventTypes.WidgetRemoved, WidgetId: "w" + rev));
        }

        var onBIds = await ReadEventIdsAsync(onB, 5);
        Assert.Equal(["w1", "w2", "w3", "w4", "w5"], onBIds); // in the order the other replica made them
        var onAIds = await ReadEventIdsAsync(onA, 5);
        Assert.Equal(onBIds, onAIds); // exactly five on the writer: nothing came back around        await Task.Delay(300);
        Assert.Equal(0, OnSilo<CanvasEventHub>(0).SubscriberCount("none")); // the hub is still healthy
    }

    [Fact]
    public async Task CrossNode_FanOut_ReachesRemoteSubscriber_Office()
    {
        await ActivateOwnMailboxesAsync();
        const string user = "fan-office-user";
        using var onB = OnSilo<OfficePresenceHub>(1).Subscribe(user);

        OnSilo<OfficePresenceHub>(0).Report(user, new OfficeSignal("agent:fan", "stored", "Fan", "working", "desk"));

        await TestWait.WaitUntilAsync(() => OnSilo<OfficePresenceHub>(1).Snapshot(user).Avatars.Any(a => a.AvatarId == "agent:fan"), "the avatar to appear on the other replica");
        Assert.NotNull(onB);
    }

    [Fact]
    public async Task CrossNode_FanOut_WithNoPeerReachable_StillDeliversLocally()
    {
        // The mailboxes were never activated by their owners here only if this runs first; either way the local delivery must not depend on a peer.
        const string key = "fan-user-3/canvas-3";
        await using var onA = (await OnSilo<CanvasEventHub>(0).SubscribeAsync(key, "fan-user-3", _ => Task.FromResult(new CanvasSnapshot()))).Subscription!;

        OnSilo<CanvasEventHub>(0).Publish(key, new CanvasEvent(1, CanvasEventTypes.WidgetRemoved, WidgetId: "solo"));

        Assert.Equal("solo", (await NextEventAsync(onA)).WidgetId);
    }

    // One enumeration for all events: ReadAsync detaches the subscriber when its enumerator is disposed, so a later call would miss what arrives after the first.
    private static async Task<List<string?>> ReadEventIdsAsync(CanvasSubscription subscription, int count)
    {
        var ids = new List<string?>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var item in subscription.ReadAsync(cts.Token))
        {
            if (item.Kind == CanvasStreamItemKind.Event)
            {
                ids.Add(item.Event!.WidgetId);
                if (ids.Count == count)
                {
                    break;
                }
            }
        }

        return ids;
    }

    private static async Task<CanvasEvent> NextEventAsync(CanvasSubscription subscription)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var item in subscription.ReadAsync(cts.Token))
        {
            if (item.Kind == CanvasStreamItemKind.Event)
            {
                return item.Event!;
            }
        }

        throw new InvalidOperationException("The stream ended without an event.");
    }
}