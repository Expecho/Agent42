using Orleans.Runtime;

namespace Agent42.Agents;

[GenerateSerializer]
[Alias("Agent42.Agents.LogbookState")]
public sealed class LogbookState
{
    /// <summary>The months that may hold entries, as <c>yyyy-MM</c>.</summary>
    [Id(0)]
    public List<string> Months { get; set; } = [];

    [Id(1)]
    public DateTimeOffset? LastSeenAt { get; set; }

    /// <summary>Latest used first.</summary>
    [Id(2)]
    public List<string> Projects { get; set; } = [];

    [Id(3)]
    public DateTimeOffset? ClearedAt { get; set; }
}

/// <summary>The index of a user's logbook (ADR 0185), on the shared "agent-state" provider.</summary>
public sealed class LogbookGrain(
    [PersistentState("logbook", AgentGrain.StorageProviderName)] IPersistentState<LogbookState> state,
    TimeProvider? time = null) : Grain, ILogbookGrain
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<DateTimeOffset?> OpenMonthAsync(string month, string? project)
    {
        var changed = await DropExpiredAsync();
        if (!state.State.Months.Contains(month))
        {
            state.State.Months.Add(month);
            changed = true;
        }

        if (project is not null && state.State.Projects.FirstOrDefault() != project)
        {
            state.State.Projects = state.State.Projects.Where(p => p != project).Prepend(project).Take(LogbookLimits.MaxProjects).ToList();
            changed = true;
        }

        if (changed)
        {
            await state.WriteStateAsync();
        }

        return state.State.ClearedAt;
    }

    public async Task<LogbookOverview> GetAsync()
    {
        if (await DropExpiredAsync())
        {
            await state.WriteStateAsync();
        }

        return new LogbookOverview(
            state.State.Months.OrderDescending(StringComparer.Ordinal).ToList(), state.State.LastSeenAt, state.State.Projects.ToList());
    }

    public async Task MarkSeenAsync(DateTimeOffset at)
    {
        var now = _time.GetUtcNow();
        var seen = at > now ? now : at;
        if (state.State.LastSeenAt is { } last && last >= seen)
        {
            return;
        }

        state.State.LastSeenAt = seen;
        await state.WriteStateAsync();
    }

    public async Task ClearAsync()
    {
        var now = _time.GetUtcNow();
        state.State.ClearedAt = now;
        state.State.Projects = [];
        await state.WriteStateAsync();
        // The months stay listed: one whose clear fails here must still be reachable by the next one.
        foreach (var month in state.State.Months)
        {
            await GrainFactory.Month(this.GetPrimaryKeyString(), month).ClearAsync(now);
        }
    }

    // A month leaves the list only after its document is gone. True when the list changed; the caller writes it.
    private async Task<bool> DropExpiredAsync()
    {
        var expired = state.State.Months.Where(m => LogbookMonths.IsExpired(m, _time.GetUtcNow())).ToList();
        foreach (var month in expired)
        {
            await GrainFactory.Month(this.GetPrimaryKeyString(), month).DeleteAsync();
            state.State.Months.Remove(month);
        }

        return expired.Count > 0;
    }
}
