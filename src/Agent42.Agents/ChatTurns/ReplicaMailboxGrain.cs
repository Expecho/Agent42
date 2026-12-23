using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans.Concurrency;
using Orleans.Placement;
using Orleans.Runtime;

namespace Agent42.Agents;

/// <summary>How a call that another replica forwarded to the owner of the work went (the wire form of the Backend's own outcome).</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.ReplicaCallOutcome")]
public enum ReplicaCallOutcome
{
    /// <summary>Done on the owner.</summary>
    Ok,

    /// <summary>The owner does not run that work (any more), or it is not the user's.</summary>
    NotFound,

    /// <summary>The owner runs it but refused (nothing to answer, not stoppable).</summary>
    Conflict,
}

/// <summary>
/// What a replica offers its mailbox: the work it owns, reachable by another replica (ADR 0176). Implemented by the Backend (the fleet task
/// service); the grain resolves it optionally, so a host without it answers <see cref="ReplicaCallOutcome.NotFound"/>. Every method works on
/// THIS process only and never forwards again.
/// </summary>
public interface IReplicaWorkEndpoint
{
    /// <summary>Asks a fleet task running here to stop. NotFound when it does not run here.</summary>
    Task<ReplicaCallOutcome> StopFleetTaskHereAsync(string userId, string taskId, CancellationToken cancellationToken);

    /// <summary>Answers an open question of a fleet task running here. NotFound when it does not run here.</summary>
    Task<ReplicaCallOutcome> AnswerFleetTaskHereAsync(string userId, string taskId, string answer, int? questionId, CancellationToken cancellationToken);

    /// <summary>The fleet task's events (the stored log, then live while it runs). Null when the task is not the user's.</summary>
    Task<IAsyncEnumerable<string>?> SubscribeFleetTaskHereAsync(string userId, string taskId, CancellationToken cancellationToken);
}

/// <summary>
/// Receives a change another replica made, to hand to the local live-stream hubs (ADR 0178). Implemented by the Backend; resolved optionally by
/// the mailbox. Works on THIS process only and never forwards again, so a broadcast cannot loop.
/// </summary>
public interface IReplicaBroadcastSink
{
    /// <summary>Delivers one change (<paramref name="kind"/> names the hub, <paramref name="key"/> its stream, <paramref name="payload"/> the JSON change) to the local subscribers.</summary>
    void Receive(string kind, string key, string payload);
}

/// <summary>
/// The owner side of a local-bridge channel reached from another replica (ADR 0180): the replica that holds the helper's socket. Implemented by the
/// Backend; resolved optionally by the mailbox. A channel is a <c>handle</c> the owner picks; messages are JSON-RPC text.
/// </summary>
public interface IReplicaBridgeEndpoint
{
    /// <summary>Opens a channel on the live socket authenticated with <paramref name="keyHash"/>, whose replies go to <paramref name="consumerReplica"/>. 0 when no such socket is here.</summary>
    Task<long> OpenAsync(string keyHash, string consumerReplica, CancellationToken cancellationToken);

    /// <summary>Sends one JSON-RPC message to the helper on the channel.</summary>
    Task SendAsync(long handle, string json, CancellationToken cancellationToken);

    /// <summary>Closes the channel.</summary>
    Task CloseAsync(long handle);

    /// <summary>Closes and forgets the server's live socket if it is here (a revocation: Regenerate, delete, disable, mode switch).</summary>
    Task EvictAsync(string userId, string serverId, string reason);
}

/// <summary>The consumer side: receives what the helper sent on a channel this replica opened through another one (ADR 0180).</summary>
public interface IReplicaBridgeSink
{
    /// <summary>One JSON-RPC message from the helper, in arrival order.</summary>
    void Deliver(long handle, string json);

    /// <summary>The channel ended on the owner (socket lost, helper closed it, evicted).</summary>
    void Closed(long handle, string reason);
}

/// <summary>
/// One replica's mailbox (ADR 0176, spike S2): a grain keyed by the replica's name that lives on that replica, so a call from ANY replica
/// reaches the owner of in-process work (a running fleet task's stop, answer and event stream). The key is the replica id, which is the
/// Orleans <c>SiloName</c> (ADR 0174). Only the work's owner serves it; nobody else can.
/// </summary>
[Alias("Agent42.Agents.IReplicaMailboxGrain")]
public interface IReplicaMailboxGrain : IGrainWithStringKey
{
    /// <summary>Activates the mailbox on its owner and answers; the owner's startup calls it, and a caller uses it to ask "is the owner alive".</summary>
    [Alias("PingAsync")]
    Task PingAsync();

    /// <summary>A change another replica made to a live stream (canvas, office): handed to this replica's hubs (ADR 0178). Best effort; a missed one costs a client a re-sync.</summary>
    [Alias("BroadcastAsync")]
    Task BroadcastAsync(string kind, string key, string payload);

    /// <summary>The owner's half of a bridge channel (ADR 0180). Open answers 0 when this replica holds no such socket.</summary>
    [Alias("BridgeOpenAsync")]
    Task<long> BridgeOpenAsync(string keyHash, string consumerReplica);

