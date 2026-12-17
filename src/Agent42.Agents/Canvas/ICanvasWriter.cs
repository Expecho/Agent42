namespace Agent42.Agents;

/// <summary>
/// The chat tools' door to the canvas (plan canvas-chat-push S1, ADR 0105 port). <c>CanvasService</c> lives in the Backend and
/// the grain-side <c>CanvasTools</c> in this assembly, so the tool reaches it through this interface. The grain resolves it
/// OPTIONALLY (<c>IServiceProvider.GetService</c>, the <c>/api/speech</c> pattern): a host that registers none yields "canvas
/// unavailable" instead of a throw. Every call takes the owner's user id and the writing <see cref="CanvasAuthor"/>; limits,
/// the rate limit and validation are the service's, not re-implemented behind this port.
/// </summary>
public interface ICanvasWriter
{
    /// <summary>The user's canvases, oldest first.</summary>
    Task<CanvasListOutcome> ListAsync(string userId, CanvasAuthor author, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds one widget (never an uploaded image) to <paramref name="canvasId"/>, auto-placed. <paramref name="expireAfterHours"/> is the
    /// opt-in sliding lifetime (0, the default, keeps it forever; ADR 0166 amendment, widget expiry). <paramref name="tags"/> are the
    /// optional labels (ADR 0166 amendment, tags); the service normalises them and refuses bad ones.
    /// </summary>
    Task<CanvasPushOutcome> PushAsync(
        string userId, CanvasAuthor author, string canvasId, string kind, string? title, string content,
        int expireAfterHours = 0, IReadOnlyList<string>? tags = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the content and/or title of a widget THIS author wrote. A widget by anyone else is refused, even though the
    /// service lets a chat author change any widget: the port's contract is "own widgets only" (plan 1 D9).
    /// <paramref name="expireAfterHours"/> null leaves the widget's lifetime alone, 0 clears it, 1 or more sets it (armed at once); with no
    /// title and no content it is a lifetime-only call. <paramref name="tags"/> null leaves the tags alone, <c>[]</c> clears them; they are
    /// applied after the content and before the lifetime, and a tags refusal (the owner set them) does not stop the other steps: it comes
    /// back as <see cref="CanvasPushOutcome.Note"/> on an otherwise successful outcome.
    /// </summary>
    Task<CanvasPushOutcome> UpdateAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, string? title, string? content,
        int? expireAfterHours = null, IReadOnlyList<string>? tags = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Appends lines to the end of a log widget THIS author wrote (same own-widgets rule as <see cref="UpdateAsync"/>). The oldest lines roll
    /// off beyond the log's caps; the appended text itself is refused, never truncated, over its own caps.
    /// </summary>
    Task<CanvasPushOutcome> AppendAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, string text,
        CancellationToken cancellationToken = default);
}

/// <summary>One canvas in a listing.</summary>
public sealed record CanvasSummary(string Id, string Title);

/// <summary>A listing: the canvases, or the reason there are none to show (<see cref="Message"/> is text for the model).</summary>
public sealed record CanvasListOutcome(bool Ok, string Message, IReadOnlyList<CanvasSummary> Canvases)
{
    public static CanvasListOutcome Success(IReadOnlyList<CanvasSummary> canvases) => new(true, "", canvases);

    public static CanvasListOutcome Fail(string message) => new(false, message, []);
}

/// <summary>
/// A write: the widget's id and revision, or the refusal text for the model. Never carries the widget body. <see cref="Note"/> is text for
/// the model appended to a SUCCESS (a part of a combined update that was not applied, such as tags the owner set).
/// </summary>
public sealed record CanvasPushOutcome(bool Ok, string Message, string? WidgetId = null, int WidgetRev = 0, int CanvasRev = 0, string? Note = null)
{
    public static CanvasPushOutcome Success(string widgetId, int widgetRev, int canvasRev) => new(true, "", widgetId, widgetRev, canvasRev);

    public static CanvasPushOutcome Fail(string message) => new(false, message);
}
