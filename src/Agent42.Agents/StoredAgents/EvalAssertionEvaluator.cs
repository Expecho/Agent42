using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agent42.Agents;

/// <summary>The assertion kinds an eval case may carry (ADR 0172).</summary>
public static class EvalAssertionKinds
{
    public const string ToolCalled = "toolCalled";
    public const string ToolNotCalled = "toolNotCalled";
    /// <summary><see cref="EvalAssertion.Value"/> is a comma-separated list of tool names that must appear in that order (not necessarily adjacent).</summary>
    public const string ToolOrder = "toolOrder";
    public const string ToolArgContains = "toolArgContains";
    public const string MaxToolCalls = "maxToolCalls";
    public const string AnswerContains = "answerContains";
    public const string AnswerNotContains = "answerNotContains";
    public const string AnswerMatches = "answerMatches";
    public const string AnswerIsJson = "answerIsJson";
    public const string MaxOutputTokens = "maxOutputTokens";

    public static readonly IReadOnlyList<string> All =
    [
        ToolCalled, ToolNotCalled, ToolOrder, ToolArgContains, MaxToolCalls,
        AnswerContains, AnswerNotContains, AnswerMatches, AnswerIsJson, MaxOutputTokens,
    ];
}

/// <summary>
/// Checks the assertions of an eval case against what one run produced (ADR 0172). Pure: no grain, no clock, so it
/// is unit-testable without a silo. The kinds are a dispatch table of small methods, which keeps cognitive
/// complexity flat as kinds are added.
/// </summary>
public static class EvalAssertionEvaluator
{
    /// <summary>A user regex runs in the server: linear-time engine plus a hard timeout.</summary>
    public static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private sealed record Run(
        IReadOnlyList<EvalToolCall> Calls, string Answer, long? OutputTokens, IReadOnlySet<string> RefusedTools);

    private delegate EvalAssertionResult Check(EvalAssertion assertion, Run run);

    private static readonly Dictionary<string, Check> Checks = new(StringComparer.Ordinal)
    {
        [EvalAssertionKinds.ToolCalled] = ToolCalled,
        [EvalAssertionKinds.ToolNotCalled] = ToolNotCalled,
        [EvalAssertionKinds.ToolOrder] = ToolOrder,
        [EvalAssertionKinds.ToolArgContains] = ToolArgContains,
        [EvalAssertionKinds.MaxToolCalls] = MaxToolCalls,
        [EvalAssertionKinds.AnswerContains] = AnswerContains,
        [EvalAssertionKinds.AnswerNotContains] = AnswerNotContains,
        [EvalAssertionKinds.AnswerMatches] = AnswerMatches,
        [EvalAssertionKinds.AnswerIsJson] = AnswerIsJson,
        [EvalAssertionKinds.MaxOutputTokens] = MaxOutputTokens,
    };

    /// <summary>
    /// Validates one assertion's shape (kind known, the fields that kind reads present, regex compiles). Null when valid.
    /// The API calls this before storing, so a stored case can always be evaluated.
    /// </summary>
    public static string? Validate(EvalAssertion a)
    {
        if (!Checks.ContainsKey(a.Kind))
        {
            return $"Unknown assertion kind '{a.Kind}'.";
        }

        var needsTool = a.Kind is EvalAssertionKinds.ToolCalled or EvalAssertionKinds.ToolNotCalled or EvalAssertionKinds.ToolArgContains;
        var needsValue = a.Kind is EvalAssertionKinds.ToolOrder or EvalAssertionKinds.ToolArgContains
            or EvalAssertionKinds.AnswerContains or EvalAssertionKinds.AnswerNotContains or EvalAssertionKinds.AnswerMatches;
        var needsNumber = a.Kind is EvalAssertionKinds.MaxToolCalls or EvalAssertionKinds.MaxOutputTokens;

        if (needsTool && string.IsNullOrWhiteSpace(a.Tool))
        {
            return $"'{a.Kind}' needs a tool name.";
        }

        if (needsValue && string.IsNullOrEmpty(a.Value))
        {
            return $"'{a.Kind}' needs a value.";
        }

        if (needsNumber && a.Number is not >= 0)
        {
            return $"'{a.Kind}' needs a number of 0 or more.";
        }

        return a.Kind == EvalAssertionKinds.AnswerMatches && !TryBuildRegex(a.Value!, out _)
            ? "The regular expression is not valid."
            : null;
    }

    /// <summary>One verdict per assertion, in order.</summary>
    /// <param name="refusedTools">Tool names the eval's narrowing removed: an assertion on one is <see cref="EvalVerdict.Refused"/>.</param>
    public static IReadOnlyList<EvalAssertionResult> Evaluate(
        IReadOnlyList<EvalAssertion> assertions,
        IReadOnlyList<EvalToolCall> trajectory,
        string answer,
        long? outputTokens,
        IReadOnlySet<string>? refusedTools = null)
    {
        var run = new Run(trajectory, answer, outputTokens, refusedTools ?? new HashSet<string>());
        return [.. assertions.Select(a => Checks.TryGetValue(a.Kind, out var check)
            ? check(a, run)
            : new EvalAssertionResult(a, EvalVerdict.Fail, $"Unknown assertion kind '{a.Kind}'."))];
    }

