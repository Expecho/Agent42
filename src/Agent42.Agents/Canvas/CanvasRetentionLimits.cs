namespace Agent42.Agents;

/// <summary>
/// The idle-retention presets and sweep cadence of a canvas (ADR 0166 amendment, plan 3 item B), in the shape of
/// <see cref="RetentionLimits"/> (ADR 0140). Retention is OPT-IN per canvas: 0 days (the default) keeps a canvas forever, because
/// deleting a user's data by default is the wrong direction. Every number here is a default, UNMEASURED (no production data when
/// it was set); revisit it with the <c>canvas.retention.deleted</c> numbers.
/// </summary>
public static class CanvasRetentionLimits
{
    /// <summary>Retention off. The default of every canvas: nothing is ever swept.</summary>
    public const int Off = 0;

    /// <summary>The idle windows the owner can pick, in days: 30, 90 and 365. <see cref="Off"/> is the fourth choice.</summary>
    public static readonly IReadOnlyList<int> Presets = [30, 90, 365];

    /// <summary>
    /// The reserved Orleans reminder name of the per-user canvas sweep, on the canvas index grain. Nothing else may register a
    /// reminder with this prefix (ADR 0140's convention).
    /// </summary>
    public const string SweepReminderName = "__canvassweep";

    /// <summary>The shortest sweep period; Orleans reminders fire at most once a minute.</summary>
    public static readonly TimeSpan MinSweepPeriod = TimeSpan.FromMinutes(15);

    /// <summary>The longest sweep period. With the smallest preset (30 days) the clamp always lands here.</summary>
    public static readonly TimeSpan MaxSweepPeriod = TimeSpan.FromHours(6);

    /// <summary>True for <see cref="Off"/> or one of <see cref="Presets"/>.</summary>
    public static bool IsValid(int days) => days == Off || Presets.Contains(days);

    /// <summary>How often the sweep runs for the SHORTEST window of a user's canvases: <c>Clamp(window / 4, 15 min, 6 h)</c>.</summary>
    public static TimeSpan SweepPeriod(TimeSpan window)
    {
        var quarter = window / 4;
        return quarter < MinSweepPeriod ? MinSweepPeriod : quarter > MaxSweepPeriod ? MaxSweepPeriod : quarter;
    }
}

/// <summary>
/// Widget expiry (ADR 0166 amendment): an opt-in, per-widget "remove after N hours" that the same <c>__canvassweep</c> reminder enforces.
/// 0 (the default of every widget) keeps it forever. Hours, not minutes: the sweep runs every 15 minutes, so a finer unit would be a
/// false promise.
/// </summary>
public static class CanvasWidgetExpiryLimits
{
    /// <summary>No expiry. The default of every widget: nothing is ever removed unless somebody asked.</summary>
    public const int Off = 0;

    /// <summary>The longest lifetime, 365 days.</summary>
    public const int MaxHours = 8760;

    /// <summary>True for <see cref="Off"/> or 1 to <see cref="MaxHours"/>.</summary>
    public static bool IsValid(int hours) => hours is >= Off and <= MaxHours;
}
