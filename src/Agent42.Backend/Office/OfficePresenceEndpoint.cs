using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// Per-key limits on presence reports (ADR 0184), apart from the canvas write budgets. Tool and subagent events have their own
/// window, so a busy key cannot use up the room a "waiting" or "turn ended" needs. Per replica (rule 12).
/// </summary>
public sealed class OfficePresenceLimiter(TimeProvider? clock = null)
{
    public const int ToolEventsPerMinute = 600;
    public const int OtherEventsPerMinute = 120;

    private readonly CanvasWriteLimiter _tools = new(clock, ToolEventsPerMinute);
    private readonly CanvasWriteLimiter _other = new(clock, OtherEventsPerMinute);

    public bool TryAcquire(string agentId, string? presenceEvent)
        => presenceEvent is OfficePresenceEvents.ToolStart or OfficePresenceEvents.ToolEnd
            or OfficePresenceEvents.SubagentStart or OfficePresenceEvents.SubagentStop
            ? _tools.TryAcquire(agentId)
            : _other.TryAcquire(agentId);
}

/// <summary>
/// <c>POST /api/canvas-mcp/presence</c> (ADR 0184): an outside client's hook says what its session is doing. It sits under the canvas
/// MCP prefix, so <see cref="CanvasMcpKeyGate"/> authenticates it and the user id comes from the key, never from <c>GetUserId()</c>.
/// </summary>
public static class OfficePresenceEndpoint
{
    public const string Route = CanvasMcpLimits.RoutePrefix + "/presence";

    /// <summary>The largest body read; a report is a handful of short fields.</summary>
    public const int MaxBytes = 2048;

    public static async Task<IResult> HandleAsync(HttpContext http, OfficePresenceLimiter limiter, CancellationToken ct)
    {
        if (http.Items[CanvasMcpKeyGate.CallerItemKey] is not CanvasMcpCaller caller)
        {
            return Results.StatusCode(StatusCodes.Status401Unauthorized);
        }

        var (signal, session) = await ReadAsync(http.Request, caller.Agent.Id, ct);
        if (!limiter.TryAcquire(caller.Agent.Id, signal?.Event))
        {
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        if (signal is null)
        {
            return Results.BadRequest();
        }

        // Optional: a host without the office accepts the report and shows nothing.
        http.RequestServices.GetService<IOfficeActivity>()?.Report(caller.UserId, signal);
        if (session is not null)
        {
            await LogAsync(http.RequestServices, caller, session);
        }

        return Results.NoContent();
    }

    // For the logbook (ADR 0185). The client waits a second or two at most, and what happens here never changes its answer.
    private static async Task LogAsync(IServiceProvider services, CanvasMcpCaller caller, LogbookSessionEvent session)
    {
        try
        {
            await services.GetRequiredService<IGrainFactory>().GetGrain<ILogbookSessionGrain>($"{caller.Agent.Id}/{session.Session}")
                .ReportAsync(caller.UserId, caller.Agent.Name, session).WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
        }
        catch (Exception ex)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OfficePresenceEndpoint)).LogWarning(ex, "Logbook: a session report was lost");
        }
    }

    private static async Task<(OfficeSignal? Signal, LogbookSessionEvent? Session)> ReadAsync(HttpRequest request, string agentId, CancellationToken ct)
    {
        var buffer = new byte[MaxBytes + 1];
        var length = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        if (length > MaxBytes)
        {
            return default;
        }

        try
        {
            using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
            var signal = ExternalPresenceMapper.Map(document.RootElement, agentId);
            return (signal, signal is null ? null : ExternalPresenceMapper.MapSession(document.RootElement));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // InvalidOperationException: a string holding half a surrogate pair parses, and throws when read.
            return default;
        }
    }
}
