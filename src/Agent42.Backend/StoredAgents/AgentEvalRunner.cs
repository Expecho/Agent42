using System.Collections.Concurrent;
using System.Text;
using Agent42.Agents;
using Microsoft.Extensions.Logging;

namespace Agent42.Backend;

/// <summary>What one eval request runs: the agent, the cases and the optional repeat override (ADR 0172).</summary>
public sealed record EvalRunRequest(string UserId, AgentDefinition Agent, IReadOnlyList<EvalCase> Cases, int? Repeats = null);

/// <summary>Per-run bounds. A seam so a test can reach the timeout branches without waiting minutes.</summary>
public sealed record EvalRunOptions(TimeSpan RunTimeout, TimeSpan OverallTimeout)
{
    public static EvalRunOptions Default { get; } = new(TimeSpan.FromSeconds(90), TimeSpan.FromMinutes(5));
}

/// <summary>The bounded record of a failing or errored run: tool names with truncated arguments and results, and the answer.</summary>
public sealed record EvalRunTrace(IReadOnlyList<EvalToolCall> ToolCalls, string Answer, IReadOnlyList<string> Reasons);

public sealed record EvalAssertionTally(EvalAssertion Assertion, int Passes, int Fails, int Refused);

/// <summary>The outcome of one case across its repeats. <c>Runs = Passes + Failures + Errors</c>.</summary>
public sealed record EvalCaseReport(
    string CaseId, string Name, int Runs, int Passes, int Failures, int Errors,
    IReadOnlyList<EvalAssertionTally> Assertions, IReadOnlyList<string> Notes,
    EvalRunTrace? FirstFailure, string? ErrorReason);

/// <summary>A whole request's outcome. <see cref="Refusal"/> is set when nothing ran (busy, unsupported kind, over the run cap).</summary>
public sealed record EvalRunReport(IReadOnlyList<EvalCaseReport> Cases, string? Refusal = null)
{
    public static EvalRunReport Refused(string reason) => new([], reason);
}

/// <summary>
/// Runs eval cases against a stored agent (ADR 0172): each run is one ephemeral turn on a bound-then-purged throwaway
/// conversation, drained with the events kept, and judged by <see cref="EvalAssertionEvaluator"/>. No judge model, no new
/// egress, and nothing is persisted.
///
/// <para><b>The timeout races the WAIT, never the turn</b> (the <see cref="AgentMcpRunner"/> shape), because
/// <c>ChatAsync</c> takes no token and a non-interactive turn never publishes its stop handle, so a timed-out run cannot be
/// cancelled. Hence: the drain runs on a detached task; the per-user gate is held until every drain has actually finished;
/// and <c>PurgeAsync</c> runs from the drain task's own tail, after the turn ended, because the grain is non-reentrant and
/// the purge ends in <c>DeactivateOnIdle</c>.</para>
/// </summary>
public static class AgentEvalRunner
{
    /// <summary>The text prefix of the grain's "no provider" notice. That notice reads as an answer, so it must read as an error.</summary>
    public const string NoProviderMarker = "No model provider is configured";

    private const int MaxToolFieldChars = 4_000;
    private const int MaxTraceFieldChars = 300;
    private const int MaxAnswerChars = 20_000;
    private const int MaxTraceAnswerChars = 2_000;

    private static readonly ConcurrentDictionary<string, bool> Running = new(StringComparer.Ordinal);

    /// <summary>True while a run of this user's evals is in flight, including drains still finishing after a timeout.</summary>
    public static bool IsRunning(string userId) => Running.ContainsKey(userId);

    /// <summary>Whether a request of this size is within the per-request run cap, and the run count it implies.</summary>
    public static int CountRuns(IReadOnlyList<EvalCase> cases, int? repeats)
        => cases.Sum(c => repeats ?? c.Repeats ?? 1);

