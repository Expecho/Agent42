using System.Text.Json.Nodes;

namespace Agent42.Backend;

/// <summary>
/// Maps one fleet event to office signals (ADR 0173), one instance per task (it remembers the root team so child rooms can name their
/// parent). It reads ids, agent names, tool names and event types only: never <c>agent.text</c>, <c>agent.thinking</c>, tool arguments or
/// results, the task text, a prompt's question or an error message. Unknown event types map to nothing.
/// </summary>
public sealed class OfficeFleetMapper(string taskId)
{
    private static readonly HashSet<string> Outcomes = ["done", "failed", "stopped", "interrupted"];

    private string? _rootTeam;

    private string RootRoom => OfficeIds.Room(taskId, "root");

    /// <summary>The signals for one event (empty when the event does not move anyone).</summary>
    public IReadOnlyList<OfficeSignal> Map(string type, JsonNode? data)
    {
        var link = OfficeIds.FleetRef(taskId);
        var team = Text(data, "teamId");
        var agent = Text(data, "agent");
        var executor = Text(data, "executorId");
        return type switch
        {
            "task.started" => [Room(RootRoom, "Fleet task", OfficeStates.Working, "Fleet task", null)],
            "team.started" => [TeamStarted(data, team)],
            "agent.started" when executor is not null => [Agent(executor, agent, OfficeStates.Working, OfficeStations.TeamRoom, agent, team)],
            "tool.call" when executor is not null => [Agent(executor, agent, OfficeStates.Working, OfficeStationMap.For(Text(data, "name")), OfficeStationMap.Caption(Text(data, "name")), team)],
            "judge.started" => [Judge(team, OfficeStates.Reviewing, "Reviewing")],
            "verdict" => [Judge(team, OfficeStates.Done, null)],
            "prompt" => [Asker(OfficeStates.Waiting, OfficeStations.UserDesk, "Waiting for you")],
            "prompt.answered" or "question.auto" => [Asker(OfficeStates.Done, OfficeStations.TeamRoom, null)],
            "agent.done" when executor is not null => [Agent(executor, agent, OfficeStates.Done, OfficeStations.TeamRoom, null, team)],
            "agent.failed" when executor is not null => [Agent(executor, agent, OfficeStates.Alert, OfficeStations.TeamRoom, "Failed", team)],
            "workflow.error" or "planner.failed" => [Room(RoomFor(team), "Team", OfficeStates.Alert, "Failed", team is null || team == _rootTeam ? null : RootRoom)],
            "task.finished" => [Finished(data)],
            _ => [],
        };
    }

    private string RoomFor(string? team) => team is null || team == _rootTeam ? RootRoom : OfficeIds.Room(taskId, team);

    private OfficeSignal TeamStarted(JsonNode? data, string? team)
    {
        var parent = Text(data, "parentTeamId");
        if (parent is null && team is not null)
        {
            _rootTeam = team;
            return Room(RootRoom, "Fleet task", OfficeStates.Working, "Fleet task", null);
        }

        return Room(RoomFor(team), "Team", OfficeStates.Working, "Team", RoomFor(parent));
    }

    private OfficeSignal Room(string id, string name, string state, string? label, string? parent)
        => new(id, OfficeAvatarKinds.Room, name, state, OfficeStations.TeamRoom, label, OfficeIds.FleetRef(taskId), Group: taskId, ParentRoom: parent);

    private OfficeSignal Agent(string executor, string? agent, string state, string station, string? label, string? team)
        => new(OfficeIds.FleetAgent(taskId, executor), OfficeAvatarKinds.Fleet, Clean(agent) ?? "Agent", state, station, Clean(label), OfficeIds.FleetRef(taskId),
            Group: taskId, ParentRoom: RoomFor(team));

    private OfficeSignal Judge(string? team, string state, string? label)
        => new(OfficeIds.FleetAgent(taskId, $"{team ?? "root"}-judge"), OfficeAvatarKinds.Fleet, "Judge", state, OfficeStations.ReviewTable, label,
            OfficeIds.FleetRef(taskId), Group: taskId, ParentRoom: RoomFor(team));

    private OfficeSignal Asker(string state, string station, string? label)
        => new(OfficeIds.FleetAgent(taskId, "asker"), OfficeAvatarKinds.Fleet, "Fleet", state, station, label, OfficeIds.FleetRef(taskId),
            Group: taskId, ParentRoom: RootRoom);

    private OfficeSignal Finished(JsonNode? data)
    {
        var status = Text(data, "status") ?? "";
        var word = status == "done" ? "completed" : Outcomes.Contains(status) ? status : "finished";
        return Room(RootRoom, "Fleet task", OfficeStates.Done, word, null) with { EndsGroup = true };
    }

    private static string? Text(JsonNode? data, string key) => data?[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    /// <summary>An agent name is chosen by the planner and already shown on /fleet/; it is still capped and stripped of control characters.</summary>
    private static string? Clean(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var clean = new string([.. name.Where(c => !char.IsControl(c))]).Trim();
        return clean.Length <= 60 ? clean : clean[..60];
    }
}
