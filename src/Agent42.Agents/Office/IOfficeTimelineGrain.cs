namespace Agent42.Agents;

/// <summary>One moment in a user's office timeline (ADR 0184): who, and that it started, waited, finished or failed.</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.OfficeTimelineEntry")]
public sealed record OfficeTimelineEntry(
    [property: Id(0)] DateTimeOffset At,
    [property: Id(1)] string AvatarId,
    [property: Id(2)] string AvatarKind,
    [property: Id(3)] string Name,
    [property: Id(4)] string Event,
    [property: Id(5)] string? Client = null,
    [property: Id(6)] string? Label = null,
    [property: Id(7)] string? Ref = null);

/// <summary>The closed set of <see cref="OfficeTimelineEntry.Event"/> values.</summary>
public static class OfficeTimelineEvents
{
    public const string Started = "started";
    public const string Waiting = "waiting";
    public const string Finished = "finished";
    public const string Failed = "failed";
}

/// <summary>
/// A user's stored office timeline, keyed by user id: shows 7 days, at most <see cref="OfficeTimelineLimits.MaxEntries"/>. Older entries
/// leave storage at the next read or write.
/// </summary>
[Alias("Agent42.Agents.IOfficeTimelineGrain")]
public interface IOfficeTimelineGrain : IGrainWithStringKey
{
    /// <summary>Adds entries in any order. Entries at or before the last clear, or older than the retention, are dropped.</summary>
    [Alias("AppendAsync")]
    Task AppendAsync(List<OfficeTimelineEntry> entries);

    /// <summary>The entries still within retention, newest first.</summary>
    [Alias("ListAsync")]
    Task<IReadOnlyList<OfficeTimelineEntry>> ListAsync();

    /// <summary>Removes everything up to <paramref name="at"/> and remembers it, so a later flush cannot bring it back.</summary>
    [Alias("ClearAsync")]
    Task ClearAsync(DateTimeOffset at);
}

/// <summary>What the timeline keeps.</summary>
public static class OfficeTimelineLimits
{
    public const int MaxEntries = 1000;
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);
}
