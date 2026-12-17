namespace Agent42.Agents;

/// <summary>
/// One check on a run of an eval case (ADR 0172). Deterministic by design: the tool-call trajectory and the answer
/// text are the only inputs, there is no judge model. Which of <see cref="Tool"/>, <see cref="Value"/> and
/// <see cref="Number"/> a kind reads is in <see cref="EvalAssertionKinds"/>.
/// </summary>
[GenerateSerializer]
[Alias("Agent42.Agents.EvalAssertion")]
public sealed record EvalAssertion(
    [property: Id(0)] string Kind,
    [property: Id(1)] string? Tool = null,
    [property: Id(2)] string? Value = null,
    [property: Id(3)] int? Number = null);

/// <summary>
/// A test case for a stored agent: one prompt, run <see cref="Repeats"/> times (default 1) against a throwaway
/// conversation, then every assertion is checked on each run. Persisted on the registry state (ADR 0172), so all
/// members are trailing-defaulted and a collection may be null when read back from a Cosmos document that lacks it.
/// </summary>
/// <param name="AllowTools">
/// Opt-in keys restored for this case only (<c>mcp:{id}</c>, <c>mcp:{id}:{tool}</c>, <c>skill:{name}</c>), and only if the
/// agent itself selected them. An MCP key here runs for real: see <see cref="AgentToolNarrowing.ForEval"/>.
/// </param>
[GenerateSerializer]
[Alias("Agent42.Agents.EvalCase")]
public sealed record EvalCase(
    [property: Id(0)] string Id,
    [property: Id(1)] string Name,
    [property: Id(2)] string Prompt,
    [property: Id(3)] List<EvalAssertion>? Assertions = null,
    [property: Id(4)] List<string>? AllowTools = null,
    [property: Id(5)] int? Repeats = null);

/// <summary>One tool call observed during a run: the model's tool name with truncated arguments and result.</summary>
public sealed record EvalToolCall(string Name, string? Input, string? Result);

/// <summary>The verdict on one assertion of one run. <see cref="Refused"/> is neither a pass nor a fail.</summary>
public enum EvalVerdict
{
    Pass,
    Fail,

    /// <summary>The asserted tool was removed from the eval's selection (an MCP tool, say), so nothing can be said.</summary>
    Refused,
}

public sealed record EvalAssertionResult(EvalAssertion Assertion, EvalVerdict Verdict, string Reason);
