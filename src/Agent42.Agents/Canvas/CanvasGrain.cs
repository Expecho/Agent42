using Orleans.Runtime;

namespace Agent42.Agents;

[GenerateSerializer]
[Alias("Agent42.Agents.CanvasState")]
public sealed class CanvasState
{
    [Id(0)]
    public string Title { get; set; } = "";

    /// <summary>Default means the canvas does not exist (no bool that defaults to true, gotchas: Cosmos omits defaults).</summary>
    [Id(1)]
    public DateTimeOffset Created { get; set; }

    [Id(2)]
    public int Rev { get; set; }

    /// <summary>A <see cref="List{T}"/>, never an <c>IReadOnlyList</c> (a collection expression there does not round-trip).</summary>
    [Id(3)]
    public List<CanvasWidgetRecord> Widgets { get; set; } = [];

    /// <summary>
    /// When the last committed write landed (create, widget write, move, rename). Trailing field, default means UNKNOWN: a canvas
    /// stored before it has no timestamp and the retention sweep leaves it alone until its next write (fail safe, ADR 0166 amendment).
    /// </summary>
    [Id(4)]
    public DateTimeOffset LastWriteUtc { get; set; }
}

/// <summary>
/// See <see cref="ICanvasGrain"/>. Rides the shared <c>agent-state</c> provider on its own "canvas" state name
/// (partitioned by grain type, so no new Cosmos container). Metadata only: at <see cref="CanvasLimits.MaxWidgetsPerCanvas"/>
/// widgets it is about 100 KB against the 2 MB item limit.
/// </summary>
public sealed class CanvasGrain(
    [PersistentState("canvas", AgentGrain.StorageProviderName)] IPersistentState<CanvasState> state,
    TimeProvider? timeProvider = null)
    : Grain, ICanvasGrain
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    private CanvasState S => state.State;

    private bool Exists => S.Created != default;

    public Task<CanvasSnapshot> GetAsync() => Task.FromResult(Snapshot());

    public async Task<CanvasSnapshot> CreateAsync(string title)
    {
        if (!Exists)
        {
            S.Title = title;
            S.Created = DateTimeOffset.UtcNow;
            S.LastWriteUtc = _time.GetUtcNow();
            S.Rev++;
            await state.WriteStateAsync();
        }

        return Snapshot();
    }

    public Task<CanvasWriteResult> RenameAsync(string title)
    {
        if (!Exists)
        {
            return Task.FromResult(Refuse(CanvasWriteStatus.NotFound));
        }

        S.Title = title;
        return CommitAsync(null);
    }

    public Task<CanvasWriteResult> AddWidgetAsync(CanvasWidgetRecord widget)
    {
        if (!Exists)
        {
            return Task.FromResult(Refuse(CanvasWriteStatus.NotFound));
        }

        if (S.Widgets.Any(w => w.Id == widget.Id))
        {
            return Task.FromResult(Refuse(CanvasWriteStatus.Conflict));
        }

        if (S.Widgets.Count >= CanvasLimits.MaxWidgetsPerCanvas)
        {
            return Task.FromResult(Refuse(CanvasWriteStatus.WidgetLimit));
        }

        if (TotalBytes() + widget.ContentBytes > CanvasLimits.MaxTotalBlobBytesPerCanvas)
        {
            return Task.FromResult(Refuse(CanvasWriteStatus.BytesLimit));
        }

        widget.Rev = Math.Max(widget.Rev, 1);
        S.Widgets.Add(widget);
        return CommitAsync(widget);
    }

    public Task<CanvasWriteResult> UpdateWidgetAsync(string widgetId, CanvasWidgetUpdate update)
    {
        var widget = Find(widgetId);
        if (widget is null)
        {
            return Task.FromResult(Refuse(CanvasWriteStatus.NotFound));
        }

        if (update.ExpectedRev is { } expected && expected != widget.Rev)
        {
            return Task.FromResult(Refuse(CanvasWriteStatus.Conflict));
        }

        var orphaned = new List<string>();
        if (update.ContentBlobKey is { } key)
        {
            if (TotalBytes() - widget.ContentBytes + update.ContentBytes > CanvasLimits.MaxTotalBlobBytesPerCanvas)
            {
                return Task.FromResult(Refuse(CanvasWriteStatus.BytesLimit));
            }

            // Only a different key orphans anything; re-pointing at the same blob (a retry) keeps it.
            if (widget.ContentBlobKey.Length > 0 && widget.ContentBlobKey != key)
            {
                orphaned.Add(widget.ContentBlobKey);
            }

            widget.ContentBlobKey = key;
            widget.ContentBytes = update.ContentBytes;
            widget.Rev++;
        }

        if (update.Title is not null)
        {
            widget.Title = update.Title;
        }

        return CommitAsync(widget, orphaned);
    }

    public Task<CanvasWriteResult> MoveWidgetAsync(string widgetId, CanvasPlacement placement)
    {
        var widget = Find(widgetId);
        if (widget is null)
        {
            return Task.FromResult(Refuse(CanvasWriteStatus.NotFound));
        }

        var rect = new CanvasRect(placement.X ?? widget.X, placement.Y ?? widget.Y, placement.W ?? widget.W, placement.H ?? widget.H);
        if (!FitsGrid(rect))
        {
            return Task.FromResult(Refuse(CanvasWriteStatus.Invalid));
        }

        widget.X = rect.X;
        widget.Y = rect.Y;
        widget.W = rect.W;
        widget.H = rect.H;
        widget.Z = placement.Z ?? widget.Z;
        return CommitAsync(widget);
    }

    public Task<CanvasWriteResult> RemoveWidgetAsync(string widgetId)
    {
        var widget = Find(widgetId);
        if (widget is null)
        {
            return Task.FromResult(Refuse(CanvasWriteStatus.NotFound));
        }

        S.Widgets.Remove(widget);
        return CommitAsync(null, [widget.ContentBlobKey]);
    }

    public async Task<CanvasWriteResult> DeleteAllAsync()
    {
        var keys = S.Widgets.Select(w => w.ContentBlobKey).Where(k => k.Length > 0).ToList();
        S.Title = "";
        S.Created = default;
        S.Rev = 0;
        S.LastWriteUtc = default;
        S.Widgets = [];
        await state.ClearStateAsync();
        return new CanvasWriteResult { Status = CanvasWriteStatus.Ok, OrphanedBlobKeys = keys };
    }

    private static bool FitsGrid(CanvasRect r)
        => r.X >= 0 && r.W >= 1 && r.Right <= CanvasLimits.GridColumns
           && r.Y is >= 0 and <= CanvasLimits.MaxCoordinate
           && r.H is >= 1 and <= CanvasLimits.MaxWidgetHeight;

    private CanvasWidgetRecord? Find(string widgetId) => Exists ? S.Widgets.Find(w => w.Id == widgetId) : null;

    private long TotalBytes() => S.Widgets.Sum(w => (long)w.ContentBytes);

    private CanvasSnapshot Snapshot() => new()
    {
        Exists = Exists,
        Title = S.Title,
        Created = S.Created,
        Rev = S.Rev,
        Widgets = [.. S.Widgets],
        LastWriteUtc = S.LastWriteUtc,
    };

    private CanvasWriteResult Refuse(CanvasWriteStatus status) => new() { Status = status, CanvasRev = S.Rev };

    // Every successful write funnels here: bump, persist, report. A throwing write leaves a stale in-memory state
    // that Orleans discards on deactivation, the same as every other grain here.
    private async Task<CanvasWriteResult> CommitAsync(CanvasWidgetRecord? widget, List<string>? orphaned = null)
    {
        S.Rev++;
        S.LastWriteUtc = _time.GetUtcNow();
        await state.WriteStateAsync();
        return new CanvasWriteResult
        {
            Status = CanvasWriteStatus.Ok,
            CanvasRev = S.Rev,
            Widget = widget,
            OrphanedBlobKeys = orphaned ?? [],
        };
    }
}
