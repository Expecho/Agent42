using System.Diagnostics;
using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// The live (SSE) leg of the public canvas share link (ADR 0166, live share amendment). OFF by default
/// (<c>Canvas:ShareLive:Enabled</c>) until the ingress has been measured with an SSE GET on an excluded path (the M2 curl): off, the
/// route answers the same bare 404 as an unknown token and the snapshot says nothing about it. The viewer falls back to polling
/// whenever the stream cannot be established, so the flag is safe to turn on.
///
/// <para>The route sits inside the <c>/api/share/*</c> wildcard Easy Auth already excludes, so it SELF-ENFORCES like its siblings:
/// the token is the only credential, the owner and canvas come from the DIRECTORY entry (never <c>GetUserId()</c>), and every miss
/// is a bare 404. It is public and unauthenticated, so it is bounded: a per-token and a global stream cap (429), a maximum
/// connection age, a per-write timeout (a client that stops reading cannot hold a socket), and a re-resolve of the token on every
/// recheck (5 s), which is what makes a revoke, a rotate, a deleted canvas or a changed html/image switch end an open
/// stream within one recheck interval. A comment line every 15 s keeps the ingress from dropping a quiet stream.</para>
/// </summary>
public static partial class AgentApi
{
    /// <summary>The config key of the operator switch (env form <c>Canvas__ShareLive__Enabled</c>). Absent or unparseable means off.</summary>
    public const string CanvasShareLiveConfigKey = "Canvas:ShareLive:Enabled";

    private static bool CanvasShareLiveEnabled(IServiceProvider services)
        => services.GetService<IConfiguration>()?.GetValue<bool>(CanvasShareLiveConfigKey) == true;

    private static async Task StreamSharedCanvasEvents(string token, IServiceProvider services, HttpContext http, CancellationToken ct)
    {
        // Every refusal before the stream starts is the bare 404 of GetSharedCanvas, flag off included (indistinguishable).
        http.Response.Headers.CacheControl = "no-store";
        if (!CanvasShareLiveEnabled(services)
            || services.GetService<CanvasService>() is not { } canvases
            || services.GetService<CanvasShareLiveGate>() is not { } gate
            || await canvases.ResolveShareAsync(token) is not { } target)
        {
            await Results.NotFound().ExecuteAsync(http);
            return;
        }

        var tokenHash = ShareToken.Hash(token);
        if (!services.GetRequiredService<CanvasShareLimiter>().TryAcquire(tokenHash))
        {
            await TooManyShareStreamsAsync(http, CanvasMessages.RateLimited);
            return;
        }

        using var lease = gate.TryEnter(tokenHash);
        if (lease is null)
        {
            CanvasMetrics.CapReached(CanvasMetrics.Caps.ShareLive);
            await TooManyShareStreamsAsync(http, "Too many live views are open.");
            return;
        }

        var attached = await canvases.SubscribeSharedAsync(target, ct);
        if (!attached.Ok)
        {
            await TooManyShareStreamsAsync(http, attached.Message);
            return;
        }

        await using var subscription = attached.Data!;
        if (!subscription.Snapshot.Exists)
        {
            await Results.NotFound().ExecuteAsync(http);
            return;
        }

        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        await http.Response.Body.FlushAsync(ct);
        var settings = services.GetRequiredService<CanvasShareLiveSettings>();
        await new ShareLiveStream(http.Response, settings, target, () => canvases.ResolveShareAsync(token)).RunAsync(subscription.ReadAsync(ct), ct);
    }

    private static Task TooManyShareStreamsAsync(HttpContext http, string message)
    {
        http.Response.Headers.RetryAfter = "15";
        return CanvasFailure(CanvasOutcome.RateLimited, message).ExecuteAsync(http);
    }

