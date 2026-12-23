using Orleans.Runtime;

namespace Agent42.Agents;

/// <summary>
/// An exclusive, expiring claim on a NAME, cluster-wide (ADR 0177, plan step 15): "this token was already accepted", "this refresh is
/// running", "this user's eval run is in flight", "a background-run slot is taken". Keyed by the name (a hash for anything user-supplied).
/// In memory on purpose: every use is a guard whose worst case after a silo's death is what it was before it existed (a replay accepted once
/// after a restart, a second refresh), and the TTL bounds a holder that never releases.
/// </summary>
[Alias("Agent42.Agents.IClusterLeaseGrain")]
public interface IClusterLeaseGrain : IGrainWithStringKey
{
    /// <summary>Takes the lease unless another holder has a live one. The same holder taking it again succeeds (a retry) and extends it.</summary>
    [Alias("TryAcquireAsync")]
    Task<bool> TryAcquireAsync(string holder, TimeSpan ttl);

    /// <summary>Releases the lease, only when <paramref name="holder"/> holds it.</summary>
    [Alias("ReleaseAsync")]
    Task ReleaseAsync(string holder);

    /// <summary>Whether someone holds a live lease.</summary>
    [Alias("IsHeldAsync")]
    Task<bool> IsHeldAsync();

    /// <summary>"Seen once": takes the name for <paramref name="ttl"/> and refuses EVERY caller, the first one included, while it is live. What a replay guard needs.</summary>
    [Alias("TryClaimOnceAsync")]
    Task<bool> TryClaimOnceAsync(TimeSpan ttl);

    /// <summary>Gives a once-claim back, whoever took it.</summary>
    [Alias("ClearAsync")]
    Task ClearAsync();
}

public sealed class ClusterLeaseGrain(TimeProvider? timeProvider = null) : Grain, IClusterLeaseGrain
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private string? _holder;
    private DateTimeOffset _expires;

    public Task<bool> TryAcquireAsync(string holder, TimeSpan ttl)
    {
        if (Live() is { } current && !string.Equals(current, holder, StringComparison.Ordinal))
        {
            return Task.FromResult(false);
        }

        _holder = holder;
        _expires = _time.GetUtcNow() + ttl;
        // Stay in memory for as long as the lease can be live, so an idle deactivation does not forget it.
        DelayDeactivation(ttl + TimeSpan.FromMinutes(1));
        return Task.FromResult(true);
    }

    public Task ReleaseAsync(string holder)
    {
        if (string.Equals(_holder, holder, StringComparison.Ordinal))
        {
            _holder = null;
            DeactivateOnIdle();
        }

        return Task.CompletedTask;
    }

    public Task<bool> IsHeldAsync() => Task.FromResult(Live() is not null);

    public Task<bool> TryClaimOnceAsync(TimeSpan ttl)
        => Live() is not null ? Task.FromResult(false) : TryAcquireAsync("once", ttl);

    public Task ClearAsync()
    {
        _holder = null;
        DeactivateOnIdle();
        return Task.CompletedTask;
    }

    private string? Live() => _holder is not null && _expires > _time.GetUtcNow() ? _holder : null;
}

/// <summary>
/// A sliding-window counter on a NAME, cluster-wide (ADR 0177): at most <c>max</c> events in any <c>window</c>. What the plain-name email
/// limiter needs, so the cap does not multiply by the replica count.
/// </summary>
[Alias("Agent42.Agents.IClusterWindowGrain")]
public interface IClusterWindowGrain : IGrainWithStringKey
{
    /// <summary>Counts one event: true while under <paramref name="max"/> inside <paramref name="window"/>.</summary>
    [Alias("TryAcquireAsync")]
    Task<bool> TryAcquireAsync(int max, TimeSpan window);
}

public sealed class ClusterWindowGrain(TimeProvider? timeProvider = null) : Grain, IClusterWindowGrain
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Queue<DateTimeOffset> _hits = new();

    public Task<bool> TryAcquireAsync(int max, TimeSpan window)
    {
        var now = _time.GetUtcNow();
        while (_hits.Count > 0 && _hits.Peek() <= now - window)
        {
            _hits.Dequeue();
        }

        DelayDeactivation(window + TimeSpan.FromMinutes(1));
        if (_hits.Count >= max)
        {
            return Task.FromResult(false);
        }

        _hits.Enqueue(now);
        return Task.FromResult(true);
    }
}
