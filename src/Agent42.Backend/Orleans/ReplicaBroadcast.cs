using System.Collections.Concurrent;
using System.Threading.Channels;
using Agent42.Agents;
using Orleans.Runtime;

namespace Agent42.Backend;

/// <summary>
/// Carries a live-stream change from the replica that made it to the live-stream hubs of every OTHER replica (ADR 0178, plan step 16, spike S2b).
/// The mechanism is the replica mailbox of ADR 0176: one call per peer to <see cref="IReplicaMailboxGrain.BroadcastAsync"/>, which hands the change
/// to <see cref="IReplicaBroadcastSink"/>. Chosen over Orleans streams (needs a provider and a new store) and store polling (latency, cost) because
/// the clients already tolerate a gap by re-reading by revision, so a lost message is cheap and a lossless transport is not worth a new dependency.
///
/// <para><b>Best effort, in order per sender.</b> Each peer has a queue and a sender of its own (one message at a time, bounded by a timeout), so
/// one replica's changes reach a peer in the order it made them. A full queue drops the new message; a peer that does not answer is skipped for 10 s (its backlog is dropped) and only it is affected. Peers are
/// the other <c>Active</c> silos of the membership table; with no silo (DevHost without Orleans clustering, a unit test) there are none and a send is a no-op.</para>
/// </summary>
public sealed class ReplicaBroadcast(IServiceProvider services, ILogger<ReplicaBroadcast> logger) : IReplicaBroadcastSink, IDisposable
{
    private static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(5);
    private const int QueueDepth = 4096;

    private static readonly TimeSpan CoolOff = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, Action<string, string>> _handlers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PeerQueue> _peers = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>One peer's own queue and sender, so a slow or dead peer delays and loses only its own changes.</summary>
    private sealed class PeerQueue(string name)
    {
        public string Name { get; } = name;

        public Channel<(string Kind, string Key, string Payload)> Queue { get; } =
            Channel.CreateBounded<(string, string, string)>(new BoundedChannelOptions(QueueDepth) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });

        public long CoolUntilTicks;
    }

    /// <summary>Registers what a received change of <paramref name="kind"/> does locally (a hub's local publish).</summary>
    public void Register(string kind, Action<string, string> handler) => _handlers[kind] = handler;

    /// <summary>Queues a change for the other replicas. Never blocks, never throws.</summary>
    public void Send(string kind, string key, string payload)
    {
        if (_disposed || services.GetService<IGrainFactory>() is not { } grains || services.GetService<IClusterMembershipService>() is null)
        {
            return;
        }

        foreach (var name in Peers())
        {
            var peer = _peers.GetOrAdd(name, n => StartPeer(grains, n));
            if (Environment.TickCount64 >= Interlocked.Read(ref peer.CoolUntilTicks))
            {
                peer.Queue.Writer.TryWrite((kind, key, payload));
            }
        }
    }

    /// <inheritdoc />
    public void Receive(string kind, string key, string payload)
    {
        if (!_handlers.TryGetValue(kind, out var handler))
        {
            return;
        }

        try
        {
            handler(key, payload);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "A broadcast of kind {Kind} could not be applied", kind);
        }
    }

    /// <summary>Clears every peer's cool-off (a test shares one silo across many tests, and one that broadcast before a mailbox existed must not mute the next).</summary>
    public void ForgetFailures()
    {
        foreach (var peer in _peers.Values)
        {
            Interlocked.Exchange(ref peer.CoolUntilTicks, 0);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var peer in _peers.Values)
        {
            peer.Queue.Writer.TryComplete();
        }
    }

    private PeerQueue StartPeer(IGrainFactory grains, string name)
    {
        var peer = new PeerQueue(name);
        _ = Task.Run(() => PumpAsync(grains, peer));
        return peer;
    }

    private async Task PumpAsync(IGrainFactory grains, PeerQueue peer)
    {
        await foreach (var (kind, key, payload) in peer.Queue.Reader.ReadAllAsync())
        {
            if (Environment.TickCount64 < Interlocked.Read(ref peer.CoolUntilTicks))
            {
                continue; // the peer failed a moment ago: its backlog is dropped, the clients re-sync
            }

            try
            {
                await grains.GetGrain<IReplicaMailboxGrain>(peer.Name).BroadcastAsync(kind, key, payload).WaitAsync(PeerTimeout);
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref peer.CoolUntilTicks, Environment.TickCount64 + (long)CoolOff.TotalMilliseconds);
                logger.LogDebug(ex, "Replica {Peer} did not take a broadcast of kind {Kind}; skipping it for {Seconds} s", peer.Name, kind, CoolOff.TotalSeconds);
            }
        }
    }
    /// <summary>The names of the other Active replicas (their mailbox keys).</summary>
    public IReadOnlyList<string> PeerNames() => Peers();

    private List<string> Peers()
    {
        var own = services.GetRequiredService<ILocalSiloDetails>().Name;
        return [.. services.GetRequiredService<IClusterMembershipService>().CurrentSnapshot.Members.Values
            .Where(m => m.Status == SiloStatus.Active && !string.Equals(m.Name, own, StringComparison.Ordinal))
            .Select(m => m.Name)];
    }
}