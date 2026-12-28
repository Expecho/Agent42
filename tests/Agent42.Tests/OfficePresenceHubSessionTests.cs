using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>The hub's rules for client sessions (ADR 0184): ordering, tombstones, subagent counts, waiting by origin, expiry, caps.</summary>
public sealed class OfficePresenceHubSessionTests
{
    private const string User = "u1";

    private readonly ManualTimeProvider _time = new();
    private readonly OfficePresenceHub _hub;
    private long _clock = 1000;

    public OfficePresenceHubSessionTests() => _hub = new OfficePresenceHub(time: _time);

    private static string Id(string session) => OfficeIds.Session("k1", session);

    private static OfficeSignal Signal(string presenceEvent, string state, long at, string session = "s1", string? child = null)
        => new(Id(session), OfficeAvatarKinds.Session, "repo", state, OfficeStations.Desk,
            Parent: OfficeIds.CanvasAgent("k1"), Client: "claude-code", Child: child, ClientAt: at, Event: presenceEvent);

    private void Send(string presenceEvent, string state, string? child = null, string session = "s1", long? at = null)
        => _hub.Report(User, Signal(presenceEvent, state, at ?? ++_clock, session, child));

    private OfficeSignal? Shown(string session = "s1") => _hub.Snapshot(User).Avatars.SingleOrDefault(a => a.AvatarId == Id(session));

    [Fact]
    public void ALateEvent_DoesNotUndoANewerOne()
    {
        Send(OfficePresenceEvents.TurnEnd, OfficeStates.Idle, at: 2000);
        var seq = _hub.Snapshot(User).Seq;
        Send(OfficePresenceEvents.ToolStart, OfficeStates.Working, at: 1999);

        Assert.Equal(OfficeStates.Idle, Shown()!.State);
        Assert.Equal(seq, _hub.Snapshot(User).Seq);
    }

    [Fact]
    public void AnEndedSession_Fades_IsNotBroughtBackByALateEvent_AndIsByANewerOne()
    {
        Send(OfficePresenceEvents.Prompt, OfficeStates.Thinking, at: 1000);
        Send(OfficePresenceEvents.SessionEnd, OfficeStates.Done, at: 2000);
        _time.Advance(TimeSpan.FromSeconds(20));
        Assert.Null(Shown());

        Send(OfficePresenceEvents.ToolEnd, OfficeStates.Thinking, at: 1500);
        Assert.Null(Shown());

        Send(OfficePresenceEvents.SessionStart, OfficeStates.Idle, at: 3000);
        Assert.NotNull(Shown());
    }

    [Fact]
    public void AnEndForAnUnknownSession_ShowsNothing_AndBlocksOlderEvents()
    {
        Send(OfficePresenceEvents.SessionEnd, OfficeStates.Done, at: 2000);
        Send(OfficePresenceEvents.Prompt, OfficeStates.Thinking, at: 1000);

        Assert.Null(Shown());
    }

    [Fact]
    public void Subagents_AreCounted_AStopBeforeItsStartAddsNothing_AndATurnEndEmptiesTheCount()
    {
        Send(OfficePresenceEvents.Prompt, OfficeStates.Thinking);
        Send(OfficePresenceEvents.SubagentStart, OfficeStates.Thinking, "a");
        Send(OfficePresenceEvents.SubagentStart, OfficeStates.Thinking, "b");
        Send(OfficePresenceEvents.SubagentStop, OfficeStates.Thinking, "c");
        Send(OfficePresenceEvents.SubagentStart, OfficeStates.Thinking, "c");
        Assert.Equal(2, Shown()!.Children);

        Send(OfficePresenceEvents.SubagentStop, OfficeStates.Thinking, "a");
        Assert.Equal(1, Shown()!.Children);

        Send(OfficePresenceEvents.TurnEnd, OfficeStates.Idle);
        Assert.Equal(0, Shown()!.Children);
        Assert.Equal(OfficeStates.Idle, Shown()!.State);
    }

    [Fact]
    public void Waiting_SurvivesOtherOrigins_AndClearsOnItsOwnNextEvent()
    {
        Send(OfficePresenceEvents.Prompt, OfficeStates.Thinking);
        Send(OfficePresenceEvents.Waiting, OfficeStates.Waiting, "a");

        Send(OfficePresenceEvents.ToolStart, OfficeStates.Working, "b");
        Send(OfficePresenceEvents.ToolEnd, OfficeStates.Thinking);
        Send(OfficePresenceEvents.Compact, OfficeStates.Thinking);
        Assert.Equal(OfficeStates.Waiting, Shown()!.State);

        Send(OfficePresenceEvents.ToolEnd, OfficeStates.Thinking, "a");
        Assert.Equal(OfficeStates.Thinking, Shown()!.State);
    }

