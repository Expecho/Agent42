namespace Agent42.Backend;

/// <summary>
/// The limits of single-agent background runs (ADR 0165), bound from the <c>BackgroundRuns</c> section. They are an independent budget:
/// they share no limiter with fleet tasks (<c>Fleet:MaxConcurrentTasks</c>) or chat-gateway turns (<c>MaxConcurrentTurns</c>), and during a
/// revision rollover two replicas allow twice these caps (accepted, ADR 0165).
/// </summary>
public sealed class BackgroundRunOptions
{
    public const string SectionName = "BackgroundRuns";

    /// <summary>Kill switch. Off, every start is refused and the composer toggle is hidden.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The duration watchdog: a run past this is stopped, exactly as the Stop button stops it.</summary>
    public double MaxDurationMinutes { get; set; } = 30;

    /// <summary>Running runs across all users in this process. A user can have only one (fixed).</summary>
    public int MaxConcurrentRuns { get; set; } = 2;

    /// <summary>
    /// Model calls one run may make before it is told to wrap up with no tools. The framework's own function-invoking client stops at 40
    /// (measured from its documentation, ADR 0165 spike), so this stays below it to be the cap that actually applies.
    /// </summary>
    public int MaxToolIterations { get; set; } = 25;

    /// <summary>Added to the duration to get the deadline after which the crash backstop first looks.</summary>
    public int ReminderGraceMinutes { get; set; } = 2;

    /// <summary>
    /// How many times an interrupted run is automatically re-driven (ADR 0175, amending 0165). One by default; 0 turns it off. A re-drive happens only when the
    /// run's turn log shows read-only tools alone, and the user is told by a push.
    /// </summary>
    public int MaxRedrives { get; set; } = 1;

    public TimeSpan MaxDuration => TimeSpan.FromMinutes(Math.Max(0.01, MaxDurationMinutes));

    public TimeSpan Deadline => MaxDuration + TimeSpan.FromMinutes(Math.Max(0, ReminderGraceMinutes));
}
