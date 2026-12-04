using System.Globalization;
using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>
/// The pure clock-time schedule maths (no grain, no Orleans). Real IANA ids: on Linux CI they resolve through
/// tzdata; on a Windows dev host .NET maps IANA ids through ICU, so the same ids work there too.
/// 2026 DST in Europe/Amsterdam: spring forward Sun 29 Mar (02:00 -> 03:00), fall back Sun 25 Oct (03:00 -> 02:00).
/// </summary>
public class ReminderScheduleTests
{
    private const string Zone = "Europe/Amsterdam";

    private static readonly DateTimeOffset Now = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static ReminderSchedule Create(
        string at, string? repeat = null, int? every = null, string? days = null, DateTimeOffset? now = null)
    {
        var ok = ReminderSchedule.TryCreate(Zone, at, repeat, every, days, now ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), out var s, out var error);
        Assert.True(ok, error);
        return s!;
    }

    private static string Local(DateTimeOffset? instant)
    {
        Assert.NotNull(instant);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(Zone);
        return TimeZoneInfo.ConvertTime(instant.Value, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    private static DateTimeOffset Utc(string iso) =>
        DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    [Fact]
    public void NextOccurrence_Once_IsTheAtInstantThenNull()
    {
        var s = Create("2026-12-02T15:00");
        var first = s.NextOccurrence(Now);
        Assert.Equal("2026-12-02 15:00", Local(first));
        Assert.Null(s.NextOccurrence(first!.Value));
    }

    [Theory]
    [InlineData("daily", 1, null, "2026-12-01T07:30", "2026-12-01T10:00:00Z", "2026-12-02 07:30")]
    [InlineData("daily", 3, null, "2026-12-01T07:30", "2026-12-01T10:00:00Z", "2026-12-04 07:30")]
    [InlineData("weekdays", 1, null, "2026-12-04T07:30", "2026-12-04T10:00:00Z", "2026-12-07 07:30")] // Fri -> Mon
    [InlineData("weekly", 1, "mon,wed", "2026-12-01T07:30", "2026-12-02T10:00:00Z", "2026-12-07 07:30")]
    [InlineData("weekly", 2, "mon", "2026-12-07T07:30", "2026-12-07T10:00:00Z", "2026-12-21 07:30")] // every 2 weeks
    [InlineData("weekly", 1, null, "2026-12-03T09:00", "2026-12-03T10:00:00Z", "2026-12-10 09:00")] // default: the anchor's weekday
    [InlineData("monthly", 1, null, "2026-12-15T09:00", "2026-12-16T10:00:00Z", "2027-01-15 09:00")]
    [InlineData("monthly", 2, null, "2026-12-15T09:00", "2026-12-16T10:00:00Z", "2027-02-15 09:00")]
    public void NextOccurrence_Recurrence(string repeat, int every, string? days, string at, string afterUtc, string expected)
    {
        var s = Create(at, repeat, every, days);
        Assert.Equal(expected, Local(s.NextOccurrence(Utc(afterUtc))));
    }

    [Fact]
    public void NextOccurrence_StrictlyAfter_SkipsAnOccurrenceExactlyAtTheInstant()
    {
        var s = Create("2026-12-01T07:30", ReminderSchedule.Daily);
        var due = s.NextOccurrence(Utc("2026-12-01T06:00:00Z")); // 07:30 local = 06:30Z
        Assert.Equal("2026-12-01 07:30", Local(due));
        Assert.Equal("2026-12-02 07:30", Local(s.NextOccurrence(due!.Value)));
    }

    [Fact]
    public void NextOccurrence_LongOutage_LandsOnTheFirstOccurrenceAfterNow()
    {
        var s = Create("2026-12-01T07:30", ReminderSchedule.Daily);
        // Ten days later: the missed ones are skipped, not replayed.
        Assert.Equal("2026-12-11 07:30", Local(s.NextOccurrence(Utc("2026-12-10T12:00:00Z"))));
    }

    [Fact]
    public void NextOccurrence_Dst_DailyStaysAtTheSameLocalTime()
    {
        var s = Create("2026-03-27T07:30", ReminderSchedule.Daily);
        var cursor = Utc("2026-03-27T12:00:00Z");
        var seen = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var next = s.NextOccurrence(cursor)!.Value;
            seen.Add(Local(next));
            cursor = next;
        }

        Assert.Equal(["2026-03-28 07:30", "2026-03-29 07:30", "2026-03-30 07:30"], seen);
        // 07:30 on the 28th is 06:30Z (CET), on the 29th 05:30Z (CEST): the UTC gap is 23h, not 24h.
        var on28 = s.NextOccurrence(Utc("2026-03-27T12:00:00Z"))!.Value;
        Assert.Equal(TimeSpan.FromHours(23), s.NextOccurrence(on28)!.Value - on28);
    }

    [Fact]
    public void NextOccurrence_Dst_FallBackStaysAtTheSameLocalTime()
    {
        var s = Create("2026-10-24T07:30", ReminderSchedule.Daily);
        Assert.Equal("2026-10-25 07:30", Local(s.NextOccurrence(Utc("2026-10-24T12:00:00Z"))));
        Assert.Equal("2026-10-26 07:30", Local(s.NextOccurrence(Utc("2026-10-25T12:00:00Z"))));
    }

    [Fact]
    public void NextOccurrence_Dst_NonexistentLocalTime_ResolvesAfterTheGap()
    {
        // 02:30 on 29 Mar 2026 does not exist in Amsterdam: the first valid instant after the gap is 03:00 CEST.
        var s = Create("2026-03-28T02:30", ReminderSchedule.Daily);
        var gapDay = s.NextOccurrence(Utc("2026-03-28T12:00:00Z"));
        Assert.Equal("2026-03-29 03:00", Local(gapDay));
        Assert.Equal(Utc("2026-03-29T01:00:00Z"), gapDay);
        // The cadence is not moved: the next day is 02:30 again.
        Assert.Equal("2026-03-30 02:30", Local(s.NextOccurrence(gapDay!.Value)));
    }

    [Fact]
    public void NextOccurrence_Dst_AmbiguousLocalTime_TakesTheFirstOccurrence()
    {
        // 02:30 on 25 Oct 2026 happens twice; the first is still CEST (00:30Z).
        var s = Create("2026-10-24T02:30", ReminderSchedule.Daily);
        Assert.Equal(Utc("2026-10-25T00:30:00Z"), s.NextOccurrence(Utc("2026-10-24T12:00:00Z")));
    }

    [Fact]
    public void NextOccurrence_MonthEnd_Clamps()
    {
        var s = Create("2026-01-31T09:00", ReminderSchedule.Monthly);
        var cursor = Utc("2026-01-31T12:00:00Z");
        var seen = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            var next = s.NextOccurrence(cursor)!.Value;
            seen.Add(Local(next));
            cursor = next;
        }

        // February clamps to the 28th, March returns to the 31st, April clamps to the 30th: the anchor day holds.
        Assert.Equal(["2026-02-28 09:00", "2026-03-31 09:00", "2026-04-30 09:00", "2026-05-31 09:00"], seen);
    }

    [Fact]
    public void Describe_NamesTheCadenceAndZone()
    {
        Assert.Equal("every 2 weeks on Mon, Wed at 07:30 (Europe/Amsterdam)",
            Create("2026-12-07T07:30", ReminderSchedule.Weekly, 2, "wed,monday").Describe());
        Assert.Equal("once at 15:00 (Europe/Amsterdam)", Create("2026-12-02T15:00").Describe());
    }

    [Theory]
    [InlineData("tomorrow 9am", null, null, null, "yyyy-MM-ddTHH:mm")]
    [InlineData("2026-11-30T09:00", null, null, null, "in the past")] // before Now
    [InlineData("2026-12-02T09:00", "fortnightly", null, null, "`repeat` must be one of")]
    [InlineData("2026-12-02T09:00", "weekdays", 2, null, "must be 1 for repeat 'weekdays'")]
    [InlineData("2026-12-02T09:00", "once", 2, null, "must be 1 for repeat 'once'")]
    [InlineData("2026-12-02T09:00", "daily", 0, null, "`every` must be between")]
    [InlineData("2026-12-02T09:00", "daily", 101, null, "`every` must be between")]
    [InlineData("2026-12-02T09:00", "daily", null, "mon", "only applies to repeat 'weekly'")]
    [InlineData("2026-12-02T09:00", "weekly", null, "funday", "unknown day 'funday'")]
    public void TryCreate_InvalidArguments_AreRefusedWithASpecificMessage(
        string at, string? repeat, int? every, string? days, string expectedFragment)
    {
        var ok = ReminderSchedule.TryCreate(Zone, at, repeat, every, days, Now, out var schedule, out var error);

        Assert.False(ok);
        Assert.Null(schedule);
        Assert.Contains(expectedFragment, error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryCreate_UnknownZone_IsRefused()
    {
        var ok = ReminderSchedule.TryCreate("Nope/Zone", "2026-12-02T09:00", null, null, null, Now, out _, out var error);
        Assert.False(ok);
        Assert.Contains("not available", error, StringComparison.Ordinal);
    }

    [Fact]
    public void DueTimeFor_NeverDropsBelowTheOrleansFloor()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), SchedulingLimits.DueTimeFor(Now.AddSeconds(5), Now));
        Assert.Equal(TimeSpan.FromHours(3), SchedulingLimits.DueTimeFor(Now.AddHours(3), Now));
    }
}
