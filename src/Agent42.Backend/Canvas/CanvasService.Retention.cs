using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// Idle retention (ADR 0166 amendment, plan 3 item B): the owner's per-canvas preset and the sweep that deletes a canvas whose window
/// has passed. The sweep reuses <see cref="DeleteCoreAsync"/> verbatim, so the share link, grain, blobs, index row and byte counter
/// all go the same way as for the Delete button.
///
/// <para><b>Idle means all of:</b> a preset is set (the default is off), the canvas has a recorded last write (a canvas from before
/// the field is UNKNOWN and left alone), that write is older than the window, and the canvas has no share link (a canvas somebody
/// can look at is in use). A canvas whose lock is held, i.e. a write is in flight, is skipped and picked up by the next tick.</para>
/// </summary>
public sealed partial class CanvasService
{
    private TimeProvider Clock => clock ?? TimeProvider.System;

    /// <summary>Sets a canvas's idle-retention days (0 = off). Owner only; an unknown canvas is a NotFound, a non-preset value Invalid.</summary>
    public async Task<CanvasResult<CanvasIndexEntry>> SetRetentionAsync(string userId, CanvasAuthor author, string canvasId, int days)
    {
        if (await GateAsync<CanvasIndexEntry>(userId, author, canvasId) is { } refused)
        {
            return refused;
        }

        if (author.Kind != CanvasAuthorKind.Owner)
        {
            return CanvasResult<CanvasIndexEntry>.Fail(CanvasOutcome.Forbidden, "Only the owner can set retention.");
        }

        if (!CanvasRetentionLimits.IsValid(days))
        {
            return CanvasResult<CanvasIndexEntry>.Fail(
                CanvasOutcome.Invalid, $"Retention must be 0 (off) or one of {string.Join(", ", CanvasRetentionLimits.Presets)} days.");
        }

        return await GuardAsync(async () =>
        {
            var index = grains.Index(userId);
            return await index.SetRetentionAsync(canvasId, days) && await index.GetAsync(canvasId) is { } entry
                ? CanvasResult<CanvasIndexEntry>.Success(entry)
                : CanvasResult<CanvasIndexEntry>.NoSuchCanvas();
        });
    }

    /// <summary>
    /// One sweep of the user's canvases that are DUE: a retention preset, or an earliest widget deadline (the index row's
    /// <see cref="CanvasIndexEntry.NextWidgetExpiryUtc"/>) that has passed. A canvas with a deadline a year out is not even read.
    /// Returns how many CANVASES it deleted (expired widgets are counted by <c>canvas.widget.expired</c>). Never throws for one bad
    /// canvas: it is logged and the rest go on. Called by <see cref="CanvasSweeper"/> off the reminder tick, and directly by tests.
    /// </summary>
    public async Task<int> SweepIdleAsync(string userId)
    {
        if (!IsSafeId(userId))
        {
            return 0;
        }

        var deleted = 0;
        var now = Clock.GetUtcNow();
        foreach (var entry in (await grains.Index(userId).ListAsync()).Where(c => c.RetentionDays > 0 || IsExpiryDue(c, now)))
        {
            try
            {
                deleted += await SweepOneAsync(userId, entry.Id) ? 1 : 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "The canvas retention sweep failed for one canvas; the next tick retries.");
            }
        }

