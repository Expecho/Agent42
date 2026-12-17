using System.Text.Json;
using Agent42.Agents;
using Orleans.Runtime;

namespace Agent42.Backend;

/// <summary>
/// Drains ONE chat turn's grain stream on a detached task and records every event (ADR 0153, D1). The POST and every reattach
/// GET are only readers of what this produces: the in-process <see cref="TurnFeed"/> for the originating request, the store
/// for everyone else. Per event it assigns a gapless sequence number from 1, stamps it on the event, pushes it to the feed and
/// hands its NDJSON line to the <see cref="ChatTurnWriter"/>, whose loop is the only thing that touches the store.
///
/// <para><b>The pump's lifetime is the host's <c>ApplicationStopping</c>, never <c>HttpContext.RequestAborted</c></b>: a client
/// that leaves must not stop the turn (ADR 0046). Host stopping marks the turn <c>interrupted</c> at once, so a graceful rollover
/// does not make readers wait out the heartbeat. A grain stream that throws ends the turn <c>failed</c>. The pump never reads
/// <c>HttpContext</c>; the request's identity was captured before leaving the request and is re-published here, because a usage
/// span with no user is silently unattributed (ADR 0010/0031) and non-owner span redaction depends on it (ADR 0121).</para>
/// </summary>
public sealed class ChatTurnPump(
    ChatTurnWriter writer, TurnFeed feed, ILogger<ChatTurnPump> logger, UserTelemetryContext? telemetry, string? application,
    IOfficeTurnObserver? office = null)
{
    /// <summary>
    /// Drains <paramref name="source"/> to its end, then closes the feed and the writer and waits for the writer's last write. Returns how
    /// the turn ended (ADR 0165): a user or watchdog stop ends the stream normally, so it reads <see cref="ChatTurnStatus.Completed"/> with
    /// <see cref="PumpedTurnEnd.Stopped"/> set from the terminal Done event.
    /// </summary>
    public async Task<PumpedTurnEnd> RunAsync(IAsyncEnumerable<AgentStreamEvent> source, CancellationToken hostStopping)
    {
        PublishIdentity();
        var writerTask = writer.RunAsync();
        var (status, stopped) = await DrainAsync(source, hostStopping);
        Observe(o => o.OnEnd(status, stopped));

        // The feed ends first so the originating request stops waiting; the writer then flushes and writes the terminal status.
        feed.Complete(status);
        writer.Complete(status);
        await writerTask;
        return new PumpedTurnEnd(status, stopped);
    }

    private async Task<(ChatTurnStatus Status, bool Stopped)> DrainAsync(IAsyncEnumerable<AgentStreamEvent> source, CancellationToken hostStopping)
    {
        long seq = 0;
        var stopped = false;
        try
        {
            await foreach (var evt in source.WithCancellation(hostStopping))
            {
                stopped |= evt.Stopped == true;
                var stamped = evt with { Seq = ++seq };
                var line = JsonSerializer.Serialize(stamped, ChatStreamJson.Options);
                feed.Append(new LoggedEvent(seq, stamped), line.Length + 1);
                writer.Enqueue(line);
                Observe(o => o.OnEvent(evt));
            }

            return (ChatTurnStatus.Completed, stopped);
        }
        catch (OperationCanceledException) when (hostStopping.IsCancellationRequested)
        {
            return (ChatTurnStatus.Interrupted, stopped);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "A chat turn's grain stream threw after {Events} events; the turn ends failed", seq);
            return (ChatTurnStatus.Failed, stopped);
        }
    }

    // The virtual office's observer (ADR 0173): it sees the event type and tool name, and a failure in it never fails the turn.
    private void Observe(Action<IOfficeTurnObserver> call)
    {
        if (office is null)
        {
            return;
        }

        try
        {
            call(office);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The office observer failed on a chat turn");
        }
    }

    // The detached task has no request, so the identity the middleware put in RequestContext is set again here, like the
    // fleet and the chat gateway do. Absent identity is left absent, never invented.
    private void PublishIdentity()
    {
        if (telemetry is not null)
        {
            RequestContext.Set(UserTelemetryContext.RequestContextKey, telemetry);
        }

        if (application is not null)
        {
            RequestContext.Set(UsageSpanProjector.ApplicationContextKey, application);
        }
    }
}
