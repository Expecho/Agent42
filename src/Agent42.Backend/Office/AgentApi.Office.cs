using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>The virtual office's endpoints (ADR 0173): a snapshot, a stream of snapshot-then-signals, and the stored timeline (ADR 0184).</summary>
public static partial class AgentApi
{
    private static readonly JsonSerializerOptions OfficeJson = new(JsonSerializerDefaults.Web);

    private static void MapOfficeEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/office/snapshot", GetOfficeSnapshot);
        app.MapGet("/api/office/stream", StreamOffice);
        app.MapGet("/api/office/timeline", GetOfficeTimeline);
        app.MapDelete("/api/office/timeline", ClearOfficeTimeline);
    }

    private static async Task<IResult> GetOfficeSnapshot(IServiceProvider services, IGrainFactory grains, HttpContext http)
        => services.GetService<OfficePresenceHub>() is { } hub
            ? Results.Json(await OfficeRoster.BuildAsync(grains, hub, http.GetUserId()), OfficeJson)
            : Results.Json(new { error = "The office is unavailable." }, statusCode: StatusCodes.Status503ServiceUnavailable);

    private static async Task<IResult> GetOfficeTimeline(IGrainFactory grains, HttpContext http)
        => Results.Json(await grains.GetGrain<IOfficeTimelineGrain>(http.GetUserId()).ListAsync(), OfficeJson);

    private static async Task<IResult> ClearOfficeTimeline(IServiceProvider services, IGrainFactory grains, HttpContext http)
    {
        var userId = http.GetUserId();
        services.GetService<OfficeTimelineRecorder>()?.Discard(userId);
        var now = services.GetService<TimeProvider>() ?? TimeProvider.System;
        await grains.GetGrain<IOfficeTimelineGrain>(userId).ClearAsync(now.GetUtcNow());
        return Results.NoContent();
    }

    /// <summary>
    /// Server-sent events, owner-scoped. Named events: <c>snapshot</c> first (the roster with the hub's state over it, and its
    /// <c>seq</c>), then <c>signal</c> frames (a client drops any at or below the snapshot's seq), and a named <c>ping</c> every
    /// <see cref="OfficeHubOptions.Ping"/> (EventSource never exposes comment lines, so the client watchdog needs a named one).
    /// <c>resnapshot</c> means the client fell behind: the stream ends and it reconnects.
    /// </summary>
    private static async Task StreamOffice(IServiceProvider services, IGrainFactory grains, HttpContext http, CancellationToken ct)
    {
        if (services.GetService<OfficePresenceHub>() is not { } hub)
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        var userId = http.GetUserId();
        // Subscribe BEFORE reading the snapshot, so a signal that races it is queued (and dropped by seq if the snapshot has it).
        using var subscription = hub.Subscribe(userId);
        if (subscription is null)
        {
            http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }

        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        try
        {
            var snapshot = await OfficeRoster.BuildAsync(grains, hub, userId);
            await WriteOfficeEventAsync(http.Response, "snapshot", snapshot, ct);
            await PumpOfficeAsync(http.Response, subscription, snapshot.Seq, hub.Options.Ping, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The browser went away.
        }
    }

    private static async Task PumpOfficeAsync(HttpResponse response, OfficeSubscription subscription, long after, TimeSpan ping, CancellationToken ct)
    {
        var reader = subscription.Reader;
        while (true)
        {
            using var tick = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tick.CancelAfter(ping);
            try
            {
                if (!await reader.WaitToReadAsync(tick.Token))
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await WriteOfficeEventAsync(response, "ping", new { }, ct);
                continue;
            }

            while (reader.TryRead(out var signal))
            {
                if (signal.Seq > after)
                {
                    await WriteOfficeEventAsync(response, "signal", signal, ct);
                }
            }
        }

        if (subscription.Overflowed)
        {
            await WriteOfficeEventAsync(response, "resnapshot", new { }, ct);
        }
    }

    private static async Task WriteOfficeEventAsync<T>(HttpResponse response, string name, T data, CancellationToken ct)
    {
        await response.WriteAsync($"event: {name}\ndata: {JsonSerializer.Serialize(data, OfficeJson)}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }
}
