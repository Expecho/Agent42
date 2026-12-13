using System.Text;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>One retained revision as the owner sees it. No blob key: content is fetched by revision number.</summary>
public sealed record CanvasRevisionInfo(int Rev, int Bytes, DateTimeOffset WhenUtc, string AuthorName, string AuthorKind);

/// <summary>
/// Widget history for the OWNER only (ADR 0166 amendment, history/undo). The grain keeps the last
/// <see cref="CanvasLimits.MaxRevisionsPerWidget"/> - 1 superseded contents of each widget; an agent or a chat author never reaches
/// these methods' data (they get the same "no such canvas" as a canvas they may not see), and the MCP and chat surfaces expose no
/// history. A restore is a NEW content write by the owner of an old content, never a rewind: it goes through the same quota check,
/// blob put and grain commit as any update, so it retains the content it replaces and may itself be pruned later.
/// </summary>
public sealed partial class CanvasService
{
    /// <summary>The retained revisions of a widget, newest first (the current content is not among them).</summary>
    public async Task<CanvasResult<IReadOnlyList<CanvasRevisionInfo>>> ListHistoryAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId)
    {
        var found = await OwnerWidgetAsync(userId, author, canvasId, widgetId);
        if (!found.Ok)
        {
            return found.As<IReadOnlyList<CanvasRevisionInfo>>();
        }

        IReadOnlyList<CanvasRevisionInfo> list =
            [.. found.Data!.Revisions.OrderByDescending(r => r.Rev).Select(r => new CanvasRevisionInfo(r.Rev, r.ContentBytes, r.WhenUtc, r.AuthorName, r.AuthorKind))];
        return CanvasResult<IReadOnlyList<CanvasRevisionInfo>>.Success(list);
    }

    /// <summary>
    /// One retained revision's content as text. An uploaded-image revision has no text and answers NotFound (the page shows it as an
    /// image revision without a preview; restoring it works).
    /// </summary>
    public async Task<CanvasResult<string>> ReadRevisionContentAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, int rev)
    {
        var found = await OwnerWidgetAsync(userId, author, canvasId, widgetId);
        if (!found.Ok)
        {
            return found.As<string>();
        }

        var revision = found.Data!.Revisions.Find(r => r.Rev == rev);
        if (revision is null || CanvasKeys.IsImageBlob(revision.ContentBlobKey))
        {
            return CanvasResult<string>.Fail(CanvasOutcome.NotFound, RevisionNotFound);
        }

        var bytes = await blobs.GetAsync(revision.ContentBlobKey);
        return bytes is null
            ? CanvasResult<string>.Fail(CanvasOutcome.NotFound, RevisionMissing)
            : CanvasResult<string>.Success(Encoding.UTF8.GetString(bytes));
    }

    /// <summary>
    /// Writes a retained revision's content back as a NEW revision attributed to the owner (who also becomes the widget's author, so
    /// an agent that wrote the widget no longer may change it). The content is re-validated and every cap is re-checked.
    /// </summary>
    public async Task<CanvasResult<CanvasChange>> RestoreRevisionAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, int rev)
    {
        if (author.Kind != CanvasAuthorKind.Owner)
        {
            return CanvasResult<CanvasChange>.NoSuchCanvas();
        }

        if (await GateAsync<CanvasChange>(userId, author, canvasId) is { } refused)
        {
            return refused;
        }

        return await WithCanvasLockAsync(userId, canvasId, () => RestoreCoreAsync(userId, author, canvasId, widgetId, rev));
    }

    private async Task<CanvasResult<CanvasChange>> RestoreCoreAsync(string userId, CanvasAuthor author, string canvasId, string widgetId, int rev)
    {
        var (_, widget, refusal) = await FindWidgetAsync(userId, author, canvasId, widgetId);
        if (refusal is not null)
        {
            return refusal;
        }

        var revision = widget!.Revisions.Find(r => r.Rev == rev);
        if (revision is null)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.NotFound, RevisionNotFound);
        }

        var bytes = await blobs.GetAsync(revision.ContentBlobKey);
        if (bytes is null)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.NotFound, RevisionMissing);
        }

        var image = CanvasKeys.IsImageBlob(revision.ContentBlobKey);
        var invalid = image ? ValidateRestoredImage(bytes) : ValidateRestoredText(widget, bytes);
        if (!invalid.IsValid)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, invalid.Refusal!);
        }

        var update = new CanvasWidgetUpdate
        {
            ExpectedRev = widget.Rev,
            AuthorId = author.Id,
            AuthorName = author.Name,
            AuthorKind = author.Kind.ToString(),
        };
        var restored = await CommitContentAsync(userId, canvasId, widget, update, bytes, image);
        if (restored.Ok)
        {
            CanvasMetrics.HistoryRestored();
        }

        return restored;
    }

    private static CanvasValidation ValidateRestoredImage(byte[] bytes)
        => bytes.Length <= CanvasLimits.MaxImageBytes && CanvasImages.Sniff(bytes) is not null
            ? CanvasValidation.Valid
            : CanvasValidation.Refuse("the stored image is no longer a valid PNG, JPEG, GIF or WebP within the size limit.");

    private static CanvasValidation ValidateRestoredText(CanvasWidgetRecord widget, byte[] bytes)
    {
        var kind = CanvasWidgetKinds.TryParse(widget.Kind, out var parsed) ? parsed : CanvasWidgetKind.Text;
        return ValidateContent(kind, Encoding.UTF8.GetString(bytes));
    }

    /// <summary>The widget of the owner's canvas, or the refusal. Anyone but the owner gets the unknown-canvas answer.</summary>
    private async Task<CanvasResult<CanvasWidgetRecord>> OwnerWidgetAsync(string userId, CanvasAuthor author, string canvasId, string widgetId)
    {
        if (author.Kind != CanvasAuthorKind.Owner || !await MayAccessAsync(userId, canvasId, author))
        {
            return CanvasResult<CanvasWidgetRecord>.NoSuchCanvas();
        }

        var snapshot = await grains.Canvas(userId, canvasId).GetAsync();
        if (!snapshot.Exists)
        {
            return CanvasResult<CanvasWidgetRecord>.NoSuchCanvas();
        }

        var widget = IsSafeId(widgetId) ? snapshot.Widgets.Find(w => w.Id == widgetId) : null;
        return widget is null
            ? CanvasResult<CanvasWidgetRecord>.Fail(CanvasOutcome.NotFound, CanvasMessages.WidgetNotFound)
            : CanvasResult<CanvasWidgetRecord>.Success(widget);
    }

    private const string RevisionNotFound = "That revision is not kept (history keeps the most recent ones).";

    private const string RevisionMissing = "The revision content is missing.";
}
