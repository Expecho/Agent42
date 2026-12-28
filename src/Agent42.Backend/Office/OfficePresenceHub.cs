using System.Threading.Channels;

namespace Agent42.Backend;

/// <summary>
/// The in-process, per-user aggregator behind <c>/office/</c> (ADR 0173): the last state of every avatar, a monotonically
/// increasing seq per user, and bounded subscriber queues. Each replica has its own hub (signals are broadcast to the others, ADR 0178) and the state is
/// derived, never authoritative: a restart empties it and the snapshot rebuilds the roster from grains.
///
/// <para><b>Refcount rule.</b> A stored agent can work in two turns at once. The hub keeps the active turn ids per avatar; the
/// displayed state is the most recently updated active turn, and the avatar settles only when the set is empty.</para>
///
/// <para><b>Exactly once.</b> <see cref="Subscribe"/> registers first, then the caller takes <see cref="Snapshot"/>; seq is
/// assigned under the same lock as the state change, so a signal is in the snapshot (seq at or below it) or in the stream, never both.</para>
/// </summary>
public sealed class OfficePresenceHub : IOfficeActivity
{
    private const string BroadcastKind = "office";
    private readonly ReplicaBroadcast? _broadcast;

    private readonly OfficeTimelineRecorder? _timeline;
    private readonly OfficeHubOptions _options;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, UserState> _users = new(StringComparer.Ordinal);
    private int _globalSubscribers;

    /// <summary>With a <paramref name="broadcast"/>, a signal reported here is also reported to the other replicas' hubs (ADR 0178), so an avatar shows wherever its work runs.</summary>
    /// <remarks>With a <paramref name="timeline"/>, the changes reported here are kept; a change from another replica is kept there.</remarks>
    public OfficePresenceHub(
        OfficeHubOptions? options = null, TimeProvider? time = null, ReplicaBroadcast? broadcast = null, OfficeTimelineRecorder? timeline = null)
    {
        _timeline = timeline;
        _options = options ?? new OfficeHubOptions();
        _time = time ?? TimeProvider.System;
        _broadcast = broadcast;
        broadcast?.Register(BroadcastKind, (userId, payload) =>
        {
            if (System.Text.Json.JsonSerializer.Deserialize<OfficeSignal>(payload) is { } signal)
            {
                ReportLocal(userId, signal);
            }
        });
    }

    /// <summary>The caps and retention this hub runs with.</summary>
    public OfficeHubOptions Options => _options;

    /// <inheritdoc />
    public void Report(string userId, OfficeSignal signal)
    {
        if (string.IsNullOrEmpty(userId))
        {
            return;
        }

        if (ReportLocal(userId, signal) is { } change)
        {
            _timeline?.Observe(userId, change.Before, change.After);
        }

        _broadcast?.Send(BroadcastKind, userId, System.Text.Json.JsonSerializer.Serialize(signal));
    }

    /// <summary>Applies to this replica's state only (a signal that arrived from another replica must not go round again).</summary>
    /// <returns>What the avatar showed before and shows now, or null when the signal changed nothing.</returns>
    internal (OfficeSignal? Before, OfficeSignal After)? ReportLocal(string userId, OfficeSignal signal)
    {
        lock (_gate)
        {
            var user = UserFor(userId);
            var now = _time.GetUtcNow();
            Purge(user, now);
            var known = user.Avatars.TryGetValue(signal.AvatarId, out var entry);
            if (!known)
            {
                if (user.Avatars.Count >= _options.MaxAvatarsPerUser || ActorRefused(user, signal) || SessionRefused(user, signal))
                {
                    return null;
                }

                entry = new Entry(signal);
            }

            var before = known ? entry!.Shown : null;
            var stamped = signal with { Seq = user.Seq + 1 };
            var shown = signal.AvatarKind == OfficeAvatarKinds.Session ? entry!.Session.Apply(before, stamped) : Apply(entry!, stamped);
            if (shown is null)
            {
                return null; // A late event: it changes nothing and takes no seq.
            }

            user.Seq++;
            user.Avatars[signal.AvatarId] = entry!;
            entry!.Shown = shown with { Since = before?.State == shown.State ? before.Since : now };
            entry.At = now;
            Fan(user, entry.Shown);
            if (signal is { EndsGroup: true, Group: { } group })
            {
                foreach (var id in user.Avatars.Where(a => a.Value.Shown.Group == group).Select(a => a.Key).ToList())
                {
                    user.Avatars.Remove(id);
                }
            }

            return (before, entry.Shown);
        }
    }

