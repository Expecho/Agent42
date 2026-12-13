namespace Agent42.Agents;

/// <summary>
/// The names, caps, allowed kinds and link format of the chat's canvas tools (plan canvas-chat-push, the shape of
/// <see cref="BackgroundRunToolLimits"/> and <see cref="FleetToolLimits"/>). The descriptions are the shared
/// <see cref="CanvasToolDescriptions"/> constants, so the MCP surface and the chat cannot drift.
/// </summary>
public static class CanvasToolLimits
{
    /// <summary>The list tool's protocol name (the same word the MCP surface uses).</summary>
    public const string ListToolName = CanvasToolDescriptions.ListName;

    /// <summary>The push tool's protocol name.</summary>
    public const string PushToolName = CanvasToolDescriptions.ChatPushName;

    /// <summary>The update tool's protocol name.</summary>
    public const string UpdateToolName = CanvasToolDescriptions.ChatUpdateName;

    /// <summary>All three tool names: the set a Copilot chat and an <c>ask_agent</c> binding never get.</summary>
    public static IReadOnlySet<string> ToolNames { get; } =
        new HashSet<string>([ListToolName, PushToolName, UpdateToolName], StringComparer.Ordinal);

    /// <summary>
    /// Canvas writes (pushes and updates) one turn may make. A turn that needs more than a handful of widgets is a model loop, not a
    /// dashboard; the per-canvas cap (100 widgets) and the per-author write limiter stay as the backstops. Counted per run on the
    /// <see cref="TurnContext"/> (ADR 0106), identically for an interactive turn and a background run.
    /// </summary>
    public const int MaxPushesPerTurn = 10;

    /// <summary>
    /// The kinds a chat may push: everything except <c>html</c> and <c>image</c> (P1). A chat that read untrusted web or email content
    /// must not put code or a third-party-loading image in front of the owner and, later, share viewers.
    /// </summary>
    public static IReadOnlyList<CanvasWidgetKind> AllowedKinds { get; } =
    [
        CanvasWidgetKind.Markdown, CanvasWidgetKind.Text, CanvasWidgetKind.Status, CanvasWidgetKind.Url,
        CanvasWidgetKind.Table, CanvasWidgetKind.Chart, CanvasWidgetKind.Diagram,
        CanvasWidgetKind.Metric, CanvasWidgetKind.Checklist, CanvasWidgetKind.Log,
        CanvasWidgetKind.Code,
    ];

    /// <summary>The allowed kinds as a comma-separated list, for refusal messages.</summary>
    public static string AllowedKindNames { get; } = string.Join(", ", AllowedKinds.Select(CanvasWidgetKinds.Name));

    /// <summary>The prefix of a chat author's id: <c>chat:{conversationId}</c> (P2).</summary>
    public const string AuthorIdPrefix = "chat:";

    /// <summary>The author a chat writes as. The id comes from the grain key (never a model argument); the name is a mutable label.</summary>
    public static CanvasAuthor ChatAuthor(string conversationId, string? agentName)
        => new(AuthorIdPrefix + conversationId, string.IsNullOrWhiteSpace(agentName) ? "Chat" : agentName.Trim(), CanvasAuthorKind.Chat);

    /// <summary>The owner page focused on one widget. Plain text the model writes into its reply (P3).</summary>
    public static string WidgetLink(string canvasId, string widgetId)
        => $"/canvas/?c={Uri.EscapeDataString(canvasId)}&w={Uri.EscapeDataString(widgetId)}";
}
