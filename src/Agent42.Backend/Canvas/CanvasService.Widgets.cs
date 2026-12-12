using Agent42.Agents;

namespace Agent42.Backend;

public sealed partial class CanvasService
{
    /// <summary>
    /// Adds a widget. The author comes from the caller's identity, never from an argument the model controls. Without a
    /// position (<paramref name="placement"/> lacking X or Y) the server places it; width and height are hints then.
    /// </summary>
    public async Task<CanvasResult<CanvasChange>> AddWidgetAsync(
        string userId, CanvasAuthor author, string canvasId, string kind, string? title, string? content, CanvasPlacement? placement = null)
    {
        if (await GateAsync<CanvasChange>(userId, author, canvasId) is { } refused)
        {
            return refused;
        }

        var invalid = ValidateNew(kind, title, content, out var widgetKind);
        if (!invalid.IsValid)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, invalid.Refusal!);
        }

        return await WithCanvasLockAsync(userId, canvasId, () => AddCoreAsync(userId, author, canvasId, widgetKind, title!.Trim(), content!, placement));
    }

    /// <summary>
    /// Replaces a widget's content and/or title. <paramref name="expectedRev"/> (the widget revision the caller read) turns a
    /// lost update into <see cref="CanvasOutcome.Conflict"/>. An agent may update only widgets it authored (D9).
    /// </summary>
    public async Task<CanvasResult<CanvasChange>> UpdateWidgetAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, string? title, string? content, int? expectedRev = null)
    {
        if (await GateAsync<CanvasChange>(userId, author, canvasId) is { } refused)
        {
            return refused;
        }

        if (title is null && content is null)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, "Nothing to update: give a title, content or both.");
        }

        var invalidTitle = title is null ? CanvasValidation.Valid : CanvasWidgetValidator.ValidateTitle(title);
        if (!invalidTitle.IsValid)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, invalidTitle.Refusal!);
        }

        return await WithCanvasLockAsync(userId, canvasId, () => UpdateCoreAsync(userId, author, canvasId, widgetId, title?.Trim(), content, expectedRev));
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

            return await CommitAsync(
                () => grains.Canvas(userId, canvasId).RemoveWidgetAsync(widget!.Id),
                null,
                StreamKey(userId, canvasId),
                r => new CanvasEvent(r.CanvasRev, CanvasEventTypes.WidgetRemoved, WidgetId: widget!.Id));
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

        var bytes = widget.ContentBlobKey.Length == 0 ? null : await blobs.GetAsync(widget.ContentBlobKey);
        return bytes is null
            ? CanvasResult<CanvasWidgetContent>.Fail(CanvasOutcome.NotFound, "The widget content is missing.")
            : CanvasResult<CanvasWidgetContent>.Success(new CanvasWidgetContent(widget, System.Text.Encoding.UTF8.GetString(bytes)));
    }

    private async Task<CanvasResult<CanvasChange>> AddCoreAsync(
        string userId, CanvasAuthor author, string canvasId, CanvasWidgetKind kind, string title, string content, CanvasPlacement? placement)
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

        var bytes = Utf8(content);
        var widget = NewRecord(userId, canvasId, author, kind, title, rect, bytes.Length);
        widget.Z = placement?.Z ?? (snapshot.Widgets.Count == 0 ? 0 : snapshot.Widgets.Max(w => w.Z) + 1);
        if (!await TryPutAsync(widget.ContentBlobKey, bytes))
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Unavailable, CanvasMessages.StorageFailed);
        }

        return await CommitAsync(
            () => canvas.AddWidgetAsync(widget),
            widget.ContentBlobKey,
            StreamKey(userId, canvasId),
            r => new CanvasEvent(r.CanvasRev, CanvasEventTypes.WidgetAdded, r.Widget));
    }

    private async Task<CanvasResult<CanvasChange>> UpdateCoreAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, string? title, string? content, int? expectedRev)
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

        var update = new CanvasWidgetUpdate { ExpectedRev = expectedRev, Title = title };
        string? newKey = null;
        if (content is not null)
        {
            var kind = CanvasWidgetKinds.TryParse(widget!.Kind, out var parsed) ? parsed : CanvasWidgetKind.Text;
            var invalid = ValidateContent(kind, content);
            if (!invalid.IsValid)
            {
                return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, invalid.Refusal!);
            }

            var bytes = Utf8(content);
            newKey = CanvasKeys.BlobKey(userId, canvasId, widget.Id, widget.Rev + 1);
            if (!await TryPutAsync(newKey, bytes))
            {
                return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Unavailable, CanvasMessages.StorageFailed);
            }

            update.ContentBlobKey = newKey;
            update.ContentBytes = bytes.Length;
        }

        return await CommitAsync(
            () => grains.Canvas(userId, canvasId).UpdateWidgetAsync(widget!.Id, update),
            newKey,
            StreamKey(userId, canvasId),
            r => new CanvasEvent(r.CanvasRev, CanvasEventTypes.WidgetUpdated, r.Widget));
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

    private static CanvasValidation ValidateNew(string kindName, string? title, string? content, out CanvasWidgetKind kind)
    {
        if (!CanvasWidgetKinds.TryParse(kindName, out kind))
        {
            return CanvasValidation.Refuse($"unknown widget kind. Use one of: {CanvasWidgetKinds.NameList}.");
        }

        var validTitle = CanvasWidgetValidator.ValidateTitle(title);
        return validTitle.IsValid ? ValidateContent(kind, content) : validTitle;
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