    /// <summary>The user's avatars as the hub last saw them, and the seq a stream must resume after. Empty for an unknown user.</summary>
    public (long Seq, IReadOnlyList<OfficeSignal> Avatars) Snapshot(string userId)
    {
        lock (_gate)
        {
            if (!_users.TryGetValue(userId, out var user))
            {
                return (0, []);
            }

            Purge(user, _time.GetUtcNow());
            return (user.Seq, [.. user.Avatars.Values.Select(e => e.Shown)]);
        }
    }

    /// <summary>Attaches a subscriber, or returns null over the per-user or global cap. Dispose it to detach.</summary>
    public OfficeSubscription? Subscribe(string userId)
    {
        lock (_gate)
        {
            var user = UserFor(userId);
            if (user.Subscribers.Count >= _options.SubscribersPerUser || _globalSubscribers >= _options.SubscribersGlobal)
            {
                return null;
            }

            var subscription = new OfficeSubscription(this, userId, _options.QueueDepth);
            user.Subscribers.Add(subscription);
            _globalSubscribers++;
            return subscription;
        }
    }

    /// <summary>Subscribers attached for one user.</summary>
    public int SubscriberCount(string userId)
    {
        lock (_gate)
        {
            return _users.TryGetValue(userId, out var user) ? user.Subscribers.Count : 0;
        }
    }

    internal void Detach(OfficeSubscription subscription)
    {
        lock (_gate)
        {
            if (_users.TryGetValue(subscription.UserId, out var user) && user.Subscribers.Remove(subscription))
            {
                _globalSubscribers--;
            }
        }
    }

    private static OfficeSignal Apply(Entry entry, OfficeSignal stamped)
    {
        if (stamped.TurnId is not { } turn)
        {
            return stamped;
        }

        if (!stamped.TurnEnd)
        {
            entry.Turns[turn] = stamped;
            return stamped;
        }

        entry.Turns.Remove(turn);
        return entry.Turns.Count == 0 ? stamped : entry.Turns.Values.MaxBy(t => t.Seq)!;
    }

    private void Fan(UserState user, OfficeSignal shown)
    {
        foreach (var subscriber in user.Subscribers.ToList())
        {
            if (!subscriber.TryEnqueue(shown))
            {
                // A full queue never grows and never blocks the producer: the subscriber is dropped and its client resnapshots.
                subscriber.MarkOverflowed();
                user.Subscribers.Remove(subscriber);
                _globalSubscribers--;
            }
        }
    }

    private void Purge(UserState user, DateTimeOffset now)
    {
        foreach (var id in user.Gone.Where(g => now - g.Value.At > OfficeSessionState.TombstoneFor).Select(g => g.Key).ToList())
        {
            user.Gone.Remove(id);
        }

        foreach (var (id, entry) in user.Avatars.ToList())
        {
            var age = now - entry.At;
            if (entry.Shown.AvatarKind == OfficeAvatarKinds.Session)
            {
                PurgeSession(user, id, entry, now);
                continue;
            }

            if (entry.Shown is { AvatarKind: OfficeAvatarKinds.Canvas, State: OfficeStates.Working } && age > OfficeSessionState.CanvasWorkingFor)
            {
                // The page settles a silent canvas agent itself; without the same rule here a reload would show it working again.
                entry.Shown = entry.Shown with { State = OfficeStates.Idle, Station = OfficeStations.Desk, Label = null, Since = entry.At + OfficeSessionState.CanvasWorkingFor };
            }

            if (entry.Shown is { State: OfficeStates.Done, AvatarKind: OfficeAvatarKinds.Fleet } && age > _options.DoneFor)
            {
                user.Avatars.Remove(id);
            }
            else if (IsSettledVisitor(entry) && age > _options.AlertFor)
            {
                // A finished background run or a quiet channel is a visitor, not staff: it goes when its outcome has been on show as
                // long as an alert is.
                user.Avatars.Remove(id);
            }
            else if (entry.Shown.AvatarKind == OfficeAvatarKinds.CanvasActor && ActorExpired(entry.Shown, age))
            {
                // A sub-actor is a label, not staff: retired (Done) it fades like a finished fleet avatar, and silent it goes. An open
                // question keeps it until the question timer sends it back to idle, after which the idle clock runs.
                user.Avatars.Remove(id);
            }
            else if (entry.Shown.State == OfficeStates.Alert && age > _options.AlertFor && entry.Turns.Count == 0)
            {
                // Since the alert ran out, not since this (lazy) purge noticed it.
                entry.Shown = entry.Shown with { State = OfficeStates.Idle, Station = OfficeStations.Desk, Label = null, Since = entry.At + _options.AlertFor };
            }
        }
    }

