using Orleans.Runtime;

namespace Agent42.Agents;

[GenerateSerializer]
[Alias("Agent42.Agents.LogbookMonthState")]
public sealed class LogbookMonthState
{
    [Id(0)]
    public List<LogbookEntry> Entries { get; set; } = [];

    [Id(1)]
    public DateTimeOffset? ClearedAt { get; set; }
}

/// <summary>One month of a user's logbook (ADR 0185), on the shared "agent-state" provider. A full month cuts its oldest summaries, then refuses:
/// an entry never disappears to make room.</summary>
public sealed class LogbookMonthGrain(
    [PersistentState("logbook-month", AgentGrain.StorageProviderName)] IPersistentState<LogbookMonthState> state) : Grain, ILogbookMonthGrain
{
    public async Task<LogbookWriteStatus> UpsertAsync(LogbookEntry entry, bool addRun, DateTimeOffset? clearedAt)
    {
        if (entry.FinishedAt <= clearedAt || entry.FinishedAt <= state.State.ClearedAt)
        {
            return LogbookWriteStatus.Dropped;
        }

        if (addRun && state.State.Entries.Find(e => e.Id == entry.Id) is { } earlier)
        {
            entry = entry with { StartedAt = earlier.StartedAt, Runs = earlier.Runs + 1 };
        }

        if (Fit([.. state.State.Entries.Where(e => e.Id != entry.Id), entry]) is not { } entries)
        {
            return LogbookWriteStatus.Dropped;
        }

        await SaveAsync(entries);
        return LogbookWriteStatus.Written;
    }

    public Task<IReadOnlyList<LogbookEntry>> QueryAsync(LogbookQuery query)
        => Task.FromResult<IReadOnlyList<LogbookEntry>>(state.State.Entries
            .Where(e => Matches(e, query) && IsBefore(e, query))
            .OrderByDescending(e => e.FinishedAt).ThenByDescending(e => e.Id, StringComparer.Ordinal)
            .Take(query.Limit)
            .ToList());

    public Task<LogbookEntry?> GetAsync(string id) => Task.FromResult(state.State.Entries.Find(e => e.Id == id));

    public async Task<bool> RemoveAsync(string id) => await RemoveWhereAsync(e => e.Id == id);

    public Task RemoveBySourceAsync(string? conversationId, string? taskId)
        => RemoveWhereAsync(e => (conversationId is not null && e.SourceConversationId == conversationId) || (taskId is not null && e.SourceTaskId == taskId));

    public async Task ClearAsync(DateTimeOffset at)
    {
        state.State.ClearedAt = at;
        await SaveAsync(state.State.Entries.Where(e => e.FinishedAt > at).ToList());
    }

    public async Task DeleteAsync()
    {
        await state.ClearStateAsync();
        DeactivateOnIdle();
    }

    private async Task<bool> RemoveWhereAsync(Predicate<LogbookEntry> match)
    {
        var kept = state.State.Entries.Where(e => !match(e)).ToList();
        if (kept.Count == state.State.Entries.Count)
        {
            return false;
        }

        await SaveAsync(kept);
        return true;
    }

    // A failed write leaves the activation as it was, so memory never shows what storage does not have.
    private async Task SaveAsync(List<LogbookEntry> entries)
    {
        var before = state.State.Entries;
        state.State.Entries = entries;
        try
        {
            await state.WriteStateAsync();
        }
        catch
        {
            state.State.Entries = before;
            throw;
        }
    }

    // The entries within the budget, oldest summaries cut first, or null when even that does not fit.
    private static List<LogbookEntry>? Fit(List<LogbookEntry> entries)
    {
        var size = entries.Sum(LogbookLimits.EstimateBytes);
        foreach (var oldest in entries.OrderBy(e => e.FinishedAt).ToList())
        {
            if (size <= LogbookLimits.MaxMonthBytes)
            {
                break;
            }

            var cut = oldest with { Summary = LogbookLimits.Cut(oldest.Summary, LogbookLimits.TrimmedSummary) };
            size -= LogbookLimits.EstimateBytes(oldest) - LogbookLimits.EstimateBytes(cut);
            entries[entries.IndexOf(oldest)] = cut;
        }

        return size <= LogbookLimits.MaxMonthBytes ? entries : null;
    }

    private static bool Matches(LogbookEntry entry, LogbookQuery query)
        => (query.Kind is null || entry.Kind == query.Kind)
            && (query.Outcome is null || entry.Outcome == query.Outcome)
            && (query.Project is null || entry.Project == query.Project)
            && (query.Text is not { Length: > 0 } text
                || new[] { entry.Title, entry.Summary, entry.Project, entry.Author, entry.Actor }
                    .Any(field => field?.Contains(text, StringComparison.OrdinalIgnoreCase) == true));

    private static bool IsBefore(LogbookEntry entry, LogbookQuery query)
        => query.BeforeAt is not { } at
            || entry.FinishedAt < at
            || (entry.FinishedAt == at && string.CompareOrdinal(entry.Id, query.BeforeId) < 0);
}
