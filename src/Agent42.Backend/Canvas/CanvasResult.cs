using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>Why a canvas operation did not (or did) happen. Ordinary refusals are results, never exceptions.</summary>
public enum CanvasOutcome
{
    Ok,

    /// <summary>
    /// The canvas or widget does not exist, or the author may not see it. An agent without access to a canvas gets exactly
    /// this (same status, same message) as for a canvas that does not exist, so it cannot probe for ids.
    /// </summary>
    NotFound,

    /// <summary>The author can see the target but may not change it (D9: an agent edits only its own widgets).</summary>
    Forbidden,

    /// <summary>The input was refused; the message says why and nothing was stored.</summary>
    Invalid,

    /// <summary>A cap was hit (canvases per user, widgets per canvas, bytes per canvas, live subscribers).</summary>
    LimitReached,

    /// <summary>The per-author write rate limit.</summary>
    RateLimited,

    /// <summary>The widget changed since the caller read it (<c>ExpectedRev</c>).</summary>
    Conflict,

    /// <summary>The store failed. Nothing served changed; try again.</summary>
    Unavailable,
}

/// <summary>The outcome of a canvas operation: a status, a message for the caller (a model reads it) and the data on success.</summary>
public sealed record CanvasResult<T>(CanvasOutcome Status, string Message, T? Data = default)
{
    public bool Ok => Status == CanvasOutcome.Ok;

    internal static CanvasResult<T> Success(T data) => new(CanvasOutcome.Ok, "", data);

    internal static CanvasResult<T> Fail(CanvasOutcome status, string message) => new(status, message);

    /// <summary>The one refusal for an unknown canvas and for an agent without access to it.</summary>
    internal static CanvasResult<T> NoSuchCanvas() => new(CanvasOutcome.NotFound, CanvasMessages.CanvasNotFound);

    /// <summary>Carries a refusal across result types.</summary>
    internal CanvasResult<TOther> As<TOther>() => new(Status, Message);
}

/// <summary>
/// What a write did: the canvas revision after it and the widget as stored (null for a remove, a rename or a delete).
/// <paramref name="BytesDelta"/> is the net change of the canvas's stored blob bytes (current contents plus retained revisions)
/// the grain reported, for the per-user counter. <paramref name="NextWidgetExpiryUtc"/> is the canvas's earliest widget deadline after
/// the write (default = none), for the index row (widget expiry).
/// </summary>
public sealed record CanvasChange(int Rev, CanvasWidgetRecord? Widget = null, long BytesDelta = 0, DateTimeOffset NextWidgetExpiryUtc = default);

/// <summary>A widget with its content as text (the bytes decoded as UTF-8).</summary>
public sealed record CanvasWidgetContent(CanvasWidgetRecord Widget, string Content);

/// <summary>An uploaded image widget's bytes with the content type sniffed from them (never from a stored or client-sent name).</summary>
public sealed record CanvasImageContent(CanvasWidgetRecord Widget, byte[] Bytes, string ContentType);

/// <summary>Refusal texts shared by the service. Keep them apostrophe-free (they are JSON-escaped on their way to a model).</summary>
internal static class CanvasMessages
{
    public const string CanvasNotFound = "Canvas not found.";
    public const string WidgetNotFound = "Widget not found.";
    public const string StorageFailed = "The canvas store failed, nothing was changed. Try again.";
    public const string RateLimited = "Too many canvas writes in a minute. Slow down and retry.";
}
