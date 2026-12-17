using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>The presence hub's contract (ADR 0173): last state per avatar, increasing seq, caps, the refcount rule, eviction.</summary>
public sealed class OfficePresenceHubTests
{
    private const string User = "u1";

    private static OfficeSignal Sig(string id, string state = OfficeStates.Working, string kind = OfficeAvatarKinds.Stored, string? turn = null,
        bool end = false, string? group = null, bool endsGroup = false, string? label = null)
        => new(id, kind, id, state, OfficeStations.Desk, label, TurnId: turn, TurnEnd: end, Group: group, EndsGroup: endsGroup);

    [Fact]
    public void Report_KeepsLastStatePerAvatar_AndSeqIncreases()
    {
        var hub = new OfficePresenceHub();
        hub.Report(User, Sig("agent:a", OfficeStates.Working));
        hub.Report(User, Sig("agent:b", OfficeStates.Waiting));
        hub.Report(User, Sig("agent:a", OfficeStates.Idle));

        var (seq, avatars) = hub.Snapshot(User);
        Assert.Equal(3, seq);
        Assert.Equal(OfficeStates.Idle, avatars.Single(a => a.AvatarId == "agent:a").State);
        Assert.Equal(OfficeStates.Waiting, avatars.Single(a => a.AvatarId == "agent:b").State);
        Assert.Equal(3, avatars.Single(a => a.AvatarId == "agent:a").Seq);
    }

    [Fact]
    public void Report_IsScopedPerUser()
    {
        var hub = new OfficePresenceHub();
        hub.Report("u1", Sig("agent:a"));
        Assert.Empty(hub.Snapshot("u2").Avatars);
        Assert.Equal(0, hub.Snapshot("u2").Seq);
    }

    [Fact]
    public void Subscribe_FansOutToTheOwnersSubscribersOnly()
    {
        var hub = new OfficePresenceHub();
        using var mine = hub.Subscribe("u1")!;
        using var theirs = hub.Subscribe("u2")!;
        hub.Report("u1", Sig("agent:a"));

        Assert.True(mine.Reader.TryRead(out var got));
        Assert.Equal("agent:a", got!.AvatarId);
        Assert.False(theirs.Reader.TryRead(out _));
    }

    [Fact]
    public void Subscribe_DetachesAFullSubscriber_AndKeepsReporting()
    {
        var hub = new OfficePresenceHub(new OfficeHubOptions(QueueDepth: 2));
        using var slow = hub.Subscribe(User)!;
        for (var i = 0; i < 3; i++)
        {
            hub.Report(User, Sig("agent:a", label: i.ToString()));
        }

        Assert.True(slow.Overflowed);
        Assert.Equal(0, hub.SubscriberCount(User));
        // The two queued signals still drain, then the reader completes.
        Assert.True(slow.Reader.TryRead(out _));
        Assert.True(slow.Reader.TryRead(out _));
        Assert.True(slow.Reader.Completion.IsCompleted);
    }

    [Fact]
    public void Subscribe_EnforcesThePerUserAndGlobalCaps_AndDisposeFreesASlot()
    {
        var hub = new OfficePresenceHub(new OfficeHubOptions(SubscribersPerUser: 1, SubscribersGlobal: 2));
        var first = hub.Subscribe("u1");
        Assert.NotNull(first);
        Assert.Null(hub.Subscribe("u1"));
        using var other = hub.Subscribe("u2");
        Assert.NotNull(other);
        Assert.Null(hub.Subscribe("u3"));

        first.Dispose();
        using var again = hub.Subscribe("u1");
        Assert.NotNull(again);
    }

    [Fact]
    public void Report_DropsNewAvatarsOverTheCap_ButStillUpdatesKnownOnes()
    {
        var hub = new OfficePresenceHub(new OfficeHubOptions(MaxAvatarsPerUser: 2));
        hub.Report(User, Sig("agent:a"));
        hub.Report(User, Sig("agent:b"));
        hub.Report(User, Sig("agent:c"));
        hub.Report(User, Sig("agent:a", OfficeStates.Idle));

        var (_, avatars) = hub.Snapshot(User);
        Assert.Equal(2, avatars.Count);
        Assert.DoesNotContain(avatars, a => a.AvatarId == "agent:c");
        Assert.Equal(OfficeStates.Idle, avatars.Single(a => a.AvatarId == "agent:a").State);
    }

