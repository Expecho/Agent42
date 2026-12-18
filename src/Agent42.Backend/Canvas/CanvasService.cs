using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// The ONLY writer of canvases (plan-canvas S5), pure of HTTP: the MCP tools, the owner API and the chat tool all go through it.
/// Every write takes a <see cref="CanvasAuthor"/> (never a key type) and the owner's user id.
///
/// <para><b>Authorization.</b> An <see cref="CanvasAuthorKind.Agent"/> may touch only canvases in its access list and is refused
/// IDENTICALLY (same status, same message) for a canvas it may not see and one that does not exist. An Owner or Chat author
/// may touch any canvas of the user (the grains are keyed by user, so "any of the owner" is the only canvas set there is). D9: an
/// agent changes only widgets it authored; Owner and Chat may change any.</para>
///
/// <para><b>Write order</b> (K5): validate, blob put under a unique key, grain write, publish, delete the superseded blob. A
/// failed put or grain write changes nothing served and publishes nothing; a grain write that fails after a put discards the new
/// blob (best effort, an orphan is tolerated and logged). Writes to one canvas are serialised by an in-process lock (single
/// replica, rule 12), which keeps <c>{widgetId}/{rev}</c> blob keys from colliding and publish order equal to Rev order.</para>
/// </summary>
public sealed partial class CanvasService(
    ICanvasGrains grains,
    ICanvasBlobs blobs,
    CanvasEventHub hub,
    CanvasWriteLimiter limiter,
    ILogger<CanvasService> logger,
    CanvasUserWriteBudget? budget = null,
    long? userByteCap = null,
    TimeProvider? clock = null,
    CanvasAppendBudget? appendBudget = null,
    CanvasQuestionWaiters? waiters = null,
    IOfficeActivity? office = null)
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    /// <summary>The live-stream key of a canvas, as <see cref="CanvasEventHub"/> and the events use it.</summary>
    public static string StreamKey(string userId, string canvasId) => CanvasKeys.GrainKey(userId, canvasId);

    /// <summary>The canvases the author may see, oldest first: all of the owner's, or an agent's access list.</summary>
    public async Task<CanvasResult<IReadOnlyList<CanvasIndexEntry>>> ListCanvasesAsync(string userId, CanvasAuthor author)
    {
        if (!IsSafeId(userId))
        {
            return CanvasResult<IReadOnlyList<CanvasIndexEntry>>.NoSuchCanvas();
        }

        var all = await grains.Index(userId).ListAsync();
        if (author.Kind != CanvasAuthorKind.Agent)
        {
            return CanvasResult<IReadOnlyList<CanvasIndexEntry>>.Success(all);
        }

        var agent = await grains.Agents(userId).GetAsync(author.Id);
        IReadOnlyList<CanvasIndexEntry> visible = agent is null ? [] : [.. all.Where(c => agent.CanAccess(c.Id))];
        return CanvasResult<IReadOnlyList<CanvasIndexEntry>>.Success(visible);
    }

    /// <summary>One canvas with its widget metadata.</summary>
    public async Task<CanvasResult<CanvasSnapshot>> GetCanvasAsync(string userId, CanvasAuthor author, string canvasId)
    {
        if (!await MayAccessAsync(userId, canvasId, author))
        {
            return CanvasResult<CanvasSnapshot>.NoSuchCanvas();
        }

        var snapshot = await grains.Canvas(userId, canvasId).GetAsync();
        return snapshot.Exists ? CanvasResult<CanvasSnapshot>.Success(snapshot) : CanvasResult<CanvasSnapshot>.NoSuchCanvas();
    }

    /// <summary>
    /// Attaches a live subscriber (snapshot first, then events; see <see cref="CanvasEventHub"/>). Refused over the per-canvas or
    /// per-user cap. The caller disposes the subscription.
    /// </summary>
    public async Task<CanvasResult<CanvasSubscription>> SubscribeAsync(
        string userId, CanvasAuthor author, string canvasId, CancellationToken cancellationToken = default)
    {
        if (!await MayAccessAsync(userId, canvasId, author))
        {
            return CanvasResult<CanvasSubscription>.NoSuchCanvas();
        }

        var canvas = grains.Canvas(userId, canvasId);
        var result = await hub.SubscribeAsync(StreamKey(userId, canvasId), userId, _ => canvas.GetAsync(), cancellationToken);
        if (result.Ok)
        {
            return CanvasResult<CanvasSubscription>.Success(result.Subscription!);
        }

        var userCap = result.Status == CanvasSubscribeStatus.UserLimit;
        CanvasMetrics.CapReached(userCap ? CanvasMetrics.Caps.SseUser : CanvasMetrics.Caps.SseCanvas);
        return CanvasResult<CanvasSubscription>.Fail(CanvasOutcome.LimitReached, "Too many live views of this canvas are open.");
    }

    /// <summary>
    /// Creates a canvas. An agent needs <see cref="CanvasAgent.CanCreate"/> and, unless it has every canvas, is granted the new
    /// one (a canvas it made but cannot reach would be useless).
    /// </summary>
    public async Task<CanvasResult<CanvasIndexEntry>> CreateCanvasAsync(string userId, CanvasAuthor author, string? title)
    {
        if (!IsSafeId(userId))
        {
            return CanvasResult<CanvasIndexEntry>.Fail(CanvasOutcome.Invalid, "Invalid user.");
        }

        var agent = author.Kind == CanvasAuthorKind.Agent ? await grains.Agents(userId).GetAsync(author.Id) : null;
        if (author.Kind == CanvasAuthorKind.Agent && agent is not { CanCreate: true })
        {
            return CanvasResult<CanvasIndexEntry>.Fail(CanvasOutcome.Forbidden, "This agent may not create canvases.");
        }

        if (!AcquireWrite(userId, author))
        {
            return CanvasResult<CanvasIndexEntry>.Fail(CanvasOutcome.RateLimited, CanvasMessages.RateLimited);
        }

        var valid = CanvasWidgetValidator.ValidateTitle(title, CanvasLimits.MaxCanvasTitleLength);
        if (!valid.IsValid)
        {
            return CanvasResult<CanvasIndexEntry>.Fail(CanvasOutcome.Invalid, valid.Refusal!);
        }

        return await GuardAsync(() => CreateCoreAsync(userId, agent, title!.Trim()));
    }

    /// <summary>Renames a canvas. Owner and Chat only: an agent that can see the canvas is refused as Forbidden.</summary>
    public async Task<CanvasResult<CanvasChange>> RenameCanvasAsync(string userId, CanvasAuthor author, string canvasId, string? title)
    {
        if (await GateAsync<CanvasChange>(userId, author, canvasId) is { } refused)
        {
            return refused;
        }

        if (author.Kind == CanvasAuthorKind.Agent)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Forbidden, "Only the owner can rename a canvas.");
        }

        var valid = CanvasWidgetValidator.ValidateTitle(title, CanvasLimits.MaxCanvasTitleLength);
        if (!valid.IsValid)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, valid.Refusal!);
        }

        var name = title!.Trim();
        return await WithCanvasLockAsync(userId, canvasId, async () =>
        {
            var result = await CommitAsync(
                () => grains.Canvas(userId, canvasId).RenameAsync(name),
                null,
                StreamKey(userId, canvasId),
                r => new CanvasEvent(r.CanvasRev, CanvasEventTypes.CanvasRenamed, Title: name));
            if (result.Ok)
            {
                await grains.Index(userId).RenameAsync(canvasId, name);
            }

            return result;
        });
    }

    /// <summary>
    /// Deletes a canvas: the grain first (its blob keys come back), then every blob, then the index row, so a failure part-way
    /// never leaves a listed canvas with missing content. Owner only.
    /// </summary>
    public async Task<CanvasResult<CanvasChange>> DeleteCanvasAsync(string userId, CanvasAuthor author, string canvasId)
    {
        if (await GateAsync<CanvasChange>(userId, author, canvasId) is { } refused)
        {
            return refused;
        }

        if (author.Kind != CanvasAuthorKind.Owner)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Forbidden, "Only the owner can delete a canvas.");
        }

        return await WithCanvasLockAsync(userId, canvasId, () => DeleteCoreAsync(userId, canvasId));
    }

    private async Task<CanvasResult<CanvasIndexEntry>> CreateCoreAsync(string userId, CanvasAgent? agent, string title)
    {
        var entry = await grains.Index(userId).AddAsync(title);
        if (entry is null)
        {
            CanvasMetrics.CapReached(CanvasMetrics.Caps.Canvases);
            return CanvasResult<CanvasIndexEntry>.Fail(
                CanvasOutcome.LimitReached, $"The limit of {CanvasLimits.MaxCanvasesPerUser} canvases is reached. Delete one first.");
        }

        try
        {
            await grains.Canvas(userId, entry.Id).CreateAsync(title);
        }
        catch
        {
            await TryRemoveIndexRowAsync(userId, entry.Id);
            throw;
        }

        if (agent is { AllCanvases: false })
        {
            await GrantAsync(userId, agent, entry.Id);
        }

        return CanvasResult<CanvasIndexEntry>.Success(entry);
    }

    private async Task<CanvasResult<CanvasChange>> DeleteCoreAsync(string userId, string canvasId)
    {
        var canvas = grains.Canvas(userId, canvasId);
        var before = await canvas.GetAsync();
        if (!before.Exists && await grains.Index(userId).GetAsync(canvasId) is null)
        {
            return CanvasResult<CanvasChange>.NoSuchCanvas();
        }

        // The share link dies first (directory before state, gotchas: share link): no public token outlives its canvas.
        await grains.Shares(userId).RemoveAsync(canvasId);
        var cleared = await canvas.DeleteAllAsync();
        await ApplyBytesAsync(userId, -before.Widgets.Sum(w => w.StoredBytes()));
        hub.Publish(StreamKey(userId, canvasId), new CanvasEvent(before.Rev + 1, CanvasEventTypes.CanvasDeleted));
        await DeleteOrphansAsync(cleared.OrphanedBlobKeys);
        try
        {
            await blobs.DeleteByPrefixAsync(CanvasKeys.BlobPrefix(userId, canvasId));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Canvas blobs under a deleted canvas were not all removed; they are orphans.");
        }

        await grains.Index(userId).RemoveAsync(canvasId);
        _locks.TryRemove(StreamKey(userId, canvasId), out _);
        return CanvasResult<CanvasChange>.Success(new CanvasChange(before.Rev + 1));
    }

    private async Task GrantAsync(string userId, CanvasAgent agent, string canvasId)
    {
        try
        {
            var spec = new CanvasAgentSpec { Name = agent.Name, CanCreate = agent.CanCreate, CanvasIds = [.. agent.CanvasIds, canvasId] };
            await grains.Agents(userId).UpdateAsync(agent.Id, spec);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "A canvas an agent created could not be added to its access list.");
        }
    }

    private async Task TryRemoveIndexRowAsync(string userId, string canvasId)
    {
        try
        {
            await grains.Index(userId).RemoveAsync(canvasId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "An index row for a canvas that failed to create was not removed.");
        }
    }

    // ---- shared plumbing ----

    /// <summary>Ids come from the server (GUIDs) or a stored key; a path-like one must never reach a file-backed blob store.</summary>
    internal static bool IsSafeId(string? id)
        => !string.IsNullOrWhiteSpace(id) && id.Length <= 200 && id is not ("." or "..") && !id.Any(char.IsControl);

    private async Task<bool> MayAccessAsync(string userId, string canvasId, CanvasAuthor author)
    {
        if (!IsSafeId(userId) || !IsSafeId(canvasId))
        {
            return false;
        }

        if (author.Kind != CanvasAuthorKind.Agent)
        {
            return true;
        }

        var agent = await grains.Agents(userId).GetAsync(author.Id);
        return agent is not null && agent.CanAccess(canvasId);
    }

    /// <summary>
    /// Owner writes are exempt from both limits: dragging a widget is not a runaway loop. Everyone else passes the per-author minute
    /// limit and then the per-user hourly budget (all of a user's keys and chat authors combined).
    /// </summary>
    private bool AcquireWrite(string userId, CanvasAuthor author)
    {
        if (author.Kind == CanvasAuthorKind.Owner)
        {
            return true;
        }

        if (!limiter.TryAcquire(author.Id))
        {
            CanvasMetrics.WriteRateLimited();
            return false;
        }

        if (budget is not null && !budget.TryAcquire(userId))
        {
            CanvasMetrics.UserBudgetExceeded();
            return false;
        }

        return true;
    }

    /// <summary>Access check, then the rate limit. Null means go ahead.</summary>
    private async Task<CanvasResult<T>?> GateAsync<T>(string userId, CanvasAuthor author, string canvasId)
    {
        if (!await MayAccessAsync(userId, canvasId, author))
        {
            return CanvasResult<T>.NoSuchCanvas();
        }

        return AcquireWrite(userId, author) ? null : CanvasResult<T>.Fail(CanvasOutcome.RateLimited, CanvasMessages.RateLimited);
    }

    private async Task<CanvasResult<T>> WithCanvasLockAsync<T>(string userId, string canvasId, Func<Task<CanvasResult<T>>> action)
    {
        var gate = _locks.GetOrAdd(StreamKey(userId, canvasId), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            return await GuardAsync(action);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>A store failure is a result, not an exception: nothing served changed.</summary>
    private async Task<CanvasResult<T>> GuardAsync<T>(Func<Task<CanvasResult<T>>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "A canvas operation failed in the store.");
            return CanvasResult<T>.Fail(CanvasOutcome.Unavailable, CanvasMessages.StorageFailed);
        }
    }

    /// <summary>
    /// Runs one grain write and finishes it: on success publish (with the grain's Rev) and delete what the write orphaned; on a
    /// refusal or a throw discard the new blob so nothing is left behind and nothing is published.
    /// </summary>
    private async Task<CanvasResult<CanvasChange>> CommitAsync(
        Func<Task<CanvasWriteResult>> write, string? newBlobKey, string streamKey, Func<CanvasWriteResult, CanvasEvent> toEvent)
    {
        CanvasWriteResult result;
        try
        {
            result = await write();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "A canvas grain write failed; previous content stays served.");
            await DiscardAsync(newBlobKey);
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Unavailable, CanvasMessages.StorageFailed);
        }

        if (!result.Ok)
        {
            await DiscardAsync(newBlobKey);
            return Refusal(result);
        }

        var published = toEvent(result);
        hub.Publish(streamKey, published);
        ReportOffice(streamKey, published);
        await DeleteOrphansAsync(result.OrphanedBlobKeys);
        return CanvasResult<CanvasChange>.Success(new CanvasChange(result.CanvasRev, result.Widget, result.BytesDelta, result.NextWidgetExpiryUtc));
    }

    private static CanvasResult<CanvasChange> Refusal(CanvasWriteResult result)
    {
        switch (result.Status)
        {
            case CanvasWriteStatus.WidgetLimit:
                CanvasMetrics.CapReached(CanvasMetrics.Caps.Widgets);
                return CanvasResult<CanvasChange>.Fail(
                    CanvasOutcome.LimitReached, $"The canvas holds the maximum of {CanvasLimits.MaxWidgetsPerCanvas} widgets. Remove one first.");
            case CanvasWriteStatus.BytesLimit:
                CanvasMetrics.CapReached(CanvasMetrics.Caps.Bytes);
                return CanvasResult<CanvasChange>.Fail(
                    CanvasOutcome.LimitReached, $"The canvas content would exceed {CanvasLimits.MaxTotalBlobBytesPerCanvas / (1024 * 1024)} MB in total.");
            case CanvasWriteStatus.Conflict:
                return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Conflict, "The widget changed since you read it. Read it again and retry.");
            case CanvasWriteStatus.Invalid:
                return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, GridRefusal);
            case CanvasWriteStatus.Answered:
                return CanvasResult<CanvasChange>.Fail(
                    CanvasOutcome.Conflict, "This question already has a final answer (or was declined) and cannot change. Ask a new question instead.");
            case CanvasWriteStatus.Expired:
                return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Conflict, "This question has expired and cannot be answered.");
            case CanvasWriteStatus.QuestionLimit:
                CanvasMetrics.CapReached(CanvasMetrics.Caps.Questions);
                return CanvasResult<CanvasChange>.Fail(
                    CanvasOutcome.LimitReached, $"The canvas holds the maximum of {CanvasLimits.MaxOpenQuestionsPerCanvas} open questions. Wait for answers or remove one first.");
            case CanvasWriteStatus.TagsLocked:
                return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Forbidden, TagsLockedMessage);
            default:
                return CanvasResult<CanvasChange>.Fail(CanvasOutcome.NotFound, CanvasMessages.WidgetNotFound);
        }
    }

    /// <summary>The refusal for an agent or chat tag write while the owner's tags stand (ADR 0166 amendment, tags).</summary>
    public const string TagsLockedMessage = "The owner set this widget's tags; only they can change them.";

    private static string GridRefusal
        => $"The position or size is out of range (x and y from -{CanvasLimits.MaxCoordinate} to {CanvasLimits.MaxCoordinate}, width 1 to {CanvasLimits.MaxWidgetWidth}, height 1 to {CanvasLimits.MaxWidgetHeight} grid units). If you passed no x and y, auto-placement has no free room: pass an explicit x and y.";

    private async Task<bool> TryPutAsync(string key, byte[] content)
    {
        try
        {
            await blobs.PutAsync(key, content);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "A canvas blob write failed; nothing was changed.");
            return false;
        }
    }

    private async Task DiscardAsync(string? key)
    {
        if (key is not null)
        {
            await DeleteOrphansAsync([key]);
        }
    }

    private async Task DeleteOrphansAsync(IEnumerable<string> keys)
    {
        foreach (var key in keys.Where(k => k.Length > 0))
        {
            try
            {
                await blobs.DeleteAsync(key);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "A canvas blob could not be deleted and is an orphan: {BlobKey}", key);
            }
        }
    }

    private static bool UsesBlobId(string imageContent)
    {
        using var doc = JsonDocument.Parse(imageContent);
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("blobId", out _);
    }

    private static CanvasValidation ValidateContent(CanvasWidgetKind kind, string? content)
    {
        var valid = CanvasWidgetValidator.Validate(kind, content);
        return valid.IsValid && kind == CanvasWidgetKind.Image && UsesBlobId(content!)
            ? CanvasValidation.Refuse("an uploaded image cannot be named by blobId. Send the image as base64 in imageBase64, or use {\"url\":\"https://...\"} with an https URL.")
            : valid;
    }

    private static byte[] Utf8(string content) => Encoding.UTF8.GetBytes(content);
}