        return deleted;
    }

    private static bool IsExpiryDue(CanvasIndexEntry entry, DateTimeOffset now)
        => entry.NextWidgetExpiryUtc != default && entry.NextWidgetExpiryUtc <= now;

    /// <summary>
    /// Writers tell the index row about a new widget deadline, inside the canvas lock so two writes cannot reach the index out of order.
    /// Only an EARLIER deadline (or the first one) is written: a slide to a later one or a clear writes nothing, because a too-early row
    /// only costs a visit that recomputes it while a too-late one would leave a widget lingering. Best effort, never fails the write.
    /// </summary>
    private async Task NoteWidgetExpiryAsync(string userId, string canvasId, DateTimeOffset next)
    {
        if (next == default)
        {
            return;
        }

        try
        {
            var index = grains.Index(userId);
            if (await index.GetAsync(canvasId) is { } entry && (entry.NextWidgetExpiryUtc == default || next < entry.NextWidgetExpiryUtc))
            {
                await index.SetNextWidgetExpiryAsync(canvasId, next);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The canvas index was not told about a widget deadline; the widget may outlive it until the next write.");
        }
    }

    // Takes the canvas lock WITHOUT waiting: a held lock is a write (or a delete) in flight, so the canvas is skipped this tick.
    // The decision is re-made under the lock from fresh reads, so a write or an owner change since the list wins.
    private async Task<bool> SweepOneAsync(string userId, string canvasId)
    {
        var gate = _locks.GetOrAdd(StreamKey(userId, canvasId), _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0))
        {
            return false;
        }

        try
        {
            var reason = await IdleReasonAsync(userId, canvasId);
            if (reason is null)
            {
                // Not idle (or no preset): a canvas whole-canvas retention does not take still sheds its expired widgets.
                await ExpireWidgetsCoreAsync(userId, canvasId);
                return false;
            }

            var result = await DeleteCoreAsync(userId, canvasId);
            if (result.Ok)
            {
                CanvasMetrics.RetentionSwept(reason);
            }

            return result.Ok;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>"idle" or "dangling" when the canvas is to be deleted now, else null (kept).</summary>
    private async Task<string?> IdleReasonAsync(string userId, string canvasId)
    {
        if (await grains.Index(userId).GetAsync(canvasId) is not { RetentionDays: > 0 } entry)
        {
            return null;
        }

        var snapshot = await grains.Canvas(userId, canvasId).GetAsync();
        if (!snapshot.Exists)
        {
            return "dangling";
        }

        if (snapshot.LastWriteUtc == default || Clock.GetUtcNow() - snapshot.LastWriteUtc <= TimeSpan.FromDays(entry.RetentionDays))
        {
            return null;
        }

        return await grains.Shares(userId).GetAsync(canvasId) is null ? "idle" : null;
    }

    /// <summary>
    /// The widget pass of one visit, UNDER the canvas lock the caller holds: the grain removes every widget past its deadline in one
    /// write (re-checking the deadline itself, so a TTL slid or cleared since the list wins), then the byte counter moves, one
    /// <c>widget-removed</c> per widget is published and the blobs go. The visit also writes the recomputed earliest deadline back to
    /// the index row, which heals a stale one in either direction. A system removal is not a write, so the idle clock does not move.
    /// </summary>
    private async Task ExpireWidgetsCoreAsync(string userId, string canvasId)
    {
        var canvas = grains.Canvas(userId, canvasId);
        var result = await canvas.ExpireWidgetsAsync(Clock.GetUtcNow());
        var index = grains.Index(userId);
        if (!result.Ok)
        {
            // A row whose canvas is gone must not be visited forever.
            await index.SetNextWidgetExpiryAsync(canvasId, default);
            return;
        }

        if (result.RemovedWidgetIds.Count > 0)
        {
            for (var i = 0; i < result.RemovedWidgetIds.Count; i++)
            {
                // The grain moved the rev by the count, so each event owns one rev, in order.
                var rev = result.CanvasRev - (result.RemovedWidgetIds.Count - 1 - i);
                hub.Publish(StreamKey(userId, canvasId), new CanvasEvent(rev, CanvasEventTypes.WidgetRemoved, WidgetId: result.RemovedWidgetIds[i]));
                CanvasMetrics.WidgetExpired();
            }

            // Events first: the grain write is already durable, so viewers must hear of it even if the counter write below throws.
            await ApplyBytesAsync(userId, result.BytesDelta);
            await DeleteOrphansAsync(result.OrphanedBlobKeys);
        }

        await index.SetNextWidgetExpiryAsync(canvasId, result.NextWidgetExpiryUtc);
    }
}
