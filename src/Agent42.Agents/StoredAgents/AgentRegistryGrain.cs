using Orleans.Runtime;

namespace Agent42.Agents;

[GenerateSerializer]
[Alias("Agent42.Agents.AgentRegistryState")]
public sealed class AgentRegistryState
{
    [Id(0)]
    public List<AgentDefinition> Agents { get; set; } = [];

    /// <summary>
    /// True once the research agent has been seeded for this user (ADR 0082). Set in the SAME write as the
    /// insert, so a crash can never seed twice, and never cleared: a user who deletes the research agent does
    /// not get it back. Trailing and defaulted, so every existing registry reads false and is seeded once.
    /// </summary>
    [Id(1)]
    public bool ResearchAgentSeeded { get; set; }

    /// <summary>
    /// Eval cases per agent id (ADR 0172). Trailing and defaulted, so every existing registry reads an empty
    /// dictionary with no migration. It may read back <c>null</c> on the Cosmos JSON path when the document lacks it,
    /// so every use goes through <c>AgentRegistryGrain.Cases</c>. Dropped with the agent, in the same write.
    /// </summary>
    [Id(2)]
    public Dictionary<string, List<EvalCase>> EvalCases { get; set; } = new();
}

/// <summary>
/// Per-user registry of stored agent personas. Rides the shared "agent-state" storage
/// provider (Orleans partitions by grain type, so no dedicated Cosmos container is
/// needed — see ADR 0001 and the pre-declared-containers gotcha).
/// </summary>
public sealed class AgentRegistryGrain : Grain, IAgentRegistryGrain
{
    private readonly IPersistentState<AgentRegistryState> _state;

    public AgentRegistryGrain(
        [PersistentState("agents", AgentGrain.StorageProviderName)] IPersistentState<AgentRegistryState> state)
    {
        _state = state;
    }

    public Task<IReadOnlyList<AgentDefinition>> GetAllAsync()
        => Task.FromResult<IReadOnlyList<AgentDefinition>>(
            [.. _state.State.Agents.OrderByDescending(a => a.UpdatedAt)]);

    public Task<AgentDefinition?> GetAsync(string id)
        => Task.FromResult(_state.State.Agents.FirstOrDefault(a => a.Id == id));

    public async Task<AgentSaveResult> SaveAsync(
        AgentDefinition agent, bool regenerateKey = false, bool regenerateEmail = false, bool? plainEmail = null)
    {
        var agents = _state.State.Agents;
        var now = DateTimeOffset.UtcNow;
        var userId = this.GetPrimaryKeyString();

        var existing = string.IsNullOrEmpty(agent.Id)
            ? -1
            : agents.FindIndex(a => a.Id == agent.Id);

        if (existing < 0)
        {
            // A request can never create the research kind: that is set only by seeding (ADR 0082). Copilot is the
            // one kind a user may choose, on create only; anything else stores an ordinary agent. A per-chat-only
            // kind is never continuous.
            var kind = AgentKinds.IsCopilot(agent.Kind) ? AgentKinds.Copilot : null;
            return await InsertAsync(agent with
            {
                Kind = kind,
                Continuous = agent.Continuous && !AgentKinds.IsPerChatOnly(kind),
                RetentionMinutes = AgentKinds.IsPerChatOnly(kind) ? null : agent.RetentionMinutes,
            });
        }

        // ── Update ── keep the existing hash by default; the request never carries it (the grain is the
        // authority). Only an explicit regenerate mints a new key.
        var previous = agents[existing];
        var storedHash = previous.ApiKeyHash;
        string? plaintext = null;

        // The inbound address runs its own order and may refuse (ADR 0141): decide it BEFORE the key is touched, so a
        // refusal changes nothing at all.
        var email = await EmailLifecycle().ApplyAsync(previous, agent, plainEmail, regenerateEmail);
        if (email.Error is not null)
        {
            return new AgentSaveResult(previous, null, email.Error);
        }

        if (regenerateKey)
        {
            // Regenerate order (constraint 2) — the OPPOSITE of create/delete, deliberately: deregister
            // the OLD hash FIRST, then write the new hash, then register it. Any crash then leaves the
            // old key DEAD (worst case a brief window where neither resolves), never a permanently-live
            // revoked key. Writing the registry first would strand a live old-hash entry the stored new
            // hash could never clear.
            if (!string.IsNullOrEmpty(previous.ApiKeyHash))
            {
                await Directory(previous.ApiKeyHash).DeregisterAsync();
            }

            var (raw, newHash) = ApiKey.Generate();
            plaintext = raw;
            storedHash = newHash;
        }

        // Kind is preserved exactly like the hash: the grain is the authority, and an update never changes it
        // (ADR 0082). Research and copilot agents are per-chat only (ADR 0016: a continuous chat is one 2 MB
        // grain), so Continuous is forced off rather than trusted.
        var updated = agent with
        {
            CreatedAt = previous.CreatedAt,
            UpdatedAt = now,
            ApiKeyHash = storedHash,
            EmailToken = email.Token,
            EmailPlain = email.Plain,
            Kind = previous.Kind,
            Continuous = agent.Continuous && !AgentKinds.IsPerChatOnly(previous.Kind),
            // Retention is per-chat-only-forbidden for the same reason (ADR 0140): a copilot transcript lives outside the session.
            RetentionMinutes = AgentKinds.IsPerChatOnly(previous.Kind) ? null : agent.RetentionMinutes,
        };
        agents[existing] = updated;
        await _state.WriteStateAsync();

        if (regenerateKey)
        {
            await Directory(storedHash).RegisterAsync(userId, updated.Id);
        }

        if (email.RegisterAfterWrite)
        {
            await EmailDirectory(email.Token!).RegisterAsync(userId, updated.Id);
        }

        return new AgentSaveResult(updated, plaintext);
    }