    [Fact]
    public void TwoTurnsOneAvatar_StaysWorkingUntilBothEnd()
    {
        var hub = new OfficePresenceHub();
        using var sub = hub.Subscribe(User)!;
        hub.Report(User, Sig("agent:a", OfficeStates.Working, turn: "t1", label: "one"));
        hub.Report(User, Sig("agent:a", OfficeStates.Thinking, turn: "t2", label: "two"));
        hub.Report(User, Sig("agent:a", OfficeStates.Idle, turn: "t2", end: true));

        // t2 ended, t1 is still active: the avatar shows t1's state, not idle.
        var shown = hub.Snapshot(User).Avatars.Single();
        Assert.Equal(OfficeStates.Working, shown.State);
        Assert.Equal("one", shown.Label);

        hub.Report(User, Sig("agent:a", OfficeStates.Idle, turn: "t1", end: true));
        Assert.Equal(OfficeStates.Idle, hub.Snapshot(User).Avatars.Single().State);

        // What a viewer saw along the way: the third signal re-announced the surviving turn, not idle.
        var seen = new List<OfficeSignal>();
        while (sub.Reader.TryRead(out var s))
        {
            seen.Add(s);
        }

        Assert.Equal([OfficeStates.Working, OfficeStates.Thinking, OfficeStates.Working, OfficeStates.Idle], seen.Select(s => s.State));
    }

    [Fact]
    public void EndsGroup_EvictsEveryAvatarOfTheTask()
    {
        var hub = new OfficePresenceHub();
        hub.Report(User, Sig("fleet:t1:a", kind: OfficeAvatarKinds.Fleet, group: "t1"));
        hub.Report(User, Sig("room:t1:root", kind: OfficeAvatarKinds.Room, group: "t1"));
        hub.Report(User, Sig("fleet:t2:a", kind: OfficeAvatarKinds.Fleet, group: "t2"));
        using var sub = hub.Subscribe(User)!;
        hub.Report(User, Sig("room:t1:root", OfficeStates.Done, OfficeAvatarKinds.Room, group: "t1", endsGroup: true));

        Assert.Equal(["fleet:t2:a"], hub.Snapshot(User).Avatars.Select(a => a.AvatarId));
        // The finishing signal itself was still delivered.
        Assert.True(sub.Reader.TryRead(out var last));
        Assert.Equal(OfficeStates.Done, last!.State);
    }

    [Fact]
    public void DoneFleetAvatars_AreEvictedAfterTheirFade()
    {
        var clock = new ManualTime();
        var hub = new OfficePresenceHub(new OfficeHubOptions(DoneRetention: TimeSpan.FromSeconds(10)), clock);
        hub.Report(User, Sig("fleet:t1:a", OfficeStates.Done, OfficeAvatarKinds.Fleet, group: "t1"));
        Assert.Single(hub.Snapshot(User).Avatars);

        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.Empty(hub.Snapshot(User).Avatars);
    }

    [Fact]
    public void Alert_IsStickyUntilANewTurn_OrTheRetentionPasses()
    {
        var clock = new ManualTime();
        var hub = new OfficePresenceHub(new OfficeHubOptions(AlertRetention: TimeSpan.FromMinutes(10)), clock);
        hub.Report(User, Sig("agent:a", OfficeStates.Alert, turn: "t1", end: true));

        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(OfficeStates.Alert, hub.Snapshot(User).Avatars.Single().State);
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(OfficeStates.Idle, hub.Snapshot(User).Avatars.Single().State);

        hub.Report(User, Sig("agent:a", OfficeStates.Alert, turn: "t2", end: true));
        hub.Report(User, Sig("agent:a", OfficeStates.Working, turn: "t3"));
        Assert.Equal(OfficeStates.Working, hub.Snapshot(User).Avatars.Single().State);
    }

    [Fact]
    public void Report_WithoutAUser_IsANoOp()
    {
        var hub = new OfficePresenceHub();
        hub.Report("", Sig("agent:a"));
        Assert.Empty(hub.Snapshot("").Avatars);
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
