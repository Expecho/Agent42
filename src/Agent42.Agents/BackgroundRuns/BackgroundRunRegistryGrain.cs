using Orleans.Runtime;

namespace Agent42.Agents;

/// <summary>
/// One row of a user's background-run index (ADR 0165). A class with property initialisers, not a positional record (gotcha "A record
/// parameter a Cosmos document lacks binds to <c>null</c>"); every field is a trailing <c>[Id(n)]</c> with a default.
/// </summary>
[GenerateSerializer]
[Alias("Agent42.Agents.BackgroundRunIndexEntry")]
public sealed class BackgroundRunIndexEntry
{
    /// <summary>The run's id, which is also its own conversation's id.</summary>
    [Id(0)]
    public string RunId { get; set; } = "";

    [Id(1)]
    public string OriginConversationId { get; set; } = "";

    /// <summary>The task text, cut: what the sidebar row shows.</summary>
    [Id(2)]
    public string Title { get; set; } = "";

    /// <summary>One of <see cref="BackgroundRunStatus"/>.</summary>
    [Id(3)]
    public string Status { get; set; } = BackgroundRunStatus.Running;

    [Id(4)]
    public DateTimeOffset StartedUtc { get; set; }

    [Id(5)]
    public DateTimeOffset? FinishedUtc { get; set; }
}

[GenerateSerializer]
[Alias("Agent42.Agents.BackgroundRunRegistryState")]
public sealed class BackgroundRunRegistryState
{
    /// <summary>Newest first, capped at <see cref="BackgroundRunRegistryGrain.MaxRuns"/>. A <see cref="List{T}"/>, never an <c>IReadOnlyList</c>.</summary>
    [Id(0)]
    public List<BackgroundRunIndexEntry> Runs { get; set; } = [];
}

/// <summary>
/// A user's index of their background runs (ADR 0165), keyed by user id like <see cref="IAgentRegistryGrain"/>. It backs
/// <c>GET /api/chat/background</c> and the origin chat's "running in background" row after a reload; the Backend's in-process run registry is
/// only the cap and watchdog accelerator. Rides the shared <c>agent-state</c> storage, partitioned by grain type, so it needs no new container.
/// </summary>
[Alias("Agent42.Agents.IBackgroundRunRegistryGrain")]
public interface IBackgroundRunRegistryGrain : IGrainWithStringKey
{
    /// <summary>Inserts the row, or replaces the one with the same run id. The newest rows are kept.</summary>
    [Alias("UpsertAsync")]
    Task UpsertAsync(BackgroundRunIndexEntry entry);

    /// <summary>The user's runs, newest first.</summary>
    [Alias("ListAsync")]
    Task<IReadOnlyList<BackgroundRunIndexEntry>> ListAsync();
}

public sealed class BackgroundRunRegistryGrain(
    [PersistentState("background-runs", AgentGrain.StorageProviderName)] IPersistentState<BackgroundRunRegistryState> state)
    : Grain, IBackgroundRunRegistryGrain
{
    /// <summary>Rows kept per user.</summary>
    public const int MaxRuns = 50;

    public async Task UpsertAsync(BackgroundRunIndexEntry entry)
    {
        var runs = state.State.Runs;
        var existing = runs.FindIndex(r => r.RunId == entry.RunId);
        if (existing >= 0)
        {
            runs[existing] = entry;
        }
        else
        {
            runs.Insert(0, entry);
        }

        if (runs.Count > MaxRuns)
        {
            runs.RemoveRange(MaxRuns, runs.Count - MaxRuns);
        }

        await state.WriteStateAsync();
    }

    public Task<IReadOnlyList<BackgroundRunIndexEntry>> ListAsync()
        => Task.FromResult<IReadOnlyList<BackgroundRunIndexEntry>>([.. state.State.Runs.OrderByDescending(r => r.StartedUtc)]);
}
