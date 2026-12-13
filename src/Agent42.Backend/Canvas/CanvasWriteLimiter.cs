using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// In-process sliding-window limiter for canvas writes, keyed by author id (CLAUDE.md rule 12: single replica, so a process-local
/// window is the whole truth). Every attempt counts, accepted or not, so a loop hammering a refusal is stopped too.
/// </summary>
public sealed class CanvasWriteLimiter(TimeProvider? clock = null, int limit = CanvasLimits.MaxWritesPerMinutePerKey, TimeSpan? window = null)
{
    private readonly TimeSpan _window = window ?? TimeSpan.FromMinutes(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _hits = new(StringComparer.Ordinal);

    /// <summary>Records one write attempt by <paramref name="authorId"/>; false when it is over the limit (and is not counted twice).</summary>
    public bool TryAcquire(string authorId)
    {
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            if (!_hits.TryGetValue(authorId, out var queue))
            {
                _hits[authorId] = queue = new Queue<DateTimeOffset>();
            }

            while (queue.Count > 0 && now - queue.Peek() >= _window)
            {
                queue.Dequeue();
            }

            if (queue.Count >= limit)
            {
                return false;
            }

            queue.Enqueue(now);
            return true;
        }
    }
}