    public static async Task<EvalRunReport> RunAsync(
        IGrainFactory grains, IServiceProvider services, EvalRunRequest request,
        EvalRunOptions? options = null, ILogger? logger = null)
    {
        if (await RefusalForAsync(services, request) is { } refusal)
        {
            return EvalRunReport.Refused(refusal);
        }

        // The process gate first (cheap), then the cluster lease (ADR 0177): one eval run per user on ALL replicas, not one per replica.
        if (!Running.TryAdd(request.UserId, true))
        {
            return EvalRunReport.Refused(InProgress);
        }

        // A holder of its own: a lease is re-taken by the SAME holder, so a shared constant would let every replica in (and let a stale run release the live one).
        var holder = Guid.NewGuid().ToString("N");
        if (!await TryLeaseAsync(grains, request.UserId, holder))
        {
            Running.TryRemove(request.UserId, out _);
            return EvalRunReport.Refused(InProgress);
        }

        var stragglers = new List<Task>();
        try
        {
            return await RunCasesAsync(grains, request, options ?? EvalRunOptions.Default, stragglers, logger);
        }
        finally
        {
            ReleaseWhenDrained(grains, request.UserId, holder, stragglers);
        }
    }

    /// <summary>The refusal when this user already has a run going, on this replica or another.</summary>
    public const string InProgress = "An eval run is already in progress. Wait for it to finish.";

    // Long enough for the run and its drains, short enough that a replica that died holding it does not block the user for long.
    private static readonly TimeSpan GateLease = TimeSpan.FromMinutes(15);

    private static string LeaseKey(string userId) => "eval-run:" + userId;

    private static Task<bool> TryLeaseAsync(IGrainFactory grains, string userId, string holder)
        => grains.GetGrain<IClusterLeaseGrain>(LeaseKey(userId)).TryAcquireAsync(holder, GateLease);

    private static void ReleaseGate(IGrainFactory grains, string userId, string holder)
    {
        Running.TryRemove(userId, out _);
        _ = grains.GetGrain<IClusterLeaseGrain>(LeaseKey(userId)).ReleaseAsync(holder).ContinueWith(static _ => { }, TaskScheduler.Default);
    }

    // The gate is released when every drain has finished, not when the wait expired: abandoned drains cannot pile up.
    // A drain never throws (RunOneAsync catches everything), so WhenAll always completes.
    private static void ReleaseWhenDrained(IGrainFactory grains, string userId, string holder, List<Task> stragglers)
    {
        var pending = stragglers.Where(t => !t.IsCompleted).ToArray();
        if (pending.Length == 0)
        {
            ReleaseGate(grains, userId, holder);
            return;
        }

        _ = Task.WhenAll(pending).ContinueWith(_ => ReleaseGate(grains, userId, holder), TaskScheduler.Default);
    }

    private static async Task<string?> RefusalForAsync(IServiceProvider services, EvalRunRequest request)
    {
        if (AgentKinds.IsCopilot(request.Agent.Kind))
        {
            return "Evals are not supported for Copilot agents.";
        }

        if (request.Cases.Count == 0)
        {
            return "This agent has no eval cases to run.";
        }

        if (CountRuns(request.Cases, request.Repeats) > EvalLimits.MaxRunsPerRequest)
        {
            return $"A request runs at most {EvalLimits.MaxRunsPerRequest} runs (cases x repeats).";
        }

        // An image-model agent would write generated bytes to the attachments blob, which a purge leaves alone (ADR 0172).
        if (services.GetService<IUserChatClientFactoryProvider>() is { } factories
            && !string.IsNullOrEmpty(request.Agent.Model)
            && (await factories.GetForUserAsync(request.UserId)).GetCapabilities(request.Agent.Model).SupportsImageGeneration)
        {
            return "Evals are not supported for agents on an image-generation model.";
        }

        return null;
    }