    public async Task EnsureResearchAgentAsync(string model)
    {
        // No concrete model means no provider yet (ADR 0019). Seeding with "" would hand the editor the
        // no-model sentinel it cannot save, so wait: the flag stays false and the next list after the user adds
        // a provider seeds it.
        if (_state.State.ResearchAgentSeeded || string.IsNullOrEmpty(model))
        {
            return;
        }

        // The raw key is discarded: nobody asked for one, and the user regenerates to get it (ADR 0022).
        await InsertAsync(
            new AgentDefinition(
                "", ResearchAgentDefaults.Name, ResearchAgentDefaults.Description, model,
                ResearchAgentDefaults.SystemPrompt, default, default,
                // ToList, never a collection expression: this list is persisted into IReadOnlyList<string>, and
                // a spread there is a compiler-internal type the Cosmos serializer cannot read back (rule 2).
                EnabledTools: ResearchAgentDefaults.EnabledTools.ToList(), Kind: AgentKinds.Research),
            markResearchSeeded: true);
    }

    // ── Insert ── mint a key and an email token (ADR 0096). Create order (constraint 2): write registry state (carrying the new hash) FIRST,
    // THEN register the hash. A crash in between leaves the agent with a hash but no directory entry — the key is
    // simply unusable (user regenerates), never a live orphan pointing at a stranger's agent. The seeded flag
    // rides the SAME write as the insert, so a crash can never seed twice.
    private async Task<AgentSaveResult> InsertAsync(AgentDefinition agent, bool markResearchSeeded = false)
    {
        var now = DateTimeOffset.UtcNow;
        var (raw, hash) = ApiKey.Generate();
        var emailToken = EmailAddress.Generate().Token;
        var inserted = agent with
        {
            Id = Guid.NewGuid().ToString(),
            CreatedAt = now,
            UpdatedAt = now,
            ApiKeyHash = hash,
            EmailToken = emailToken,
        };
        _state.State.Agents.Add(inserted);
        _state.State.ResearchAgentSeeded |= markResearchSeeded;
        await _state.WriteStateAsync();

        await Directory(hash).RegisterAsync(this.GetPrimaryKeyString(), inserted.Id);
        await EmailDirectory(emailToken).RegisterAsync(this.GetPrimaryKeyString(), inserted.Id);
        return new AgentSaveResult(inserted, raw);
    }

    public async Task DeleteAsync(string id)
    {
        var agent = _state.State.Agents.FirstOrDefault(a => a.Id == id);
        if (agent is null)
        {
            return;
        }

        // The webhook is cleared BEFORE anything else (ADR 0094), the opposite of the key order below, on purpose:
        // conversations outlive their agent (ADR 0003) and keep delivering under its id without consulting this
        // registry, so a webhook left behind by a mid-failure would keep SENDING content. Clearing first fails safe —
        // a failed clear throws here and the agent survives, without a webhook at worst.
        await GrainFactory.GetGrain<IAgentWebhookGrain>(AgentWebhookKeys.KeyFor(this.GetPrimaryKeyString(), id))
            .ClearAsync();

        // Delete order (constraint 2): remove from the registry (write) FIRST, THEN deregister the hash.
        // A mid-failure leaves at worst an orphan directory entry, and the run endpoint re-checks the
        // agent exists after resolving — so a resolved-but-deleted agent still fails closed (401).
        // The agent's eval cases go in the SAME write (ADR 0172): a separate write could strand cases of a deleted agent
        // in the one document every registry write shares.
        _state.State.Agents.RemoveAll(a => a.Id == id);
        Cases().Remove(id);
        await _state.WriteStateAsync();

        if (!string.IsNullOrEmpty(agent.ApiKeyHash))
        {
            await Directory(agent.ApiKeyHash).DeregisterAsync();
        }

        await EmailLifecycle().ReleaseAsync(agent);
    }