    private void PurgeSession(UserState user, string id, Entry entry, DateTimeOffset now)
    {
        var expired = entry.Session.Expire(entry.Shown, entry.At, now, _options);
        if (expired is not null)
        {
            entry.Shown = expired;
            return;
        }

        user.Avatars.Remove(id);
        user.Gone[id] = (now, entry.Session.LastAt);
    }

    /// <summary>
    /// A new session is refused presence without a parent, over the per-key cap, when it arrives already ended, or when it is older than
    /// the last event of the session that was removed under this id (a late async hook must not bring a finished session back).
    /// </summary>
    private bool SessionRefused(UserState user, OfficeSignal signal)
    {
        if (signal.AvatarKind != OfficeAvatarKinds.Session)
        {
            return false;
        }

        if (user.Gone.TryGetValue(signal.AvatarId, out var gone) && (signal.ClientAt ?? 0) <= gone.ClientAt)
        {
            return true;
        }

        if (signal.Event == OfficePresenceEvents.SessionEnd)
        {
            // Nothing to show, but remember it: an earlier event may still be on its way.
            user.Gone[signal.AvatarId] = (_time.GetUtcNow(), signal.ClientAt ?? 0);
            return true;
        }

        return signal.Parent is null
            || user.Avatars.Values.Count(e => e.Shown.AvatarKind == OfficeAvatarKinds.Session && e.Shown.Parent == signal.Parent) >= _options.MaxSessionsPerAgent;
    }

    private static bool IsSettledVisitor(Entry entry)
        => entry.Shown is { AvatarKind: OfficeAvatarKinds.Background or OfficeAvatarKinds.Channel, State: OfficeStates.Idle or OfficeStates.Alert }
            && (entry.Shown.AvatarKind == OfficeAvatarKinds.Background || entry.Turns.Count == 0);

    private bool ActorExpired(OfficeSignal shown, TimeSpan age)
        => shown.State == OfficeStates.Done ? age > _options.DoneFor : shown.State != OfficeStates.Waiting && age > _options.ActorIdleFor;

    /// <summary>
    /// A NEW sub-actor is refused presence without a parent, when it arrives already retired (a retire for an actor that is not shown), or
    /// when its parent already has the cap in avatars not yet purged (the write that produced it is never refused: only its avatar is
    /// withheld). Existing actors keep updating.
    /// </summary>
    private bool ActorRefused(UserState user, OfficeSignal signal)
        => signal.AvatarKind == OfficeAvatarKinds.CanvasActor
            && (signal.Parent is null
                || signal.State == OfficeStates.Done
                || user.Avatars.Values.Count(e => e.Shown.AvatarKind == OfficeAvatarKinds.CanvasActor && e.Shown.Parent == signal.Parent) >= _options.MaxActorsPerAgent);

    private UserState UserFor(string userId)
    {
        if (!_users.TryGetValue(userId, out var user))
        {
            _users[userId] = user = new UserState();
        }

        return user;
    }

    private sealed class UserState
    {
        public long Seq { get; set; }

        public Dictionary<string, Entry> Avatars { get; } = new(StringComparer.Ordinal);

        public List<OfficeSubscription> Subscribers { get; } = [];

        /// <summary>Sessions removed or ended lately: when, and the client time of their last event.</summary>
        public Dictionary<string, (DateTimeOffset At, long ClientAt)> Gone { get; } = new(StringComparer.Ordinal);
    }

    private sealed class Entry(OfficeSignal first)
    {
        public OfficeSignal Shown { get; set; } = first;

        public DateTimeOffset At { get; set; }

        public Dictionary<string, OfficeSignal> Turns { get; } = new(StringComparer.Ordinal);

        public OfficeSessionState Session { get; } = new();
    }
}

/// <summary>One live viewer's bounded queue. A full queue detaches it (<see cref="Overflowed"/>), and the client reconnects for a fresh snapshot.</summary>
public sealed class OfficeSubscription : IDisposable
{
    private readonly OfficePresenceHub _hub;
    private readonly Channel<OfficeSignal> _channel;

    internal OfficeSubscription(OfficePresenceHub hub, string userId, int depth)
    {
        _hub = hub;
        UserId = userId;
        _channel = Channel.CreateBounded<OfficeSignal>(new BoundedChannelOptions(depth)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
    }

    public string UserId { get; }

    /// <summary>True when the hub dropped this subscriber because its queue filled.</summary>
    public bool Overflowed { get; private set; }

    public ChannelReader<OfficeSignal> Reader => _channel.Reader;

    internal bool TryEnqueue(OfficeSignal signal) => _channel.Writer.TryWrite(signal);

    internal void MarkOverflowed()
    {
        Overflowed = true;
        _channel.Writer.TryComplete();
    }

    public void Dispose()
    {
        _hub.Detach(this);
        _channel.Writer.TryComplete();
    }
}
