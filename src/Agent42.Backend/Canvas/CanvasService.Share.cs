using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// The share link of a canvas (ADR 0166 MR-D), owner side and public side. The owner methods take the user id from
/// <c>GetUserId()</c>; the public ones take NO user id: the owner and the canvas come from the directory entry the token
/// names, and every miss is the same "nothing" (a revoked token, a deleted canvas and a token that never existed look alike).
/// </summary>
public sealed partial class CanvasService
{
    /// <summary>The longest token the public routes bother hashing; a real one is 47 characters.</summary>
    private const int MaxTokenLength = 200;

    /// <summary>The author the public read paths act as. A read needs only the owner scope the directory resolved.</summary>
    public static CanvasAuthor SharedViewer(string userId) => new(userId, "Shared view", CanvasAuthorKind.Owner);

    /// <summary>The canvas's link, or Ok with no data when it is not shared.</summary>
    public async Task<CanvasResult<CanvasShareLink?>> GetShareAsync(string userId, string canvasId)
        => await ExistsAsync(userId, canvasId)
            ? await GuardAsync(async () => CanvasResult<CanvasShareLink?>.Success(await grains.Shares(userId).GetAsync(canvasId)))
            : CanvasResult<CanvasShareLink?>.NoSuchCanvas();

    /// <summary>
    /// Shares the canvas, or changes the html and image switch of an existing link (the token stays). <paramref name="includeHtmlAndImages"/>
    /// has no default on purpose: D7 says off unless the owner ticked it, so the caller must say.
    /// </summary>
    public async Task<CanvasResult<CanvasShareLink?>> EnableShareAsync(string userId, string canvasId, bool includeHtmlAndImages)
        => await ExistsAsync(userId, canvasId)
            ? await GuardAsync(async () => CanvasResult<CanvasShareLink?>.Success(await grains.Shares(userId).EnableAsync(canvasId, includeHtmlAndImages)))
            : CanvasResult<CanvasShareLink?>.NoSuchCanvas();

    /// <summary>Replaces the token; the old one stops resolving first. NotFound when the canvas is not shared.</summary>
    public async Task<CanvasResult<CanvasShareLink?>> RotateShareAsync(string userId, string canvasId)
    {
        if (!await ExistsAsync(userId, canvasId))
        {
            return CanvasResult<CanvasShareLink?>.NoSuchCanvas();
        }

        return await GuardAsync(async () => await grains.Shares(userId).RotateAsync(canvasId) is { } link
            ? CanvasResult<CanvasShareLink?>.Success(link)
            : CanvasResult<CanvasShareLink?>.Fail(CanvasOutcome.NotFound, "This canvas is not shared."));
    }

    /// <summary>Stops sharing (directory first). Idempotent: a canvas that was not shared is Ok too.</summary>
    public async Task<CanvasResult<CanvasShareLink?>> StopShareAsync(string userId, string canvasId)
        => await ExistsAsync(userId, canvasId)
            ? await GuardAsync(async () =>
            {
                await grains.Shares(userId).RemoveAsync(canvasId);
                return CanvasResult<CanvasShareLink?>.Success(null);
            })
            : CanvasResult<CanvasShareLink?>.NoSuchCanvas();

    /// <summary>
    /// The canvas a public token opens, or null for anything that is not a live share: unknown or revoked token, a canvas that
    /// is gone. The token's hash keys the directory, so a conversation or fleet token never resolves here.
    /// </summary>
    public async Task<CanvasShareTarget?> ResolveShareAsync(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxTokenLength)
        {
            return null;
        }

        var target = await grains.ShareDirectory(ShareToken.Hash(token)).ResolveAsync();
        if (target is null || !IsSafeId(target.UserId) || !IsSafeId(target.CanvasId))
        {
            return null;
        }

        return (await grains.Canvas(target.UserId, target.CanvasId).GetAsync()).Exists ? target : null;
    }

    /// <summary>The shared canvas's current snapshot (the caller filters it for the public view).</summary>
    public Task<CanvasSnapshot> ReadSharedSnapshotAsync(CanvasShareTarget target)
        => grains.Canvas(target.UserId, target.CanvasId).GetAsync();

    /// <summary>
    /// Attaches a public live-stream subscriber to the shared canvas (subscribe first, then snapshot, like the owner stream). The
    /// hub's per-canvas and per-user caps still apply (the owner's own views count too); a refusal is counted as <c>share-live</c>.
    /// </summary>
    public async Task<CanvasResult<CanvasSubscription>> SubscribeSharedAsync(CanvasShareTarget target, CancellationToken cancellationToken = default)
    {
        var canvas = grains.Canvas(target.UserId, target.CanvasId);
        var result = await hub.SubscribeAsync(StreamKey(target.UserId, target.CanvasId), target.UserId, _ => canvas.GetAsync(), cancellationToken);
        if (result.Ok)
        {
            return CanvasResult<CanvasSubscription>.Success(result.Subscription!);
        }

        CanvasMetrics.CapReached(CanvasMetrics.Caps.ShareLive);
        return CanvasResult<CanvasSubscription>.Fail(CanvasOutcome.LimitReached, "Too many live views are open.");
    }

    private async Task<bool> ExistsAsync(string userId, string canvasId)
        => IsSafeId(userId) && IsSafeId(canvasId) && (await grains.Canvas(userId, canvasId).GetAsync()).Exists;
}