    public Task<IReadOnlyList<EvalCase>> GetEvalCasesAsync(string agentId)
        => Task.FromResult<IReadOnlyList<EvalCase>>(
            Cases().TryGetValue(agentId, out var cases) ? [.. cases] : []);

    public async Task<EvalCasesSaveResult> SetEvalCasesAsync(string agentId, IReadOnlyList<EvalCase> cases)
    {
        if (_state.State.Agents.All(a => a.Id != agentId))
        {
            return new EvalCasesSaveResult([], "Unknown agent.");
        }

        var error = ValidateCases(cases);
        if (error is not null)
        {
            return new EvalCasesSaveResult(await GetEvalCasesAsync(agentId), error);
        }

        // Ids are the grain's to mint: a request keeps an id only when it names a case this agent already has and no
        // earlier case in the same request claimed it, so a client can neither pick one nor collide two cases.
        var known = Cases().TryGetValue(agentId, out var existing) ? existing.Select(c => c.Id).ToHashSet() : [];
        var claimed = new HashSet<string>();
        var kept = cases
            .Select(c => c with
            {
                Id = known.Contains(c.Id) && claimed.Add(c.Id) ? c.Id : Guid.NewGuid().ToString("n"),
                Assertions = c.Assertions?.ToList() ?? [],
                AllowTools = c.AllowTools?.Distinct(StringComparer.Ordinal).ToList() ?? [],
            })
            .ToList();

        var others = Cases().Where(kv => kv.Key != agentId).Sum(kv => kv.Value.Sum(EvalLimits.SizeOf));
        if (others + kept.Sum(EvalLimits.SizeOf) > EvalLimits.MaxTotalBytesPerUser)
        {
            // Refused BEFORE the write: the registry document is shared by every agent of the user, so the cap is
            // what keeps it writable (ADR 0172).
            return new EvalCasesSaveResult(await GetEvalCasesAsync(agentId), "Your eval cases take too much space in total. Delete some first.");
        }

        if (kept.Count == 0)
        {
            Cases().Remove(agentId);
        }
        else
        {
            Cases()[agentId] = kept;
        }

        await _state.WriteStateAsync();
        return new EvalCasesSaveResult(kept, null);
    }

    private static string? ValidateCases(IReadOnlyList<EvalCase> cases)
    {
        if (cases.Count > EvalLimits.MaxCasesPerAgent)
        {
            return $"An agent holds at most {EvalLimits.MaxCasesPerAgent} eval cases.";
        }

        return cases.Select(EvalLimits.Validate).FirstOrDefault(e => e is not null);
    }

    // The Cosmos JSON path binds a key a document lacks to null, not to the C# default (rule 2).
    private Dictionary<string, List<EvalCase>> Cases() => _state.State.EvalCases ??= new();

    // The email directory entry for a raw token (ADR 0096): its own grain type, never the key directory, so an
    // address can never authenticate as an API key. The registry keeps it in sync on every token change.
    private IEmailAddressDirectoryGrain EmailDirectory(string token)
        => GrainFactory.GetGrain<IEmailAddressDirectoryGrain>(EmailAddress.Hash(token));

    // Reads this grain's own state directly, never through its own interface (a self-call would deadlock).
    private EmailAddressLifecycle EmailLifecycle()
        => new(GrainFactory, this.GetPrimaryKeyString(), id => _state.State.Agents.FirstOrDefault(a => a.Id == id));

    // The global key-hash → owner directory grain for a given hash (ADR 0022). Keyed by the hash, so
    // this is an O(1) grain reference — the registry keeps it in sync on every hash change.
    private IAgentKeyDirectoryGrain Directory(string hash)
        => GrainFactory.GetGrain<IAgentKeyDirectoryGrain>(hash);
}
