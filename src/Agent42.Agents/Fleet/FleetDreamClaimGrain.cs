using Orleans.Runtime;

namespace Agent42.Agents;

/// <summary>
/// "A dream of this user is running somewhere" (ADR 0176, plan step 12), keyed by user id. The in-process registry of running dreams answers
/// only for its own replica; this claim is the cluster-wide guard, so two replicas (a manual click on one, the reminder tick on another, or
/// a grain that moved) cannot both start one. The claim carries a TTL (the dream's own timeout plus slack) because a replica that dies
/// mid-dream never releases it.
/// </summary>
[Alias("Agent42.Agents.IFleetDreamClaimGrain")]
public interface IFleetDreamClaimGrain : IGrainWithStringKey
{
    /// <summary>Takes the claim unless a live one is held by another replica. Re-taking one's own claim succeeds (a retry).</summary>
    [Alias("TryClaimAsync")]
    Task<bool> TryClaimAsync(string replicaId, TimeSpan ttl);

    /// <summary>Releases the claim, only when <paramref name="replicaId"/> holds it.</summary>
    [Alias("ReleaseAsync")]
    Task ReleaseAsync(string replicaId);

    /// <summary>The replica holding a live claim, or null.</summary>
    [Alias("OwnerAsync")]
    Task<string?> OwnerAsync();
}

/// <summary>The claim, persisted so a move of the grain to another silo does not forget a dream that still runs.</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.FleetDreamClaimState")]
public sealed class FleetDreamClaimState
{
    [Id(0)] public string? OwnerReplicaId { get; set; }

    [Id(1)] public DateTimeOffset ExpiresUtc { get; set; }
}

public sealed class FleetDreamClaimGrain(
    [PersistentState("dream-claim", AgentGrain.StorageProviderName)] IPersistentState<FleetDreamClaimState> state,
    TimeProvider? timeProvider = null) : Grain, IFleetDreamClaimGrain
{
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;

    public async Task<bool> TryClaimAsync(string replicaId, TimeSpan ttl)
    {
        if (LiveOwner() is { } owner && !string.Equals(owner, replicaId, StringComparison.Ordinal))
        {
            return false;
        }

        state.State.OwnerReplicaId = replicaId;
        state.State.ExpiresUtc = time.GetUtcNow() + ttl;
        await state.WriteStateAsync();
        return true;
    }

    public async Task ReleaseAsync(string replicaId)
    {
        if (string.Equals(state.State.OwnerReplicaId, replicaId, StringComparison.Ordinal))
        {
            state.State.OwnerReplicaId = null;
            state.State.ExpiresUtc = default;
            await state.WriteStateAsync();
        }
    }

    public Task<string?> OwnerAsync() => Task.FromResult(LiveOwner());

    private string? LiveOwner()
        => state.State.OwnerReplicaId is { Length: > 0 } owner && state.State.ExpiresUtc > time.GetUtcNow() ? owner : null;
}
