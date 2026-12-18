using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>The wire names of a canvas change (<see cref="CanvasEvent.Type"/>), kebab-case like the SSE event names.</summary>
public static class CanvasEventTypes
{
    public const string WidgetAdded = "widget-added";
    public const string WidgetUpdated = "widget-updated";
    public const string WidgetMoved = "widget-moved";

    /// <summary>The owner answered or declined a question (ADR 0168). Never forwarded to a share viewer (default-deny).</summary>
    public const string WidgetAnswered = "widget-answered";
    public const string WidgetRemoved = "widget-removed";
    public const string CanvasRenamed = "canvas-renamed";
    public const string CanvasDeleted = "canvas-deleted";
}

/// <summary>
/// One live change to a canvas. <see cref="Rev"/> is the canvas revision the grain returned for the write
/// (<see cref="CanvasWriteResult.CanvasRev"/>); a client drops any event whose Rev is at or below its snapshot's.
/// Exactly one of the payload members is set: <see cref="Widget"/> for added/updated/moved, <see cref="WidgetId"/> for
/// removed, <see cref="Title"/> for renamed, none for deleted. <see cref="WriterActor"/> is the sub-actor that made THIS change (never persisted;
/// the widget's own <c>Actor</c> is its creator's): only the office reads it.
/// </summary>
public sealed record CanvasEvent(int Rev, string Type, CanvasWidgetRecord? Widget = null, string? WidgetId = null, string? Title = null, string? WriterActor = null);

/// <summary>What one item of a canvas live stream is.</summary>
public enum CanvasStreamItemKind
{
    /// <summary>The first item: the full canvas at its snapshot Rev.</summary>
    Snapshot,

    /// <summary>A change with a Rev above the snapshot's, in publish order.</summary>
    Event,

    /// <summary>The subscriber fell behind and was dropped; the stream ends and the client resubscribes (a new snapshot).</summary>
    Resnapshot,
}

/// <summary>One item of a canvas live stream: a snapshot, an event or the resnapshot signal.</summary>
public sealed record CanvasStreamItem(CanvasStreamItemKind Kind, CanvasSnapshot? Snapshot = null, CanvasEvent? Event = null);
