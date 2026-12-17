namespace Agent42.Agents;

/// <summary>
/// One canvas: its title, its widget metadata and a revision. Grain key is <see cref="CanvasKeys.GrainKey"/>
/// (<c>{userId}/{canvasId}</c>). Orleans serialises the writes, which is why metadata lives here and content in
/// Blob (<see cref="ICanvasBlobs"/>). Every successful write bumps <see cref="CanvasSnapshot.Rev"/>. The grain
/// never touches Blob: a write that orphans a blob returns its key in <see cref="CanvasWriteResult.OrphanedBlobKeys"/>
/// and the service (blob first, grain second, delete the orphan last) cleans up.
/// </summary>
[Alias("Agent42.Agents.ICanvasGrain")]
public interface ICanvasGrain : IGrainWithStringKey
{
    /// <summary>The canvas, or a snapshot with <see cref="CanvasSnapshot.Exists"/> false.</summary>
    [Alias("GetAsync")]
    Task<CanvasSnapshot> GetAsync();

    /// <summary>Creates the canvas. Idempotent: an existing canvas is returned unchanged.</summary>
    [Alias("CreateAsync")]
    Task<CanvasSnapshot> CreateAsync(string title);

    /// <summary>Renames the canvas.</summary>
    [Alias("RenameAsync")]
    Task<CanvasWriteResult> RenameAsync(string title);

    /// <summary>Adds a widget. The caller chose its id and wrote its content blob first; its Rev must be 1.</summary>
    [Alias("AddWidgetAsync")]
    Task<CanvasWriteResult> AddWidgetAsync(CanvasWidgetRecord widget);

    /// <summary>Updates a widget's content pointer and/or title, with an optional optimistic revision check.</summary>
    [Alias("UpdateWidgetAsync")]
    Task<CanvasWriteResult> UpdateWidgetAsync(string widgetId, CanvasWidgetUpdate update);

    /// <summary>The owner answers or declines a question widget (ADR 0168): first answer wins, bound to the widget revision the owner saw.</summary>
    [Alias("AnswerAsync")]
    Task<CanvasWriteResult> AnswerAsync(string widgetId, int rev, string answer, bool declined);

    /// <summary>Moves, resizes and/or restacks a widget (<see cref="CanvasWriteStatus.Invalid"/> when outside the grid).</summary>
    [Alias("MoveWidgetAsync")]
    Task<CanvasWriteResult> MoveWidgetAsync(string widgetId, CanvasPlacement placement);

    /// <summary>Sets (1 to 8760 hours, armed at once) or clears (0) a widget's opt-in lifetime (ADR 0166 amendment, widget expiry). Invalid for a question.</summary>
    [Alias("SetWidgetExpiryAsync")]
    Task<CanvasWriteResult> SetWidgetExpiryAsync(string widgetId, int hours);

    /// <summary>
    /// Replaces a widget's tags with the already-normalised <paramref name="tags"/> (<c>[]</c> clears; ADR 0166 amendment, tags). An owner
    /// write sets the owner-wins flag when the list is not empty and releases it when it is; a non-owner write while the flag is set is
    /// <see cref="CanvasWriteStatus.TagsLocked"/>. Moves the rev and the last-write time, not the widget's updated time.
    /// </summary>
    [Alias("SetWidgetTagsAsync")]
    Task<CanvasWriteResult> SetWidgetTagsAsync(string widgetId, List<string> tags, bool byOwner);

    /// <summary>Removes every widget whose deadline is at or before <paramref name="now"/> in one write; does not touch the last-write time.</summary>
    [Alias("ExpireWidgetsAsync")]
    Task<CanvasWriteResult> ExpireWidgetsAsync(DateTimeOffset now);

    /// <summary>Removes a widget; its blob key comes back as orphaned.</summary>
    [Alias("RemoveWidgetAsync")]
    Task<CanvasWriteResult> RemoveWidgetAsync(string widgetId);

    /// <summary>Clears the canvas entirely (grain state deleted). Idempotent; every widget blob key comes back as orphaned.</summary>
    [Alias("DeleteAllAsync")]
    Task<CanvasWriteResult> DeleteAllAsync();
}
