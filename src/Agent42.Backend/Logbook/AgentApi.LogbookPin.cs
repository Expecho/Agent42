using System.Globalization;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// Pinning an entry to a canvas (ADR 0185): a copy in a markdown widget, written by the owner. Later changes to the entry don't follow, and the text is
/// as visible as the canvas is, so the page warns when it has a share link.
/// </summary>
public static partial class AgentApi
{
    private sealed record LogbookPinRequest(string? CanvasId);

    private static async Task<IResult> PinLogbookEntry(string id, LogbookPinRequest request, IGrainFactory grains, IServiceProvider services, HttpContext http)
    {
        if (services.GetService<CanvasService>() is not { } canvases)
        {
            return CanvasUnavailable();
        }

        var userId = http.GetUserId();
        if (LogbookMonths.OfId(id) is not { } month || await grains.Month(userId, month).GetAsync(id) is not { } entry)
        {
            return LogbookNotFound();
        }

        var canvasId = request.CanvasId ?? "";
        var finished = await grains.InUserZoneAsync(userId, entry.FinishedAt);
        return CanvasReply(
            await canvases.AddWidgetAsync(
                userId, CanvasOwner(http), canvasId, "markdown", LogbookLimits.Cut(entry.Title, CanvasLimits.MaxTitleLength), PinnedText(entry, finished)),
            change => new { url = $"/canvas/?c={Uri.EscapeDataString(canvasId)}&w={Uri.EscapeDataString(change.Widget!.Id)}" });
    }

    // The summary comes last: an unclosed code fence or list in it cannot swallow the lines above.
    private static string PinnedText(LogbookEntry entry, DateTimeOffset finished)
    {
        var outcome = entry.Outcome switch
        {
            LogbookOutcomes.Partial => "Partly done",
            LogbookOutcomes.Unreported => "Not reported",
            var other => char.ToUpperInvariant(other[0]) + other[1..],
        };
        var day = finished.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
        return $"**{outcome}** on {day} · [Open in the logbook](/office/?view=logbook&log={entry.Id})\n\n{entry.Summary}".TrimEnd();
    }
}
