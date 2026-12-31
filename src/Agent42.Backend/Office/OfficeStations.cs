namespace Agent42.Backend;

/// <summary>
/// Which station an avatar walks to for a tool (ADR 0173). Looks at the tool NAME only, never its input or result. A name this table does not
/// know is an outside tool (an MCP server's), so it uses the outside line; the built-in housekeeping tools stay at the avatar's own desk.
/// </summary>
public static class OfficeStationMap
{
    private static readonly string[] Library = ["web_search", "read_web_page", "webdocumentfetch", "searxng"];
    private static readonly string[] Cabinets = ["search_documents", "read_document", "attachments", "read_past_chat", "search_past_chats", "recall_memory"];
    private static readonly string[] DeskPrefixes =
    [
        "get_", "list_", "read_fleet", "read_skill", "read_recent", "load_skill", "run_in_background", "start_fleet",
        "stop_fleet", "rerun_fleet", "analyze_fleet", "send_push", "reminders", "lease", "skill", "update_shared_state",
    ];

    /// <summary>The station for a tool name.</summary>
    public static string For(string? toolName)
    {
        var name = toolName ?? "";
        if (Library.Contains(name, StringComparer.Ordinal))
        {
            return OfficeStations.Library;
        }

        if (Cabinets.Contains(name, StringComparer.Ordinal))
        {
            return OfficeStations.Cabinets;
        }

        if (name == Agent42.Agents.LogbookReport.ToolName)
        {
            return OfficeStations.Cabinets;
        }

        if (name == "ask_agent")
        {
            return OfficeStations.Meeting;
        }

        if (name == "generate_image")
        {
            return OfficeStations.Studio;
        }

        if (name.StartsWith("canvas", StringComparison.Ordinal))
        {
            return OfficeStations.Whiteboard;
        }

        return name.Length == 0 || DeskPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal)) ? OfficeStations.Desk : OfficeStations.Phone;
    }

    /// <summary>A short caption from a tool name: underscores to spaces, letters, digits and a few separators only, capped.</summary>
    public static string? Caption(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return null;
        }

        var clean = new string([.. toolName.Where(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or ':')]).Replace('_', ' ');
        return clean.Length == 0 ? null : clean.Length <= 40 ? clean : clean[..40];
    }
}
