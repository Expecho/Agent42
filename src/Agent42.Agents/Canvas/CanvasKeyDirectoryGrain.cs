using Orleans.Runtime;

namespace Agent42.Agents;

/// <summary>The owner a canvas key hash resolves to. Crosses the grain boundary, so explicit member ids.</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.CanvasKeyOwner")]
public sealed record CanvasKeyOwner(
    [property: Id(0)] string UserId,
    [property: Id(1)] string AgentId);

[GenerateSerializer]
[Alias("Agent42.Agents.CanvasKeyDirectoryState")]
public sealed class CanvasKeyDirectoryState
{
    // Null until a hash is registered; ResolveAsync keys "registered" off both being present.
    [Id(0)]
    public string? UserId { get; set; }

    [Id(1)]
    public string? AgentId { get; set; }
}

/// <summary>
/// Global canvas key-hash to owner directory, grain key = the hash. Its OWN grain type, never
/// <see cref="IAgentKeyDirectoryGrain"/>: each credential namespace gets a directory of its own, so a
/// stored-agent key can never resolve here and a canvas key can never resolve there. The
/// <see cref="ICanvasAgentRegistryGrain"/> keeps it in sync on every key change (K1 order).
/// </summary>
[Alias("Agent42.Agents.ICanvasKeyDirectoryGrain")]
public interface ICanvasKeyDirectoryGrain : IGrainWithStringKey
{
    /// <summary>Points this hash at the agent.</summary>
    [Alias("RegisterAsync")]
    Task RegisterAsync(string userId, string agentId);

    /// <summary>The owner this hash points at, or null (fail closed).</summary>
    [Alias("ResolveAsync")]
    Task<CanvasKeyOwner?> ResolveAsync();

    /// <summary>Removes the registration so the hash stops resolving.</summary>
    [Alias("DeregisterAsync")]
    Task DeregisterAsync();
}

/// <summary>See <see cref="ICanvasKeyDirectoryGrain"/>. Shared <c>agent-state</c> provider, state name "canvas-key-directory".</summary>
public sealed class CanvasKeyDirectoryGrain(
    [PersistentState("canvas-key-directory", AgentGrain.StorageProviderName)] IPersistentState<CanvasKeyDirectoryState> state)
    : Grain, ICanvasKeyDirectoryGrain
{
    public async Task RegisterAsync(string userId, string agentId)
    {
        state.State.UserId = userId;
        state.State.AgentId = agentId;
        await state.WriteStateAsync();
    }

    public Task<CanvasKeyOwner?> ResolveAsync()
        => Task.FromResult(
            state.State is { UserId: { Length: > 0 } userId, AgentId: { Length: > 0 } agentId }
                ? new CanvasKeyOwner(userId, agentId)
                : null);

    public async Task DeregisterAsync()
    {
        state.State.UserId = null;
        state.State.AgentId = null;
        await state.ClearStateAsync();
    }
}
