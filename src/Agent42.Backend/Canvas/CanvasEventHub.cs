using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>The hub's caps; the defaults are the <see cref="CanvasLimits"/> values, a test passes smaller ones.</summary>
public sealed record CanvasEventHubLimits(
    int PerCanvas = CanvasLimits.MaxSseSubscribersPerCanvas,
    int PerUser = CanvasLimits.MaxSseSubscribersPerUser,
    int QueueDepth = CanvasLimits.MaxSseQueueDepth);

/// <summary>Why a subscribe was refused (or that it was not).</summary>
public enum CanvasSubscribeStatus
{
    Ok,

    /// <summary><see cref="CanvasLimits.MaxSseSubscribersPerCanvas"/> reached for this canvas.</summary>
    CanvasLimit,

    /// <summary><see cref="CanvasLimits.MaxSseSubscribersPerUser"/> reached for this user.</summary>
    UserLimit,
}

/// <summary>The outcome of <see cref="CanvasEventHub.SubscribeAsync"/>. <see cref="Subscription"/> is set only when Ok; dispose it.</summary>
public sealed record CanvasSubscribeResult(CanvasSubscribeStatus Status, CanvasSubscription? Subscription = null)
{
    public bool Ok => Status == CanvasSubscribeStatus.Ok;
}

/// <summary>
/// In-process fan-out of canvas changes to live SSE subscribers (plan-canvas K9). The canvas service publishes AFTER the
/// grain write, carrying the grain's revision; the hub never invents one. Each replica has its own hub and a change is broadcast to the others (ADR 0178),
/// durable truth is the grain plus the blob, so a restart only costs the clients a resubscribe.
///
/// <para><b>Exactly once.</b> <see cref="SubscribeAsync"/> registers the subscriber FIRST, then takes the snapshot. An event
/// published in between is queued; the stream drops queued events whose Rev is at or below the snapshot's, so a change is in
/// the snapshot or in the stream, never both and never neither.</para>
///
/// <para><b>Bounded.</b> Each subscriber has a queue of <see cref="CanvasLimits.MaxSseQueueDepth"/>. A full queue never grows
/// and never blocks the writer: the subscriber is removed and its stream ends with a
/// <see cref="CanvasStreamItemKind.Resnapshot"/> item after the events already queued.</para>
/// </summary>
public sealed class CanvasEventHub
{
    private const string BroadcastKind = "canvas";
    private readonly ReplicaBroadcast? _broadcast;

    private readonly CanvasEventHubLimits _limits;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<CanvasSubscription>> _byCanvas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _byUser = new(StringComparer.Ordinal);

    /// <summary>With a <paramref name="broadcast"/>, a change published here also reaches the subscribers on the other replicas (ADR 0178).</summary>
    public CanvasEventHub(CanvasEventHubLimits? limits = null, ReplicaBroadcast? broadcast = null)
    {
        _limits = limits ?? new CanvasEventHubLimits();
        _broadcast = broadcast;
        broadcast?.Register(BroadcastKind, (key, payload) =>
        {
            if (JsonSerializer.Deserialize<CanvasEvent>(payload) is { } change)
            {
                PublishLocal(key, change);
            }
        });
    }

    /// <summary>Subscribers currently attached to one canvas.</summary>
    public int SubscriberCount(string canvasKey)
    {
        lock (_gate)
        {
            return _byCanvas.TryGetValue(canvasKey, out var list) ? list.Count : 0;
        }
    }

    /// <summary>Subscribers currently attached for one user, across canvases.</summary>
    public int SubscriberCountForUser(string userId)
    {
        lock (_gate)
        {
            return _byUser.GetValueOrDefault(userId);
        }
    }

