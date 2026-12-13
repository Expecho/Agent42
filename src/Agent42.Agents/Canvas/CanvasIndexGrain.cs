using Orleans.Runtime;

namespace Agent42.Agents;

/// <summary>One row of a user's canvas list. A class with trailing <c>[Id(n)]</c> and defaults.</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.CanvasIndexEntry")]
public sealed class CanvasIndexEntry
{
    [Id(0)]
    public string Id { get; set; } = "";

    [Id(1)]
    public string Title { get; set; } = "";

    [Id(2)]
    public DateTimeOffset Created { get; set; }
}

[GenerateSerializer]
[Alias("Agent42.Agents.CanvasIndexState")]
public sealed class CanvasIndexState
{
    /// <summary>Oldest first. A <see cref="List{T}"/>, never an <c>IReadOnlyList</c>.</summary>
    [Id(0)]
    public List<CanvasIndexEntry> Canvases { get; set; } = [];

    /// <summary>
    /// The user's total widget content bytes over all canvases (the quota counter, ADR 0166 amendment). Trailing field with the
    /// default 0: an index written before it reads as 0 and is healed by <see cref="ICanvasIndexGrain.SetTotalBytesAsync"/>.
    /// </summary>
    [Id(1)]
    public long TotalBytes { get; set; }
}

/// <summary>
/// A user's list of canvases, keyed by user id. Owns the <see cref="CanvasLimits.MaxCanvasesPerUser"/> cap. The
/// widgets live in <see cref="ICanvasGrain"/>; this only names them.
/// </summary>
[Alias("Agent42.Agents.ICanvasIndexGrain")]
public interface ICanvasIndexGrain : IGrainWithStringKey
{
    /// <summary>The user's canvases, oldest first.</summary>
    [Alias("ListAsync")]
    Task<IReadOnlyList<CanvasIndexEntry>> ListAsync();

    /// <summary>One canvas's row, or null.</summary>
    [Alias("GetAsync")]
    Task<CanvasIndexEntry?> GetAsync(string canvasId);

    /// <summary>Adds a canvas with a fresh id, or returns null when the user is at the cap.</summary>
    [Alias("AddAsync")]
    Task<CanvasIndexEntry?> AddAsync(string title);

    /// <summary>Renames a row; false when it doesn't exist.</summary>
    [Alias("RenameAsync")]
    Task<bool> RenameAsync(string canvasId, string title);

    /// <summary>Removes a row; false when it didn't exist.</summary>
    [Alias("RemoveAsync")]
    Task<bool> RemoveAsync(string canvasId);

    /// <summary>The quota counter: total widget content bytes (see <see cref="CanvasIndexState.TotalBytes"/>).</summary>
    [Alias("GetTotalBytesAsync")]
    Task<long> GetTotalBytesAsync();

    /// <summary>Applies a signed delta to the counter (clamped at 0) and returns the new total. Called once per committed write.</summary>
    [Alias("AddBytesAsync")]
    Task<long> AddBytesAsync(long delta);

    /// <summary>Replaces the counter with a recomputed sum (the self-heal; see <c>CanvasService.ReconcileBytesAsync</c>).</summary>
    [Alias("SetTotalBytesAsync")]
    Task SetTotalBytesAsync(long total);
}

/// <summary>See <see cref="ICanvasIndexGrain"/>. Shared <c>agent-state</c> provider, state name "canvas-index".</summary>
public sealed class CanvasIndexGrain(
    [PersistentState("canvas-index", AgentGrain.StorageProviderName)] IPersistentState<CanvasIndexState> state)
    : Grain, ICanvasIndexGrain
{
    public Task<IReadOnlyList<CanvasIndexEntry>> ListAsync() => Task.FromResult<IReadOnlyList<CanvasIndexEntry>>([.. state.State.Canvases]);

    public Task<CanvasIndexEntry?> GetAsync(string canvasId) => Task.FromResult(state.State.Canvases.Find(c => c.Id == canvasId));

    public async Task<CanvasIndexEntry?> AddAsync(string title)
    {
        if (state.State.Canvases.Count >= CanvasLimits.MaxCanvasesPerUser)
        {
            return null;
        }

        var entry = new CanvasIndexEntry { Id = Guid.NewGuid().ToString("N"), Title = title, Created = DateTimeOffset.UtcNow };
        state.State.Canvases.Add(entry);
        await state.WriteStateAsync();
        return entry;
    }

    public async Task<bool> RenameAsync(string canvasId, string title)
    {
        var entry = state.State.Canvases.Find(c => c.Id == canvasId);
        if (entry is null)
        {
            return false;
        }

        entry.Title = title;
        await state.WriteStateAsync();
        return true;
    }

    public async Task<bool> RemoveAsync(string canvasId)
    {
        if (state.State.Canvases.RemoveAll(c => c.Id == canvasId) == 0)
        {
            return false;
        }

        await state.WriteStateAsync();
        return true;
    }

    public Task<long> GetTotalBytesAsync() => Task.FromResult(state.State.TotalBytes);

    public async Task<long> AddBytesAsync(long delta)
    {
        if (delta == 0)
        {
            return state.State.TotalBytes;
        }

        state.State.TotalBytes = Math.Max(0, state.State.TotalBytes + delta);
        await state.WriteStateAsync();
        return state.State.TotalBytes;
    }

    public async Task SetTotalBytesAsync(long total)
    {
        state.State.TotalBytes = Math.Max(0, total);
        await state.WriteStateAsync();
    }
}