    [Alias("BridgeSendAsync")]
    Task BridgeSendAsync(long handle, string json);

    [Alias("BridgeCloseAsync")]
    Task BridgeCloseAsync(long handle);

    [Alias("BridgeEvictAsync")]
    Task BridgeEvictAsync(string userId, string serverId, string reason);

    /// <summary>The consumer's half: what the owner's helper sent, and that the channel ended.</summary>
    [Alias("BridgeDeliverAsync")]
    Task BridgeDeliverAsync(long handle, string json);

    [Alias("BridgeClosedAsync")]
    Task BridgeClosedAsync(long handle, string reason);

    [Alias("FleetStopAsync")]
    Task<ReplicaCallOutcome> FleetStopAsync(string userId, string taskId);

    [Alias("FleetAnswerAsync")]
    Task<ReplicaCallOutcome> FleetAnswerAsync(string userId, string taskId, string answer, int? questionId);

    /// <summary>The fleet task's JSON event lines; empty when the task is not the user's.</summary>
    [Alias("FleetSubscribeAsync")]
    IAsyncEnumerable<string> FleetSubscribeAsync(string userId, string taskId, CancellationToken cancellationToken = default);
}

/// <summary>
/// The mailbox. <b>It refuses to activate anywhere but on the silo it is named after</b> (measured in S2: after its owner is killed a call to
/// the same key does NOT fail, the survivor silently activates a ghost mailbox for the dead replica, and without this check a stop or answer to a
/// dead owner would be swallowed). A caller reads the throw as "owner gone" and falls back to the store and the janitor.
/// </summary>
[PreferLocalPlacement]
[Reentrant]
public sealed class ReplicaMailboxGrain(ILocalSiloDetails silo, ILogger<ReplicaMailboxGrain> logger) : Grain, IReplicaMailboxGrain
{
    private IReplicaWorkEndpoint? Endpoint => ServiceProvider.GetService<IReplicaWorkEndpoint>();

    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        var key = this.GetPrimaryKeyString();
        if (!string.Equals(key, silo.Name, StringComparison.Ordinal))
        {
            logger.LogWarning("Mailbox {Key} refused to activate on silo {Silo}: its owner is another replica", key, silo.Name);
            throw new InvalidOperationException($"Replica mailbox '{key}' belongs to another replica; this one is '{silo.Name}'.");
        }

        // The owner's mailbox stays for the life of the process: a deactivated one would be re-created on the next call, which is harmless, but a
        // ping that every caller makes should not pay for an activation each time.
        DelayDeactivation(TimeSpan.FromDays(365));
        return Task.CompletedTask;
    }

    public Task PingAsync() => Task.CompletedTask;

    private IReplicaBridgeEndpoint? Bridge => ServiceProvider.GetService<IReplicaBridgeEndpoint>();

    public async Task<long> BridgeOpenAsync(string keyHash, string consumerReplica)
        => Bridge is { } bridge ? await bridge.OpenAsync(keyHash, consumerReplica, CancellationToken.None) : 0;

    public Task BridgeSendAsync(long handle, string json) => Bridge?.SendAsync(handle, json, CancellationToken.None) ?? Task.CompletedTask;

    public Task BridgeCloseAsync(long handle) => Bridge?.CloseAsync(handle) ?? Task.CompletedTask;

    public Task BridgeEvictAsync(string userId, string serverId, string reason) => Bridge?.EvictAsync(userId, serverId, reason) ?? Task.CompletedTask;

    public Task BridgeDeliverAsync(long handle, string json)
    {
        ServiceProvider.GetService<IReplicaBridgeSink>()?.Deliver(handle, json);
        return Task.CompletedTask;
    }

    public Task BridgeClosedAsync(long handle, string reason)
    {
        ServiceProvider.GetService<IReplicaBridgeSink>()?.Closed(handle, reason);
        return Task.CompletedTask;
    }

    public Task BroadcastAsync(string kind, string key, string payload)
    {
        ServiceProvider.GetService<IReplicaBroadcastSink>()?.Receive(kind, key, payload);
        return Task.CompletedTask;
    }

    public async Task<ReplicaCallOutcome> FleetStopAsync(string userId, string taskId)
        => Endpoint is { } endpoint ? await endpoint.StopFleetTaskHereAsync(userId, taskId, CancellationToken.None) : ReplicaCallOutcome.NotFound;

    public async Task<ReplicaCallOutcome> FleetAnswerAsync(string userId, string taskId, string answer, int? questionId)
        => Endpoint is { } endpoint ? await endpoint.AnswerFleetTaskHereAsync(userId, taskId, answer, questionId, CancellationToken.None) : ReplicaCallOutcome.NotFound;

    public async IAsyncEnumerable<string> FleetSubscribeAsync(
        string userId, string taskId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Endpoint is not { } endpoint || await endpoint.SubscribeFleetTaskHereAsync(userId, taskId, cancellationToken) is not { } lines)
        {
            yield break;
        }

        await foreach (var line in lines.WithCancellation(cancellationToken))
        {
            yield return line;
        }
    }
}
