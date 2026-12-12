using Orleans.Runtime;

namespace Agent42.Agents;

/// <summary>
/// A named canvas agent: an identity with one API key and an access list. Only the key's HASH is stored. A class
/// with trailing <c>[Id(n)]</c> and defaults; both booleans default to false (Cosmos omits defaults, so a
/// default-true bool would flip on reload).
/// </summary>
[GenerateSerializer]
[Alias("Agent42.Agents.CanvasAgent")]
public sealed class CanvasAgent
{
    [Id(0)]
    public string Id { get; set; } = "";

    [Id(1)]
    public string Name { get; set; } = "";

    [Id(2)]
    public string KeyHash { get; set; } = "";

    /// <summary>True means every canvas of the owner; <see cref="CanvasIds"/> is then empty.</summary>
    [Id(3)]
    public bool AllCanvases { get; set; }

    [Id(4)]
    public List<string> CanvasIds { get; set; } = [];

    /// <summary>May the agent create canvases (the <c>canvas_create</c> tool).</summary>
    [Id(5)]
    public bool CanCreate { get; set; }

    [Id(6)]
    public DateTimeOffset Created { get; set; }

    /// <summary>True when this agent may write to the canvas.</summary>
    public bool CanAccess(string canvasId) => AllCanvases || CanvasIds.Contains(canvasId);
}

/// <summary>What the owner chooses for an agent (never the key or the id).</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.CanvasAgentSpec")]
public sealed class CanvasAgentSpec
{
    [Id(0)]
    public string Name { get; set; } = "";

    [Id(1)]
    public bool AllCanvases { get; set; }

    [Id(2)]
    public List<string> CanvasIds { get; set; } = [];

    [Id(3)]
    public bool CanCreate { get; set; }
}

/// <summary>The outcome of a mint, update or regenerate. <see cref="RawKey"/> is set exactly once, on mint and regenerate.</summary>
[GenerateSerializer]
[Alias("Agent42.Agents.CanvasAgentSaveResult")]
public sealed class CanvasAgentSaveResult
{
    [Id(0)]
    public CanvasAgent? Agent { get; set; }

    [Id(1)]
    public string? RawKey { get; set; }

    /// <summary>A refusal message; null on success. Nothing changed when set.</summary>
    [Id(2)]
    public string? Error { get; set; }
}

[GenerateSerializer]
[Alias("Agent42.Agents.CanvasAgentRegistryState")]
public sealed class CanvasAgentRegistryState
{
    /// <summary>A <see cref="List{T}"/>, never an <c>IReadOnlyList</c>.</summary>
    [Id(0)]
    public List<CanvasAgent> Agents { get; set; } = [];
}

/// <summary>
/// A user's canvas agents, keyed by user id. Owns the key lifecycle and keeps <see cref="ICanvasKeyDirectoryGrain"/>
/// in sync in the order the stored-agent registry proves (ADR 0022): register after the write on mint, deregister
/// the OLD hash first on regenerate, write first and deregister second on delete.
/// </summary>
[Alias("Agent42.Agents.ICanvasAgentRegistryGrain")]
public interface ICanvasAgentRegistryGrain : IGrainWithStringKey
{
    /// <summary>The user's agents, oldest first.</summary>
    [Alias("ListAsync")]
    Task<IReadOnlyList<CanvasAgent>> ListAsync();

    /// <summary>One agent, or null (the resolve-by-id the key gate does after the directory lookup).</summary>
    [Alias("GetAsync")]
    Task<CanvasAgent?> GetAsync(string agentId);

    /// <summary>Creates an agent and its key. The raw key is returned once; only its hash is kept.</summary>
    [Alias("MintAsync")]
    Task<CanvasAgentSaveResult> MintAsync(CanvasAgentSpec spec);

    /// <summary>Changes name and access. Never touches the key.</summary>
    [Alias("UpdateAsync")]
    Task<CanvasAgentSaveResult> UpdateAsync(string agentId, CanvasAgentSpec spec);

    /// <summary>Replaces the key. The old one stops resolving first.</summary>
    [Alias("RegenerateKeyAsync")]
    Task<CanvasAgentSaveResult> RegenerateKeyAsync(string agentId);

    /// <summary>Deletes the agent and revokes its key. Idempotent.</summary>
    [Alias("DeleteAsync")]
    Task DeleteAsync(string agentId);
}

