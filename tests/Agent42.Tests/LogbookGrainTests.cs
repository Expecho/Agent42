using Agent42.Agents;
using Microsoft.Extensions.DependencyInjection;

namespace Agent42.Tests;

/// <summary>The stored logbook (ADR 0185) through its writer: upsert, daily merge, the month budget, retention, clear and delete by source.</summary>
public sealed class LogbookGrainTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private static readonly LogbookQuery Everything = new(null, null, null, null, null, null, 10_000);

    private IServiceProvider Silo => Cluster.GetSiloServiceProvider(Cluster.Primary!.SiloAddress);

    private DateTimeOffset Now => Silo.GetRequiredService<TimeProvider>().GetUtcNow();

    private ILogbookWriter Writer => Silo.GetRequiredService<ILogbookWriter>();

    private ILogbookGrain Index(string user) => Cluster.GrainFactory.GetGrain<ILogbookGrain>(user);

    private async Task<List<LogbookEntry>> EntriesAsync(string user)
    {
        var entries = new List<LogbookEntry>();
        foreach (var month in (await Index(user).GetAsync()).Months)
        {
            entries.AddRange(await Cluster.GrainFactory.Month(user, month).QueryAsync(Everything));
        }

        return entries;
    }

    private static LogbookWork Work(string key, string outcome = LogbookOutcomes.Done, bool daily = false, string summary = "It worked.")
        => new(LogbookKinds.Fleet, key, "fleet", "Fleet", "Title of " + key, summary, outcome, daily);

    [Fact]
    public async Task TheSameKey_UpdatesTheEntry()
    {
        const string user = "logbook-upsert";
        var started = Now;
        var first = await Writer.WriteAsync(user, Work("fleet:1") with { StartedAt = started });
        var second = await Writer.WriteAsync(user, Work("fleet:1", LogbookOutcomes.Interrupted) with { StartedAt = started });
        await Writer.WriteAsync(user, Work("fleet:2") with { StartedAt = started });

        Assert.Equal(first, second);
        var entries = await EntriesAsync(user);
        Assert.Equal(2, entries.Count);
        var entry = entries.Single(e => e.Id == first);
        Assert.Equal((LogbookOutcomes.Interrupted, 1), (entry.Outcome, entry.Runs));
    }

    [Fact]
    public async Task ADailySource_KeepsOneEntryPerDay_WithACountAndTheLatestOutcome()
    {
        const string user = "logbook-daily";
        // A fixed moment on the next UTC noon, so the runs cannot straddle midnight.
        var noon = new DateTimeOffset(Now.UtcDateTime.Date, TimeSpan.Zero).AddHours(12);
        await Writer.WriteAsync(user, Work("reminder:c:r", daily: true) with { StartedAt = noon, FinishedAt = noon });
        await Writer.WriteAsync(user, Work("reminder:c:r", LogbookOutcomes.Failed, daily: true) with { StartedAt = noon.AddHours(1), FinishedAt = noon.AddHours(1) });
        await Writer.WriteAsync(user, Work("reminder:c:r", daily: true) with { StartedAt = noon.AddDays(-1), FinishedAt = noon.AddDays(-1) });

        var entries = await EntriesAsync(user);

        Assert.Equal(2, entries.Count);
        var today = entries.MaxBy(e => e.FinishedAt)!;
        Assert.Equal((2, LogbookOutcomes.Failed, noon, noon.AddHours(1)), (today.Runs, today.Outcome, today.StartedAt, today.FinishedAt));
    }

    [Fact]
    public async Task ADay_IsTheUsersOwn()
    {
        const string user = "logbook-zone";
        var profile = Cluster.GrainFactory.GetGrain<IUserProfileGrain>(user);
        await profile.SaveAsync(await profile.GetAsync() with { TimeZone = "Asia/Tokyo" });
        // 14:00 and 16:00 UTC are two days in Tokyo.
        var date = new DateTimeOffset(Now.UtcDateTime.Date, TimeSpan.Zero);

        await Writer.WriteAsync(user, Work("reminder:c:r", daily: true) with { FinishedAt = date.AddHours(14) });
        await Writer.WriteAsync(user, Work("reminder:c:r", daily: true) with { FinishedAt = date.AddHours(16) });

        Assert.Equal(2, (await EntriesAsync(user)).Count);
    }

    [Fact]
    public async Task AFullMonth_CutsTheOldestSummaries_ThenRefuses_AndDropsNothing()
    {
        const string user = "logbook-full";
        var month = Cluster.GrainFactory.Month(user, "2026-12");
        var at = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        LogbookEntry Entry(int i) => new() { Id = $"e{i:D6}", Title = "t", Summary = new string('x', 100_000), FinishedAt = at.AddMinutes(i) };

        var written = 0;
        while (await month.UpsertAsync(Entry(written), false, null) == LogbookWriteStatus.Written && written < 5_000)
        {
            written++;
        }

        var kept = await month.QueryAsync(Everything);
        Assert.InRange(written, 20, 4_999);
        Assert.Equal(written, kept.Count);
        Assert.InRange(kept.Sum(LogbookLimits.EstimateBytes), 1, LogbookLimits.MaxMonthBytes);
        Assert.Equal(LogbookLimits.TrimmedSummary, kept[^1].Summary.Length);
    }

    [Fact]
    public async Task AMonth_LeavesAYearAfterItsLastDay()
    {
        const string user = "logbook-retention";
        var month = LogbookMonths.Of(Now);
        await Writer.WriteAsync(user, Work("fleet:old"));
        var end = DateTimeOffset.Parse(month + "-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture).AddMonths(1);

        Fixture.AdvanceClock(end - Now + LogbookLimits.Retention - TimeSpan.FromHours(1));
        Assert.Single(await EntriesAsync(user));

        Fixture.AdvanceClock(TimeSpan.FromHours(2));
        Assert.Empty((await Index(user).GetAsync()).Months);
        Assert.Empty(await Cluster.GrainFactory.Month(user, month).QueryAsync(Everything));
    }

    [Fact]
    public async Task ClearedEntries_DoNotComeBackFromALateWrite()
    {
        const string user = "logbook-clear";
        var before = Now;
        await Writer.WriteAsync(user, Work("fleet:1"));

        await Index(user).ClearAsync();
        Assert.Empty(await EntriesAsync(user));
        Assert.Null(await Writer.WriteAsync(user, Work("fleet:1") with { StartedAt = before, FinishedAt = before }));
        Assert.Empty(await EntriesAsync(user));

        Fixture.AdvanceClock(TimeSpan.FromSeconds(1));
        Assert.NotNull(await Writer.WriteAsync(user, Work("fleet:2")));
        Assert.Single(await EntriesAsync(user));
    }

    [Fact]
    public async Task DeleteBySource_TakesOnlyThatSource()
    {
        const string user = "logbook-source";
        await Writer.WriteAsync(user, Work("a") with { SourceConversationId = "c1" });
        await Writer.WriteAsync(user, Work("b") with { SourceTaskId = "c1" });
        await Writer.WriteAsync(user, Work("c"));

        await Agent42.Backend.LogbookReader.RemoveBySourceAsync(Cluster.GrainFactory, user, "c1", null);
        Assert.Equal(["Title of b", "Title of c"], (await EntriesAsync(user)).Select(e => e.Title).Order());

        await Agent42.Backend.LogbookReader.RemoveBySourceAsync(Cluster.GrainFactory, user, null, "c1");
        Assert.Equal("Title of c", Assert.Single(await EntriesAsync(user)).Title);
    }

    [Fact]
    public async Task Seen_OnlyMovesForward_AndNeverPastNow()
    {
        var index = Index("logbook-seen");
        var now = Now;

        await index.MarkSeenAsync(now.AddMinutes(-1));
        await index.MarkSeenAsync(now.AddMinutes(-5));
        Assert.Equal(now.AddMinutes(-1), (await index.GetAsync()).LastSeenAt);

        await index.MarkSeenAsync(now.AddDays(3));
        Assert.InRange((await index.GetAsync()).LastSeenAt!.Value, now, now.AddMinutes(1));
    }
}
