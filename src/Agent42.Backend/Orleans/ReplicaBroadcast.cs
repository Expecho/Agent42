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
/// <para><b>Best effort, in order per sender.</b> A single consumer sends one message at a time (all peers in parallel, each bounded by a timeout), so
/// one replica's changes reach a peer in the order it made them. A full queue drops the new message; a peer that does not answer is skipped. Peers are
/// the other <c>Active</c> silos of the membership table; with no silo (DevHost without Orleans clustering, a unit test) there are none and a send is a no-op.</para>
/// </summary>
public sealed class ReplicaBroadcast(IServiceProvider services, ILogger<ReplicaBroadcast> logger) : IReplicaBroadcastSink, IDisposable
{
    private static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(5);
    private const int QueueDepth = 4096;

    private readonly ConcurrentDictionary<string, Action<string, string>> _handlers = new(StringComparer.Ordinal);
    private readonly Channel<(string Kind, string Key, string Payload)> _queue =
        Channel.CreateBounded<(string, string, string)>(new BoundedChannelOptions(QueueDepth) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private int _started;

    /// <summary>Registers what a received change of <paramref name="kind"/> does locally (a hub''s local publish).</summary>
    public void Register(string kind, Action<string, string> handler) => _handlers[kind] = handler;

    /// <summary>Queues a change for the other replicas. Never blocks, never throws.</summary>
    public void Send(string kind, string key, string payload)
    {
        if (services.GetService<IGrainFactory>() is null || services.GetService<IClusterMembershipService>() is null)
        {
            return;
        }

        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            _ = Task.Run(PumpAsync);
        }

        _queue.Writer.TryWrite((kind, key, payload));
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

    public void Dispose() => _queue.Writer.TryComplete();

    private async Task PumpAsync()
    {
        await foreach (var (kind, key, payload) in _queue.Reader.ReadAllAsync())
        {
            try
            {
                var peers = Peers();
                var grains = services.GetRequiredService<IGrainFactory>();
                await Task.WhenAll(peers.Select(peer => DeliverAsync(grains, peer, kind, key, payload)));
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "A broadcast of kind {Kind} was not sent", kind);
            }
        }
    }

    private async Task DeliverAsync(IGrainFactory grains, string peer, string kind, string key, string payload)
    {
        try
        {
            await grains.GetGrain<IReplicaMailboxGrain>(peer).BroadcastAsync(kind, key, payload).WaitAsync(PeerTimeout);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Replica {Peer} did not take a broadcast of kind {Kind}", peer, kind);
        }
    }

    private List<string> Peers()
    {
        var own = services.GetRequiredService<ILocalSiloDetails>().Name;
        return [.. services.GetRequiredService<IClusterMembershipService>().CurrentSnapshot.Members.Values
            .Where(m => m.Status == SiloStatus.Active && !string.Equals(m.Name, own, StringComparison.Ordinal))
            .Select(m => m.Name)];
    }
}