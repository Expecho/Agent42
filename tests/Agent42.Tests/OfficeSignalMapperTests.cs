using System.Text.Json.Nodes;
using Agent42.Agents;
using Agent42.Backend;

namespace Agent42.Tests;

/// <summary>
/// The server-side state-to-behaviour mapping (ADR 0173): every row of the table, and the no-content rule. A canary string in every field a
/// producer must NOT forward is fed in, and no signal field may ever carry it.
/// </summary>
public sealed class OfficeSignalMapperTests
{
    private const string Canary = "SECRET-CANARY-42";

    private static JsonNode Data(object o) => System.Text.Json.JsonSerializer.SerializeToNode(o)!;

    private static OfficeSignal Only(IReadOnlyList<OfficeSignal> signals) => Assert.Single(signals);

    // ---- tools ----

    [Theory]
    [InlineData("web_search", OfficeStations.Library)]
    [InlineData("read_web_page", OfficeStations.Library)]
    [InlineData("search_documents", OfficeStations.Cabinets)]
    [InlineData("read_document", OfficeStations.Cabinets)]
    [InlineData("generate_image", OfficeStations.Studio)]
    [InlineData("canvas_push", OfficeStations.Whiteboard)]
    [InlineData("canvas_add_widget", OfficeStations.Whiteboard)]
    [InlineData("ask_agent", OfficeStations.Meeting)]
    [InlineData("get_date", OfficeStations.Desk)]
    [InlineData("list_fleet_tasks", OfficeStations.Desk)]
    [InlineData("calendar_create_event", OfficeStations.Phone)]
    [InlineData("", OfficeStations.Desk)]
    public void Station_ForTool(string tool, string station) => Assert.Equal(station, OfficeStationMap.For(tool));

    [Fact]
    public void Caption_IsCleanedAndCapped()
    {
        Assert.Equal("web search", OfficeStationMap.Caption("web_search"));
        Assert.Equal(40, OfficeStationMap.Caption(new string('a', 90))!.Length);
        Assert.Null(OfficeStationMap.Caption("  "));
        Assert.DoesNotContain("<", OfficeStationMap.Caption("a<b>c")!);
    }

    // ---- fleet: one theory per table row ----

    private static OfficeFleetMapper Fleet() => new("task1");

    [Fact]
    public void Fleet_TaskStarted_OpensTheRoot()
    {
        var s = Only(Fleet().Map("task.started", Data(new { taskId = "task1", task = Canary })));
        Assert.Equal(OfficeAvatarKinds.Room, s.AvatarKind);
        Assert.Equal(OfficeStates.Working, s.State);
        Assert.Equal("Fleet task", s.Label);
        Assert.Equal("/fleet/?task=task1", s.Ref);
        Assert.Equal("task1", s.Group);
    }

    [Fact]
    public void Fleet_TeamStarted_RootThenNestedRooms()
    {
        var mapper = Fleet();
        var root = Only(mapper.Map("team.started", Data(new { teamId = "team-1", depth = 0, task = Canary })));
        Assert.Equal(OfficeIds.Room("task1", "root"), root.AvatarId);

        var child = Only(mapper.Map("team.started", Data(new { teamId = "team-2", parentTeamId = "team-1", depth = 1, task = Canary })));
        Assert.Equal(OfficeIds.Room("task1", "team-2"), child.AvatarId);
        Assert.Equal(root.AvatarId, child.ParentRoom);
        Assert.Equal("Team", child.Label);
    }

