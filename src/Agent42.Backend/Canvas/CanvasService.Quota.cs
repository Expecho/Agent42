using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>What the owner page shows: the user's content bytes and canvas count against their caps.</summary>
public sealed record CanvasUsage(long TotalBytes, long MaxBytes, int Canvases, int MaxCanvases);

/// <summary>
/// The per-user byte quota (ADR 0166 amendment). The counter lives in the index grain (<see cref="CanvasIndexState.TotalBytes"/>) so
/// it survives a restart and a rollover overlap. Deltas are applied AFTER the canvas grain commit and exactly once, so a failed put or
/// grain write never moves it. A failed counter write (or a crash between commit and counter) leaves it drifted; drift is bounded by
/// <see cref="ReconcileBytesAsync"/>, which recomputes the sum from the canvas snapshots, and runs whenever a write would be refused
/// and whenever the owner reads usage. The check-then-apply across two canvases of one user is not atomic, so concurrent writes can
/// overshoot the cap by at most the in-flight writes (each at most 64 KB of content, 1 MB of image); the next write is refused.
/// </summary>
public sealed partial class CanvasService
{
    /// <summary>The per-user cap: <see cref="CanvasLimits.MaxTotalBytesPerUser"/> unless a test injected a small one.</summary>
    private long ByteCap => userByteCap ?? CanvasLimits.MaxTotalBytesPerUser;

    /// <summary>The user's usage after a reconcile, so the meter shows the truth, not a drifted counter.</summary>
    public async Task<CanvasResult<CanvasUsage>> GetUsageAsync(string userId)
    {
        if (!IsSafeId(userId))
        {
            return CanvasResult<CanvasUsage>.NoSuchCanvas();
        }

        return await GuardAsync(async () =>
        {
            var total = await ReconcileBytesAsync(userId);
            var canvases = (await grains.Index(userId).ListAsync()).Count;
            return CanvasResult<CanvasUsage>.Success(
                new CanvasUsage(total, ByteCap, canvases, CanvasLimits.MaxCanvasesPerUser));
        });
    }

    /// <summary>Recomputes the counter from the canvases' widget bytes (current contents plus retained revisions), stores it and returns it.</summary>
    public async Task<long> ReconcileBytesAsync(string userId)
    {
        var sum = 0L;
        foreach (var entry in await grains.Index(userId).ListAsync())
        {
            var snapshot = await grains.Canvas(userId, entry.Id).GetAsync();
            sum += snapshot.Widgets.Sum(w => w.StoredBytes());
        }

        await grains.Index(userId).SetTotalBytesAsync(sum);
        return sum;
    }

    /// <summary>
    /// A refusal when <paramref name="delta"/> more bytes would take the user over the cap, else null. A counter that says "over" is
    /// re-derived once before it is believed, so drift can never lock a user out.
    /// </summary>
    private async Task<CanvasResult<CanvasChange>?> QuotaRefusalAsync(string userId, long delta)
    {
        var total = await grains.Index(userId).GetTotalBytesAsync();
        if (total + delta <= ByteCap)
        {
            return null;
        }

        total = await ReconcileBytesAsync(userId);
        if (total + delta <= ByteCap)
        {
            return null;
        }

        CanvasMetrics.CapReached(CanvasMetrics.Caps.UserBytes);
        return CanvasResult<CanvasChange>.Fail(
            CanvasOutcome.LimitReached,
            $"Your canvases hold {Size(total)}, and this write would exceed the limit of {Size(ByteCap)} in total. Delete or shrink a widget or canvas first.");
    }

    private static string Size(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / (1024 * 1024)} MB" : $"{bytes / 1024} KB";

    /// <summary>Applies a committed write's byte delta. Never fails the write: a missed delta is healed by the reconcile.</summary>
    private async Task ApplyBytesAsync(string userId, long delta)
    {
        if (delta == 0)
        {
            return;
        }

        try
        {
            await grains.Index(userId).AddBytesAsync(delta);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The canvas byte counter was not updated; the next reconcile corrects it.");
        }
    }
}