    private static async Task<EvalRunReport> RunCasesAsync(
        IGrainFactory grains, EvalRunRequest request, EvalRunOptions options, List<Task> stragglers, ILogger? logger)
    {
        var deadline = DateTimeOffset.UtcNow + options.OverallTimeout;
        var reports = new List<EvalCaseReport>();
        foreach (var c in request.Cases)
        {
            var runs = new List<RunOutcome>();
            for (var i = 0; i < (request.Repeats ?? c.Repeats ?? 1); i++)
            {
                runs.Add(DateTimeOffset.UtcNow >= deadline
                    ? RunOutcome.Errored("timed out: the request deadline passed before this run started")
                    : await RunOneAsync(grains, request, c, Min(options.RunTimeout, deadline - DateTimeOffset.UtcNow), stragglers, logger));
            }

            reports.Add(Summarise(request.Agent, c, runs));
        }

        return new EvalRunReport(reports);
    }

    // A run never waits past the request deadline, so the request as a whole is bounded by it.
    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private sealed record RunOutcome(
        IReadOnlyList<EvalAssertionResult> Results, IReadOnlyList<EvalToolCall> Calls, string Answer, string? Error)
    {
        public static RunOutcome Errored(string error) => new([], [], "", error);

        public bool Failed => Error is null && Results.Any(r => r.Verdict == EvalVerdict.Fail);
    }

    private static async Task<RunOutcome> RunOneAsync(
        IGrainFactory grains, EvalRunRequest request, EvalCase c, TimeSpan timeout, List<Task> stragglers, ILogger? logger)
    {
        var drain = Task.Run(() => DrainAsync(grains, request, c, logger));
        using var timer = new CancellationTokenSource();
        var finished = await Task.WhenAny(drain, Task.Delay(timeout, timer.Token));
        if (finished != drain)
        {
            stragglers.Add(drain);
            return RunOutcome.Errored($"timed out after {timeout.TotalSeconds:0} seconds");
        }

        await timer.CancelAsync();
        return await drain;
    }

    // Never throws. Purge sits in the finally of THIS task, after the turn ended, never concurrently with it.
    private static async Task<RunOutcome> DrainAsync(IGrainFactory grains, EvalRunRequest request, EvalCase c, ILogger? logger)
    {
        var agent = request.Agent;
        var grain = grains.GetGrain<IAgentGrain>($"{request.UserId}/eval-{Guid.NewGuid():n}");
        var selection = AgentToolNarrowing.ForEval(agent.EnabledTools, c.AllowTools);
        try
        {
            // The name carries " (eval)" so the usage dashboard's "application" does not blur eval spend into real use.
            await grain.BindAgentAsync(
                new AgentBinding(agent.Id, $"{agent.Name} (eval)", agent.SystemPrompt, agent.Model, [.. selection], agent.Kind),
                ephemeral: true);

            var (calls, answer, tokens) = await CollectAsync(grain, c.Prompt);
            if (answer.Contains(NoProviderMarker, StringComparison.Ordinal) && calls.Count == 0)
            {
                return RunOutcome.Errored("no model provider is configured");
            }

            var results = EvalAssertionEvaluator.Evaluate(
                c.Assertions ?? [], calls, answer, tokens, RefusedTools(c, calls, agent.EnabledTools, selection));
            return new RunOutcome(results, calls, answer, null);
        }
        catch (Exception ex)
        {
            // Curated, never the exception: a provider's message can carry an endpoint or deployment name.
            logger?.LogWarning(ex, "Eval run failed for agent {AgentId}", agent.Id);
            return RunOutcome.Errored("the model or provider failed");
        }
        finally
        {
            await PurgeQuietlyAsync(grain, logger);
        }
    }

    private static async Task PurgeQuietlyAsync(IAgentGrain grain, ILogger? logger)
    {
        try
        {
            await grain.PurgeAsync();
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Eval conversation purge failed");
        }
    }

