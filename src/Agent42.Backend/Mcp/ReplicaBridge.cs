using System.Collections.Concurrent;
using System.Text.Json;
using Agent42.Agents;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Orleans.Runtime;

namespace Agent42.Backend;

/// <summary>
/// The OWNER side of the local bridge across replicas (ADR 0180, plan R7): the replica that holds a helper's WebSocket opens a channel on it on behalf
/// of another replica's MCP client, forwards what the client sends, and pushes what the helper answers to the consumer's mailbox, in order. A handle
/// is picked at random so two owners never collide. A handle whose consumer replica has left the cluster is closed by the sweep, so a dead consumer
/// cannot pin the helper's channels (<see cref="LocalBridgeLimits.MaxChannels"/>).
/// </summary>
public sealed class ReplicaBridgeEndpoint(LocalBridgeRegistry registry, IServiceProvider services, ILogger<ReplicaBridgeEndpoint> logger)
    : BackgroundService, IReplicaBridgeEndpoint
{
    private static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(30);

    private sealed record Channel(ITransport Transport, string Consumer);

    private readonly ConcurrentDictionary<long, Channel> _open = new();
    private HashSet<long> _missedLastSweep = [];

    /// <summary>The channels currently open for another replica.</summary>
    public int OpenCount => _open.Count;

    public async Task<long> OpenAsync(string keyHash, string consumerReplica, CancellationToken cancellationToken)
    {
        if (registry.FindByKeyHash(keyHash) is not { } connection)
        {
            return 0;
        }

        var transport = await connection.OpenChannelAsync(cancellationToken);
        long handle;
        do
        {
            handle = Random.Shared.NextInt64(1, long.MaxValue);
        }
        while (!_open.TryAdd(handle, new Channel(transport, consumerReplica)));

        _ = Task.Run(() => PumpAsync(handle, transport, consumerReplica), CancellationToken.None);
        return handle;
    }

    public async Task SendAsync(long handle, string json, CancellationToken cancellationToken)
    {
        if (!_open.TryGetValue(handle, out var channel))
        {
            throw new InvalidOperationException("The local bridge channel is closed.");
        }

        var message = JsonSerializer.Deserialize<JsonRpcMessage>(json, McpJsonUtilities.DefaultOptions)
            ?? throw new InvalidOperationException("Not a JSON-RPC message.");
        await channel.Transport.SendMessageAsync(message, cancellationToken);
    }

    public async Task CloseAsync(long handle)
    {
        if (_open.TryRemove(handle, out var channel))
        {
            await channel.Transport.DisposeAsync();
        }
    }

    public Task EvictAsync(string userId, string serverId, string reason) => registry.EvictAsync(userId, serverId, reason);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SweepEvery);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await SweepAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    /// <summary>Closes every channel whose consumer replica was not an Active member on this sweep or the one before.</summary>
    public async Task SweepAsync()
    {
        if (services.GetService<IClusterMembershipService>() is not { } membership)
        {
            return;
        }

        var active = membership.CurrentSnapshot.Members.Values.Where(m => m.Status == SiloStatus.Active).Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        // Two sweeps in a row: a consumer that has only just joined may not be Active in this replica's snapshot yet.
        var missing = new HashSet<long>();
        foreach (var (handle, channel) in _open.ToArray())
        {
            if (active.Contains(channel.Consumer))
            {
                continue;
            }

            if (_missedLastSweep.Contains(handle))
            {
                await CloseAsync(handle);
            }
            else
            {
                missing.Add(handle);
            }
        }

        _missedLastSweep = missing;
    }

    // Everything the helper sends on the channel goes to the consumer, one at a time so the order is kept.
    private async Task PumpAsync(long handle, ITransport transport, string consumer)
    {
        var mailbox = services.GetRequiredService<IGrainFactory>().GetGrain<IReplicaMailboxGrain>(consumer);
        var reason = "closed";
        try
        {
            await foreach (var message in transport.MessageReader.ReadAllAsync())
            {
                await mailbox.BridgeDeliverAsync(handle, JsonSerializer.Serialize(message, typeof(JsonRpcMessage), McpJsonUtilities.DefaultOptions));
            }
        }
        catch (Exception ex)
        {
            reason = "lost";
            logger.LogDebug(ex, "A bridge channel for replica {Consumer} ended", consumer);
        }
        finally
        {
            if (_open.TryRemove(handle, out _))
            {
                await transport.DisposeAsync();
            }

            try
            {
                await mailbox.BridgeClosedAsync(handle, reason);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Replica {Consumer} was not told its bridge channel ended", consumer);
            }
        }
    }
}

