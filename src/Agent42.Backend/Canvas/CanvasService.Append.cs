using System.Text;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// Appending lines to a <c>log</c> widget (ADR 0166 amendment, log append): a server-side read-modify-write under the per-canvas lock,
/// so two writers appending never lose a line and a chat, which has no read tool, can still add to a log. The one sanctioned rolling
/// window: after the new lines are added the OLDEST lines are dropped, on line boundaries, until the line and byte caps hold. The new
/// text itself is never truncated (over its own caps it is refused).
/// </summary>
public sealed partial class CanvasService
{
    /// <summary>
    /// Appends <paramref name="text"/> (one or more lines) to a log widget. An agent may append only to a log it authored (D9). A
    /// widget of another kind is refused. Counts toward the per-key limit and the separate append budget, never the 600/h write budget.
    /// </summary>
    public async Task<CanvasResult<CanvasChange>> AppendWidgetAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, string text)
    {
        if (!await MayAccessAsync(userId, canvasId, author))
        {
            return CanvasResult<CanvasChange>.NoSuchCanvas();
        }

        if (!AcquireAppend(userId, author))
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.RateLimited, CanvasMessages.RateLimited);
        }

        var normalized = CanvasLogText.Normalize(text ?? "");
        var invalid = ValidateAppendText(normalized);
        if (!invalid.IsValid)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, invalid.Refusal!);
        }

        return await WithCanvasLockAsync(userId, canvasId, () => AppendCoreAsync(userId, author, canvasId, widgetId, normalized));
    }

    /// <summary>The per-author minute limit, then the user's APPEND budget (not the write budget). The owner is exempt from both.</summary>
    private bool AcquireAppend(string userId, CanvasAuthor author)
    {
        if (author.Kind == CanvasAuthorKind.Owner)
        {
            return true;
        }

        if (!limiter.TryAcquire(author.Id))
        {
            CanvasMetrics.WriteRateLimited();
            return false;
        }

        if (appendBudget is not null && !appendBudget.TryAcquire(userId))
        {
            CanvasMetrics.UserBudgetExceeded();
            return false;
        }

        return true;
    }

    private static CanvasValidation ValidateAppendText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return CanvasValidation.Refuse("text is empty: give at least one line to append.");
        }

        if (Encoding.UTF8.GetByteCount(text) > CanvasLimits.MaxLogAppendBytes)
        {
            return CanvasValidation.Refuse($"text is larger than {CanvasLimits.MaxLogAppendBytes / 1024} KB. Nothing was appended (never truncated); send fewer lines per call.");
        }

        var lines = CanvasLogText.Lines(text);
        if (lines.Length > CanvasLimits.MaxLogAppendLines)
        {
            return CanvasValidation.Refuse($"text has {lines.Length} lines, at most {CanvasLimits.MaxLogAppendLines} per call. Nothing was appended (never truncated).");
        }

        var tooLong = Array.FindIndex(lines, l => l.Length > CanvasLimits.MaxLogLineChars);
        return tooLong < 0
            ? CanvasValidation.Valid
            : CanvasValidation.Refuse($"line {tooLong + 1} is longer than {CanvasLimits.MaxLogLineChars} characters. Nothing was appended (never truncated).");
    }

    /// <summary>
    /// Runs inside the canvas lock and calls <see cref="CommitContentAsync"/> directly: the lock is a non-reentrant semaphore, so going
    /// through <c>UpdateWidgetAsync</c> would deadlock. The lock is in-process only, so across the two replicas of a revision rollover
    /// two appenders could read the same log; <c>ExpectedRev</c> makes the grain refuse the stale one and it is re-read and re-composed once.
    /// </summary>
    private async Task<CanvasResult<CanvasChange>> AppendCoreAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, string text)
    {
        for (var attempt = 0; ; attempt++)
        {
            var (_, widget, refusal) = await FindWidgetAsync(userId, author, canvasId, widgetId);
            if (refusal is not null)
            {
                return refusal;
            }

            if (!CanvasWidgetKinds.TryParse(widget!.Kind, out var kind) || kind != CanvasWidgetKind.Log)
            {
                return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, "append works only on log widgets. Use update to replace the content of this widget.");
            }

            var current = widget.ContentBlobKey.Length == 0 ? null : await blobs.GetAsync(widget.ContentBlobKey);
            if (current is null)
            {
                return CanvasResult<CanvasChange>.Fail(CanvasOutcome.NotFound, "The widget content is missing.");
            }

            var composed = ComposeLog(Encoding.UTF8.GetString(current), text);
            var invalid = ValidateContent(CanvasWidgetKind.Log, composed);
            if (!invalid.IsValid)
            {
                return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, invalid.Refusal!);
            }

            var result = await CommitContentAsync(userId, canvasId, widget, new CanvasWidgetUpdate { ExpectedRev = widget.Rev }, Utf8(composed), image: false, uniqueKey: true, writerActor: author.Actor);
            if (result.Status != CanvasOutcome.Conflict || attempt > 0)
            {
                return result;
            }
        }
    }

    /// <summary>
    /// The current lines plus the new ones, with the oldest dropped (whole lines only, never mid-character) until both
    /// <see cref="CanvasLimits.MaxLogLines"/> and <see cref="CanvasLimits.MaxLogBytes"/> hold. The new text is validated to fit alone,
    /// so at least the new lines always survive.
    /// </summary>
    internal static string ComposeLog(string current, string appended)
    {
        var lines = new List<string>(CanvasLogText.Lines(CanvasLogText.Normalize(current)));
        lines.AddRange(CanvasLogText.Lines(appended));
        var bytes = lines.Sum(l => (long)Encoding.UTF8.GetByteCount(l)) + Math.Max(0, lines.Count - 1);
        var drop = 0;
        while (drop < lines.Count - 1 && (lines.Count - drop > CanvasLimits.MaxLogLines || bytes > CanvasLimits.MaxLogBytes))
        {
            bytes -= Encoding.UTF8.GetByteCount(lines[drop]) + 1;
            drop++;
        }

        return string.Join('\n', lines.Skip(drop));
    }
}