    [Fact]
    public void Fleet_AgentLifecycle_StartedToolDoneFailed()
    {
        var mapper = Fleet();
        mapper.Map("team.started", Data(new { teamId = "team-1", depth = 0 }));
        var started = Only(mapper.Map("agent.started", Data(new { teamId = "team-1", executorId = "Writer_abc", agent = "Writer" })));
        Assert.Equal(OfficeAvatarKinds.Fleet, started.AvatarKind);
        Assert.Equal(OfficeStates.Working, started.State);
        Assert.Equal(OfficeStations.TeamRoom, started.Station);
        Assert.Equal("Writer", started.Name);
        Assert.Equal(OfficeIds.Room("task1", "root"), started.ParentRoom);

        var tool = Only(mapper.Map("tool.call", Data(new { teamId = "team-1", executorId = "Writer_abc", agent = "Writer", name = "web_search", arguments = Canary })));
        Assert.Equal(started.AvatarId, tool.AvatarId);
        Assert.Equal(OfficeStations.Library, tool.Station);
        Assert.Equal("web search", tool.Label);

        Assert.Equal(OfficeStates.Done, Only(mapper.Map("agent.done", Data(new { teamId = "team-1", executorId = "Writer_abc", agent = "Writer" }))).State);
        var failed = Only(mapper.Map("agent.failed", Data(new { teamId = "team-1", executorId = "Writer_abc", agent = "Writer", error = Canary })));
        Assert.Equal(OfficeStates.Alert, failed.State);
        Assert.Equal("Failed", failed.Label);
    }

    [Fact]
    public void Fleet_JudgeAndPrompt_MapToReviewingAndWaiting()
    {
        var mapper = Fleet();
        var judge = Only(mapper.Map("judge.started", Data(new { teamId = "team-1", attempt = 1 })));
        Assert.Equal(OfficeStates.Reviewing, judge.State);
        Assert.Equal(OfficeStations.ReviewTable, judge.Station);
        Assert.Equal(OfficeStates.Done, Only(mapper.Map("verdict", Data(new { teamId = "team-1", feedback = Canary }))).State);

        var prompt = Only(mapper.Map("prompt", Data(new { id = "q1", question = Canary })));
        Assert.Equal(OfficeStates.Waiting, prompt.State);
        Assert.Equal(OfficeStations.UserDesk, prompt.Station);
        Assert.Equal("Waiting for you", prompt.Label);
        Assert.Equal(OfficeStates.Done, Only(mapper.Map("prompt.answered", Data(new { id = "q1" }))).State);
    }

    [Theory]
    [InlineData("done", "completed")]
    [InlineData("failed", "failed")]
    [InlineData("stopped", "stopped")]
    [InlineData("weird-status-" + Canary, "finished")]
    public void Fleet_TaskFinished_EndsTheGroupWithAnOutcomeWord(string status, string word)
    {
        var s = Only(Fleet().Map("task.finished", Data(new { taskId = "task1", status, result = Canary, reason = Canary })));
        Assert.True(s.EndsGroup);
        Assert.Equal(OfficeStates.Done, s.State);
        Assert.Equal(word, s.Label);
    }

    [Fact]
    public void Fleet_PlannerFailure_AlertsTheRoomWithoutTheErrorText()
    {
        var s = Only(Fleet().Map("planner.failed", Data(new { teamId = "team-1", error = Canary })));
        Assert.Equal(OfficeStates.Alert, s.State);
        Assert.Equal("Failed", s.Label);
    }

    [Theory]
    [InlineData("agent.text")]
    [InlineData("agent.thinking")]
    [InlineData("tool.result")]
    [InlineData("magentic.plan")]
    [InlineData("todos.updated")]
    [InlineData("something.new")]
    public void Fleet_ContentAndUnknownEvents_MapToNothing(string type)
        => Assert.Empty(Fleet().Map(type, Data(new { teamId = "team-1", executorId = "W_1", agent = "W", text = Canary, result = Canary })));

    [Fact]
    public void Fleet_NoSignalFieldEverCarriesContent()
    {
        var mapper = Fleet();
        var all = new List<OfficeSignal>();
        foreach (var type in new[] { "task.started", "team.started", "agent.started", "tool.call", "judge.started", "verdict", "prompt", "agent.failed", "planner.failed", "task.finished" })
        {
            all.AddRange(mapper.Map(type, Data(new
            {
                taskId = "task1",
                teamId = "team-1",
                executorId = "W_1",
                agent = "W",
                name = "web_search",
                status = "done",
                task = Canary,
                text = Canary,
                arguments = Canary,
                result = Canary,
                error = Canary,
                question = Canary,
                feedback = Canary,
                reason = Canary,
            })));
        }

        Assert.NotEmpty(all);
        Assert.DoesNotContain(all, s => System.Text.Json.JsonSerializer.Serialize(s).Contains(Canary, StringComparison.Ordinal));
    }