/// <summary>
/// The CONSUMER side (ADR 0180): this replica's MCP client wants a helper whose socket another replica holds. <see cref="OpenAsync"/> asks every
/// other replica for a channel on the key (exactly one has it) and returns a transport that forwards through the owner's mailbox. <see cref="EvictPeersAsync"/>
/// carries a revocation to every other replica, because the directory of sockets is per replica and the revoked helper must stop serving wherever it is
/// connected (R8, a security property).
/// </summary>
public sealed class ReplicaBridgeClient(IServiceProvider services, ILoggerFactory loggerFactory) : IReplicaBridgeSink
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);
    private const int EarlyCap = 64;

    private readonly ConcurrentDictionary<long, RemoteBridgeTransport> _channels = new();
    private static readonly TimeSpan EarlyFor = TimeSpan.FromSeconds(10);
    private const int EarlyPerHandle = 100;

    private readonly Dictionary<long, (DateTimeOffset At, List<string> Messages)> _early = [];
    private readonly Lock _gate = new();
    private readonly ILogger _logger = loggerFactory.CreateLogger<ReplicaBridgeClient>();

    private IReadOnlyList<string> Peers => services.GetService<ReplicaBroadcast>()?.PeerNames() ?? [];

    /// <summary>A channel on the helper another replica holds, or null when no other replica has a live socket for this key.</summary>
    public async Task<ITransport?> OpenAsync(string keyHash, CancellationToken cancellationToken)
    {
        if (Peers is not { Count: > 0 } peers || services.GetService<IGrainFactory>() is not { } grains || services.GetService<ILocalSiloDetails>() is not { } silo)
        {
            return null;
        }

        var results = await Task.WhenAll(peers.Select(peer => OpenOnPeerAsync(grains, peer, keyHash, silo.Name, cancellationToken)));

        var hits = results.Where(r => r.Handle != 0).ToList();
        if (cancellationToken.IsCancellationRequested)
        {
            foreach (var hit in hits)
            {
                _ = grains.GetGrain<IReplicaMailboxGrain>(hit.Peer).BridgeCloseAsync(hit.Handle);
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        foreach (var extra in hits.Skip(1))
        {
            // Two replicas holding the same key's socket should not happen; keep one, give the other back.
            _ = grains.GetGrain<IReplicaMailboxGrain>(extra.Peer).BridgeCloseAsync(extra.Handle);
        }

        if (hits.Count == 0)
        {
            return null;
        }

        var transport = new RemoteBridgeTransport(hits[0].Handle, hits[0].Peer, grains, this, loggerFactory);
        List<string>? early = null;
        lock (_gate)
        {
            _channels[hits[0].Handle] = transport;
            if (_early.Remove(hits[0].Handle, out var held))
            {
                early = held.Messages;
            }
        }

        foreach (var json in early ?? [])
        {
            Offer(transport, json);
        }

        return transport;
    }

    private async Task<(string Peer, long Handle)> OpenOnPeerAsync(IGrainFactory grains, string peer, string keyHash, string own, CancellationToken cancellationToken)
    {
        var mailbox = grains.GetGrain<IReplicaMailboxGrain>(peer);
        var call = mailbox.BridgeOpenAsync(keyHash, own);
        try
        {
            return (peer, await call.WaitAsync(CallTimeout, cancellationToken));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Replica {Peer} did not answer a bridge open in time", peer);

            // The call may still complete later with a channel nobody will use: give it back when it does.
            _ = call.ContinueWith(
                t => { if (t.IsCompletedSuccessfully && t.Result != 0) { _ = mailbox.BridgeCloseAsync(t.Result); } },
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return (peer, 0L);
        }
    }

    /// <summary>Asks every other replica to close this server's live socket, if it holds it. Best effort per peer; never throws.</summary>
    public async Task EvictPeersAsync(string userId, string serverId, string reason)
    {
        if (services.GetService<IGrainFactory>() is not { } grains)
        {
            return;
        }

        IReadOnlyList<string> peers;
        try
        {
            peers = Peers;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The other replicas could not be listed to evict a local-bridge socket");
            return;
        }

        await Task.WhenAll(peers.Select(async peer =>
        {
            try
            {
                await grains.GetGrain<IReplicaMailboxGrain>(peer).BridgeEvictAsync(userId, serverId, reason).WaitAsync(CallTimeout);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Replica {Peer} could not be asked to evict a local-bridge socket", peer);
            }
        }));
    }

    public void Deliver(long handle, string json)
    {
        RemoteBridgeTransport? transport;
        lock (_gate)
        {
            if (!_channels.TryGetValue(handle, out transport))
            {
                // Arrived before OpenAsync registered the transport (the helper may speak first): keep it for a moment, then forget it.
                var now = DateTimeOffset.UtcNow;
                foreach (var stale in _early.Where(e => now - e.Value.At > EarlyFor).Select(e => e.Key).ToList())
                {
                    _early.Remove(stale);
                }

                if (_early.Count < EarlyCap || _early.ContainsKey(handle))
                {
                    if (!_early.TryGetValue(handle, out var held))
                    {
                        _early[handle] = held = (now, []);
                    }

                    if (held.Messages.Count < EarlyPerHandle)
                    {
                        held.Messages.Add(json);
                    }
                }

                return;
            }
        }

        Offer(transport, json);
    }

    public void Closed(long handle, string reason)
    {
        lock (_gate)
        {
            _early.Remove(handle);
        }

        if (_channels.TryRemove(handle, out var transport))
        {
            transport.Fault(new IOException("The local bridge closed: " + reason));
        }
    }

    internal void Forget(long handle) => _channels.TryRemove(handle, out _);

    private static void Offer(RemoteBridgeTransport transport, string json)
    {
        var write = transport.DeliverAsync(json);
        if (!write.IsCompletedSuccessfully)
        {
            _ = write.AsTask().ContinueWith(static _ => { }, TaskScheduler.Default);
        }
    }
}

/// <summary>One MCP session over a bridge channel that lives on another replica (ADR 0180): the transport the MCP client sees, forwarding through the owner's mailbox.</summary>
public sealed class RemoteBridgeTransport : TransportBase
{
    private readonly long _handle;
    private readonly string _owner;
    private readonly IGrainFactory _grains;
    private readonly ReplicaBridgeClient _client;
    private int _disposed;

    internal RemoteBridgeTransport(long handle, string owner, IGrainFactory grains, ReplicaBridgeClient client, ILoggerFactory loggerFactory)
        : base($"local-bridge-remote:{owner}", loggerFactory)
    {
        _handle = handle;
        _owner = owner;
        _grains = grains;
        _client = client;
        SetConnected();
    }

    public override async Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException("The local bridge channel is closed.");
        }

        try
        {
            await _grains.GetGrain<IReplicaMailboxGrain>(_owner)
                .BridgeSendAsync(_handle, JsonSerializer.Serialize(message, typeof(JsonRpcMessage), McpJsonUtilities.DefaultOptions));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Fault(ex);
            throw;
        }
    }

    internal async ValueTask DeliverAsync(string json)
    {
        if (JsonSerializer.Deserialize<JsonRpcMessage>(json, McpJsonUtilities.DefaultOptions) is { } message && IsConnected)
        {
            await WriteMessageAsync(message);
        }
    }

    internal void Fault(Exception? error)
    {
        _client.Forget(_handle);
        SetDisconnected(error);
    }

    public override async ValueTask DisposeAsync()
    {
        // Also after a fault: a transient send failure must not leave the owner's channel open (it would pin one of the helper's MaxChannels).
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _client.Forget(_handle);
        if (IsConnected)
        {
            SetDisconnected();
        }

        try
        {
            await _grains.GetGrain<IReplicaMailboxGrain>(_owner).BridgeCloseAsync(_handle);
        }
        catch (Exception)
        {
            // The owner is gone: its channel went with it.
        }
    }
}