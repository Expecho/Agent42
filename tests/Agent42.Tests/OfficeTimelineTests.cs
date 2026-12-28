using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>The stored office timeline (ADR 0184): what counts as a moment, what is kept, and how it is written.</summary>
public sealed class OfficeTimelineTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private DateTimeOffset Now => Cluster.GetSiloServiceProvider(Cluster.Primary.SiloAddress).GetRequiredService<TimeProvider>().GetUtcNow();

    // The grain's clock is the silo's, so a hand-moved one starts there.
    private ManualTimeProvider ClockAtNow()
    {
        var time = new ManualTimeProvider();
        time.Advance(Now - time.GetUtcNow());
        return time;
    }

    private IOfficeTimelineGrain Grain(string user) => Cluster.GrainFactory.GetGrain<IOfficeTimelineGrain>(user);

    private OfficeTimelineEntry Entry(string name, TimeSpan ago = default)
        => new(Now - ago, "agent:" + name, OfficeAvatarKinds.Stored, name, OfficeTimelineEvents.Started);

    private static OfficeSignal Signal(string state, string kind = OfficeAvatarKinds.Stored, string? label = null)
        => new("agent:a1", kind, "Scribe", state, OfficeStations.Desk, label, "/?c=c1");

    [Theory]
    [InlineData(null, "thinking", "stored", "started")]
    [InlineData("idle", "working", "session", "started")]
    [InlineData("idle", "away", "background", "started")]
    [InlineData("alert", "thinking", "stored", "started")]
    [InlineData("working", "thinking", "stored", null)]
    [InlineData("working", "waiting", "session", "waiting")]
    [InlineData("waiting", "working", "session", null)]
    [InlineData("waiting", "idle", "session", "finished")]
    [InlineData("thinking", "idle", "stored", "finished")]
    [InlineData("working", "done", "fleet", "finished")]
    [InlineData("working", "alert", "stored", "failed")]
    [InlineData(null, "idle", "session", null)]
    [InlineData("idle", "done", "session", null)]
    [InlineData("working", "working", "stored", null)]
    [InlineData(null, "working", "canvas", null)]
    [InlineData("working", "idle", "canvas-actor", null)]
    [InlineData("working", "waiting", "canvas", "waiting")]
    [InlineData(null, "working", "room", null)]
    [InlineData("working", "alert", "room", null)]
    [InlineData("waiting", "done", "fleet", null)]
    public void OnlyRealMoments_AreRecorded(string? before, string after, string kind, string? expected)
        => Assert.Equal(expected, OfficeTimelineRecorder.EventFor(before is null ? null : Signal(before, kind), Signal(after, kind)));

    // A fleet task's outcome comes from its root room closing: a failed or stopped planner has no agent to say it.
    [Theory]
    [InlineData("completed", "finished")]
    [InlineData("stopped", "finished")]
    [InlineData("failed", "failed")]
    [InlineData("interrupted", "failed")]
    public void AFleetTasksOutcome_IsRecordedFromItsClosingRoom(string outcome, string expected)
    {
        var closing = Signal(OfficeStates.Done, OfficeAvatarKinds.Room, outcome) with { EndsGroup = true };

        Assert.Equal(expected, OfficeTimelineRecorder.EventFor(Signal(OfficeStates.Working, OfficeAvatarKinds.Room), closing));
    }

    [Fact]
    public async Task Entries_ComeBackNewestFirst_AndOldOnesAreDropped()
    {
        var grain = Grain("timeline-order");

        await grain.AppendAsync([Entry("older", TimeSpan.FromHours(2)), Entry("stale", TimeSpan.FromDays(8))]);
        await grain.AppendAsync([Entry("newest"), Entry("middle", TimeSpan.FromHours(1))]);

        Assert.Equal(["newest", "middle", "older"], (await grain.ListAsync()).Select(e => e.Name));

        Fixture.AdvanceClock(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(90));
        Assert.Equal(["newest", "middle"], (await grain.ListAsync()).Select(e => e.Name));
    }

    [Fact]
    public async Task OnlyTheNewestThousand_AreKept()
    {
        var grain = Grain("timeline-cap");

        await grain.AppendAsync([.. Enumerable.Range(0, OfficeTimelineLimits.MaxEntries + 5).Select(i => Entry($"e{i}", TimeSpan.FromSeconds(i)))]);

        var kept = await grain.ListAsync();
        Assert.Equal(OfficeTimelineLimits.MaxEntries, kept.Count);
        Assert.Equal("e0", kept[0].Name);
    }

    [Fact]
    public async Task ClearedHistory_DoesNotComeBackFromALateFlush()
    {
        var grain = Grain("timeline-clear");
        var late = Entry("late", TimeSpan.FromMinutes(1));
        await grain.AppendAsync([Entry("before", TimeSpan.FromMinutes(2))]);

        await grain.ClearAsync(Now);
        await grain.AppendAsync([late]);
        Assert.Empty(await grain.ListAsync());

        Fixture.AdvanceClock(TimeSpan.FromSeconds(1));
        await grain.AppendAsync([Entry("after")]);
        Assert.Equal("after", Assert.Single(await grain.ListAsync()).Name);
    }

    [Fact]
    public async Task TheHubRecordsLocalChanges_AndTheRecorderWritesThemOnShutdown()
    {
        var time = ClockAtNow();
        var recorder = new OfficeTimelineRecorder(Cluster.GrainFactory, NullLogger<OfficeTimelineRecorder>.Instance, time);
        using var broadcast = new ReplicaBroadcast(new ServiceCollection().BuildServiceProvider(), NullLogger<ReplicaBroadcast>.Instance);
        var hub = new OfficePresenceHub(time: time, broadcast: broadcast, timeline: recorder);

        hub.Report("timeline-hub", Signal(OfficeStates.Thinking));
        hub.Report("timeline-hub", Signal(OfficeStates.Working, label: "web search"));
        hub.Report("timeline-hub", Signal(OfficeStates.Idle));
        // A signal another replica broadcast is shown here and kept there.
        broadcast.Receive("office", "timeline-hub", System.Text.Json.JsonSerializer.Serialize(Signal(OfficeStates.Thinking)));
        Assert.Equal(OfficeStates.Thinking, Assert.Single(hub.Snapshot("timeline-hub").Avatars).State);
        Assert.Empty(await Grain("timeline-hub").ListAsync());

        await recorder.StoppingAsync(CancellationToken.None);

        var entries = await Grain("timeline-hub").ListAsync();
        Assert.Equal([OfficeTimelineEvents.Finished, OfficeTimelineEvents.Started], entries.Select(e => e.Event).Order());
        Assert.All(entries, e => Assert.Equal(("Scribe", "/?c=c1"), (e.Name, e.Ref)));
    }

    [Fact]
    public async Task AFullBufferDrops_AndAClearDiscardsWhatIsWaiting()
    {
        var recorder = new OfficeTimelineRecorder(Cluster.GrainFactory, NullLogger<OfficeTimelineRecorder>.Instance, ClockAtNow());
        for (var i = 0; i < OfficeTimelineRecorder.MaxPending + 10; i++)
        {
            recorder.Observe("timeline-full", null, Signal(OfficeStates.Thinking));
        }

        recorder.Observe("timeline-other", null, Signal(OfficeStates.Thinking)); // no room
        recorder.Discard("timeline-full");
        recorder.Observe("timeline-other", null, Signal(OfficeStates.Waiting)); // room again

        await recorder.FlushAsync();

        Assert.Empty(await Grain("timeline-full").ListAsync());
        Assert.Equal(OfficeTimelineEvents.Waiting, Assert.Single(await Grain("timeline-other").ListAsync()).Event);
    }

    [Fact]
    public async Task TheRunningRecorder_FlushesOnItsOwn()
    {
        using var recorder = new OfficeTimelineRecorder(
            Cluster.GrainFactory, NullLogger<OfficeTimelineRecorder>.Instance, ClockAtNow(), TimeSpan.FromMilliseconds(20));
        await recorder.StartAsync(CancellationToken.None);

        recorder.Observe("timeline-timer", null, Signal(OfficeStates.Thinking));

        await TestWait.WaitUntilAsync(() => Task.Run(async () => (await Grain("timeline-timer").ListAsync()).Count == 1).GetAwaiter().GetResult());
        await recorder.StopAsync(CancellationToken.None);
    }
}
