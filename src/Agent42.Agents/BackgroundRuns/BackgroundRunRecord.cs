namespace Agent42.Agents;

/// <summary>
/// The state of a single-agent background run (ADR 0165), written on the RUN's own conversation grain: which chat started it,
/// when, and how it ended. A trailing <c>[Id(n)]</c> on <c>AgentGrainState</c> defaulting to null, so old Cosmos state reads as
/// null (CLAUDE.md rule 2). A class with property initialisers, not a positional record (gotcha "A record parameter a Cosmos
/// document lacks binds to <c>null</c>").
/// </summary>
[GenerateSerializer]
[Alias("Agent42.Agents.BackgroundRunRecord")]
public sealed class BackgroundRunRecord
{
    /// <summary>The run's id (the child conversation id).</summary>
    [Id(0)]
    public string RunId { get; set; } = "";

    /// <summary>The conversation that started the run, which gets the result. Empty when the run was started from the composer with no origin.</summary>
    [Id(1)]
    public string OriginConversationId { get; set; } = "";

    [Id(2)]
    public DateTimeOffset StartedUtc { get; set; }

    [Id(3)]
    public DateTimeOffset? FinishedUtc { get; set; }

    /// <summary>One of <see cref="BackgroundRunStatus"/>.</summary>
    [Id(4)]
    public string Status { get; set; } = BackgroundRunStatus.Running;

    /// <summary>Why a run ended other than completed (a short, curated reason), or null.</summary>
    [Id(5)]
    public string? Reason { get; set; }

    /// <summary>When the duration watchdog stops the run, plus a grace. The crash-backstop reminder (<see cref="BackgroundRunLimits.ReminderName"/>) first fires after it.</summary>
    [Id(6)]
    public DateTimeOffset? DeadlineUtc { get; set; }

    /// <summary>How many times the run was automatically re-driven after an interruption (ADR 0175). Trailing <c>[Id(7)]</c>, so old state reads 0.</summary>
    [Id(7)]
    public int Attempts { get; set; }
}

/// <summary>The reserved reminder name and timing of the crash backstop (ADR 0165), the <c>__mailwatch</c> pattern.</summary>
public static class BackgroundRunLimits
{
    /// <summary>The reserved reminder a background run registers on its own conversation. Never a user's scheduled prompt.</summary>
    public const string ReminderName = "__bgrun";

    /// <summary>How often the backstop looks again while the run is still reported running (a rollover or a slow stop).</summary>
    public static readonly TimeSpan TickPeriod = TimeSpan.FromMinutes(5);
}

/// <summary>The statuses of a <see cref="BackgroundRunRecord"/>. A string, like the fleet's, so a new one needs no migration.</summary>
public static class BackgroundRunStatus
{
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Stopped = "stopped";
    public const string Interrupted = "interrupted";

    /// <summary>True for every status but <see cref="Running"/>.</summary>
    public static bool IsTerminal(string status) => status != Running;
}