    /// <summary>
    /// Attaches a subscriber and returns it with its snapshot. Refused (nothing attached) over the per-canvas or per-user cap.
    /// Cancelling <paramref name="cancellationToken"/> detaches the subscriber even if nobody reads the stream. A throwing
    /// <paramref name="snapshotProvider"/> detaches it and rethrows.
    /// </summary>
    public async Task<CanvasSubscribeResult> SubscribeAsync(
        string canvasKey,
        string userId,
        Func<CancellationToken, Task<CanvasSnapshot>> snapshotProvider,
        CancellationToken cancellationToken = default)
    {
        var subscription = new CanvasSubscription(this, canvasKey, userId, _limits.QueueDepth);
        var refusal = TryAttach(subscription);
        if (refusal != CanvasSubscribeStatus.Ok)
        {
            return new CanvasSubscribeResult(refusal);
        }

        try
        {
            subscription.BindCancellation(cancellationToken);
            subscription.Snapshot = await snapshotProvider(cancellationToken);
            return new CanvasSubscribeResult(CanvasSubscribeStatus.Ok, subscription);
        }
        catch
        {
            await subscription.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Delivers a change to every subscriber of the canvas. Never blocks and never throws for a slow subscriber: a full queue
    /// drops that subscriber. A <see cref="CanvasEventTypes.CanvasDeleted"/> event ends every stream after it.
    /// </summary>
    public void Publish(string canvasKey, CanvasEvent change)
    {
        PublishLocal(canvasKey, change);
        _broadcast?.Send(BroadcastKind, canvasKey, JsonSerializer.Serialize(change));
    }

    /// <summary>Delivers to this replica's subscribers only (a change that arrived from another replica must not go round again).</summary>
    internal void PublishLocal(string canvasKey, CanvasEvent change)
    {
        CanvasSubscription[] targets;
        lock (_gate)
        {
            targets = _byCanvas.TryGetValue(canvasKey, out var list) ? [.. list] : [];
        }

        var ending = change.Type == CanvasEventTypes.CanvasDeleted;
        foreach (var subscription in targets)
        {
            if (!subscription.TryEnqueue(change))
            {
                subscription.MarkOverflowed();
                Detach(subscription);
            }
            else if (ending)
            {
                Detach(subscription);
            }
        }
    }

    internal void Detach(CanvasSubscription subscription)
    {
        lock (_gate)
        {
            if (_byCanvas.TryGetValue(subscription.CanvasKey, out var list) && list.Remove(subscription))
            {
                if (list.Count == 0)
                {
                    _byCanvas.Remove(subscription.CanvasKey);
                }

                Release(subscription.UserId);
            }
        }

        subscription.CompleteQueue();
    }

    private CanvasSubscribeStatus TryAttach(CanvasSubscription subscription)
    {
        lock (_gate)
        {
            var onCanvas = _byCanvas.TryGetValue(subscription.CanvasKey, out var list) ? list.Count : 0;
            if (onCanvas >= _limits.PerCanvas)
            {
                return CanvasSubscribeStatus.CanvasLimit;
            }

            if (_byUser.GetValueOrDefault(subscription.UserId) >= _limits.PerUser)
            {
                return CanvasSubscribeStatus.UserLimit;
            }

            if (list is null)
            {
                _byCanvas[subscription.CanvasKey] = list = [];
            }

            list.Add(subscription);
            _byUser[subscription.UserId] = _byUser.GetValueOrDefault(subscription.UserId) + 1;
            return CanvasSubscribeStatus.Ok;
        }
    }

    private void Release(string userId)
    {
        var remaining = _byUser.GetValueOrDefault(userId) - 1;
        if (remaining <= 0)
        {
            _byUser.Remove(userId);
        }
        else
        {
            _byUser[userId] = remaining;
        }
    }
}

/// <summary>
/// One attached live-stream subscriber. Read <see cref="Snapshot"/> via <see cref="ReadAsync"/>; dispose (or cancel the token
/// given to <see cref="CanvasEventHub.SubscribeAsync"/>) to detach.
/// </summary>
public sealed class CanvasSubscription : IAsyncDisposable
{
    private readonly CanvasEventHub _hub;
    private readonly Channel<CanvasEvent> _queue;
    private CancellationTokenRegistration _cancellation;
    private volatile bool _overflowed;

    internal CanvasSubscription(CanvasEventHub hub, string canvasKey, string userId, int queueDepth)
    {
        _hub = hub;
        CanvasKey = canvasKey;
        UserId = userId;
        _queue = Channel.CreateBounded<CanvasEvent>(new BoundedChannelOptions(queueDepth)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    public string CanvasKey { get; }

    public string UserId { get; }

    /// <summary>The canvas as of the subscribe, set before the subscription is returned.</summary>
    public CanvasSnapshot Snapshot { get; internal set; } = new();

    /// <summary>True once the queue overflowed and the subscriber was dropped (the stream ends with a resnapshot item).</summary>
    public bool Overflowed => _overflowed;

    internal bool TryEnqueue(CanvasEvent change) => _queue.Writer.TryWrite(change);

    internal void MarkOverflowed() => _overflowed = true;

    internal void CompleteQueue() => _queue.Writer.TryComplete();

    internal void BindCancellation(CancellationToken cancellationToken)
        => _cancellation = cancellationToken.Register(static state => ((CanvasSubscription)state!).Detach(), this);

    /// <summary>
    /// The stream: the snapshot, then every queued or later event above its Rev in publish order, then (when the subscriber was
    /// dropped for being slow) one resnapshot item. Ends when the canvas is deleted or the subscriber is detached; cancelling
    /// <paramref name="cancellationToken"/> throws <see cref="OperationCanceledException"/> and detaches.
    /// </summary>
    public async IAsyncEnumerable<CanvasStreamItem> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        try
        {
            yield return new CanvasStreamItem(CanvasStreamItemKind.Snapshot, Snapshot);
            await foreach (var change in _queue.Reader.ReadAllAsync(cancellationToken))
            {
                if (change.Rev > Snapshot.Rev)
                {
                    yield return new CanvasStreamItem(CanvasStreamItemKind.Event, Event: change);
                }
            }

            if (_overflowed)
            {
                yield return new CanvasStreamItem(CanvasStreamItemKind.Resnapshot);
            }
        }
        finally
        {
            Detach();
        }
    }

    public ValueTask DisposeAsync()
    {
        Detach();
        return ValueTask.CompletedTask;
    }

    private void Detach()
    {
        _cancellation.Dispose();
        _hub.Detach(this);
    }
}
