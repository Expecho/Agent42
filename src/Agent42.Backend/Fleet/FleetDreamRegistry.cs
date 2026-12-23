using System.Collections.Concurrent;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// The dreams running (ADR 0176; plan step 12). Two layers: the dreams in THIS process (each value completes when its run has written its final
/// state and left the registry), and, when the host has a silo, a per-user claim in <see cref="IFleetDreamClaimGrain"/> that says "a dream of this
/// user runs on replica X". The claim is what makes "one dream per user" hold across replicas and across a move of the reminder's grain; the local
/// map is what <see cref="WhenIdleAsync"/> waits on. Shared by the lessons store (an entry stored as <c>running</c> that is running nowhere was
/// interrupted) and the dream runner (which registers and removes).
/// </summary>
internal sealed class FleetDreamRegistry(IGrainFactory? grains = null, string replicaId = "local", TimeSpan? claimFor = null, ILogger? logger = null)
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _running = new(StringComparer.Ordinal);

    // Longer than the dream's own timeout, so a live run never loses its claim, and short enough that a dead replica's claim ends soon.
    private readonly TimeSpan _claimFor = claimFor ?? TimeSpan.FromMinutes(5);

    private IFleetDreamClaimGrain? Claim(string userId) => grains?.GetGrain<IFleetDreamClaimGrain>(userId);

    /// <summary>Whether a dream of the user runs on any replica.</summary>
    public async Task<bool> IsRunningAsync(string userId)
        => _running.ContainsKey(userId)
            // A claim THIS replica holds for a dream that is not in its own map is the leftover of a restart (the same replica id), not a run.
            || (Claim(userId) is { } claim && await claim.OwnerAsync() is { } owner && !string.Equals(owner, replicaId, StringComparison.Ordinal));

    /// <summary>Registers the run; false when a dream of the user already runs here or on another replica.</summary>
    public async Task<bool> TryAddAsync(string userId, TaskCompletionSource run)
    {
        if (!_running.TryAdd(userId, run))
        {
            return false;
        }

        if (Claim(userId) is { } claim && !await TryClaimAsync(claim, userId))
        {
            _running.TryRemove(userId, out _);
            return false;
        }

        return true;
    }

    public async Task RemoveAsync(string userId)
    {
        _running.TryRemove(userId, out _);
        if (Claim(userId) is not { } claim)
        {
            return;
        }

        // Best effort: a release that fails must not replace the dream's result or leave its waiters hanging; the claim expires by itself.
        try
        {
            await claim.ReleaseAsync(replicaId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "A dream's claim could not be released; it expires by itself");
        }
    }

    public Task WhenIdleAsync(string userId) => _running.TryGetValue(userId, out var run) ? run.Task : Task.CompletedTask;

    private async Task<bool> TryClaimAsync(IFleetDreamClaimGrain claim, string userId)
    {
        try
        {
            return await claim.TryClaimAsync(replicaId, _claimFor);
        }
        catch
        {
            _running.TryRemove(userId, out _);
            throw;
        }
    }
}