/// <summary>See <see cref="ICanvasAgentRegistryGrain"/>. Shared <c>agent-state</c> provider, state name "canvas-agents".</summary>
public sealed class CanvasAgentRegistryGrain(
    [PersistentState("canvas-agents", AgentGrain.StorageProviderName)] IPersistentState<CanvasAgentRegistryState> state)
    : Grain, ICanvasAgentRegistryGrain
{
    /// <summary>Agent name length, in characters.</summary>
    public const int MaxNameLength = 60;

    public Task<IReadOnlyList<CanvasAgent>> ListAsync() => Task.FromResult<IReadOnlyList<CanvasAgent>>([.. state.State.Agents]);

    public Task<CanvasAgent?> GetAsync(string agentId) => Task.FromResult(state.State.Agents.Find(a => a.Id == agentId));

    public async Task<CanvasAgentSaveResult> MintAsync(CanvasAgentSpec spec)
    {
        if (Validate(spec) is { } error)
        {
            return new CanvasAgentSaveResult { Error = error };
        }

        if (state.State.Agents.Count >= CanvasLimits.MaxAgentsPerUser)
        {
            return new CanvasAgentSaveResult { Error = $"A user may hold at most {CanvasLimits.MaxAgentsPerUser} canvas agents." };
        }

        // Create order: write the registry (carrying the new hash) FIRST, THEN register the hash. A crash between
        // leaves an agent whose key is simply unusable (regenerate), never a live key for a stranger.
        var (raw, hash) = ApiKey.Generate(ApiKey.CanvasPrefix);
        var agent = new CanvasAgent { Id = Guid.NewGuid().ToString("N"), KeyHash = hash, Created = DateTimeOffset.UtcNow };
        Apply(agent, spec);
        state.State.Agents.Add(agent);
        await state.WriteStateAsync();

        await Directory(hash).RegisterAsync(this.GetPrimaryKeyString(), agent.Id);
        return new CanvasAgentSaveResult { Agent = agent, RawKey = raw };
    }

    public async Task<CanvasAgentSaveResult> UpdateAsync(string agentId, CanvasAgentSpec spec)
    {
        var agent = state.State.Agents.Find(a => a.Id == agentId);
        if (agent is null)
        {
            return new CanvasAgentSaveResult { Error = "Unknown canvas agent." };
        }

        if (Validate(spec) is { } error)
        {
            return new CanvasAgentSaveResult { Error = error };
        }

        Apply(agent, spec);
        await state.WriteStateAsync();
        return new CanvasAgentSaveResult { Agent = agent };
    }

    public async Task<CanvasAgentSaveResult> RegenerateKeyAsync(string agentId)
    {
        var agent = state.State.Agents.Find(a => a.Id == agentId);
        if (agent is null)
        {
            return new CanvasAgentSaveResult { Error = "Unknown canvas agent." };
        }

        // Regenerate order, the OPPOSITE of create/delete on purpose: deregister the OLD hash FIRST, then write
        // the new hash, then register it. Any crash leaves the old key DEAD (a brief window where neither
        // resolves), never a permanently-live revoked key.
        if (agent.KeyHash.Length > 0)
        {
            await Directory(agent.KeyHash).DeregisterAsync();
        }

        var (raw, hash) = ApiKey.Generate(ApiKey.CanvasPrefix);
        agent.KeyHash = hash;
        await state.WriteStateAsync();

        await Directory(hash).RegisterAsync(this.GetPrimaryKeyString(), agent.Id);
        return new CanvasAgentSaveResult { Agent = agent, RawKey = raw };
    }

    public async Task DeleteAsync(string agentId)
    {
        var agent = state.State.Agents.Find(a => a.Id == agentId);
        if (agent is null)
        {
            return;
        }

        // Delete order: remove from the registry (write) FIRST, THEN deregister the hash. A mid-failure leaves at
        // worst an orphan directory entry, and the key gate re-checks the agent exists after resolving, so a
        // resolved-but-deleted agent still fails closed.
        state.State.Agents.Remove(agent);
        await state.WriteStateAsync();

        if (agent.KeyHash.Length > 0)
        {
            await Directory(agent.KeyHash).DeregisterAsync();
        }
    }

    private static string? Validate(CanvasAgentSpec spec)
    {
        var name = spec.Name.Trim();
        return name.Length == 0 ? "An agent needs a name."
            : name.Length > MaxNameLength ? $"The name may be at most {MaxNameLength} characters."
            : null;
    }

    // The grain is the authority on shape: trim the name, drop blank and duplicate ids, and clear the id list when
    // the agent has access to everything.
    private static void Apply(CanvasAgent agent, CanvasAgentSpec spec)
    {
        agent.Name = spec.Name.Trim();
        agent.AllCanvases = spec.AllCanvases;
        agent.CanvasIds = spec.AllCanvases
            ? []
            : [.. spec.CanvasIds.Select(id => id.Trim()).Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).Take(CanvasLimits.MaxCanvasesPerUser)];
        agent.CanCreate = spec.CanCreate;
    }

    private ICanvasKeyDirectoryGrain Directory(string hash) => GrainFactory.GetGrain<ICanvasKeyDirectoryGrain>(hash);
}
