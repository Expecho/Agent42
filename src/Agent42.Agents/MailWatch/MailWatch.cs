namespace Agent42.Agents;

/// <summary>What a mail watch follows (ADR 0162): one Gmail thread, or everything matching a Gmail query.</summary>
[GenerateSerializer, Alias("MailWatchKind")]
public enum MailWatchKind
{
    Thread = 0,
    Query = 1,
}

/// <summary>
/// One mail watch of a conversation (ADR 0162), persisted in <see cref="AgentGrainState.MailWatches"/>. Immutable: the
/// poller returns a changed copy and the grain swaps it in only after every await of that watch's poll, because an
/// <c>AlwaysInterleave</c> state write can run mid-tick. <see cref="SeenMessageIds"/> is a <see cref="List{T}"/>,
/// never an <c>IReadOnlyList</c> (a collection expression into one breaks the Cosmos JSON path, CLAUDE.md rule 2).
/// </summary>
[GenerateSerializer, Alias("MailWatch")]
public sealed record MailWatch
{
    [Id(0)] public string Name { get; init; } = "";

    [Id(1)] public MailWatchKind Kind { get; init; }

    /// <summary>The MCP server the watch polls through (<see cref="McpServerTools.ServerId"/>).</summary>
    [Id(2)] public string ServerId { get; init; } = "";

    [Id(3)] public string? ThreadId { get; init; }

    [Id(4)] public string? Query { get; init; }

    [Id(5)] public string Goal { get; init; } = "";

    [Id(6)] public int CheckEveryMinutes { get; init; } = MailWatchLimits.DefaultCheckEveryMinutes;

    [Id(7)] public DateTimeOffset CreatedUtc { get; init; }

    [Id(8)] public DateTimeOffset ExpiresUtc { get; init; }

    [Id(9)] public DateTimeOffset NextCheckUtc { get; init; }

    [Id(10)] public List<string> SeenMessageIds { get; init; } = [];

    [Id(11)] public int TurnsTriggered { get; init; }

    [Id(12)] public int ConsecutiveFailures { get; init; }

    [Id(13)] public bool FailureNotified { get; init; }
}

/// <summary>A mail-watch turn that started and has not ended (ADR 0175). A class with initialisers, like <see cref="BackgroundRunRecord"/> (CLAUDE.md rule 2).</summary>
[GenerateSerializer, Alias("PendingMailTurn")]
public sealed class PendingMailTurn
{
    [Id(0)] public string Prompt { get; set; } = "";

    [Id(1)] public DateTimeOffset StartedUtc { get; set; }

    /// <summary>How many times it was re-run after an interruption. One is the limit.</summary>
    [Id(2)] public int Attempts { get; set; }
}
