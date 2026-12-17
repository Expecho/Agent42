using Agent42.Agents;

namespace Agent42.Backend;

public sealed partial class CanvasService
{
    /// <summary>
    /// Adds a widget. The author comes from the caller's identity, never from an argument the model controls. Without a
    /// position (<paramref name="placement"/> lacking X or Y) the server places it; width and height are hints then.
    /// </summary>
    public async Task<CanvasResult<CanvasChange>> AddWidgetAsync(
        string userId, CanvasAuthor author, string canvasId, string kind, string? title, string? content,
        CanvasPlacement? placement = null, string? imageBase64 = null, int expireAfterHours = 0, IEnumerable<string>? tags = null)
    {
        if (await GateAsync<CanvasChange>(userId, author, canvasId) is { } refused)
        {
            return refused;
        }

        var cleanTags = CanvasTags.Normalize(tags, out var tagRefusal);
        if (cleanTags is null)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, tagRefusal!);
        }

        content = NormalizeContent(kind, content);
        var invalid = ValidateNew(kind, title, content, imageBase64, out var widgetKind, out var image);
        if (invalid.IsValid)
        {
            invalid = ValidateExpiry(widgetKind == CanvasWidgetKind.Question, expireAfterHours);
        }

        if (!invalid.IsValid)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, invalid.Refusal!);
        }

        return await WithCanvasLockAsync(
            userId, canvasId,
            () => AddCoreAsync(userId, author, canvasId, widgetKind, title!.Trim(), image?.Bytes ?? Utf8(content!), image is not null, placement, expireAfterHours, cleanTags));
    }

    /// <summary>
    /// Replaces a widget's tags (ADR 0166 amendment, tags); <c>[]</c> clears. Own operation for the same reason as widget expiry: the
    /// MCP add and update tools are at the 11-parameter ceiling. An agent may change only its own widgets (D9), Owner and Chat any (the
    /// chat writer adapter adds its own ownership check). Owner wins: after an Owner write that leaves tags, an Agent or Chat write is
    /// <see cref="CanvasOutcome.Forbidden"/> until the owner clears them. Counts as a write (it moves the idle clock) and publishes
    /// <c>widget-updated</c>. An Owner write is never rate limited, as for every Owner write.
    /// </summary>
    public async Task<CanvasResult<CanvasChange>> SetWidgetTagsAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, IEnumerable<string>? tags)
    {
        if (await GateAsync<CanvasChange>(userId, author, canvasId) is { } refused)
        {
            return refused;
        }

        var clean = CanvasTags.Normalize(tags, out var tagRefusal);
        if (clean is null)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, tagRefusal!);
        }

        return await WithCanvasLockAsync(userId, canvasId, async () =>
        {
            var (_, widget, refusal) = await FindWidgetAsync(userId, author, canvasId, widgetId);
            if (refusal is not null)
            {
                return refusal;
            }

            return await CommitAsync(
                () => grains.Canvas(userId, canvasId).SetWidgetTagsAsync(widget!.Id, clean, author.Kind == CanvasAuthorKind.Owner),
                null,
                StreamKey(userId, canvasId),
                r => new CanvasEvent(r.CanvasRev, CanvasEventTypes.WidgetUpdated, r.Widget));
        });
    }

    /// <summary>
    /// Sets (1 to 8760 hours, armed at once from now) or clears (0) a widget's opt-in lifetime (ADR 0166 amendment, widget expiry). Its
    /// own operation because an update with no title or content is refused. An agent may change only its own widgets (D9); Owner and Chat
    /// any (the chat writer adapter adds its own ownership check). Invalid for a question. Counts as a write and publishes
    /// <c>widget-updated</c>, so the owner's badge refreshes.
    /// </summary>
    public async Task<CanvasResult<CanvasChange>> SetWidgetExpiryAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, int expireAfterHours)
    {
        if (await GateAsync<CanvasChange>(userId, author, canvasId) is { } refused)
        {
            return refused;
        }

        var invalid = ValidateExpiry(false, expireAfterHours);
        if (!invalid.IsValid)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, invalid.Refusal!);
        }

        return await WithCanvasLockAsync(userId, canvasId, async () =>
        {
            var (_, widget, refusal) = await FindWidgetAsync(userId, author, canvasId, widgetId);
            if (refusal is not null)
            {
                return refusal;
            }

            if (IsQuestion(widget!) && expireAfterHours > 0)
            {
                return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, QuestionExpiryRefusal);
            }

            var set = await CommitAsync(
                () => grains.Canvas(userId, canvasId).SetWidgetExpiryAsync(widget!.Id, expireAfterHours),
                null,
                StreamKey(userId, canvasId),
                r => new CanvasEvent(r.CanvasRev, CanvasEventTypes.WidgetUpdated, r.Widget));
            if (set.Ok)
            {
                await NoteWidgetExpiryAsync(userId, canvasId, set.Data!.NextWidgetExpiryUtc);
            }

            return set;
        });
    }

    private const string QuestionExpiryRefusal = "A question widget cannot expire this way: it has its own answer deadline. Remove it instead.";

    private static CanvasValidation ValidateExpiry(bool isQuestion, int hours)
    {
        if (!CanvasWidgetExpiryLimits.IsValid(hours))
        {
            return CanvasValidation.Refuse($"expireAfterHours must be 0 (never) or 1 to {CanvasWidgetExpiryLimits.MaxHours}.");
        }

        return isQuestion && hours > 0 ? CanvasValidation.Refuse(QuestionExpiryRefusal) : CanvasValidation.Valid;
    }

    /// <summary>
    /// Replaces a widget's content and/or title. <paramref name="expectedRev"/> (the widget revision the caller read) turns a
    /// lost update into <see cref="CanvasOutcome.Conflict"/>. An agent may update only widgets it authored (D9).
    /// </summary>
    public async Task<CanvasResult<CanvasChange>> UpdateWidgetAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, string? title, string? content,
        int? expectedRev = null, string? imageBase64 = null)
    {
        if (await GateAsync<CanvasChange>(userId, author, canvasId) is { } refused)
        {
            return refused;
        }

        if (title is null && content is null && imageBase64 is null)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, "Nothing to update: give a title, content or both.");
        }

        var invalidTitle = title is null ? CanvasValidation.Valid : CanvasWidgetValidator.ValidateTitle(title);
        if (!invalidTitle.IsValid)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, invalidTitle.Refusal!);
        }

        var image = DecodeUpload(content, imageBase64, out var invalidImage);
        if (!invalidImage.IsValid)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, invalidImage.Refusal!);
        }

        return await WithCanvasLockAsync(
            userId, canvasId, () => UpdateCoreAsync(userId, author, canvasId, widgetId, title?.Trim(), content, expectedRev, image));
    }

    /// <summary>Moves, resizes and/or restacks a widget. An agent may move only its own widgets (D9); the owner any.</summary>
    public async Task<CanvasResult<CanvasChange>> MoveWidgetAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, CanvasPlacement placement)
    {
        if (await GateAsync<CanvasChange>(userId, author, canvasId) is { } refused)
        {
            return refused;
        }

        return await WithCanvasLockAsync(userId, canvasId, async () =>
        {
            var (_, widget, refusal) = await FindWidgetAsync(userId, author, canvasId, widgetId);
            if (refusal is not null)
            {
                return refusal;
            }

            return await CommitAsync(
                () => grains.Canvas(userId, canvasId).MoveWidgetAsync(widget!.Id, placement),
                null,
                StreamKey(userId, canvasId),
                r => new CanvasEvent(r.CanvasRev, CanvasEventTypes.WidgetMoved, r.Widget));
        });
    }

    /// <summary>Removes a widget and its content blob. An agent may remove only its own widgets (D9).</summary>
    public async Task<CanvasResult<CanvasChange>> RemoveWidgetAsync(string userId, CanvasAuthor author, string canvasId, string widgetId)
    {
        if (await GateAsync<CanvasChange>(userId, author, canvasId) is { } refused)
        {
            return refused;
        }

        return await WithCanvasLockAsync(userId, canvasId, async () =>
        {
            var (_, widget, refusal) = await FindWidgetAsync(userId, author, canvasId, widgetId);
            if (refusal is not null)
            {
                return refusal;
            }

            var removed = await CommitAsync(
                () => grains.Canvas(userId, canvasId).RemoveWidgetAsync(widget!.Id),
                null,
                StreamKey(userId, canvasId),
                r => new CanvasEvent(r.CanvasRev, CanvasEventTypes.WidgetRemoved, WidgetId: widget!.Id));
            if (removed.Ok)
            {
                await ApplyBytesAsync(userId, removed.Data!.BytesDelta);
            }

            return removed;
        });
    }

    /// <summary>A widget's content as UTF-8 text, with its record. No rate limit: a read.</summary>
    public async Task<CanvasResult<CanvasWidgetContent>> ReadWidgetContentAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId)
    {
        if (!await MayAccessAsync(userId, canvasId, author))
        {
            return CanvasResult<CanvasWidgetContent>.NoSuchCanvas();
        }

        var snapshot = await grains.Canvas(userId, canvasId).GetAsync();
        if (!snapshot.Exists)
        {
            return CanvasResult<CanvasWidgetContent>.NoSuchCanvas();
        }

        var widget = snapshot.Widgets.Find(w => w.Id == widgetId);
        if (widget is null)
        {
            return CanvasResult<CanvasWidgetContent>.Fail(CanvasOutcome.NotFound, CanvasMessages.WidgetNotFound);
        }

        if (CanvasKeys.IsImageBlob(widget.ContentBlobKey))
        {
            // The content of an uploaded image is its blobId form, never the bytes (the owner route serves those).
            return CanvasResult<CanvasWidgetContent>.Success(new CanvasWidgetContent(widget, UploadedImageContent(widget)));
        }

        var bytes = widget.ContentBlobKey.Length == 0 ? null : await blobs.GetAsync(widget.ContentBlobKey);
        return bytes is null
            ? CanvasResult<CanvasWidgetContent>.Fail(CanvasOutcome.NotFound, "The widget content is missing.")
            : CanvasResult<CanvasWidgetContent>.Success(new CanvasWidgetContent(widget, System.Text.Encoding.UTF8.GetString(bytes)));
    }

    /// <summary>
    /// An uploaded image widget's bytes and sniffed content type. NotFound for an unknown canvas or widget, for a widget that is
    /// not an uploaded image (a url image, any other kind), and for bytes that no longer sniff as a supported image.
    /// </summary>
    public async Task<CanvasResult<CanvasImageContent>> ReadWidgetImageAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId)
    {
        if (!await MayAccessAsync(userId, canvasId, author))
        {
            return CanvasResult<CanvasImageContent>.NoSuchCanvas();
        }

        var snapshot = await grains.Canvas(userId, canvasId).GetAsync();
        var widget = snapshot.Exists && IsSafeId(widgetId) ? snapshot.Widgets.Find(w => w.Id == widgetId) : null;
        if (widget is null || !CanvasKeys.IsImageBlob(widget.ContentBlobKey))
        {
            return CanvasResult<CanvasImageContent>.Fail(CanvasOutcome.NotFound, CanvasMessages.WidgetNotFound);
        }

        var bytes = await blobs.GetAsync(widget.ContentBlobKey);
        return bytes is not null && CanvasImages.Sniff(bytes) is { } contentType
            ? CanvasResult<CanvasImageContent>.Success(new CanvasImageContent(widget, bytes, contentType))
            : CanvasResult<CanvasImageContent>.Fail(CanvasOutcome.NotFound, "The widget content is missing.");
    }

    private static string UploadedImageContent(CanvasWidgetRecord widget) => "{\"blobId\":\"" + widget.Id + "\"}";

    /// <summary>Decodes an upload (null when there is none). <paramref name="content"/> and an upload are exclusive.</summary>
    private static CanvasImageUpload? DecodeUpload(string? content, string? imageBase64, out CanvasValidation validation)
    {
        validation = CanvasValidation.Valid;
        if (imageBase64 is null)
        {
            return null;
        }

        if (content is not null)
        {
            validation = CanvasValidation.Refuse("give either content or imageBase64, not both.");
            return null;
        }

        var upload = CanvasImages.Decode(imageBase64);
        if (!upload.IsValid)
        {
            validation = CanvasValidation.Refuse(upload.Refusal!);
        }

        return upload;
    }

    private async Task<CanvasResult<CanvasChange>> AddCoreAsync(
        string userId, CanvasAuthor author, string canvasId, CanvasWidgetKind kind, string title, byte[] bytes, bool image, CanvasPlacement? placement,
        int expireAfterHours, List<string> tags)
    {
        var canvas = grains.Canvas(userId, canvasId);
        var snapshot = await canvas.GetAsync();
        if (!snapshot.Exists)
        {
            return CanvasResult<CanvasChange>.NoSuchCanvas();
        }

        if (snapshot.Widgets.Count >= CanvasLimits.MaxWidgetsPerCanvas)
        {
            return Refusal(new CanvasWriteResult { Status = CanvasWriteStatus.WidgetLimit });
        }

        if (ResolveRect(snapshot, kind, placement) is not { } rect)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, GridRefusal);
        }

        if (await QuotaRefusalAsync(userId, bytes.Length) is { } overQuota)
        {
            return overQuota;
        }

        var widget = NewRecord(userId, canvasId, author, kind, title, rect, bytes.Length);
        if (image)
        {
            widget.ContentBlobKey = CanvasKeys.ImageBlobKey(userId, canvasId, widget.Id, 1);
        }

        widget.Z = placement?.Z ?? (snapshot.Widgets.Count == 0 ? 0 : snapshot.Widgets.Max(w => w.Z) + 1);
        StampExpiry(widget, kind, bytes);
        widget.ExpireAfterHours = expireAfterHours;
        widget.Tags = tags;
        if (!await TryPutAsync(widget.ContentBlobKey, bytes))
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Unavailable, CanvasMessages.StorageFailed);
        }

        var added = await CommitAsync(
            () => canvas.AddWidgetAsync(widget),
            widget.ContentBlobKey,
            StreamKey(userId, canvasId),
            r => new CanvasEvent(r.CanvasRev, CanvasEventTypes.WidgetAdded, r.Widget));
        if (added.Ok)
        {
            await ApplyBytesAsync(userId, bytes.Length);
            await NoteWidgetExpiryAsync(userId, canvasId, added.Data!.NextWidgetExpiryUtc);
        }

        return added;
    }

    private async Task<CanvasResult<CanvasChange>> UpdateCoreAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, string? title, string? content, int? expectedRev,
        CanvasImageUpload? image)
    {
        var (_, widget, refusal) = await FindWidgetAsync(userId, author, canvasId, widgetId);
        if (refusal is not null)
        {
            return refusal;
        }

        if (expectedRev is { } expected && expected != widget!.Rev)
        {
            return Refusal(new CanvasWriteResult { Status = CanvasWriteStatus.Conflict });
        }

        // The banner on a question names the agent that asked it, so nobody else may reword it (the owner deletes it instead).
        if ((content is not null || image is not null) && IsQuestion(widget!) && author.Kind != CanvasAuthorKind.Agent)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Forbidden, "Only the agent that asked a question can change it. Remove it instead.");
        }

        var update = new CanvasWidgetUpdate { ExpectedRev = expectedRev, Title = title };
        if (content is null && image is null)
        {
            return await CommitContentAsync(userId, canvasId, widget!, update, null, false);
        }

        content = NormalizeContent(widget!.Kind, content);
        var invalid = ValidateUpdateContent(widget!, content, image);
        return invalid.IsValid
            ? await CommitContentAsync(userId, canvasId, widget!, update, image?.Bytes ?? Utf8(content!), image is not null)
            : CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, invalid.Refusal!);
    }

    /// <summary>
    /// The shared tail of an update and a restore: quota pre-check, blob put under a new unique key, grain commit, then the counter.
    /// The superseded content is RETAINED as a revision by the grain (which also prunes), so the delta the counter moves by is the
    /// grain's <see cref="CanvasChange.BytesDelta"/>, not new minus old. <paramref name="bytes"/> null is a title-only update.
    /// <paramref name="uniqueKey"/> adds a random suffix to the blob key (an append, which can race another replica for the same revision).
    /// </summary>
    private async Task<CanvasResult<CanvasChange>> CommitContentAsync(
        string userId, string canvasId, CanvasWidgetRecord widget, CanvasWidgetUpdate update, byte[]? bytes, bool image, bool uniqueKey = false)
    {
        string? newKey = null;
        if (bytes is not null)
        {
            // A kind with no history frees nothing by the bound, but its content is replaced outright: the net delta is what grows.
            var delta = bytes.Length - (CanvasWidgetKinds.KeepsHistory(widget.Kind) ? CanvasRevisions.BoundFreedBytes(widget) : widget.ContentBytes);
            if (delta > 0 && await QuotaRefusalAsync(userId, delta) is { } overQuota)
            {
                return overQuota;
            }

            newKey = image
                ? CanvasKeys.ImageBlobKey(userId, canvasId, widget.Id, widget.Rev + 1)
                : CanvasKeys.BlobKey(userId, canvasId, widget.Id, widget.Rev + 1);
            if (uniqueKey)
            {
                // An append re-reads and may retry after a stale revision. A second replica can have written the same {rev + 1} key, and a refused
                // write discards its own new blob, so a shared key would delete the winner's content: make this key its own.
                newKey += "-" + Guid.NewGuid().ToString("N")[..8];
            }
            if (!await TryPutAsync(newKey, bytes))
            {
                return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Unavailable, CanvasMessages.StorageFailed);
            }

            update.ContentBlobKey = newKey;
            update.ContentBytes = bytes.Length;
        }

        var updated = await CommitAsync(
            () => grains.Canvas(userId, canvasId).UpdateWidgetAsync(widget.Id, update),
            newKey,
            StreamKey(userId, canvasId),
            r => new CanvasEvent(r.CanvasRev, CanvasEventTypes.WidgetUpdated, r.Widget));
        if (updated.Ok)
        {
            await ApplyBytesAsync(userId, updated.Data!.BytesDelta);
            await NoteWidgetExpiryAsync(userId, canvasId, updated.Data!.NextWidgetExpiryUtc);
        }

        return updated;
    }

    /// <summary>Line endings of a log become LF before validation and byte counting (the validator never rewrites). Other kinds pass through.</summary>
    private static string? NormalizeContent(string kindName, string? content)
        => content is not null && CanvasWidgetKinds.TryParse(kindName, out var kind) && kind == CanvasWidgetKind.Log
            ? CanvasLogText.Normalize(content)
            : content;

    private static CanvasValidation ValidateUpdateContent(CanvasWidgetRecord widget, string? content, CanvasImageUpload? image)
    {
        var kind = CanvasWidgetKinds.TryParse(widget.Kind, out var parsed) ? parsed : CanvasWidgetKind.Text;
        if (image is null)
        {
            return ValidateContent(kind, content);
        }

        return kind == CanvasWidgetKind.Image ? CanvasValidation.Valid : CanvasValidation.Refuse("imageBase64 is only for image widgets.");
    }

    /// <summary>The canvas snapshot and the widget, or the refusal: unknown canvas, unknown widget, or D9.</summary>
    private async Task<(CanvasSnapshot? Snapshot, CanvasWidgetRecord? Widget, CanvasResult<CanvasChange>? Refusal)> FindWidgetAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId)
    {
        var snapshot = await grains.Canvas(userId, canvasId).GetAsync();
        if (!snapshot.Exists)
        {
            return (null, null, CanvasResult<CanvasChange>.NoSuchCanvas());
        }

        var widget = IsSafeId(widgetId) ? snapshot.Widgets.Find(w => w.Id == widgetId) : null;
        if (widget is null)
        {
            return (snapshot, null, CanvasResult<CanvasChange>.Fail(CanvasOutcome.NotFound, CanvasMessages.WidgetNotFound));
        }

        return author.Kind == CanvasAuthorKind.Agent && widget.AuthorId != author.Id
            ? (snapshot, widget, CanvasResult<CanvasChange>.Fail(CanvasOutcome.Forbidden, "This widget was written by another author. An agent can change only its own widgets."))
            : (snapshot, widget, null);
    }

    private static CanvasValidation ValidateNew(
        string kindName, string? title, string? content, string? imageBase64, out CanvasWidgetKind kind, out CanvasImageUpload? image)
    {
        image = null;
        if (!CanvasWidgetKinds.TryParse(kindName, out kind))
        {
            return CanvasValidation.Refuse($"unknown widget kind. Use one of: {CanvasWidgetKinds.NameList}.");
        }

        var validTitle = CanvasWidgetValidator.ValidateTitle(title);
        if (!validTitle.IsValid)
        {
            return validTitle;
        }

        if (imageBase64 is null)
        {
            return ValidateContent(kind, content);
        }

        if (kind != CanvasWidgetKind.Image)
        {
            return CanvasValidation.Refuse("imageBase64 is only for image widgets.");
        }

        image = DecodeUpload(content, imageBase64, out var invalid);
        return invalid;
    }

    private static CanvasWidgetRecord NewRecord(
        string userId, string canvasId, CanvasAuthor author, CanvasWidgetKind kind, string title, CanvasRect rect, int bytes)
    {
        var id = Guid.NewGuid().ToString("N");
        var widget = new CanvasWidgetRecord
        {
            Id = id,
            Kind = CanvasWidgetKinds.Name(kind),
            Title = title,
            X = rect.X,
            Y = rect.Y,
            W = rect.W,
            H = rect.H,
            Rev = 1,
            ContentBlobKey = CanvasKeys.BlobKey(userId, canvasId, id, 1),
            ContentBytes = bytes,
        };
        widget.SetAuthor(author);
        return widget;
    }

    /// <summary>An explicit position when both X and Y are given (null when it falls outside the grid), else the server's placement.</summary>
    private static CanvasRect? ResolveRect(CanvasSnapshot snapshot, CanvasWidgetKind kind, CanvasPlacement? p)
    {
        if (p is { X: { } x, Y: { } y })
        {
            var (dw, dh) = CanvasWidgetKinds.DefaultSize(kind);
            var rect = new CanvasRect(x, y, p.W ?? dw, p.H ?? dh);
            return FitsGrid(rect) ? rect : null;
        }

        var existing = snapshot.Widgets.Select(w => new CanvasRect(w.X, w.Y, w.W, w.H)).ToList();
        return CanvasLayout.AutoPlace(existing, kind, p?.W, p?.H);
    }

    // The same rule the grain applies to a move.
    private static bool FitsGrid(CanvasRect r)
        => r.X >= 0 && r.W >= 1 && r.Right <= CanvasLimits.GridColumns
           && r.Y is >= 0 and <= CanvasLimits.MaxCoordinate
           && r.H is >= 1 and <= CanvasLimits.MaxWidgetHeight;
}
