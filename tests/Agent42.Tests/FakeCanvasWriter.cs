using System.Collections.Concurrent;
using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>
/// An <see cref="ICanvasWriter"/> that records every write instead of reaching the canvas service (plan canvas-chat-push). It honours the
/// port's contract (an update touches only widgets the same author id pushed), so a tool-level test can show "B cannot update A's widget";
/// the real adapter's enforcement is pinned separately in <c>CanvasWriterAdapterTests</c>. Registered as a concrete singleton in
/// <see cref="TestSiloConfigurator"/> and reset per test.
/// </summary>
public sealed class FakeCanvasWriter : ICanvasWriter
{
    public sealed record Push(
        string UserId, CanvasAuthor Author, string CanvasId, string Kind, string? Title, string Content, int ExpireAfterHours = 0, IReadOnlyList<string>? Tags = null);

    public sealed record Update(
        string UserId, CanvasAuthor Author, string CanvasId, string WidgetId, string? Title, string? Content, int? ExpireAfterHours = null, IReadOnlyList<string>? Tags = null);

    public sealed record Append(string UserId, CanvasAuthor Author, string CanvasId, string WidgetId, string Text);

    private readonly ConcurrentQueue<Push> _pushes = new();
    private readonly ConcurrentQueue<Update> _updates = new();
    private readonly ConcurrentQueue<Append> _appends = new();
    private readonly ConcurrentDictionary<string, (string AuthorId, int Rev)> _widgets = new(StringComparer.Ordinal);

    /// <summary>Every recorded push, in order.</summary>
    public IReadOnlyList<Push> Pushes => [.. _pushes];

    /// <summary>Every update that was allowed, in order.</summary>
    public IReadOnlyList<Update> Updates => [.. _updates];

    /// <summary>Every append that was allowed, in order.</summary>
    public IReadOnlyList<Append> Appends => [.. _appends];

    /// <summary>When set, every call is refused with this text.</summary>
    public string? NextError { get; set; }

    /// <summary>When set, an update that carries tags succeeds without them and reports this note (the owner set the tags).</summary>
    public string? TagsNote { get; set; }

    /// <summary>When set, every call throws it (a tool must turn that into text).</summary>
    public Exception? Throws { get; set; }

    public void Reset()
    {
        _pushes.Clear();
        _updates.Clear();
        _appends.Clear();
        _widgets.Clear();
        NextError = null;
        TagsNote = null;
        Throws = null;
    }

    public Task<CanvasListOutcome> ListAsync(string userId, CanvasAuthor author, CancellationToken cancellationToken = default)
    {
        if (Throws is { } ex)
        {
            return Task.FromException<CanvasListOutcome>(ex);
        }

        return Task.FromResult(NextError is { } error
            ? CanvasListOutcome.Fail(error)
            : CanvasListOutcome.Success([new CanvasSummary("canvas-1", "Board")]));
    }

    public Task<CanvasPushOutcome> PushAsync(
        string userId, CanvasAuthor author, string canvasId, string kind, string? title, string content,
        int expireAfterHours = 0, IReadOnlyList<string>? tags = null, CancellationToken cancellationToken = default)
    {
        if (Throws is { } ex)
        {
            return Task.FromException<CanvasPushOutcome>(ex);
        }

        if (NextError is { } error)
        {
            return Task.FromResult(CanvasPushOutcome.Fail(error));
        }

        _pushes.Enqueue(new Push(userId, author, canvasId, kind, title, content, expireAfterHours, tags));
        var id = "widget-" + _pushes.Count;
        _widgets[id] = (author.Id, 1);
        return Task.FromResult(CanvasPushOutcome.Success(id, 1, _pushes.Count));
    }

    public Task<CanvasPushOutcome> UpdateAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, string? title, string? content,
        int? expireAfterHours = null, IReadOnlyList<string>? tags = null, CancellationToken cancellationToken = default)
    {
        if (NextError is { } error)
        {
            return Task.FromResult(CanvasPushOutcome.Fail(error));
        }

        if (!_widgets.TryGetValue(widgetId, out var widget))
        {
            return Task.FromResult(CanvasPushOutcome.Fail("Widget not found."));
        }

        if (widget.AuthorId != author.Id)
        {
            return Task.FromResult(CanvasPushOutcome.Fail("That widget was written by someone else."));
        }

        var refusedTags = tags is not null && TagsNote is not null;
        _updates.Enqueue(new Update(userId, author, canvasId, widgetId, title, content, expireAfterHours, refusedTags ? null : tags));
        _widgets[widgetId] = (widget.AuthorId, widget.Rev + 1);
        var outcome = CanvasPushOutcome.Success(widgetId, widget.Rev + 1, _pushes.Count + _updates.Count);
        return Task.FromResult(refusedTags ? outcome with { Note = TagsNote } : outcome);
    }

    public Task<CanvasPushOutcome> AppendAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, string text,
        CancellationToken cancellationToken = default)
    {
        if (NextError is { } error)
        {
            return Task.FromResult(CanvasPushOutcome.Fail(error));
        }

        if (!_widgets.TryGetValue(widgetId, out var widget))
        {
            return Task.FromResult(CanvasPushOutcome.Fail("Widget not found."));
        }

        if (widget.AuthorId != author.Id)
        {
            return Task.FromResult(CanvasPushOutcome.Fail("That widget was written by someone else."));
        }

        _appends.Enqueue(new Append(userId, author, canvasId, widgetId, text));
        _widgets[widgetId] = (widget.AuthorId, widget.Rev + 1);
        return Task.FromResult(CanvasPushOutcome.Success(widgetId, widget.Rev + 1, _pushes.Count + _updates.Count + _appends.Count));
    }
}
