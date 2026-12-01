namespace Agent42.Agents;

/// <summary>
/// Fixed constants for clock-time reminders (the shape of <see cref="RetentionLimits"/>): not per-user and
/// not operator config. Orleans reminders are a fixed period with a one-minute floor, always recur, and a
/// missed tick is never replayed, so a clock-time reminder is registered with a short-lived <c>dueTime</c>
/// (the time to the next occurrence) and a <see cref="HeartbeatMinutes"/> period that only ever ticks after
/// an outage or a failed handler.
/// </summary>
public static class SchedulingLimits
{
    /// <summary>The Orleans period of a clock-time reminder, in minutes. A recovery tick lands at most this late.</summary>
    public const int HeartbeatMinutes = 60;

    /// <summary>
    /// How late an occurrence may run, in minutes. A later one is skipped (a recurring reminder moves on, a
    /// one-shot is dropped) instead of firing hours after the moment the user asked for.
    /// </summary>
    public const int GraceMinutes = 120;

    /// <summary>The largest <c>every</c> accepted ("every 100 days/weeks/months").</summary>
    public const int MaxEvery = 100;

    /// <summary>Orleans' reminder floor: a dueTime below this is rejected by the runtime.</summary>
    public const double MinimumDueMinutes = 1;

    /// <summary>
    /// The Orleans <c>dueTime</c> for an occurrence at <paramref name="nextUtc"/>, seen from <paramref name="nowUtc"/>:
    /// never below the one-minute floor, so an occurrence a few seconds away still registers.
    /// </summary>
    public static TimeSpan DueTimeFor(DateTimeOffset nextUtc, DateTimeOffset nowUtc)
    {
        var due = nextUtc - nowUtc;
        var floor = TimeSpan.FromMinutes(MinimumDueMinutes);
        return due < floor ? floor : due;
    }
}
