using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// The Backend side of <see cref="ICanvasWriter"/> (plan canvas-chat-push S1): a thin adapter over <see cref="CanvasService"/>. Limits,
/// validation, the write rate limit and authorization are the service's; the one rule added here is the port's "own widgets only",
/// because the service lets a Chat author change any widget (the owner's own chat edits for them) while a chat TOOL must not touch
/// a widget another chat, an agent or the owner wrote.
/// </summary>
public sealed class CanvasWriterAdapter(CanvasService service) : ICanvasWriter
{
    private const string NotYours = "That widget was written by someone else. A chat can change only the widgets it pushed itself.";

    public async Task<CanvasListOutcome> ListAsync(string userId, CanvasAuthor author, CancellationToken cancellationToken = default)
    {
        var result = await service.ListCanvasesAsync(userId, author);
        return result.Ok
            ? CanvasListOutcome.Success([.. result.Data!.Select(c => new CanvasSummary(c.Id, c.Title))])
            : CanvasListOutcome.Fail(result.Message);
    }

    public async Task<CanvasPushOutcome> PushAsync(
        string userId, CanvasAuthor author, string canvasId, string kind, string? title, string content,
        int expireAfterHours = 0, CancellationToken cancellationToken = default)
        => Outcome(await service.AddWidgetAsync(userId, author, canvasId, kind, title, content, expireAfterHours: expireAfterHours));

    public async Task<CanvasPushOutcome> UpdateAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, string? title, string? content,
        int? expireAfterHours = null, CancellationToken cancellationToken = default)
    {
        if (await OwnWidgetRefusalAsync(userId, author, canvasId, widgetId) is { } refused)
        {
            return refused;
        }

        // The lifetime is its own operation: an update with no title or content is refused by the service. A content write first, so a
        // new lifetime re-arms from the write; the order cannot leave an expiring widget the model did not ask for.
        var written = title is not null || content is not null
            ? Outcome(await service.UpdateWidgetAsync(userId, author, canvasId, widgetId, title, content, expectedRev: null, imageBase64: null))
            : null;
        if (expireAfterHours is not { } hours || written is { Ok: false })
        {
            return written ?? CanvasPushOutcome.Fail("Nothing to update: give a title, content or expireAfterHours.");
        }

        return Outcome(await service.SetWidgetExpiryAsync(userId, author, canvasId, widgetId, hours), widgetId);
    }

    public async Task<CanvasPushOutcome> AppendAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, string text,
        CancellationToken cancellationToken = default)
        => await OwnWidgetRefusalAsync(userId, author, canvasId, widgetId)
           ?? Outcome(await service.AppendWidgetAsync(userId, author, canvasId, widgetId, text));

    /// <summary>The refusal when the canvas or widget is not visible, or the widget was not written by this author; null to go ahead.</summary>
    private async Task<CanvasPushOutcome?> OwnWidgetRefusalAsync(string userId, CanvasAuthor author, string canvasId, string widgetId)
    {
        var canvas = await service.GetCanvasAsync(userId, author, canvasId);
        if (!canvas.Ok)
        {
            return CanvasPushOutcome.Fail(canvas.Message);
        }

        var widget = canvas.Data!.Widgets.Find(w => w.Id == widgetId);
        if (widget is null)
        {
            return CanvasPushOutcome.Fail(CanvasMessages.WidgetNotFound);
        }

        // Compared by the stored author id: the name is a mutable label (plan P2).
        return widget.AuthorId != author.Id ? CanvasPushOutcome.Fail(NotYours) : null;
    }

    private static CanvasPushOutcome Outcome(CanvasResult<CanvasChange> result, string? widgetId = null)
        => result.Ok && result.Data!.Widget is { } widget && (widgetId is null || widget.Id == widgetId)
            ? CanvasPushOutcome.Success(widget.Id, widget.Rev, result.Data.Rev)
            : CanvasPushOutcome.Fail(result.Ok ? "The canvas store returned no widget." : result.Message);
}
