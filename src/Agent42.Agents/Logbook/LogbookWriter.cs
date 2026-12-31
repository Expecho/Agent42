using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Agent42.Agents;

/// <summary>One finished piece of work, as its source knows it. The writer trims it and builds the entry.</summary>
/// <param name="SourceKey">What makes the work unique for this user. The same key again updates the entry.</param>
/// <param name="Daily">The source repeats: one entry per key and local day, with a run count.</param>
public sealed record LogbookWork(string Kind, string SourceKey, string AuthorId, string Author, string? Title, string? Summary, string Outcome, bool Daily = false)
{
    /// <summary>The stored entry to replace. The caller has checked that it is the author's own.</summary>
    public string? EntryId { get; init; }

    public string? Actor { get; init; }

    public string? Project { get; init; }

    public IReadOnlyList<LogbookLink> Links { get; init; } = [];

    public string? SourceConversationId { get; init; }

    public string? SourceTaskId { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public DateTimeOffset? FinishedAt { get; init; }
}

/// <summary>Where finished work is logged (ADR 0185). Implementations never throw and never hold a run up for long.</summary>
public interface ILogbookWriter
{
    /// <summary>Stores the work. Returns the entry's id, or null when nothing was stored.</summary>
    Task<string?> WriteAsync(string userId, LogbookWork work);
}

/// <summary>
/// Writes to the logbook grains. A failed or slow write loses that entry: a log is never worth failing the work it describes. Logs ids only.
/// </summary>
public sealed class LogbookWriter(
    IGrainFactory grains, ILogger<LogbookWriter> logger, TimeProvider? time = null, TimeSpan? timeout = null) : ILogbookWriter
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(5);

    public async Task<string?> WriteAsync(string userId, LogbookWork work)
    {
        try
        {
            // Real time, not the injected clock: this bounds a wait.
            var (id, status) = await StoreAsync(userId, work).WaitAsync(_timeout);
            if (status == LogbookWriteStatus.Written)
            {
                return id;
            }

            logger.LogInformation("Logbook: a {Kind} entry was not kept (cleared, expired or the month is full)", work.Kind);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Logbook: a {Kind} entry could not be written", work.Kind);
        }

        return null;
    }

    private async Task<(string Id, LogbookWriteStatus Status)> StoreAsync(string userId, LogbookWork work)
    {
        var finished = work.FinishedAt ?? _time.GetUtcNow();
        var started = work.StartedAt ?? finished;
        // An agent says itself when it started, so its entry goes under the month it was written in.
        var written = work.Kind is LogbookKinds.Agent or LogbookKinds.Chat or LogbookKinds.Session;
        var (month, key) = (LogbookMonths.Of(written ? finished : started), work.SourceKey);
        month = work.EntryId is null ? month : LogbookMonths.OfId(work.EntryId)!;
        if (work.Daily)
        {
            var day = (await grains.InUserZoneAsync(userId, finished)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            (month, key) = (day[..7], $"{key}:{day}");
        }

        if (LogbookMonths.IsExpired(month, _time.GetUtcNow()))
        {
            return ("", LogbookWriteStatus.Dropped);
        }

        var entry = Build(work, work.EntryId ?? IdOf(month, key), started, finished);
        var cleared = await grains.GetGrain<ILogbookGrain>(userId).OpenMonthAsync(month, entry.Project);
        return (entry.Id, await grains.Month(userId, month).UpsertAsync(entry, work.Daily, cleared));
    }

    private static LogbookEntry Build(LogbookWork work, string id, DateTimeOffset started, DateTimeOffset finished) => new()
    {
        Id = id,
        Kind = work.Kind,
        AuthorId = work.AuthorId,
        Author = LogbookLimits.FirstLine(work.Author, LogbookLimits.MaxTitle),
        Actor = work.Actor,
        Title = LogbookLimits.FirstLine(work.Title, LogbookLimits.MaxTitle) is { Length: > 0 } title ? title : "Untitled",
        Summary = LogbookLimits.Cut(work.Summary, work.Kind is LogbookKinds.Agent or LogbookKinds.Chat ? LogbookLimits.MaxSummary : LogbookLimits.MaxAutoSummary),
        Outcome = work.Outcome,
        Project = LogbookLimits.FirstLine(work.Project, LogbookLimits.MaxProject) is { Length: > 0 } project ? project : null,
        Links = work.Links.Where(l => LogbookLimits.IsAllowedUrl(l.Url)).Take(LogbookLimits.MaxLinks)
            .Select(l => l with { Label = LogbookLimits.FirstLine(l.Label, LogbookLimits.MaxLinkLabel) }).ToList(),
        SourceConversationId = work.SourceConversationId,
        SourceTaskId = work.SourceTaskId,
        StartedAt = started,
        FinishedAt = finished,
    };

    private static string IdOf(string month, string key)
        => month.Replace("-", "", StringComparison.Ordinal) + "-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
}

public static class LogbookDays
{
    /// <summary>The moment on the user's own clock, so an evening run does not land on tomorrow. UTC when no zone is stored or this host does not know it.</summary>
    public static async Task<DateTimeOffset> InUserZoneAsync(this IGrainFactory grains, string userId, DateTimeOffset at)
    {
        var zoneId = (await grains.GetGrain<IUserProfileGrain>(userId).GetAsync()).TimeZone;
        return !string.IsNullOrEmpty(zoneId) && TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var zone) ? TimeZoneInfo.ConvertTime(at, zone) : at;
    }
}
