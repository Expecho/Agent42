using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// Tags a chat turn started by something other than a user's chat (ADR 0173). A background run's turn is attributed to the run's own
/// avatar <c>bg:{runId}</c> and never moves the stored agent's: <see cref="BackgroundRuns"/> alone sets its start and finish.
/// </summary>
public sealed record OfficeTurnTag(string? BackgroundRunId)
{
    public static OfficeTurnTag Background(string runId) => new(runId);
}

/// <summary>What the chat pump reports a turn to: each streamed event, then how the turn ended. Never throws into the turn (the pump catches).</summary>
public interface IOfficeTurnObserver
{
    void OnEvent(AgentStreamEvent evt);

    void OnEnd(ChatTurnStatus status, bool stopped);
}

/// <summary>
/// Maps one chat turn's events to office signals and reports them (ADR 0173). It reads the event TYPE and the tool NAME only: never
/// <c>Text</c>, <c>ToolInput</c> or <c>ToolResult</c>. Signals go out on state transitions, never one per text delta.
/// </summary>
public sealed class OfficeChatMapper : IOfficeTurnObserver
{
    private readonly IOfficeActivity _office;
    private readonly string _userId;
    private readonly string _turnId;
    private readonly string _avatarId;
    private readonly string _kind;
    private readonly string _name;
    private readonly string? _backgroundRun;
    private readonly string _link;
    private (string State, string Station, string? Label)? _last;

    /// <summary>A stored agent's turn; <paramref name="link"/> opens its conversation.</summary>
    public OfficeChatMapper(IOfficeActivity office, string userId, string turnId, string agentId, string agentName, string link)
    {
        (_office, _userId, _turnId, _link) = (office, userId, turnId, link);
        (_avatarId, _kind, _name) = (OfficeIds.Agent(agentId), OfficeAvatarKinds.Stored, agentName);
    }

    /// <summary>A background run's turn: only the run's avatar label changes, its state stays away.</summary>
    public OfficeChatMapper(IOfficeActivity office, string userId, string turnId, string backgroundRunId)
    {
        (_office, _userId, _turnId, _link) = (office, userId, turnId, OfficeIds.Chat(backgroundRunId));
        (_avatarId, _kind, _name, _backgroundRun) = (OfficeIds.Background(backgroundRunId), OfficeAvatarKinds.Background, "Background run", backgroundRunId);
    }

    private OfficeChatMapper(IOfficeActivity office, string userId, string turnId, (string Id, string Kind, string Name) avatar, string link)
    {
        (_office, _userId, _turnId, _link) = (office, userId, turnId, link);
        (_avatarId, _kind, _name) = avatar;
    }

    /// <summary>A run with no stored agent, shown as the channel it came through (ADR 0184).</summary>
    public static OfficeChatMapper ForChannel(IOfficeActivity office, string userId, string turnId, string source, string name, string link)
        => new(office, userId, turnId, (OfficeIds.Channel(source), OfficeAvatarKinds.Channel, name), link);

    /// <summary>The turn began: the agent sits at its desk.</summary>
    public void Begin() => Report(OfficeStates.Thinking, OfficeStations.Desk, null, end: false);

    public void OnEvent(AgentStreamEvent evt)
    {
        switch (evt.Type)
        {
            case AgentStreamEventType.ToolCallStart:
                Report(OfficeStates.Working, OfficeStationMap.For(evt.ToolName), OfficeStationMap.Caption(evt.ToolName), end: false);
                break;
            case AgentStreamEventType.ToolCallEnd:
            case AgentStreamEventType.TextDelta:
                Report(OfficeStates.Thinking, OfficeStations.Desk, "Writing", end: false);
                break;
        }
    }

    public void OnEnd(ChatTurnStatus status, bool stopped)
    {
        if (_backgroundRun is not null)
        {
            return;
        }

        var failed = status is ChatTurnStatus.Failed or ChatTurnStatus.Interrupted;
        _last = null;
        Report(failed ? OfficeStates.Alert : OfficeStates.Idle, OfficeStations.Desk, failed ? (status == ChatTurnStatus.Failed ? "Failed" : "Interrupted") : null, end: true);
    }

    private void Report(string state, string station, string? label, bool end)
    {
        if (_last == (state, station, label))
        {
            return;
        }

        _last = (state, station, label);
        var background = _backgroundRun is not null;
        _office.Report(_userId, new OfficeSignal(
            _avatarId, _kind, _name,
            background ? OfficeStates.Away : state,
            background ? OfficeStations.Door : station,
            label, _link,
            TurnId: background ? null : _turnId, TurnEnd: end));
    }
}
