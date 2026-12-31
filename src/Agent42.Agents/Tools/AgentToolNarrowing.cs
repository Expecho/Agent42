namespace Agent42.Agents;

/// <summary>
/// Narrows a stored agent's tool selection at BIND time for the surfaces that run it on someone else's behalf or
/// unattended: the exposed-agent MCP server (ADR 0070) and evals (ADR 0172).
///
/// <para><b>Bind time, deliberately, and not per run.</b> A per-run value lives in the run's <c>TurnContext</c>
/// (ADR 0106) and is gone when the run ends. A binding is materialised into grain state once and read as a value on
/// every rebuild, so it holds for every run of the conversation and cannot leak into anyone else's turn.</para>
///
/// <para><b>Filtered, never rebuilt.</b> A null selection is the <c>null == all</c> sentinel, so it expands to
/// <see cref="ToolCatalog.AllSelectableToolKeys"/>, which carries the <c>skills</c> and <c>mcp</c> wildcards.
/// Substituting a hand-written list would silently drop both. It only ever NARROWS: nothing is added (except
/// <see cref="ForEval"/>'s opt-ins, which only restore keys the agent itself selected).</para>
/// </summary>
public static class AgentToolNarrowing
{
    /// <summary>
    /// The keys an external caller or an unattended run must not reach (ADR 0070 and the amendments that grew
    /// this set): <see cref="ToolCatalog.Memory"/> (ADR 0056/0057), <see cref="ToolCatalog.PushNotification"/>
    /// (ADR 0075), <see cref="ToolCatalog.PastChats"/> (ADR 0112), <see cref="ToolCatalog.Fleet"/> (ADR 0115),
    /// <see cref="ToolCatalog.Background"/> (ADR 0165), <see cref="ToolCatalog.Canvas"/> (ADR 0166),
    /// <see cref="ToolCatalog.Logbook"/> (ADR 0185) and <see cref="ToolCatalog.AppBuilder"/> (ADR 0182; running an explicitly listed <c>app:{name}</c> stays allowed).
    /// Each is the owner's, spans their other conversations or acts outside the turn; see ADR 0070 for the
    /// reasoning per key.
    /// </summary>
    public static readonly IReadOnlySet<string> ExcludedFromAskAgent =
        new HashSet<string>(
            [ToolCatalog.Memory, ToolCatalog.PushNotification, ToolCatalog.PastChats, ToolCatalog.Fleet, ToolCatalog.Background, ToolCatalog.Canvas, ToolCatalog.AppBuilder, ToolCatalog.Logbook],
            StringComparer.Ordinal);

    /// <summary>The agent's selection with <see cref="ExcludedFromAskAgent"/> removed (ADR 0070).</summary>
    public static IReadOnlyList<string> WithoutOwnerScopedTools(IReadOnlyList<string>? enabledTools)
        => (enabledTools ?? ToolCatalog.AllSelectableToolKeys)
            .Where(key => !ExcludedFromAskAgent.Contains(key))
            .ToList();

    /// <summary>
    /// The tool selection an eval runs with (ADR 0172): the agent's selection minus the owner-scoped keys minus every
    /// MCP key (the bare <c>mcp</c> wildcard and each <c>mcp:*</c>), so by default no MCP tool, which is a live write,
    /// runs. A case may opt a key back in through <paramref name="allowTools"/>, and only these shapes count:
    /// <c>mcp:{id}</c>, <c>mcp:{id}:{tool}</c> and <c>skill:{name}</c>. The owner-scoped keys can never be opted in,
    /// because an ephemeral turn makes them refuse or skip regardless.
    ///
    /// <para><b>An opt-in never adds a key the agent lacks.</b> It is restored only when the agent's own selection
    /// covers it: the key itself, the <c>mcp</c> wildcard, or a server key that is a prefix of a per-tool key (a prefix
    /// test, not a parser, as in <see cref="ToolCatalog.McpToolKey"/>); for a skill, the key itself or the
    /// <c>skills</c> wildcard.</para>
    /// </summary>
    public static IReadOnlyList<string> ForEval(IReadOnlyList<string>? enabledTools, IReadOnlyList<string>? allowTools)
    {
        var agentKeys = enabledTools ?? ToolCatalog.AllSelectableToolKeys;
        var result = agentKeys
            .Where(key => !ExcludedFromAskAgent.Contains(key) && key != ToolCatalog.Mcp
                && !ToolCatalog.IsMcpServerKey(key) && !ToolCatalog.IsAppKey(key))
            .ToList();

        foreach (var key in (allowTools ?? []).Distinct(StringComparer.Ordinal))
        {
            if (IsOptInShape(key) && Covers(agentKeys, key) && !result.Contains(key))
            {
                result.Add(key);
            }
        }

        return result;
    }

    /// <summary>True for the only keys a case may opt in: per-server or per-tool MCP keys and per-skill keys.</summary>
    public static bool IsOptInShape(string key) => ToolCatalog.IsMcpServerKey(key) || ToolCatalog.IsSkillKey(key);

    private static bool Covers(IReadOnlyList<string> agentKeys, string key)
    {
        if (agentKeys.Contains(key, StringComparer.Ordinal))
        {
            return true;
        }

        if (ToolCatalog.IsSkillKey(key))
        {
            return agentKeys.Contains(ToolCatalog.Skills, StringComparer.Ordinal);
        }

        return agentKeys.Contains(ToolCatalog.Mcp, StringComparer.Ordinal)
            || agentKeys.Any(k => ToolCatalog.IsMcpServerKey(k) && key.StartsWith(k + ":", StringComparison.Ordinal));
    }
}
