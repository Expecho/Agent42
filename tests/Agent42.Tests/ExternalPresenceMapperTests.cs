using System.Text.Json;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>The presence contract (ADR 0184): a closed set of fields, and nothing else reaches a signal.</summary>
public sealed class ExternalPresenceMapperTests
{
    private const string Canary = "CANARY-SECRET";

    private static OfficeSignal? Map(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ExternalPresenceMapper.Map(document.RootElement, "k1");
    }

    private static string Body(string presenceEvent, string extra = "")
        => $$"""{"event":"{{presenceEvent}}","session":"abcdef12-3456","client":"claude-code","at":5{{extra}}}""";

    [Theory]
    [InlineData(OfficePresenceEvents.SessionStart, OfficeStates.Idle, OfficeStations.Desk, null)]
    [InlineData(OfficePresenceEvents.SessionEnd, OfficeStates.Done, OfficeStations.Door, null)]
    [InlineData(OfficePresenceEvents.Prompt, OfficeStates.Thinking, OfficeStations.Desk, null)]
    [InlineData(OfficePresenceEvents.ToolEnd, OfficeStates.Thinking, OfficeStations.Desk, null)]
    [InlineData(OfficePresenceEvents.SubagentStart, OfficeStates.Thinking, OfficeStations.Desk, null)]
    [InlineData(OfficePresenceEvents.SubagentStop, OfficeStates.Thinking, OfficeStations.Desk, null)]
    [InlineData(OfficePresenceEvents.Waiting, OfficeStates.Waiting, OfficeStations.UserDesk, "Needs permission")]
    [InlineData(OfficePresenceEvents.TurnEnd, OfficeStates.Idle, OfficeStations.Desk, "Finished")]
    [InlineData(OfficePresenceEvents.TurnFailed, OfficeStates.Alert, OfficeStations.Desk, "Failed")]
    [InlineData(OfficePresenceEvents.Compact, OfficeStates.Thinking, OfficeStations.Desk, "Tidying up")]
    public void EachEvent_HasItsState(string presenceEvent, string state, string station, string? label)
    {
        var signal = Map(Body(presenceEvent))!;

        Assert.Equal((state, station, label), (signal.State, signal.Station, signal.Label));
        Assert.Equal("session:k1:abcdef12-3456", signal.AvatarId);
        Assert.Equal("canvas:k1", signal.Parent);
        Assert.Equal("session abcd", signal.Name);
        Assert.Equal(5, signal.ClientAt);
    }

    [Theory]
    [InlineData("Read", OfficeStations.Cabinets)]
    [InlineData("WebFetch", OfficeStations.Library)]
    [InlineData("Task", OfficeStations.Meeting)]
    [InlineData("mcp__x__canvas_add_widget", OfficeStations.Whiteboard)]
    [InlineData("mcp__slack__post", OfficeStations.Phone)]
    [InlineData("mcp__agent42-canvas__log_work", OfficeStations.Cabinets)]
    [InlineData("Bash", OfficeStations.Desk)]
    public void ATool_HasItsStation(string tool, string station)
        => Assert.Equal(station, Map(Body(OfficePresenceEvents.ToolStart, $",\"tool\":\"{tool}\""))!.Station);

    [Fact]
    public void OnlyTheClosedFieldSet_ReachesTheSignal()
    {
        var signal = Map(Body(OfficePresenceEvents.ToolStart,
            $$""","tool":"Bash","repo":"my-repo","subagent":"a1b2","wait":"{{Canary}}","prompt":"{{Canary}}","tool_input":{"command":"{{Canary}}"},"cwd":"/home/{{Canary}}","message":"{{Canary}}" """))!;

        Assert.DoesNotContain("CANARY", JsonSerializer.Serialize(signal));
        Assert.Equal(("my-repo", "a1b2", "claude-code"), (signal.Name, signal.Child, signal.Client));
    }

    [Fact]
    public void ABadOptionalField_IsDropped_NotRefused()
    {
        var signal = Map("""{"event":"tool_start","session":"abcdef12","client":"CANARY","tool":"rm -rf /","repo":"a/b","subagent":"x y"}""")!;

        Assert.Equal(("other", "session abcd", null, null), (signal.Client, signal.Name, signal.Label, signal.Child));
        Assert.True(signal.ClientAt > 0);
    }

    [Theory]
    [InlineData("""{"event":"nope","session":"abcdef12"}""")]
    [InlineData("""{"event":"prompt","session":"short"}""")]
    [InlineData("""{"event":"prompt","session":"abcdef12 3456"}""")]
    [InlineData("""{"event":"prompt"}""")]
    [InlineData("[]")]
    public void AnUnknownEventOrABadSession_IsNoSignal(string body) => Assert.Null(Map(body));
}
