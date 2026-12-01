using System.Globalization;

namespace Agent42.Agents;

/// <summary>
/// A calendar schedule for a clock-time reminder, frozen in the zone it was created in. Pure data plus the
/// next-occurrence maths: no grain, no Orleans, no clock (every method takes the instant it needs).
///
/// <para>Only primitives are stored (a minutes-from-midnight int, a day-of-week bitmask, an ISO date string for
/// the cadence anchor, the IANA id) so the record round-trips on the Cosmos JSON path with no surprises. It
/// lives in the flat <c>Agent42.Agents</c> namespace with an alias because Cosmos grain storage writes
/// <c>$type</c> with the CLR name (ADR 0039).</para>
///
/// <para><b>Calendar rules.</b> The local time may not exist (spring-forward gap) — it resolves to the first
/// valid instant after the gap — or be ambiguous (fall-back), which resolves to the first occurrence.
/// Monthly on the 29th-31st clamps to the last day of a short month without moving the anchor day. "Every N"
/// counts from <see cref="AnchorDate"/>, the local date of the first occurrence, so "every 2 weeks" stays on
/// the same fortnight.</para>
/// </summary>
[GenerateSerializer]
[Alias("Agent42.Agents.ReminderSchedule")]
public sealed record ReminderSchedule(
    [property: Id(0)] string TimeZoneId,
    [property: Id(1)] int MinutesOfDay,
    [property: Id(2)] string Repeat,
    [property: Id(3)] int Every,
    [property: Id(4)] int DaysOfWeekMask,
    [property: Id(5)] string AnchorDate)
{
    public const string Once = "once";
    public const string Daily = "daily";
    public const string Weekdays = "weekdays";
    public const string Weekly = "weekly";
    public const string Monthly = "monthly";

    private static readonly string[] Repeats = [Once, Daily, Weekdays, Weekly, Monthly];
    private static readonly string[] AtFormats = ["yyyy-MM-ddTHH:mm", "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm:ss"];

    // The stored zone, or UTC when this host cannot resolve it (a missing tz database). A schedule is only ever
    // created with a resolvable zone, so this is the fire-time fallback; ZoneAvailable lets the caller log it.
    private TimeZoneInfo ResolveZone() => TryFindZone() ?? TimeZoneInfo.Utc;

    /// <summary>False when the stored zone cannot be resolved here and the maths fell back to UTC.</summary>
    public bool ZoneAvailable => TryFindZone() is not null;

    private TimeZoneInfo? TryFindZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId);
        }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    }

    /// <summary>True for a one-shot (it fires once and is then removed).</summary>
    public bool IsOnce => Repeat == Once;

    /// <summary>
    /// Validates the model's arguments and builds the schedule, or returns a specific message saying what is
    /// wrong. <paramref name="at"/> is local time in <paramref name="timeZoneId"/> (<c>yyyy-MM-ddTHH:mm</c>) and
    /// must be in the future; for a recurring reminder it is the anchor of the cadence.
    /// </summary>
    public static bool TryCreate(
        string timeZoneId, string? at, string? repeat, int? every, string? daysOfWeek,
        DateTimeOffset nowUtc, out ReminderSchedule? schedule, out string error)
    {
        schedule = null;
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            error = $"The timezone '{timeZoneId}' is not available on this server.";
            return false;
        }

        if (!DateTime.TryParseExact(at?.Trim(), AtFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            error = "`at` must be a local date and time like 2026-12-02T07:30 (yyyy-MM-ddTHH:mm), in the user's timezone.";
            return false;
        }

        var kind = string.IsNullOrWhiteSpace(repeat) ? Once : repeat.Trim().ToLowerInvariant();
        if (!Repeats.Contains(kind))
        {
            error = $"`repeat` must be one of: {string.Join(", ", Repeats)}.";
            return false;
        }

        var n = every ?? 1;
        if (!ValidateCadence(kind, n, daysOfWeek, local, out var mask, out error))
        {
            return false;
        }

        var candidate = new ReminderSchedule(
            timeZoneId, (int)local.TimeOfDay.TotalMinutes, kind, n, mask,
            DateOnly.FromDateTime(local).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        if (kind == Once && candidate.NextOccurrence(nowUtc) is null)
        {
            error = $"`at` ({local:yyyy-MM-ddTHH:mm}) is in the past in {timeZoneId}. Pick a future time.";
            return false;
        }

        if (kind != Once && ToInstant(zone, DateOnly.FromDateTime(local), candidate.MinutesOfDay) <= nowUtc)
        {
            error = $"`at` ({local:yyyy-MM-ddTHH:mm}) is in the past in {timeZoneId}. Pick the first future occurrence.";
            return false;
        }

        schedule = candidate;
        error = "";
        return true;
    }

    private static bool ValidateCadence(
        string kind, int every, string? daysOfWeek, DateTime local, out int mask, out string error)
    {
        mask = 0;
        error = "";
        if (every < 1 || every > SchedulingLimits.MaxEvery)
        {
            error = $"`every` must be between 1 and {SchedulingLimits.MaxEvery}.";
            return false;
        }

        if (kind is Once or Weekdays && every != 1)
        {
            error = $"`every` must be 1 for repeat '{kind}'.";
            return false;
        }

        if (kind != Weekly)
        {
            if (!string.IsNullOrWhiteSpace(daysOfWeek))
            {
                error = "`daysOfWeek` only applies to repeat 'weekly'.";
                return false;
            }

            return true;
        }

        if (string.IsNullOrWhiteSpace(daysOfWeek))
        {
            mask = 1 << (int)local.DayOfWeek;
            return true;
        }

        return TryParseDays(daysOfWeek, out mask, out error);
    }

    private static bool TryParseDays(string text, out int mask, out string error)
    {
        mask = 0;
        error = "";
        foreach (var part in text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var key = part.ToLowerInvariant();
            DayOfWeek? day = null;
            foreach (var d in Enum.GetValues<DayOfWeek>())
            {
                var full = d.ToString().ToLowerInvariant();
                if (key == full || key == full[..3])
                {
                    day = d;
                }
            }

            if (day is null)
            {
                error = $"`daysOfWeek` has an unknown day '{part}'. Use names like mon,wed,fri.";
                return false;
            }

            mask |= 1 << (int)day.Value;
        }

        if (mask == 0)
        {
            error = "`daysOfWeek` has no days. Use names like mon,wed,fri.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// The first occurrence strictly after <paramref name="afterUtc"/>, or null when there is none (a one-shot
    /// that has already happened). Counted from the anchor, never from "now", so it does not drift.
    /// </summary>
    public DateTimeOffset? NextOccurrence(DateTimeOffset afterUtc)
    {
        var zone = ResolveZone();
        var anchor = DateOnly.ParseExact(AnchorDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);

        if (IsOnce)
        {
            var at = ToInstant(zone, anchor, MinutesOfDay);
            return at > afterUtc ? at : null;
        }

        // One day back covers a spring-forward gap pushing an instant across midnight.
        var start = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(afterUtc, zone).DateTime).AddDays(-1);
        if (start < anchor)
        {
            start = anchor;
        }

        return Repeat == Monthly
            ? NextMonthly(zone, anchor, start, afterUtc)
            : NextByDay(zone, anchor, start, afterUtc);
    }

    private DateTimeOffset? NextByDay(TimeZoneInfo zone, DateOnly anchor, DateOnly start, DateTimeOffset afterUtc)
    {
        var anchorMonday = anchor.AddDays(-(((int)anchor.DayOfWeek + 6) % 7));
        for (var i = 0; i < (7 * Every) + 14; i++)
        {
            var date = start.AddDays(i);
            if (!Matches(date, anchor, anchorMonday))
            {
                continue;
            }

            var instant = ToInstant(zone, date, MinutesOfDay);
            if (instant > afterUtc)
            {
                return instant;
            }
        }

        return null;
    }

    private bool Matches(DateOnly date, DateOnly anchor, DateOnly anchorMonday)
    {
        switch (Repeat)
        {
            case Daily:
                return (date.DayNumber - anchor.DayNumber) % Every == 0;
            case Weekdays:
                return date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
            case Weekly:
                var monday = date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
                return ((monday.DayNumber - anchorMonday.DayNumber) / 7) % Every == 0
                    && (DaysOfWeekMask & (1 << (int)date.DayOfWeek)) != 0;
            default:
                return false;
        }
    }

    private DateTimeOffset? NextMonthly(TimeZoneInfo zone, DateOnly anchor, DateOnly start, DateTimeOffset afterUtc)
    {
        var first = new DateOnly(anchor.Year, anchor.Month, 1);
        var months = ((start.Year - anchor.Year) * 12) + start.Month - anchor.Month;
        for (var m = Math.Max(months, 0); m <= months + Every + 1; m++)
        {
            if (m % Every != 0)
            {
                continue;
            }

            var month = first.AddMonths(m);
            var day = Math.Min(anchor.Day, DateTime.DaysInMonth(month.Year, month.Month));
            var instant = ToInstant(zone, new DateOnly(month.Year, month.Month, day), MinutesOfDay);
            if (instant > afterUtc)
            {
                return instant;
            }
        }

        return null;
    }

    /// <summary>
    /// Wall-clock to instant. A time inside a spring-forward gap becomes the first valid instant after the gap;
    /// an ambiguous (fall-back) time takes its first occurrence.
    /// </summary>
    private static DateTimeOffset ToInstant(TimeZoneInfo zone, DateOnly date, int minutesOfDay)
    {
        var local = date.ToDateTime(TimeOnly.MinValue).AddMinutes(minutesOfDay);
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(1);
        }

        var offset = zone.IsAmbiguousTime(local)
            ? zone.GetAmbiguousTimeOffsets(local).Max()
            : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    /// <summary>An instant rendered as local time in the stored zone, e.g. "2026-12-02 07:30".</summary>
    public string FormatLocal(DateTimeOffset instant) =>
        TimeZoneInfo.ConvertTime(instant, ResolveZone()).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>A one-line description for the tool reply and logs, e.g. "every weekday at 07:30 (Europe/Amsterdam)".</summary>
    public string Describe()
    {
        var time = $"{MinutesOfDay / 60:00}:{MinutesOfDay % 60:00} ({TimeZoneId})";
        var cadence = Repeat switch
        {
            Daily => Every == 1 ? "every day" : $"every {Every} days",
            Weekdays => "every weekday",
            Weekly => (Every == 1 ? "every week" : $"every {Every} weeks") + " on " + DayNames(),
            Monthly => Every == 1 ? "every month" : $"every {Every} months",
            _ => "once",
        };
        return $"{cadence} at {time}";
    }

    private string DayNames() => string.Join(
        ", ",
        Enum.GetValues<DayOfWeek>().Where(d => (DaysOfWeekMask & (1 << (int)d)) != 0).Select(d => d.ToString()[..3]));
}
