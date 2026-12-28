namespace Agent42.Backend;

/// <summary>
/// The rules of one client session's avatar (ADR 0184). Its hooks run asynchronously, so events arrive late, out of order, or not at
/// all: a state change older than the last applied one is dropped, subagents are counted however late they report, a waiting state
/// belongs to whoever asked (a subagent or the main loop), and a silent session settles and then leaves.
/// Not thread-safe: the hub calls it under its lock.
/// </summary>
internal sealed class OfficeSessionState
{
    /// <summary>A canvas agent's "working" settles after this long without a write (the page's own rule).</summary>
    public static readonly TimeSpan CanvasWorkingFor = TimeSpan.FromMinutes(3);

    /// <summary>How long a removed session is remembered, so a late event cannot bring it back.</summary>
    public static readonly TimeSpan TombstoneFor = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan ThinkingFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan WorkingFor = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan IdleFor = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan WaitingFor = TimeSpan.FromHours(2);

    private readonly HashSet<string> _children = new(StringComparer.Ordinal);
    private readonly HashSet<string> _stopped = new(StringComparer.Ordinal);
    private readonly HashSet<string> _waiting = new(StringComparer.Ordinal);
    private long _resetAt;

    /// <summary>The client time of the last applied state change.</summary>
    public long LastAt { get; private set; }

    /// <summary>Applies one event to what is shown, or returns null when it came too late to mean anything.</summary>
    public OfficeSignal? Apply(OfficeSignal? shown, OfficeSignal next)
    {
        var at = next.ClientAt ?? 0;
        var origin = next.Child ?? "";
        if (next.Event is OfficePresenceEvents.SubagentStart or OfficePresenceEvents.SubagentStop)
        {
            var asked = next.Event == OfficePresenceEvents.SubagentStop && _waiting.Remove(origin);
            Count(next.Event == OfficePresenceEvents.SubagentStart, origin, at);
            // A subagent that stopped is not waiting for anybody (a refused prompt sends no other event).
            var keep = asked && _waiting.Count == 0 ? next : shown ?? next;
            return keep with { Seq = next.Seq, Children = _children.Count };
        }

        if (at < LastAt)
        {
            return null;
        }

        LastAt = at;
        if (next.Event is OfficePresenceEvents.Prompt or OfficePresenceEvents.TurnEnd or OfficePresenceEvents.TurnFailed)
        {
            // A lost subagent_stop must not leave a "+N" behind for ever.
            _children.Clear();
            _stopped.Clear();
            _resetAt = at;
        }

        Waiting(next.Event, origin);
        var stillWaiting = _waiting.Count > 0 && next.Event != OfficePresenceEvents.Waiting;
        return stillWaiting && shown is not null
            ? shown with { Seq = next.Seq, Children = _children.Count }
            : next with { Children = _children.Count };
    }

    /// <summary>What the avatar shows at <paramref name="now"/> after silence since <paramref name="at"/>, or null when it has gone.</summary>
    public OfficeSignal? Expire(OfficeSignal shown, DateTimeOffset at, DateTimeOffset now, OfficeHubOptions options)
    {
        var silent = now - at;
        var settled = Settle(shown, at, silent, options.AlertFor);
        var gone = settled.State switch
        {
            OfficeStates.Done => silent > options.DoneFor,
            OfficeStates.Waiting => silent > WaitingFor,
            OfficeStates.Idle => now - (settled.Since ?? at) > IdleFor,
            _ => false,
        };

        return gone ? null : settled;
    }

    private OfficeSignal Settle(OfficeSignal shown, DateTimeOffset at, TimeSpan silent, TimeSpan alertFor)
    {
        TimeSpan? limit = shown.State switch
        {
            OfficeStates.Thinking => ThinkingFor,
            OfficeStates.Working => WorkingFor,
            OfficeStates.Alert => alertFor,
            _ => null,
        };
        if (limit is not { } after || silent <= after)
        {
            return shown;
        }

        _children.Clear();
        return shown with { State = OfficeStates.Idle, Station = OfficeStations.Desk, Label = null, Children = 0, Since = at + after };
    }

    private void Count(bool start, string child, long at)
    {
        if (!start)
        {
            _stopped.Add(child);
            _children.Remove(child);
        }
        else if (at >= _resetAt && !_stopped.Contains(child))
        {
            _children.Add(child);
        }
    }

    private void Waiting(string? presenceEvent, string origin)
    {
        switch (presenceEvent)
        {
            case OfficePresenceEvents.Waiting:
                _waiting.Add(origin);
                break;
            case OfficePresenceEvents.Prompt or OfficePresenceEvents.SessionStart or OfficePresenceEvents.SessionEnd:
                _waiting.Clear();
                break;
            case OfficePresenceEvents.ToolStart or OfficePresenceEvents.ToolEnd or OfficePresenceEvents.TurnEnd or OfficePresenceEvents.TurnFailed:
                _waiting.Remove(origin);
                break;
        }
    }
}
