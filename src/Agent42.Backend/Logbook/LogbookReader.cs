using System.Globalization;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>Where a page of the logbook ended. The month comes first: an entry is stored under the month its work began in, which can be earlier than the
/// one it finished in, so the finish time alone would skip it.</summary>
public sealed record LogbookCursor(string Month, DateTimeOffset At, string Id)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Month}|{At.UtcTicks}|{Id}");

    public static LogbookCursor? Parse(string text)
        => text.Split('|') is [{ Length: 7 } month, var ticks, var id]
            && DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            && long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out var at) && at <= DateTimeOffset.MaxValue.UtcTicks
            ? new LogbookCursor(month, new DateTimeOffset(at, TimeSpan.Zero), id)
            : null;
}

/// <summary>One page of entries. <paramref name="Next"/> is null at the end.</summary>
public sealed record LogbookPage(IReadOnlyList<LogbookEntry> Entries, string? Next, DateTimeOffset? LastSeenAt, IReadOnlyList<string> Projects);

/// <summary>Walks a user's logbook months, newest first (ADR 0185). At most fourteen of them, so there is no search index.</summary>
public static class LogbookReader
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 100;

    /// <summary>The next page of <paramref name="filter"/>; its own cursor fields and limit are ignored.</summary>
    public static async Task<LogbookPage> ReadAsync(IGrainFactory grains, string userId, LogbookQuery filter, LogbookCursor? before, int limit)
    {
        var overview = await grains.GetGrain<ILogbookGrain>(userId).GetAsync();
        var found = new List<(string Month, LogbookEntry Entry)>();
        foreach (var month in overview.Months.Where(m => before is null || string.CompareOrdinal(m, before.Month) <= 0))
        {
            var inMonth = before?.Month == month;
            var page = await grains.Month(userId, month).QueryAsync(filter with
            {
                BeforeAt = inMonth ? before!.At : null,
                BeforeId = inMonth ? before!.Id : null,
                // One more than asked, to know whether there is a next page.
                Limit = limit + 1 - found.Count,
            });
            found.AddRange(page.Select(e => (month, e)));
            if (found.Count > limit)
            {
                break;
            }
        }

        var shown = found.Take(limit).ToList();
        var next = found.Count > limit ? new LogbookCursor(shown[^1].Month, shown[^1].Entry.FinishedAt, shown[^1].Entry.Id).ToString() : null;
        return new LogbookPage(shown.ConvertAll(f => f.Entry), next, overview.LastSeenAt, overview.Projects);
    }

    /// <summary>Removes the entries made from a deleted conversation or fleet task.</summary>
    public static async Task RemoveBySourceAsync(IGrainFactory grains, string userId, string? conversationId, string? taskId)
    {
        var overview = await grains.GetGrain<ILogbookGrain>(userId).GetAsync();
        await Task.WhenAll(overview.Months.Select(m => grains.Month(userId, m).RemoveBySourceAsync(conversationId, taskId)));
    }
}