    /// <summary>One open public stream: shapes each hub item for the public view, writes it, and watches the token between items.</summary>
    private sealed class ShareLiveStream(
        HttpResponse response, CanvasShareLiveSettings settings, CanvasShareTarget opened, Func<Task<CanvasShareTarget?>> resolve)
    {
        private readonly HashSet<string> _shown = new(StringComparer.Ordinal);
        private IAsyncEnumerator<CanvasStreamItem> _items = null!;
        private Task<bool> _next = Task.FromResult(false);
        private long _lastWrite = Stopwatch.GetTimestamp();
        private long _lastCheck = Stopwatch.GetTimestamp();

        public async Task RunAsync(IAsyncEnumerable<CanvasStreamItem> items, CancellationToken aborted)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(aborted);
            lifetime.CancelAfter(settings.MaxAge);
            var ct = lifetime.Token;
            _items = items.GetAsyncEnumerator(ct);
            _next = _items.MoveNextAsync().AsTask();
            try
            {
                await PumpAsync(ct);
            }
            catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
            {
                // Max age reached (or a write stalled past its timeout): tell the viewer to reconnect, once, if it still reads.
                await TryWriteAsync("event: resnapshot\ndata: {}\n\n", CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                // The browser went away.
            }
            finally
            {
                // A stream that ends on its own (revoked) still has a read parked on the hub queue; cancel it or the handler waits for the max age.
                await lifetime.CancelAsync();
                await _next.ContinueWith(_ => { }, TaskScheduler.Default);
                await _items.DisposeAsync();
            }
        }

        // The loop never trusts WhenAny's argument order: the periodic recheck and the heartbeat are decided from elapsed time on
        // every iteration, so a hub backlog cannot starve them. Before ANY hub item is written the token is re-resolved (at most
        // settings.ResolveCache old), so after a revoke nothing but a write already in flight reaches the client.
        private async Task PumpAsync(CancellationToken ct)
        {
            while (true)
            {
                if (!await ValidateAsync(settings.Recheck, ct))
                {
                    return;
                }

                if (Stopwatch.GetElapsedTime(_lastWrite) >= settings.KeepAlive)
                {
                    await WriteAsync($"event: ping\ndata: {{}}\n\n", ct);
                }

                var wake = Task.Delay(settings.Recheck, ct);
                if (await Task.WhenAny(_next, wake) != _next)
                {
                    continue;
                }

                if (!await _next || !await ValidateAsync(settings.ResolveCache, ct))
                {
                    return;
                }

                if (Shape(_items.Current) is { } frame)
                {
                    await WriteAsync($"event: {frame.Name}\ndata: {frame.Data}\n\n", ct);
                }

                _next = _items.MoveNextAsync().AsTask();
            }
        }

        // False ends the stream. A token that no longer resolves ends it silently (the viewer reconnects and gets the 404); a
        // narrowed or widened switch asks the viewer for a fresh snapshot, because the frames it holds were shaped for the old one.
        // A resolve newer than maxAge is reused.
        private async Task<bool> ValidateAsync(TimeSpan maxAge, CancellationToken ct)
        {
            if (Stopwatch.GetElapsedTime(_lastCheck) < maxAge)
            {
                return true;
            }

            var now = await resolve();
            _lastCheck = Stopwatch.GetTimestamp();
            if (now is null || now.UserId != opened.UserId || now.CanvasId != opened.CanvasId)
            {
                return false;
            }

            if (now.IncludeHtmlAndImages != opened.IncludeHtmlAndImages)
            {
                await WriteAsync($"event: resnapshot\ndata: {{}}\n\n", ct);
                return false;
            }

            return true;
        }

        // The public allowlist: the same shaping as the snapshot route. null drops the item (a widget the viewer may not see, a
        // delete: the hub ends the stream after it and the viewer's reconnect finds the 404).
        private (string Name, string Data)? Shape(CanvasStreamItem item)
        {
            var include = opened.IncludeHtmlAndImages;
            if (item.Kind == CanvasStreamItemKind.Snapshot)
            {
                var snapshot = ToSharedCanvasResponse(item.Snapshot!, include, live: true);
                foreach (var widget in snapshot.Widgets)
                {
                    _shown.Add(widget.Id);
                }

                return ("snapshot", JsonSerializer.Serialize(snapshot, CanvasSseJson));
            }

            if (item.Kind == CanvasStreamItemKind.Resnapshot)
            {
                return ("resnapshot", "{}");
            }

            var change = item.Event!;
            return change.Type switch
            {
                CanvasEventTypes.WidgetRemoved => change.WidgetId is { } gone && _shown.Remove(gone)
                    ? (change.Type, JsonSerializer.Serialize(new { rev = change.Rev, widgetId = gone }, CanvasSseJson))
                    : null,
                CanvasEventTypes.CanvasRenamed => (change.Type, JsonSerializer.Serialize(new { rev = change.Rev, title = change.Title }, CanvasSseJson)),
                CanvasEventTypes.WidgetAdded or CanvasEventTypes.WidgetUpdated or CanvasEventTypes.WidgetMoved => ShapeWidget(change, include),
                _ => null,   // default-deny: canvas-deleted ends the stream via the hub; anything unknown is not forwarded
            };
        }

        private (string Name, string Data)? ShapeWidget(CanvasEvent change, bool include)
        {
            var w = change.Widget;
            if (w is null)
            {
                return null;
            }

            if (!IsShownToViewer(w.Kind, include))
            {
                // A widget the viewer already shows that became hidden (a kind change) must go, or the page keeps a stale one.
                return _shown.Remove(w.Id)
                    ? (CanvasEventTypes.WidgetRemoved, JsonSerializer.Serialize(new { rev = change.Rev, widgetId = w.Id }, CanvasSseJson))
                    : null;
            }

            _shown.Add(w.Id);
            var shaped = new SharedCanvasWidgetResponse(w.Id, w.Kind, w.Title, w.AuthorName, w.AuthorKind, w.X, w.Y, w.W, w.H, w.Z, w.Rev);
            return (change.Type, JsonSerializer.Serialize(new { rev = change.Rev, widget = shaped }, CanvasSseJson));
        }

        // Every write has a deadline: a client that stops reading must not hold the socket (the stream's age cap is the other bound).
        private async Task WriteAsync(string text, CancellationToken ct)
        {
            using var write = CancellationTokenSource.CreateLinkedTokenSource(ct);
            write.CancelAfter(settings.WriteTimeout);
            await response.WriteAsync(text, write.Token);
            await response.Body.FlushAsync(write.Token);
            _lastWrite = Stopwatch.GetTimestamp();
        }

        private async Task TryWriteAsync(string text, CancellationToken ct)
        {
            try
            {
                await WriteAsync(text, ct);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                // The client is gone or not reading; nothing more to say.
            }
        }
    }
}
