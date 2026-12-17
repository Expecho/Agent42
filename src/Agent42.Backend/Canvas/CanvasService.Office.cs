using System.Collections.Concurrent;
using Agent42.Agents;

namespace Agent42.Backend;

public sealed partial class CanvasService
{
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _questionTimers = new(StringComparer.Ordinal);

    /// <summary>
    /// The virtual office's view of one published change (ADR 0173), reported at the write path, not by subscribing to the per-canvas hub (that
    /// would eat the owner's own live-view budget). Only a canvas AGENT's writes count: the owner's own edits report nothing, and a chat's
    /// push is already on the chat's stored agent through its turn. The label is the widget KIND (metadata), never title or content.
    /// A question that opens is <c>waiting</c> at the owner's desk; its answer, decline or expiry sends the asker back (<c>idle</c>).
    /// The port never throws into a write.
    /// </summary>
    private void ReportOffice(string streamKey, CanvasEvent evt)
    {
        if (office is null || evt.Widget is not { } widget || widget.AuthorKind != nameof(CanvasAuthorKind.Agent))
        {
            return;
        }

        try
        {
            var parts = streamKey.Split('/');
            var (userId, canvasId) = (Uri.UnescapeDataString(parts[0]), Uri.UnescapeDataString(parts[1]));
            var avatar = OfficeIds.CanvasAgent(widget.AuthorId);
            var link = OfficeIds.CanvasRef(canvasId, widget.Id);
            OfficeSignal Signal(string state, string station, string? label)
                => new(avatar, OfficeAvatarKinds.Canvas, widget.AuthorName, state, station, label, link);
            var timer = $"{streamKey}/{widget.Id}";

            if (evt.Type == CanvasEventTypes.WidgetAnswered)
            {
                StopQuestionTimer(timer);
                office.Report(userId, Signal(OfficeStates.Idle, OfficeStations.Desk, null));
            }
            else if (IsQuestion(widget) && CanvasQuestionStates.Of(widget, Clock.GetUtcNow()) == CanvasQuestionStates.Open)
            {
                office.Report(userId, Signal(OfficeStates.Waiting, OfficeStations.UserDesk, "Waiting for you"));
                StartQuestionTimer(timer, widget.ExpiresUtc, () => office.Report(userId, Signal(OfficeStates.Idle, OfficeStations.Desk, null)));
            }
            else if (evt.Type is CanvasEventTypes.WidgetAdded or CanvasEventTypes.WidgetUpdated)
            {
                office.Report(userId, Signal(OfficeStates.Working, OfficeStations.Whiteboard, widget.Kind));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The office could not be told about a canvas change");
        }
    }

    // Expiry is lazy in the grain (nothing sweeps), so the avatar's way back is a timer in this process (rule 12): when it fires and the
    // question was neither answered nor replaced, the asker goes back to its desk. A restart drops the timer; the avatar then stays until its next write.
    private void StartQuestionTimer(string key, DateTimeOffset expires, Action onExpired)
    {
        var remaining = expires - Clock.GetUtcNow();
        if (expires == default || remaining <= TimeSpan.Zero)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        if (_questionTimers.TryGetValue(key, out var previous))
        {
            previous.Cancel();
        }

        _questionTimers[key] = cts;
        _ = Task.Delay(remaining, Clock, cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled && _questionTimers.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, cts)))
            {
                try
                {
                    onExpired();
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "The office could not be told that a question expired");
                }
            }

            cts.Dispose();
        }, TaskScheduler.Default);
    }

    private void StopQuestionTimer(string key)
    {
        if (_questionTimers.TryRemove(key, out var cts))
        {
            cts.Cancel();
        }
    }
}
