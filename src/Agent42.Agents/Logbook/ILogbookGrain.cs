namespace Agent42.Agents;

/// <summary>What a reader needs before it walks the months.</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.LogbookOverview")]
public sealed record LogbookOverview(
    [property: Id(0)] List<string> Months,
    [property: Id(1)] DateTimeOffset? LastSeenAt,
    [property: Id(2)] List<string> Projects);

/// <summary>A user's logbook index (ADR 0185), keyed by user id: which months exist, what was seen, the recent projects. The entries are in
/// <see cref="ILogbookMonthGrain"/>, which never calls back.</summary>
[Alias("Agent42.Agents.ILogbookGrain")]
public interface ILogbookGrain : IGrainWithStringKey
{
    /// <summary>Lists <paramref name="month"/> before anything is written to it. Returns when the logbook was last cleared.</summary>
    [Alias("OpenMonthAsync")]
    Task<DateTimeOffset?> OpenMonthAsync(string month, string? project);

    /// <summary>The months, newest first. Deletes the expired ones.</summary>
    [Alias("GetAsync")]
    Task<LogbookOverview> GetAsync();

    /// <summary>Moves the "last seen" moment forward, never back or past now.</summary>
    [Alias("MarkSeenAsync")]
    Task MarkSeenAsync(DateTimeOffset at);

    /// <summary>Removes every entry finished up to now, and keeps a late write from bringing one back.</summary>
    [Alias("ClearAsync")]
    Task ClearAsync();
}

/// <summary>How a write to a month ended.</summary>
public enum LogbookWriteStatus
{
    Written,

    /// <summary>Not stored on purpose: cleared, expired, or the month is full.</summary>
    Dropped,

    /// <summary>The storage or the grain failed.</summary>
    Failed,
}

/// <summary>What a reader is looking for in one month.</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.LogbookQuery")]
public sealed record LogbookQuery(
    [property: Id(0)] string? Text,
    [property: Id(1)] string? Kind,
    [property: Id(2)] string? Outcome,
    [property: Id(3)] string? Project,
    [property: Id(4)] DateTimeOffset? BeforeAt,
    [property: Id(5)] string? BeforeId,
    [property: Id(6)] int Limit);

/// <summary>One month of a user's logbook, keyed <c>{userId}/{yyyy-MM}</c>.</summary>
[Alias("Agent42.Agents.ILogbookMonthGrain")]
public interface ILogbookMonthGrain : IGrainWithStringKey
{
    /// <summary>Adds the entry, or replaces the one with its id. With <paramref name="addRun"/> a replaced entry keeps its start and counts one run more.</summary>
    [Alias("UpsertAsync")]
    Task<LogbookWriteStatus> UpsertAsync(LogbookEntry entry, bool addRun, DateTimeOffset? clearedAt);

    /// <summary>The matching entries, latest finished first.</summary>
    [Alias("QueryAsync")]
    Task<IReadOnlyList<LogbookEntry>> QueryAsync(LogbookQuery query);

    [Alias("GetAsync")]
    Task<LogbookEntry?> GetAsync(string id);

    [Alias("RemoveAsync")]
    Task<bool> RemoveAsync(string id);

    /// <summary>Removes the entries made from a conversation or a fleet task.</summary>
    [Alias("RemoveBySourceAsync")]
    Task RemoveBySourceAsync(string? conversationId, string? taskId);

    [Alias("ClearAsync")]
    Task ClearAsync(DateTimeOffset at);

    /// <summary>Deletes the stored month.</summary>
    [Alias("DeleteAsync")]
    Task DeleteAsync();
}

/// <summary>The month of an entry, as a grain key and as the start of an entry id.</summary>
public static class LogbookMonths
{
    public static string Of(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The month an entry id names, or null when it is not one.</summary>
    public static string? OfId(string id)
        => id.Length == 39 && id[6] == '-' && id.AsSpan(0, 6).IndexOfAnyExceptInRange('0', '9') < 0 && id.AsSpan(7).IndexOfAnyExcept("0123456789abcdef") < 0
            ? $"{id[..4]}-{id[4..6]}"
            : null;

    /// <summary>Whether the month's last day is further back than the retention.</summary>
    public static bool IsExpired(string month, DateTimeOffset now)
    {
        var start = DateTimeOffset.ParseExact(month + "-01", "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);
        return now - start.AddMonths(1) > LogbookLimits.Retention;
    }

    public static ILogbookMonthGrain Month(this IGrainFactory grains, string userId, string month)
        => grains.GetGrain<ILogbookMonthGrain>($"{userId}/{month}");
}