    private static EvalAssertionResult Pass(EvalAssertion a, string reason) => new(a, EvalVerdict.Pass, reason);

    private static EvalAssertionResult Fail(EvalAssertion a, string reason) => new(a, EvalVerdict.Fail, reason);

    private static EvalAssertionResult Of(EvalAssertion a, bool ok, string passReason, string failReason)
        => ok ? Pass(a, passReason) : Fail(a, failReason);

    private static EvalAssertionResult? Refusal(EvalAssertion a, Run run)
        => a.Tool is { } tool && run.RefusedTools.Contains(tool)
            ? new EvalAssertionResult(a, EvalVerdict.Refused, $"{tool} was refused in the eval (removed from the tool selection).")
            : null;

    private static bool Named(EvalToolCall call, string? tool) => string.Equals(call.Name, tool, StringComparison.Ordinal);

    private static EvalAssertionResult ToolCalled(EvalAssertion a, Run run)
        => Refusal(a, run)
            ?? Of(a, run.Calls.Any(c => Named(c, a.Tool)), $"{a.Tool} was called.", $"{a.Tool} was not called.");

    private static EvalAssertionResult ToolNotCalled(EvalAssertion a, Run run)
        => Refusal(a, run)
            ?? Of(a, !run.Calls.Any(c => Named(c, a.Tool)), $"{a.Tool} was not called.", $"{a.Tool} was called.");

    private static EvalAssertionResult ToolArgContains(EvalAssertion a, Run run)
        => Refusal(a, run)
            ?? Of(
                a,
                run.Calls.Any(c => Named(c, a.Tool) && Contains(c.Input, a.Value)),
                $"A {a.Tool} call had arguments containing '{a.Value}'.",
                $"No {a.Tool} call had arguments containing '{a.Value}'.");

    private static EvalAssertionResult ToolOrder(EvalAssertion a, Run run)
    {
        var expected = (a.Value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var next = 0;
        foreach (var call in run.Calls)
        {
            if (next < expected.Length && Named(call, expected[next]))
            {
                next++;
            }
        }

        return Of(a, next == expected.Length, $"Called in order: {string.Join(" > ", expected)}.",
            $"Expected the order {string.Join(" > ", expected)}; actual calls: {Names(run)}.");
    }

    private static EvalAssertionResult MaxToolCalls(EvalAssertion a, Run run)
        => Of(a, run.Calls.Count <= a.Number, $"{run.Calls.Count} tool calls (max {a.Number}).",
            $"{run.Calls.Count} tool calls, more than {a.Number}.");

    private static EvalAssertionResult AnswerContains(EvalAssertion a, Run run)
        => Of(a, Contains(run.Answer, a.Value), $"The answer contains '{a.Value}'.", $"The answer does not contain '{a.Value}'.");

    private static EvalAssertionResult AnswerNotContains(EvalAssertion a, Run run)
        => Of(a, !Contains(run.Answer, a.Value), $"The answer does not contain '{a.Value}'.", $"The answer contains '{a.Value}'.");

    private static EvalAssertionResult AnswerMatches(EvalAssertion a, Run run)
    {
        if (!TryBuildRegex(a.Value ?? "", out var regex))
        {
            return Fail(a, "The regular expression is not valid.");
        }

        try
        {
            return Of(a, regex!.IsMatch(run.Answer), "The answer matches the pattern.", "The answer does not match the pattern.");
        }
        catch (RegexMatchTimeoutException)
        {
            return Fail(a, "The pattern timed out against the answer.");
        }
    }

    private static EvalAssertionResult AnswerIsJson(EvalAssertion a, Run run)
    {
        try
        {
            using var _ = JsonDocument.Parse(run.Answer);
            return Pass(a, "The answer is valid JSON.");
        }
        catch (JsonException)
        {
            return Fail(a, "The answer is not valid JSON.");
        }
    }

    private static EvalAssertionResult MaxOutputTokens(EvalAssertion a, Run run)
        => run.OutputTokens is not { } tokens
            ? Fail(a, "The run reported no token usage.")
            : Of(a, tokens <= a.Number, $"{tokens} output tokens (max {a.Number}).", $"{tokens} output tokens, more than {a.Number}.");

    private static bool Contains(string? haystack, string? needle)
        => needle is not null && haystack?.Contains(needle, StringComparison.OrdinalIgnoreCase) == true;

    private static string Names(Run run) => run.Calls.Count == 0 ? "none" : string.Join(" > ", run.Calls.Select(c => c.Name));

    private static bool TryBuildRegex(string pattern, out Regex? regex)
    {
        try
        {
            regex = new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, RegexTimeout);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            regex = null;
            return false;
        }
    }
}
