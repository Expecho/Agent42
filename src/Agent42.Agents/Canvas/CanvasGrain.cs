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
/// widgets it is about 100 KB, plus the revision records (<see cref="CanvasLimits.MaxRevisionsPerWidget"/>) of each widget, against
/// the 2 MB item limit.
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

        if (widget.Kind == CanvasWidgetKinds.Name(CanvasWidgetKind.Question) && OpenQuestions() >= CanvasLimits.MaxOpenQuestionsPerCanvas)
        {
            return Task.FromResult(Refuse(CanvasWriteStatus.QuestionLimit));
        }

        widget.Rev = Math.Max(widget.Rev, 1);
        widget.CreatedUtc = widget.ContentWhenUtc = _time.GetUtcNow();
        widget.ExpireAfterHours = Math.Clamp(widget.ExpireAfterHours, CanvasWidgetExpiryLimits.Off, CanvasWidgetExpiryLimits.MaxHours);
        StampRemoveAfter(widget);
        S.Widgets.Add(widget);
        return CommitAsync(widget, null, widget.ContentBytes);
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

        // An answered or declined question is final: the agent asks a new one (the owner answered THIS prompt).
        if (update.ContentBlobKey is not null && widget.QuestionState.Length > 0)
        {
            return Task.FromResult(Refuse(CanvasWriteStatus.Answered));
        }

        var before = TotalBytes();
        var orphaned = new List<string>();
        if (update.ContentBlobKey is { } key && !TryReplaceContent(widget, update, key, orphaned))
        {
            return Task.FromResult(Refuse(CanvasWriteStatus.BytesLimit));
        }

        if (update.Title is not null)
        {
            widget.Title = update.Title;
        }

        if (update.AuthorId is not null)
        {
            widget.AuthorId = update.AuthorId;
            widget.AuthorName = update.AuthorName ?? "";
            widget.AuthorKind = update.AuthorKind ?? "";
        }

        return CommitAsync(widget, orphaned, TotalBytes() - before);
    }

    /// <summary>
    /// Swaps in new content: the superseded one is RETAINED as a revision (ADR 0166 amendment, history) and the oldest revisions
    /// beyond the bound, or beyond what the per-canvas byte cap leaves room for, are dropped from the manifest and returned as
    /// orphans for the caller to delete AFTER this commit (manifest first, blob second). False, with nothing changed, when it
    /// cannot fit even with no history at all. A kind that keeps no history (<see cref="CanvasWidgetKinds.KeepsHistory"/>, the log)
    /// retains nothing: its superseded blob is an ORPHAN instead, or every write would leak one blob that no quota counts.
    /// </summary>
    private bool TryReplaceContent(CanvasWidgetRecord widget, CanvasWidgetUpdate update, string key, List<string> orphaned)
    {
        var history = widget.Revisions.ToList();
        // Only a different key supersedes anything; re-pointing at the same blob (a retry) keeps it.
        if (widget.ContentBlobKey.Length > 0 && widget.ContentBlobKey != key)
        {
            if (CanvasWidgetKinds.KeepsHistory(widget.Kind))
            {
                history.Add(CanvasRevisions.Snapshot(widget));
            }
            else
            {
                orphaned.Add(widget.ContentBlobKey);
            }
        }

        var withoutPrune = TotalBytes() - widget.StoredBytes() + update.ContentBytes + history.Sum(r => (long)r.ContentBytes);
        var drop = CanvasRevisions.PlanPrune(history, withoutPrune, CanvasLimits.MaxTotalBlobBytesPerCanvas);
        if (drop < 0)
        {
            return false;
        }

        orphaned.AddRange(history.Take(drop).Select(r => r.ContentBlobKey));
        widget.Revisions = history.Skip(drop).ToList();
        widget.ContentBlobKey = key;
        widget.ContentBytes = update.ContentBytes;
        widget.ContentWhenUtc = _time.GetUtcNow();
        widget.Rev++;
        StampRemoveAfter(widget);
        return true;
    }

    /// <summary>
    /// The owner answers (or declines) a question. State machine: the FIRST answer wins and is final; the same answer again is an
    /// idempotent Ok with no write; a different one is <see cref="CanvasWriteStatus.Answered"/>. <paramref name="rev"/> is the widget
    /// revision the owner's card showed: a mismatch is a Conflict (the agent swapped the prompt under them). An expired question is
    /// refused, never revived. <paramref name="answer"/> is already validated and canonical (the service owns the schema).
    /// </summary>
    public async Task<CanvasWriteResult> AnswerAsync(string widgetId, int rev, string answer, bool declined)
    {
        var widget = Find(widgetId);
        if (widget is null || widget.Kind != CanvasWidgetKinds.Name(CanvasWidgetKind.Question))
        {
            return Refuse(CanvasWriteStatus.NotFound);
        }

        var state = declined ? CanvasQuestionStates.Declined : CanvasQuestionStates.Answered;
        if (widget.QuestionState.Length > 0)
        {
            var same = widget.AnsweredRev == rev && widget.QuestionState == state && widget.Answer == answer;
            if (same)
            {
                return new CanvasWriteResult { Status = CanvasWriteStatus.Ok, CanvasRev = S.Rev, Widget = widget };
            }

            return Refuse(widget.AnsweredRev == rev ? CanvasWriteStatus.Answered : CanvasWriteStatus.Conflict);
        }

        if (CanvasQuestionStates.Of(widget, _time.GetUtcNow()) == CanvasQuestionStates.Expired)
        {
            return Refuse(CanvasWriteStatus.Expired);
        }

        if (widget.Rev != rev)
        {
            return Refuse(CanvasWriteStatus.Conflict);
        }

        widget.Answer = answer;
        widget.QuestionState = state;
        widget.AnsweredRev = rev;
        widget.AnsweredUtc = _time.GetUtcNow();
        return await CommitAsync(widget);
    }

    private int OpenQuestions()
    {
        var now = _time.GetUtcNow();
        return S.Widgets.Count(w => w.Kind == CanvasWidgetKinds.Name(CanvasWidgetKind.Question) && CanvasQuestionStates.Of(w, now) == CanvasQuestionStates.Open);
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

    /// <summary>
    /// Sets (hours 1 to <see cref="CanvasWidgetExpiryLimits.MaxHours"/>, armed at once from now) or clears (0) a widget's lifetime. A
    /// question carries none (its own deadline is <see cref="CanvasWidgetRecord.ExpiresUtc"/>) and an out-of-range value is Invalid.
    /// Counts as a write: the rev moves so the owner's badge refreshes.
    /// </summary>
    public Task<CanvasWriteResult> SetWidgetExpiryAsync(string widgetId, int hours)
    {
        var widget = Find(widgetId);
        if (widget is null)
        {
            return Task.FromResult(Refuse(CanvasWriteStatus.NotFound));
        }

        if (!CanvasWidgetExpiryLimits.IsValid(hours) || (hours > 0 && widget.Kind == CanvasWidgetKinds.Name(CanvasWidgetKind.Question)))
        {
            return Task.FromResult(Refuse(CanvasWriteStatus.Invalid));
        }

        widget.ExpireAfterHours = hours;
        StampRemoveAfter(widget);
        return CommitAsync(widget);
    }

    /// <summary>
    /// Replaces a widget's tags (ADR 0166 amendment). Owner wins: an owner write sets <see cref="CanvasWidgetRecord.TagsOwnerSet"/> while
    /// the list is not empty (clearing every tag hands control back to agents), and a non-owner write while it is set is
    /// <see cref="CanvasWriteStatus.TagsLocked"/>. A tag edit is not a content write, so the widget's updated time stays.
    /// </summary>
    public Task<CanvasWriteResult> SetWidgetTagsAsync(string widgetId, List<string> tags, bool byOwner)
    {
        var widget = Find(widgetId);
        if (widget is null)
        {
            return Task.FromResult(Refuse(CanvasWriteStatus.NotFound));
        }

        if (!byOwner && widget.TagsOwnerSet)
        {
            return Task.FromResult(Refuse(CanvasWriteStatus.TagsLocked));
        }

        widget.Tags = [.. tags];
        if (byOwner)
        {
            widget.TagsOwnerSet = tags.Count > 0;
        }

        return CommitAsync(widget);
    }

    /// <summary>
    /// Removes every widget whose deadline has passed, in ONE write. A system removal is nobody's write, so
    /// <see cref="CanvasState.LastWriteUtc"/> stays (else an agent posting expiring tiles would keep a canvas with a retention preset from
    /// ever going idle). The rev moves by the number removed, so each <c>widget-removed</c> event can carry its own. The deadline is
    /// re-checked HERE: a TTL slid or cleared since the caller listed the canvas wins. Nothing due is an Ok with no write.
    /// </summary>
    public async Task<CanvasWriteResult> ExpireWidgetsAsync(DateTimeOffset now)
    {
        if (!Exists)
        {
            return Refuse(CanvasWriteStatus.NotFound);
        }

        var due = S.Widgets.Where(w => w.RemoveAfterUtc != default && w.RemoveAfterUtc <= now).ToList();
        if (due.Count == 0)
        {
            return new CanvasWriteResult { Status = CanvasWriteStatus.Ok, CanvasRev = S.Rev, NextWidgetExpiryUtc = EarliestDeadline() };
        }

        var keys = due.SelectMany(w => w.Revisions.Select(r => r.ContentBlobKey).Prepend(w.ContentBlobKey)).Where(k => k.Length > 0).ToList();
        var freed = due.Sum(w => w.StoredBytes());
        S.Widgets.RemoveAll(due.Contains);
        S.Rev += due.Count;
        await state.WriteStateAsync();
        return new CanvasWriteResult
        {
            Status = CanvasWriteStatus.Ok,
            CanvasRev = S.Rev,
            OrphanedBlobKeys = keys,
            BytesDelta = -freed,
            RemovedWidgetIds = [.. due.Select(w => w.Id)],
            NextWidgetExpiryUtc = EarliestDeadline(),
        };
    }

    // Sliding TTL: every content write and a TTL change re-stamps the deadline from now; 0 hours leaves none.
    private void StampRemoveAfter(CanvasWidgetRecord widget)
        => widget.RemoveAfterUtc = widget.ExpireAfterHours > 0 ? _time.GetUtcNow().AddHours(widget.ExpireAfterHours) : default;

    private DateTimeOffset EarliestDeadline()
        => S.Widgets.Where(w => w.RemoveAfterUtc != default).Select(w => w.RemoveAfterUtc).DefaultIfEmpty(default).Min();

    public Task<CanvasWriteResult> RemoveWidgetAsync(string widgetId)
    {
        var widget = Find(widgetId);
        if (widget is null)
        {
            return Task.FromResult(Refuse(CanvasWriteStatus.NotFound));
        }

        S.Widgets.Remove(widget);
        return CommitAsync(null, [widget.ContentBlobKey, .. widget.Revisions.Select(r => r.ContentBlobKey)], -widget.StoredBytes());
    }

    public async Task<CanvasWriteResult> DeleteAllAsync()
    {
        var keys = S.Widgets.SelectMany(w => w.Revisions.Select(r => r.ContentBlobKey).Prepend(w.ContentBlobKey)).Where(k => k.Length > 0).ToList();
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

    /// <summary>Current contents plus retained revisions: what the per-canvas byte cap counts.</summary>
    private long TotalBytes() => S.Widgets.Sum(w => w.StoredBytes());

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
    private async Task<CanvasWriteResult> CommitAsync(CanvasWidgetRecord? widget, List<string>? orphaned = null, long bytesDelta = 0)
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
            BytesDelta = bytesDelta,
            NextWidgetExpiryUtc = EarliestDeadline(),
        };
    }
}
