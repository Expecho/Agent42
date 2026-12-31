using System.Text.Json;
using System.Text.RegularExpressions;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// Turns an outside client's presence report into an office signal (ADR 0184). Pure, and a closed set: only the fields named here are
/// ever read, so anything else a client sends (a prompt, a tool argument, a path) cannot reach a signal or a log.
/// </summary>
public static partial class ExternalPresenceMapper
{
    private static readonly HashSet<string> Clients = new(StringComparer.Ordinal) { "claude-code", "codex", "cursor", "copilot", "gemini" };

    /// <summary>The signal for one report, or null when the event or the session id is not one this contract knows.</summary>
    public static OfficeSignal? Map(JsonElement body, string agentId)
    {
        if (body.ValueKind != JsonValueKind.Object
            || Text(body, "session") is not { } session || !SessionId().IsMatch(session)
            || Text(body, "event") is not { } presenceEvent
            || Shown(presenceEvent, Text(body, "wait"), ToolName(body)) is not { } shown)
        {
            return null;
        }

        var repo = CanvasActors.Normalize(Text(body, "repo"), out _);
        var client = Text(body, "client");
        var child = Text(body, "subagent");
        return new OfficeSignal(
            OfficeIds.Session(agentId, session),
            OfficeAvatarKinds.Session,
            string.IsNullOrEmpty(repo) ? $"session {session[..4]}" : repo,
            shown.State,
            shown.Station,
            shown.Label,
            Ref: "/canvas/",
            Parent: OfficeIds.CanvasAgent(agentId),
            Client: client is not null && Clients.Contains(client) ? client : "other",
            Child: child is not null && SubagentId().IsMatch(child) ? child : null,
            ClientAt: At(body),
            Event: presenceEvent);
    }

    /// <summary>What the logbook counts of a report <see cref="Map"/> accepted (ADR 0185), or null for an event it does not need.</summary>
    public static LogbookSessionEvent? MapSession(JsonElement body)
    {
        LogbookSessionEventKind? kind = Text(body, "event") switch
        {
            OfficePresenceEvents.SessionStart => LogbookSessionEventKind.Start,
            OfficePresenceEvents.ToolEnd => IsLogWork(ToolName(body)) ? LogbookSessionEventKind.LogWork : LogbookSessionEventKind.ToolEnd,
            OfficePresenceEvents.SessionEnd => LogbookSessionEventKind.End,
            _ => null,
        };
        var repo = CanvasActors.Normalize(Text(body, "repo"), out _);
        return kind is { } known ? new LogbookSessionEvent(Text(body, "session")!, known, string.IsNullOrEmpty(repo) ? null : repo) : null;
    }

    private static bool IsLogWork(string? tool)
        => tool is not null && tool.StartsWith("mcp__", StringComparison.Ordinal) && tool.EndsWith("__" + LogbookReport.ToolName, StringComparison.Ordinal);

    /// <summary>Which station a client's tool sends its session to. Looks at the tool NAME only.</summary>
    public static string Station(string? tool) => tool switch
    {
        "Read" or "Grep" or "Glob" or "NotebookRead" => OfficeStations.Cabinets,
        "WebSearch" or "WebFetch" => OfficeStations.Library,
        "Task" or "Agent" => OfficeStations.Meeting,
        _ when IsLogWork(tool) => OfficeStations.Cabinets,
        not null when tool.StartsWith("mcp__", StringComparison.Ordinal)
            => tool.Contains("canvas", StringComparison.OrdinalIgnoreCase) ? OfficeStations.Whiteboard : OfficeStations.Phone,
        _ => OfficeStations.Desk,
    };

    private static (string State, string Station, string? Label)? Shown(string presenceEvent, string? wait, string? tool) => presenceEvent switch
    {
        OfficePresenceEvents.SessionStart => (OfficeStates.Idle, OfficeStations.Desk, null),
        OfficePresenceEvents.SessionEnd => (OfficeStates.Done, OfficeStations.Door, null),
        OfficePresenceEvents.Prompt or OfficePresenceEvents.ToolEnd
            or OfficePresenceEvents.SubagentStart or OfficePresenceEvents.SubagentStop => (OfficeStates.Thinking, OfficeStations.Desk, null),
        OfficePresenceEvents.ToolStart => (OfficeStates.Working, Station(tool), OfficeStationMap.Caption(tool)),
        OfficePresenceEvents.Waiting => (OfficeStates.Waiting, OfficeStations.UserDesk, wait == "input" ? "Needs input" : "Needs permission"),
        OfficePresenceEvents.TurnEnd => (OfficeStates.Idle, OfficeStations.Desk, "Finished"),
        OfficePresenceEvents.TurnFailed => (OfficeStates.Alert, OfficeStations.Desk, "Failed"),
        // Thinking, not idle: idle would read as finished.
        OfficePresenceEvents.Compact => (OfficeStates.Thinking, OfficeStations.Desk, "Tidying up"),
        _ => null,
    };

    private static string? ToolName(JsonElement body)
        => Text(body, "tool") is { } tool && Tool().IsMatch(tool) ? tool : null;

    private static long At(JsonElement body)
        => body.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.Number && at.TryGetInt64(out var ms) && ms > 0
            ? ms
            : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string? Text(JsonElement body, string name)
        => body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"^[A-Za-z0-9-]{8,64}\z")]
    private static partial Regex SessionId();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}\z")]
    private static partial Regex SubagentId();

    [GeneratedRegex(@"^[A-Za-z0-9_.:-]{1,64}\z")]
    private static partial Regex Tool();
}
