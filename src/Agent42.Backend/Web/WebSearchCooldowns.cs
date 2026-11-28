using System.Collections.Concurrent;

namespace Agent42.Backend;

/// <summary>A provider currently benched, for the chain and for config health.</summary>
public sealed record BenchedProvider(string Name, WebSearchFailureKind Kind, DateTimeOffset Until);

/// <summary>
/// In-memory, per-process record of which keyed providers are benched and until when (ADR 0155). Single replica is
/// load-bearing (CLAUDE.md rule 12), so a restart relearns it. Takes a <see cref="TimeProvider"/> so tests control time.
/// </summary>
public sealed class WebSearchCooldowns(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, BenchedProvider> _benched = new(StringComparer.OrdinalIgnoreCase);

    public void Bench(string name, WebSearchFailureKind kind, TimeSpan? retryAfter = null)
    {
        // Per-user keys make the key space open-ended (ADR 0157): drop what has expired before adding, so the map is
        // bounded by what is currently benched (at most a cooldown's worth), not by every key ever saved.
        var now = _time.GetUtcNow();
        foreach (var expired in _benched.Where(e => e.Value.Until <= now))
        {
            _benched.TryRemove(expired);
        }

        _benched[name] = new BenchedProvider(name, kind, now + WebSearchOptions.CooldownFor(kind, retryAfter));
    }

    /// <summary>The bench entry while it is still in force; an expired one is removed and reported as not benched.</summary>
    public bool TryGetBenched(string name, out BenchedProvider benched)
    {
        if (_benched.TryGetValue(name, out var entry))
        {
            if (entry.Until > _time.GetUtcNow())
            {
                benched = entry;
                return true;
            }

            _benched.TryRemove(new KeyValuePair<string, BenchedProvider>(name, entry));
        }

        benched = null!;
        return false;
    }

    public IReadOnlyList<BenchedProvider> Snapshot()
    {
        var now = _time.GetUtcNow();
        // A per-user entry (name|hash, ADR 0157) is never listed: the hash must not reach health, logs or the UI.
        return [.. _benched.Values.Where(b => b.Until > now && !b.Name.Contains('|')).OrderBy(b => b.Name, StringComparer.Ordinal)];
    }
}
