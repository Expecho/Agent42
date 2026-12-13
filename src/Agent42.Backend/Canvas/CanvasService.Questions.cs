using System.Text;
using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// What the owner's answer to a question reads as (ADR 0168). <see cref="Status"/> is open, answered, declined or expired; <see cref="AnswerJson"/>
/// is the canonical answer (null unless answered); <see cref="AnsweredRev"/> is the widget revision the owner answered (0 unless answered or declined).
/// </summary>
public sealed record CanvasAnswer(string Status, string? AnswerJson, int AnsweredRev, DateTimeOffset? AnsweredUtc, DateTimeOffset ExpiresUtc);

/// <summary>
/// Questions an outside agent asks the owner (ADR 0168). The owner answers through <see cref="AnswerQuestionAsync"/> and ONLY the owner:
/// never an agent, a chat or a share viewer. The answer is validated here against the question's own schema and bound to the widget
/// revision the owner saw, so a prompt swapped under them cannot inherit their "yes".
/// </summary>
public sealed partial class CanvasService
{
    private const string QuestionChanged = "The question changed since you saw it. Reload the canvas and answer the current one.";

    /// <summary>
    /// The owner answers or declines a question. <paramref name="rev"/> is the widget revision the card was drawn from; a different one
    /// is a Conflict. The FIRST answer wins and is final; repeating the same answer is idempotent; a different one is a Conflict.
    /// </summary>
    public async Task<CanvasResult<CanvasChange>> AnswerQuestionAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, int rev, JsonElement? answer, bool declined)
    {
        if (!await MayAccessAsync(userId, canvasId, author))
        {
            return CanvasResult<CanvasChange>.NoSuchCanvas();
        }

        if (author.Kind != CanvasAuthorKind.Owner)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Forbidden, "Only the owner can answer a question.");
        }

        return await WithCanvasLockAsync(userId, canvasId, () => AnswerCoreAsync(userId, author, canvasId, widgetId, rev, answer, declined));
    }

    private async Task<CanvasResult<CanvasChange>> AnswerCoreAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, int rev, JsonElement? answer, bool declined)
    {
        var (_, widget, refusal) = await FindWidgetAsync(userId, author, canvasId, widgetId);
        if (refusal is not null)
        {
            return refusal;
        }

        if (!IsQuestion(widget!))
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.NotFound, CanvasMessages.WidgetNotFound);
        }

        if (widget!.Rev != rev)
        {
            return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Conflict, QuestionChanged);
        }

        var canonical = "";
        if (!declined)
        {
            var (ok, value, invalid) = await CanonicalAnswerAsync(widget, answer);
            if (!ok)
            {
                return CanvasResult<CanvasChange>.Fail(CanvasOutcome.Invalid, invalid);
            }

            canonical = value;
        }

        var committed = await CommitAsync(
            () => grains.Canvas(userId, canvasId).AnswerAsync(widget.Id, rev, canonical, declined),
            null,
            StreamKey(userId, canvasId),
            r => new CanvasEvent(r.CanvasRev, CanvasEventTypes.WidgetAnswered, r.Widget));
        if (committed.Ok)
        {
            waiters?.Wake(StreamKey(userId, canvasId), widget.Id);
        }

        return committed;
    }

    /// <summary>
    /// <see cref="GetAnswerAsync"/> that may park for up to <paramref name="waitSeconds"/> (0 to 30) while the question is open. The
    /// in-process waiter is only an accelerator: on EVERY wake and on a 2 s backstop the grain is re-read and access (key, canvas,
    /// author) is re-checked, so an answer given on another replica, a revoked key, a removed widget or a deleted canvas ends the wait
    /// within one backstop interval with no release hook. Capped at 3 parked calls per key and 10 per user. Cancellation returns the
    /// last state (the caller is gone).
    /// </summary>
    public async Task<CanvasResult<CanvasAnswer>> WaitForAnswerAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, int waitSeconds, CancellationToken cancellationToken = default)
    {
        var read = await GetAnswerAsync(userId, author, canvasId, widgetId);
        var wait = Math.Clamp(waitSeconds, 0, CanvasLimits.MaxQuestionWaitSeconds);
        if (!read.Ok || read.Data!.Status != CanvasQuestionStates.Open || wait == 0 || waiters is null)
        {
            return read;
        }

        using var slot = waiters.TryEnter(userId, author.Id);
        if (slot is null)
        {
            CanvasMetrics.CapReached(CanvasMetrics.Caps.QuestionWaiters);
            return CanvasResult<CanvasAnswer>.Fail(
                CanvasOutcome.LimitReached, $"Too many calls are already waiting for an answer ({CanvasLimits.MaxQuestionWaitersPerKey} per key, {CanvasLimits.MaxQuestionWaitersPerUser} per user). Call again with waitSeconds 0 and poll.");
        }

        return await ParkAsync(userId, author, canvasId, widgetId, wait, read, waiters, cancellationToken);
    }

    private async Task<CanvasResult<CanvasAnswer>> ParkAsync(
        string userId, CanvasAuthor author, string canvasId, string widgetId, int wait, CanvasResult<CanvasAnswer> read,
        CanvasQuestionWaiters parked, CancellationToken cancellationToken)
    {
        // Real elapsed time, not the injectable clock: this is a wait, and a frozen test clock must not park it forever.
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var budget = TimeSpan.FromSeconds(wait);
        while (!cancellationToken.IsCancellationRequested)
        {
            var left = budget - System.Diagnostics.Stopwatch.GetElapsedTime(started);
            if (left <= TimeSpan.Zero)
            {
                break;
            }

            // Register BEFORE the re-read, so a wake between the two is not lost.
            using var registration = parked.Register(StreamKey(userId, canvasId), widgetId);
            read = await GetAnswerAsync(userId, author, canvasId, widgetId);
            if (!read.Ok || read.Data!.Status != CanvasQuestionStates.Open)
            {
                return read;
            }

            try
            {
                await Task.WhenAny(registration.Woken, Task.Delay(left < parked.Backstop ? left : parked.Backstop, cancellationToken));
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return await GetAnswerAsync(userId, author, canvasId, widgetId);
    }

    private async Task<(bool Ok, string Canonical, string Refusal)> CanonicalAnswerAsync(CanvasWidgetRecord widget, JsonElement? answer)
    {
        if (answer is not { } given || given.ValueKind == JsonValueKind.Undefined)
        {
            return (false, "", "Give an answer, or decline.");
        }

        var bytes = widget.ContentBlobKey.Length == 0 ? null : await blobs.GetAsync(widget.ContentBlobKey);
        if (bytes is null || !CanvasQuestionSpec.TryParse(Encoding.UTF8.GetString(bytes), out var spec, out _))
        {
            return (false, "", "The question content is missing or no longer valid.");
        }

        return spec!.TryCanonicalAnswer(given, out var canonical, out var error) ? (true, canonical, "") : (false, "", error);
    }

    /// <summary>
    /// The state of a question and, once answered, its answer. The owner may read any question; an AGENT only the question it asked
    /// (another agent gets the same refusal as for an unknown widget); a chat is refused (ADR 0168 Q9). No rate limit: a read.
    /// </summary>
    public async Task<CanvasResult<CanvasAnswer>> GetAnswerAsync(string userId, CanvasAuthor author, string canvasId, string widgetId)
    {
        if (!await MayAccessAsync(userId, canvasId, author))
        {
            return CanvasResult<CanvasAnswer>.NoSuchCanvas();
        }

        var snapshot = await grains.Canvas(userId, canvasId).GetAsync();
        var widget = snapshot.Exists && IsSafeId(widgetId) ? snapshot.Widgets.Find(w => w.Id == widgetId) : null;
        var mine = author.Kind switch
        {
            CanvasAuthorKind.Owner => true,
            CanvasAuthorKind.Agent => widget?.AuthorId == author.Id,
            _ => false,
        };
        if (widget is null || !IsQuestion(widget) || !mine)
        {
            return CanvasResult<CanvasAnswer>.Fail(CanvasOutcome.NotFound, CanvasMessages.WidgetNotFound);
        }

        var status = CanvasQuestionStates.Of(widget, Clock.GetUtcNow());
        var answered = status == CanvasQuestionStates.Answered;
        var final = status is CanvasQuestionStates.Answered or CanvasQuestionStates.Declined;
        return CanvasResult<CanvasAnswer>.Success(new CanvasAnswer(
            status,
            answered ? widget.Answer : null,
            final ? widget.AnsweredRev : 0,
            final ? widget.AnsweredUtc : null,
            widget.ExpiresUtc));
    }

    private static bool IsQuestion(CanvasWidgetRecord widget)
        => CanvasWidgetKinds.TryParse(widget.Kind, out var kind) && kind == CanvasWidgetKind.Question;

    /// <summary>Stamps the expiry of a new question into its record, once, from the content's <c>expiresInMinutes</c> (an update never moves it).</summary>
    private void StampExpiry(CanvasWidgetRecord widget, CanvasWidgetKind kind, byte[] content)
    {
        if (kind != CanvasWidgetKind.Question)
        {
            return;
        }

        var minutes = CanvasQuestionSpec.TryParse(Encoding.UTF8.GetString(content), out var spec, out _)
            ? spec!.ExpiresInMinutes
            : CanvasLimits.DefaultQuestionExpiryMinutes;
        widget.ExpiresUtc = Clock.GetUtcNow().AddMinutes(minutes);
    }
}