    [Fact]
    public void Waiting_HoldsWhileAnyOriginWaits_AndAPromptClearsIt()
    {
        Send(OfficePresenceEvents.Waiting, OfficeStates.Waiting, "a");
        Send(OfficePresenceEvents.Waiting, OfficeStates.Waiting, "b");
        Send(OfficePresenceEvents.ToolEnd, OfficeStates.Thinking, "b");
        Assert.Equal(OfficeStates.Waiting, Shown()!.State);

        Send(OfficePresenceEvents.Prompt, OfficeStates.Thinking);
        Assert.Equal(OfficeStates.Thinking, Shown()!.State);
    }

    [Fact]
    public void Waiting_OfASubagentThatStops_IsOver()
    {
        Send(OfficePresenceEvents.Prompt, OfficeStates.Thinking);
        Send(OfficePresenceEvents.Waiting, OfficeStates.Waiting, "a");
        Send(OfficePresenceEvents.SubagentStop, OfficeStates.Thinking, "a");
        Assert.Equal(OfficeStates.Thinking, Shown()!.State);

        Send(OfficePresenceEvents.TurnEnd, OfficeStates.Idle);
        Assert.Equal(OfficeStates.Idle, Shown()!.State);
    }

    [Fact]
    public void AWaitThatArrivesAfterAnotherOriginsLaterEvent_StillShows_AndItsLateAnswerEndsIt()
    {
        Send(OfficePresenceEvents.Prompt, OfficeStates.Thinking, at: 1000);
        Send(OfficePresenceEvents.ToolStart, OfficeStates.Working, "b", at: 1101);
        Send(OfficePresenceEvents.Waiting, OfficeStates.Waiting, "a", at: 1100);
        Assert.Equal(OfficeStates.Waiting, Shown()!.State);

        Send(OfficePresenceEvents.ToolStart, OfficeStates.Working, "b", at: 1300);
        Send(OfficePresenceEvents.ToolEnd, OfficeStates.Thinking, "a", at: 1200);
        Assert.Equal(OfficeStates.Thinking, Shown()!.State);
    }

    [Fact]
    public void AWaitOlderThanTheEndOfTheTurn_IsDropped()
    {
        Send(OfficePresenceEvents.TurnEnd, OfficeStates.Idle, at: 2000);
        Send(OfficePresenceEvents.Waiting, OfficeStates.Waiting, "a", at: 1999);

        Assert.Equal(OfficeStates.Idle, Shown()!.State);
    }

    [Fact]
    public void Subagents_AreBounded()
    {
        Send(OfficePresenceEvents.Prompt, OfficeStates.Thinking);
        for (var i = 0; i < 100; i++)
        {
            Send(OfficePresenceEvents.SubagentStart, OfficeStates.Thinking, $"c{i}");
        }

        Assert.Equal(64, Shown()!.Children);
    }

    [Theory]
    [InlineData(OfficeStates.Thinking, 10)]
    [InlineData(OfficeStates.Working, 30)]
    public void ASilentSession_Settles_ThenLeaves(string state, int settleMinutes)
    {
        Send(OfficePresenceEvents.ToolStart, state);
        _time.Advance(TimeSpan.FromMinutes(settleMinutes - 1));
        Assert.Equal(state, Shown()!.State);

        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(OfficeStates.Idle, Shown()!.State);

        _time.Advance(TimeSpan.FromMinutes(30));
        Assert.Null(Shown());
    }

    [Fact]
    public void AWaitingSession_LeavesAfterTwoHours()
    {
        Send(OfficePresenceEvents.Waiting, OfficeStates.Waiting);
        _time.Advance(TimeSpan.FromMinutes(119));
        Assert.Equal(OfficeStates.Waiting, Shown()!.State);

        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(Shown());
    }

    [Fact]
    public void ASilentCanvasAgent_StopsShowingAsWorking()
    {
        _hub.Report(User, new OfficeSignal("canvas:k1", OfficeAvatarKinds.Canvas, "Claude", OfficeStates.Working, OfficeStations.Whiteboard));
        _time.Advance(TimeSpan.FromMinutes(4));

        Assert.Equal(OfficeStates.Idle, _hub.Snapshot(User).Avatars.Single().State);
    }

    [Fact]
    public void Sessions_AreCappedPerKey()
    {
        for (var i = 0; i < 17; i++)
        {
            Send(OfficePresenceEvents.Prompt, OfficeStates.Thinking, session: $"s{i}");
        }

        Assert.Equal(16, _hub.Snapshot(User).Avatars.Count);
        Assert.Null(Shown("s16"));
    }

    [Fact]
    public void ASessionWithoutAParent_NeverAppears()
    {
        _hub.Report(User, Signal(OfficePresenceEvents.Prompt, OfficeStates.Thinking, 1) with { Parent = null });

        Assert.Empty(_hub.Snapshot(User).Avatars);
    }
}
