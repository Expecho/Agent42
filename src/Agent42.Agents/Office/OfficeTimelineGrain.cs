using Orleans.Runtime;

namespace Agent42.Agents;

[GenerateSerializer]
[Alias("Agent42.Agents.OfficeTimelineState")]
public sealed class OfficeTimelineState
{
    /// <summary>Newest first.</summary>
    [Id(0)]
    public List<OfficeTimelineEntry> Entries { get; set; } = [];

    /// <summary>When the user last cleared the timeline.</summary>
    [Id(1)]
    public DateTimeOffset? ClearedAt { get; set; }
}

/// <summary>The user's office timeline (ADR 0184), on the shared "agent-state" provider under its own state name.</summary>
public sealed class OfficeTimelineGrain(
    [PersistentState("office-timeline", AgentGrain.StorageProviderName)] IPersistentState<OfficeTimelineState> state,
    TimeProvider? time = null) : Grain, IOfficeTimelineGrain
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task AppendAsync(List<OfficeTimelineEntry> entries)
    {
        var cleared = state.State.ClearedAt;
        var added = entries.Where(e => cleared is null || e.At > cleared).Where(Kept).ToList();
        if (added.Count == 0)
        {
            return;
        }

        state.State.Entries = state.State.Entries.Concat(added)
            .Where(Kept)
            .OrderByDescending(e => e.At)
            .Take(OfficeTimelineLimits.MaxEntries)
            .ToList();
        await state.WriteStateAsync();
    }

    public async Task<IReadOnlyList<OfficeTimelineEntry>> ListAsync()
    {
        // Entries past the retention leave storage when they are next read or added to.
        if (state.State.Entries.RemoveAll(e => !Kept(e)) > 0)
        {
            await state.WriteStateAsync();
        }

        return state.State.Entries.ToList();
    }

    public async Task ClearAsync(DateTimeOffset at)
    {
        state.State.ClearedAt = state.State.ClearedAt > at ? state.State.ClearedAt : at;
        state.State.Entries = state.State.Entries.Where(e => e.At > at).ToList();
        await state.WriteStateAsync();
    }

    private bool Kept(OfficeTimelineEntry entry) => _time.GetUtcNow() - entry.At <= OfficeTimelineLimits.Retention;
}