    private static async Task<(List<EvalToolCall> Calls, string Answer, long? Tokens)> CollectAsync(IAgentGrain grain, string prompt)
    {
        var calls = new List<EvalToolCall>();
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        var answer = new StringBuilder();
        long? tokens = null;

        // interactive: false, so the follow-up suggestion call (ADR 0036) is not a second, discarded model call.
        await foreach (var evt in grain.ChatAsync(prompt, model: null, attachments: null, ephemeral: true, interactive: false))
        {
            switch (evt.Type)
            {
                case AgentStreamEventType.TextDelta when evt.Text is { Length: > 0 } text && answer.Length < MaxAnswerChars:
                    answer.Append(text);
                    break;
                case AgentStreamEventType.TextReset:
                    // A research loop's later iteration started its answer (ADR 0082): what came before was a draft.
                    answer.Clear();
                    break;
                case AgentStreamEventType.ToolCallStart:
                    ids[evt.ToolCallId ?? $"#{calls.Count}"] = calls.Count;
                    calls.Add(new EvalToolCall(evt.ToolName ?? "", Truncate(evt.ToolInput, MaxToolFieldChars), null));
                    break;
                case AgentStreamEventType.ToolCallEnd when ids.TryGetValue(evt.ToolCallId ?? "", out var index):
                    calls[index] = calls[index] with { Result = Truncate(evt.ToolResult, MaxToolFieldChars) };
                    break;
                case AgentStreamEventType.Done:
                    tokens = evt.OutputTokens ?? tokens;
                    break;
            }
        }

        return (calls, answer.ToString(), tokens);
    }

    // Tools an assertion names that the eval removed: a static tool whose key left the selection, or any tool the
    // catalog does not know while MCP keys were stripped (an MCP tool name is not derivable from its key). A tool that WAS
    // called is never refused.
    private static IReadOnlySet<string> RefusedTools(
        EvalCase c, IReadOnlyList<EvalToolCall> calls, IReadOnlyList<string>? agentKeys, IReadOnlyList<string> selection)
    {
        var selected = selection.ToHashSet(StringComparer.Ordinal);
        var strippedMcp = (agentKeys ?? ToolCatalog.AllSelectableToolKeys).Any(k => k == ToolCatalog.Mcp || ToolCatalog.IsMcpServerKey(k))
            && !selection.Any(ToolCatalog.IsMcpServerKey);
        var called = calls.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        var refused = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in (c.Assertions ?? []).Select(a => a.Tool).OfType<string>().Distinct())
        {
            var key = ToolCatalog.KeyFor(tool);
            if (!called.Contains(tool) && (key is null ? strippedMcp && tool != ToolCatalog.AlwaysOnDateTool : !selected.Contains(key)))
            {
                refused.Add(tool);
            }
        }

        return refused;
    }

    private static EvalCaseReport Summarise(AgentDefinition agent, EvalCase c, List<RunOutcome> runs)
    {
        var errors = runs.Count(r => r.Error is not null);
        var failures = runs.Count(r => r.Failed);
        var scored = runs.Where(r => r.Error is null).ToList();
        var tallies = (c.Assertions ?? []).Select((a, i) => new EvalAssertionTally(
            a,
            scored.Count(r => r.Results[i].Verdict == EvalVerdict.Pass),
            scored.Count(r => r.Results[i].Verdict == EvalVerdict.Fail),
            scored.Count(r => r.Results[i].Verdict == EvalVerdict.Refused))).ToList();

        var notes = scored.SelectMany(r => r.Results).Where(r => r.Verdict == EvalVerdict.Refused)
            .Select(r => r.Reason).Distinct().ToList();
        var first = runs.FirstOrDefault(r => r.Failed);

        return new EvalCaseReport(
            c.Id, c.Name, runs.Count, runs.Count - failures - errors, failures, errors, tallies, notes,
            first is null ? null : Trace(first),
            runs.FirstOrDefault(r => r.Error is not null)?.Error);
    }

    private static EvalRunTrace Trace(RunOutcome run) => new(
        [.. run.Calls.Select(x => new EvalToolCall(x.Name, Truncate(x.Input, MaxTraceFieldChars), Truncate(x.Result, MaxTraceFieldChars)))],
        Truncate(run.Answer, MaxTraceAnswerChars) ?? "",
        [.. run.Results.Where(r => r.Verdict == EvalVerdict.Fail).Select(r => r.Reason)]);

    private static string? Truncate(string? value, int max)
        => value is null || value.Length <= max ? value : value[..max] + "…";
}
