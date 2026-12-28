using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>Office presence for runs no chat pump carries (ADR 0184): which avatar lights, how it ends, and that nothing else travels.</summary>
public sealed class RunPresenceTests
{
    private static RunPresence Presence(IOfficeActivity office) => new(office, NullLogger<RunPresence>.Instance);

    [Fact]
    public void AStoredAgentsRun_ShowsOnItsOwnAvatar_AndLinksToItsConversation()
    {
        var office = new RecordingOffice();

        var turn = Presence(office).Begin("u1", "telegram", "a1", "Scribe", "conv 1")!;
        turn.End(failed: false);

        Assert.All(office.Signals, s => Assert.Equal(("agent:a1", OfficeAvatarKinds.Stored, "Scribe", "/?c=conv%201"), (s.AvatarId, s.AvatarKind, s.Name, s.Ref)));
        Assert.Equal([OfficeStates.Thinking, OfficeStates.Idle], office.Signals.Select(s => s.State));
    }

    [Theory]
    [InlineData("reminders", "Reminders")]
    [InlineData("Signal", "Signal")]
    [InlineData("api", "API")]
    public void ARunWithoutAStoredAgent_GetsItsChannelsAvatar(string source, string name)
    {
        var office = new RecordingOffice();

        Presence(office).Begin("u1", source, null, null, "c1")!.End(failed: true);

        Assert.All(office.Signals, s => Assert.Equal(($"channel:{source.ToLowerInvariant()}", OfficeAvatarKinds.Channel, name), (s.AvatarId, s.AvatarKind, s.Name)));
        Assert.Equal(OfficeStates.Alert, office.Signals[^1].State);
    }

    [Fact]
    public void ToolEvents_MoveTheAvatar_WithoutCarryingTheirContent()
    {
        var office = new RecordingOffice();
        var turn = Presence(office).Begin("u1", "mail", null, null, "c1")!;

        turn.OnEvent(new AgentStreamEvent(AgentStreamEventType.ToolCallStart, Text: "CANARY-TEXT", ToolName: "web_search", ToolInput: "CANARY-INPUT"));

        Assert.Equal(OfficeStations.Library, office.Signals[^1].Station);
        Assert.DoesNotContain("CANARY", System.Text.Json.JsonSerializer.Serialize(office.Signals));
    }

    [Fact]
    public void TwoRunsOfOneChannel_SettleOnlyWhenBothEnded_ThenTheChannelLeaves()
    {
        var time = new ManualTimeProvider();
        var hub = new OfficePresenceHub(time: time);
        var first = Presence(hub).Begin("u1", "slack", null, null, "c1")!;
        var second = Presence(hub).Begin("u1", "slack", null, null, "c2")!;

        first.End(failed: false);
        Assert.Equal(OfficeStates.Thinking, Assert.Single(hub.Snapshot("u1").Avatars).State);

        second.End(failed: false);
        time.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(OfficeStates.Idle, Assert.Single(hub.Snapshot("u1").Avatars).State);

        time.Advance(TimeSpan.FromMinutes(2));
        Assert.Empty(hub.Snapshot("u1").Avatars);
    }

    [Fact]
    public void ABrokenOffice_NeverThrowsIntoARun()
    {
        var presence = Presence(new RecordingOffice { Throw = true });

        var turn = presence.Begin("u1", "mail", null, null, "c1");
        turn?.OnEvent(new AgentStreamEvent(AgentStreamEventType.TextDelta, Text: "x"));
        turn?.End(failed: false);
    }
}
