namespace Agent42.Agents;

/// <summary>
/// The retention rules of a widget's content history (ADR 0166 amendment, history/undo), pure so the grain and the service's
/// pre-check apply the same arithmetic. History keeps at most <see cref="CanvasLimits.MaxRevisionsPerWidget"/> - 1 superseded
/// contents per widget and yields to the per-canvas byte cap: a write that would not fit first drops the widget's oldest revisions.
/// </summary>
public static class CanvasRevisions
{
    /// <summary>The widget's current content as the revision it becomes once superseded (the author is the one who wrote it).</summary>
    public static CanvasRevisionRecord Snapshot(CanvasWidgetRecord widget) => new()
    {
        Rev = widget.Rev,
        ContentBlobKey = widget.ContentBlobKey,
        ContentBytes = widget.ContentBytes,
        AuthorId = widget.AuthorId,
        AuthorName = widget.AuthorName,
        AuthorKind = widget.AuthorKind,
        WhenUtc = widget.ContentWhenUtc,
    };

    /// <summary>
    /// How many of the OLDEST entries of <paramref name="history"/> (oldest first, the new snapshot already appended) must be
    /// dropped: enough to respect the revision bound, then more while <paramref name="totalWithoutPrune"/> still exceeds
    /// <paramref name="cap"/>. -1 when even dropping them all does not fit (the write is refused).
    /// </summary>
    public static int PlanPrune(IReadOnlyList<CanvasRevisionRecord> history, long totalWithoutPrune, long cap)
    {
        var drop = Math.Max(0, history.Count - (CanvasLimits.MaxRevisionsPerWidget - 1));
        var total = totalWithoutPrune - history.Take(drop).Sum(r => (long)r.ContentBytes);
        while (total > cap && drop < history.Count)
        {
            total -= history[drop].ContentBytes;
            drop++;
        }

        return total > cap ? -1 : drop;
    }

    /// <summary>
    /// The bytes the revision bound alone frees when this widget's content is next replaced (the cap-pressure prune is not
    /// foreseen). The service subtracts it from a write's delta so a widget at its bound is not refused for bytes the write frees.
    /// </summary>
    public static long BoundFreedBytes(CanvasWidgetRecord widget)
    {
        var drop = Math.Max(0, widget.Revisions.Count + 1 - (CanvasLimits.MaxRevisionsPerWidget - 1));
        return drop == 0 ? 0 : widget.Revisions.Append(Snapshot(widget)).Take(drop).Sum(r => (long)r.ContentBytes);
    }
}