    // ---- chat turns ----

    private static AgentStreamEvent Ev(AgentStreamEventType type, string? tool = null)
        => new(type, Text: Canary, ToolName: tool, ToolInput: Canary, ToolResult: Canary);

    [Fact]
    public void AConversationLink_IsEscaped()
        => Assert.Equal("/?c=a%20b%26c", OfficeIds.Chat("a b&c"));

    private static (RecordingOffice Office, OfficeChatMapper Mapper) Chat()
    {
        var office = new RecordingOffice();
        return (office, new OfficeChatMapper(office, "u1", "turn1", "a1", "Scribe", OfficeIds.Chat("c 1")));
    }

    [Fact]
    public void Chat_ToolThenTextThenDone_WalksAndSettles()
    {
        var (office, mapper) = Chat();
        mapper.Begin();
        mapper.OnEvent(Ev(AgentStreamEventType.ToolCallStart, "web_search"));
        mapper.OnEvent(Ev(AgentStreamEventType.ToolCallEnd, "web_search"));
        for (var i = 0; i < 5; i++)
        {
            mapper.OnEvent(Ev(AgentStreamEventType.TextDelta));
        }

        mapper.OnEnd(ChatTurnStatus.Completed, stopped: false);

        // Text deltas are one transition, never one signal per delta.
        Assert.Equal(
            [OfficeStates.Thinking, OfficeStates.Working, OfficeStates.Thinking, OfficeStates.Idle],
            office.Signals.Select(s => s.State));
        Assert.Equal(OfficeStations.Library, office.Signals[1].Station);
        Assert.Equal("web search", office.Signals[1].Label);
        Assert.All(office.Signals, s =>
        {
            Assert.Equal("agent:a1", s.AvatarId);
            Assert.Equal("turn1", s.TurnId);
            Assert.Equal("/?c=c%201", s.Ref);
        });
        Assert.True(office.Signals[^1].TurnEnd);
        Assert.DoesNotContain(office.Signals, s => System.Text.Json.JsonSerializer.Serialize(s).Contains(Canary, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(ChatTurnStatus.Failed, "Failed")]
    [InlineData(ChatTurnStatus.Interrupted, "Interrupted")]
    public void Chat_FailedOrInterrupted_Alerts(ChatTurnStatus status, string label)
    {
        var (office, mapper) = Chat();
        mapper.OnEnd(status, stopped: false);
        var s = Only(office.Signals);
        Assert.Equal(OfficeStates.Alert, s.State);
        Assert.Equal(label, s.Label);
        Assert.True(s.TurnEnd);
    }

    [Fact]
    public void Chat_StoppedTurn_EndsIdle()
    {
        var (office, mapper) = Chat();
        mapper.OnEnd(ChatTurnStatus.Completed, stopped: true);
        Assert.Equal(OfficeStates.Idle, Only(office.Signals).State);
    }

    [Fact]
    public void Chat_BackgroundTurn_OnlyRelabelsTheRunsAvatar()
    {
        var office = new RecordingOffice();
        var mapper = new OfficeChatMapper(office, "u1", "turn1", "run9");
        mapper.OnEvent(Ev(AgentStreamEventType.ToolCallStart, "generate_image"));
        mapper.OnEnd(ChatTurnStatus.Failed, stopped: false);

        var s = Only(office.Signals);
        Assert.Equal("bg:run9", s.AvatarId);
        Assert.Equal(OfficeStates.Away, s.State);
        Assert.Equal("generate image", s.Label);
        Assert.Null(s.TurnId);
    }
}
