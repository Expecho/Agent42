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

    /// <summary>
    /// Idle days after which the sweep deletes the canvas (<see cref="CanvasRetentionLimits"/>). Trailing field, default 0 = OFF: a row
    /// written before it, and every new canvas, is never swept (no default-true flag, gotchas: Cosmos omits defaults).
    /// </summary>
    [Id(3)]
    public int RetentionDays { get; set; }

    /// <summary>
    /// The earliest <see cref="CanvasWidgetRecord.RemoveAfterUtc"/> on the canvas (widget expiry); default means none. It selects which
    /// canvases the sweep visits, so a too-EARLY value only costs a visit that recomputes it, while a too-LATE one leaves a widget
    /// lingering: writers lower it, only the sweep's visit raises or clears it.
    /// </summary>
    [Id(4)]
    public DateTimeOffset NextWidgetExpiryUtc { get; set; }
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

    /// <summary>
    /// The period, in seconds, the sweep reminder was last registered with (0 = none known). Orleans cannot read a reminder's period back,
    /// so this is what lets a reconcile skip the re-register when nothing changed.
    /// </summary>
    [Id(2)]
    public int SweepPeriodSeconds { get; set; }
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

    /// <summary>
    /// Sets a canvas's idle-retention days (0 = off, else one of <see cref="CanvasRetentionLimits.Presets"/>) and registers or
    /// unregisters the user's sweep reminder to match. False when the row does not exist or the value is not a preset.
    /// </summary>
    [Alias("SetRetentionAsync")]
    Task<bool> SetRetentionAsync(string canvasId, int days);

    /// <summary>
    /// Records a canvas's earliest widget deadline (default = none) and registers, re-periods or unregisters the sweep reminder to match.
    /// A no-op write when the value is unchanged. False when the row does not exist.
    /// </summary>
    [Alias("SetNextWidgetExpiryAsync")]
    Task<bool> SetNextWidgetExpiryAsync(string canvasId, DateTimeOffset next);
}

/// <summary>
/// See <see cref="ICanvasIndexGrain"/>. Shared <c>agent-state</c> provider, state name "canvas-index". Also hosts the user's idle
/// sweep reminder (<see cref="CanvasRetentionLimits.SweepReminderName"/>, ADR 0166 amendment): STATE-DRIVEN, registered while any
/// canvas has a retention preset OR a widget deadline (<see cref="CanvasIndexEntry.NextWidgetExpiryUtc"/>) and unregistered when
/// neither remains (also by a stale tick). The tick only asks the optional
/// <see cref="ICanvasSweeper"/> port (an OPTIONAL constructor parameter, so a host without it still activates) to start; the delete itself runs in the Backend over <c>CanvasService</c>.
/// </summary>
public sealed class CanvasIndexGrain(
    [PersistentState("canvas-index", AgentGrain.StorageProviderName)] IPersistentState<CanvasIndexState> state,
    ICanvasSweeper? sweeper = null)
    : Grain, ICanvasIndexGrain, IRemindable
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
        var hadPreset = state.State.Canvases.Exists(c => c.Id == canvasId && HasTrigger(c));
        if (state.State.Canvases.RemoveAll(c => c.Id == canvasId) == 0)
        {
            return false;
        }

        await state.WriteStateAsync();
        if (hadPreset)
        {
            await ReconcileSweepReminderAsync();
        }

        return true;
    }

    public async Task<bool> SetRetentionAsync(string canvasId, int days)
    {
        var entry = state.State.Canvases.Find(c => c.Id == canvasId);
        if (entry is null || !CanvasRetentionLimits.IsValid(days))
        {
            return false;
        }

        entry.RetentionDays = days;
        await state.WriteStateAsync();
        await ReconcileSweepReminderAsync();
        return true;
    }

    public async Task<bool> SetNextWidgetExpiryAsync(string canvasId, DateTimeOffset next)
    {
        var entry = state.State.Canvases.Find(c => c.Id == canvasId);
        if (entry is null)
        {
            return false;
        }

        if (entry.NextWidgetExpiryUtc != next)
        {
            entry.NextWidgetExpiryUtc = next;
            await state.WriteStateAsync();
        }

        await ReconcileSweepReminderAsync();
        return true;
    }

    private static bool HasTrigger(CanvasIndexEntry c) => c.RetentionDays > 0 || c.NextWidgetExpiryUtc != default;

    /// <summary>
    /// One tick of the sweep. Never runs a model and never deletes here: it unregisters when no canvas has a trigger any more (a
    /// stale tick) and otherwise asks the optional port to start the sweep, which skips canvases being written.
    /// </summary>
    public async Task ReceiveReminder(string reminderName, TickStatus status)
    {
        if (reminderName != CanvasRetentionLimits.SweepReminderName)
        {
            return;
        }

        if (!state.State.Canvases.Exists(HasTrigger))
        {
            await UnregisterSweepReminderAsync();
            return;
        }

        sweeper?.StartSweep(this.GetPrimaryKeyString());
    }

    // Registers, re-periods or unregisters the reminder to match the triggers (a retention preset, a widget deadline). Idempotent, and it
    // touches the reminder table only when something changed: the reminder is missing or the wanted period differs from the stored one.
    // The period is the retention rule for the shortest window, or the minimum when a widget deadline is pending, or the smaller of both.
    private async Task ReconcileSweepReminderAsync()
    {
        var wanted = WantedPeriod();
        if (wanted is null)
        {
            await UnregisterSweepReminderAsync();
            if (state.State.SweepPeriodSeconds != 0)
            {
                state.State.SweepPeriodSeconds = 0;
                await state.WriteStateAsync();
            }

            return;
        }

        var seconds = (int)wanted.Value.TotalSeconds;
        if (state.State.SweepPeriodSeconds == seconds && await this.GetReminder(CanvasRetentionLimits.SweepReminderName) is not null)
        {
            return;
        }

        await this.RegisterOrUpdateReminder(CanvasRetentionLimits.SweepReminderName, wanted.Value, wanted.Value);
        if (state.State.SweepPeriodSeconds != seconds)
        {
            state.State.SweepPeriodSeconds = seconds;
            await state.WriteStateAsync();
        }
    }

    private TimeSpan? WantedPeriod()
    {
        var canvases = state.State.Canvases;
        var shortest = canvases.Where(c => c.RetentionDays > 0).Select(c => c.RetentionDays).DefaultIfEmpty(0).Min();
        var widgetTrigger = canvases.Exists(c => c.NextWidgetExpiryUtc != default);
        if (shortest == 0)
        {
            return widgetTrigger ? CanvasRetentionLimits.MinSweepPeriod : null;
        }

        var retention = CanvasRetentionLimits.SweepPeriod(TimeSpan.FromDays(shortest));
        return widgetTrigger && CanvasRetentionLimits.MinSweepPeriod < retention ? CanvasRetentionLimits.MinSweepPeriod : retention;
    }

    private async Task UnregisterSweepReminderAsync()
    {
        if (await this.GetReminder(CanvasRetentionLimits.SweepReminderName) is { } reminder)
        {
            await this.UnregisterReminder(reminder);
        }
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
