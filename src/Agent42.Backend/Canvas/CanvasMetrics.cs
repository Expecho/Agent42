using System.Diagnostics.Metrics;

namespace Agent42.Backend;

/// <summary>
/// The canvas's metrics (AC23, ADR 0009/0010): on the app's own meter so the existing OpenTelemetry setup exports them.
/// They feed the plan's go/no-go on whether the limits are right, so every refusal that a limit causes is counted.
/// </summary>
public static class CanvasMetrics
{
    /// <summary>Values of the <c>cap</c> tag on <see cref="CapRefused"/>.</summary>
    public static class Caps
    {
        public const string Canvases = "canvases";
        public const string Widgets = "widgets";
        public const string Questions = "questions";
        public const string QuestionWaiters = "question-waiters";
        public const string Bytes = "bytes";
        public const string SseCanvas = "sse-canvas";
        public const string SseUser = "sse-user";
        public const string UserBytes = "user-bytes";
        public const string ShareLive = "share-live";
    }

    public const string RateLimitedName = "canvas.writes.rate_limited";
    public const string CapRefusedName = "canvas.cap.refused";
    public const string UserBudgetRejectedName = "canvas.writes.user_budget_rejected";
    public const string SharePollName = "canvas.share.polls";
    public const string ShareLiveConnectionsName = "canvas.share.live.connections";
    public const string RetentionDeletedName = "canvas.retention.deleted";
    public const string WidgetExpiredName = "canvas.widget.expired";
    public const string HistoryRestoredName = "canvas.history.restored";
    public const string MapRendersName = "canvas.map.renders";
    public const string MapFailuresName = "canvas.map.failures";

    private static readonly Meter Meter = new(LiveTelemetryCaptureExtensions.OtelSourceName);

    private static readonly Counter<long> RateLimited =
        Meter.CreateCounter<long>(RateLimitedName, unit: "{write}", description: "Canvas writes refused by the per-author write rate limit.");

    private static readonly Counter<long> UserBudgetRejected =
        Meter.CreateCounter<long>(UserBudgetRejectedName, unit: "{write}", description: "Canvas writes refused by the per-user hourly write budget.");

    private static readonly Counter<long> CapRefused =
        Meter.CreateCounter<long>(CapRefusedName, unit: "{refusal}", description: "Canvas operations refused because a cap was reached, tagged by cap.");

    private static readonly Counter<long> SharePolls =
        Meter.CreateCounter<long>(SharePollName, unit: "{poll}", description: "Polls of a shared canvas snapshot.");

    private static readonly UpDownCounter<long> ShareLiveConnections =
        Meter.CreateUpDownCounter<long>(ShareLiveConnectionsName, unit: "{connection}", description: "Open live (SSE) streams of shared canvases.");

    private static readonly Counter<long> RetentionDeleted =
        Meter.CreateCounter<long>(RetentionDeletedName, unit: "{canvas}", description: "Canvases the idle retention sweep removed, tagged by reason (idle, dangling).");

    private static readonly Counter<long> WidgetExpiredCounter =
        Meter.CreateCounter<long>(WidgetExpiredName, unit: "{widget}", description: "Widgets the expiry sweep removed because their opt-in lifetime ran out.");

    private static readonly Counter<long> HistoryRestoredCounter =
        Meter.CreateCounter<long>(HistoryRestoredName, unit: "{restore}", description: "Widget revisions the owner restored from history.");

    private static readonly Counter<long> MapRenders =
        Meter.CreateCounter<long>(MapRendersName, unit: "{render}", description: "Map widgets drawn by Google Static Maps (one billed request), tagged by source (owner, share).");

    private static readonly Counter<long> MapFailures =
        Meter.CreateCounter<long>(MapFailuresName, unit: "{failure}", description: "Map draws that did not produce an image, tagged by reason (budget, google-<status>, oversize, not-image, exception).");

    /// <summary>One map drawn; <paramref name="source"/> is <c>owner</c> or <c>share</c>.</summary>
    public static void MapRendered(string source) => MapRenders.Add(1, new KeyValuePair<string, object?>("source", source));

    /// <summary>One map draw that failed, with a reason that never contains the key or a URL.</summary>
    public static void MapFailed(string reason) => MapFailures.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>One widget removed by the expiry sweep.</summary>
    public static void WidgetExpired() => WidgetExpiredCounter.Add(1);

    /// <summary>One revision restored (a new owner write of an old content).</summary>
    public static void HistoryRestored() => HistoryRestoredCounter.Add(1);

    /// <summary>One canvas removed by the retention sweep; <paramref name="reason"/> is <c>idle</c> or <c>dangling</c>.</summary>
    public static void RetentionSwept(string reason) => RetentionDeleted.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>One write refused by the limiter.</summary>
    public static void WriteRateLimited() => RateLimited.Add(1);

    /// <summary>One write refused by the per-user budget.</summary>
    public static void UserBudgetExceeded() => UserBudgetRejected.Add(1);

    /// <summary>One operation refused by <paramref name="cap"/> (one of <see cref="Caps"/>).</summary>
    public static void CapReached(string cap) => CapRefused.Add(1, new KeyValuePair<string, object?>("cap", cap));

    /// <summary>A live share stream opened (+1) or closed (-1).</summary>
    public static void ShareLiveChanged(int delta) => ShareLiveConnections.Add(delta);

    /// <summary>One poll of a shared canvas (called by the public share route).</summary>
    public static void SharePoll() => SharePolls.Add(1);
}
