using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// In-process sliding-window limiter for polls of a shared canvas, keyed by the share token's hash (CLAUDE.md rule 12: single
/// replica, so a process-local window is the whole truth). A sibling of <see cref="CanvasWriteLimiter"/>, not a reuse: that
/// one is keyed by author and tuned to writes. Callers key it only by a token that RESOLVED, so an attacker guessing tokens
/// cannot grow the dictionary; a key whose window emptied is dropped.
/// </summary>
public sealed class CanvasShareLimiter(TimeProvider? clock = null, int limit = CanvasLimits.MaxSharePollsPerMinutePerToken)
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _hits = new(StringComparer.Ordinal);

    /// <summary>Records one poll of <paramref name="tokenHash"/>; false when it is over the limit (a refused poll is not counted).</summary>
    public bool TryAcquire(string tokenHash)
    {
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            Sweep(now);
            if (!_hits.TryGetValue(tokenHash, out var queue))
            {
                _hits[tokenHash] = queue = new Queue<DateTimeOffset>();
            }

            if (queue.Count >= limit)
            {
                return false;
            }

            queue.Enqueue(now);
            return true;
        }
    }

    // Drops expired hits everywhere, and a key left with none, so a revoked token's entry does not linger.
    private void Sweep(DateTimeOffset now)
    {
        foreach (var key in _hits.Keys.ToList())
        {
            var queue = _hits[key];
            while (queue.Count > 0 && now - queue.Peek() >= Window)
            {
                queue.Dequeue();
            }

            if (queue.Count == 0)
            {
                _hits.Remove(key);
            }
        }
    }
}
