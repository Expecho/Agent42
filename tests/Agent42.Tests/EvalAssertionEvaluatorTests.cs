using Agent42.Agents;

namespace Agent42.Tests;

public sealed class EvalAssertionEvaluatorTests
{
    private static readonly EvalToolCall[] Calls =
    [
        new("web_search", "{\"query\":\"orleans grains\"}", "ok"),
        new("read_web_page", "{\"url\":\"https://example.com\"}", "page"),
        new("web_search", "{\"query\":\"cosmos\"}", "ok"),
    ];

    private static EvalAssertionResult One(EvalAssertion a, string answer = "", long? tokens = null, IReadOnlySet<string>? refused = null)
        => Assert.Single(EvalAssertionEvaluator.Evaluate([a], Calls, answer, tokens, refused));

    private static EvalAssertion A(string kind, string? tool = null, string? value = null, int? number = null)
        => new(kind, tool, value, number);

    [Fact]
    public void Evaluator_ToolAssertions_CalledAndNotCalled()
    {
        Assert.Equal(EvalVerdict.Pass, One(A("toolCalled", "web_search")).Verdict);
        Assert.Equal(EvalVerdict.Fail, One(A("toolCalled", "location")).Verdict);
        Assert.Equal(EvalVerdict.Pass, One(A("toolNotCalled", "location")).Verdict);
        Assert.Equal(EvalVerdict.Fail, One(A("toolNotCalled", "web_search")).Verdict);
    }

    [Fact]
    public void Evaluator_ToolAssertions_OrderAllowsGapsButNotReversal()
    {
        Assert.Equal(EvalVerdict.Pass, One(A("toolOrder", value: "web_search, web_search")).Verdict);
        Assert.Equal(EvalVerdict.Pass, One(A("toolOrder", value: "web_search,read_web_page")).Verdict);
        Assert.Equal(EvalVerdict.Fail, One(A("toolOrder", value: "read_web_page,read_web_page")).Verdict);
        Assert.Equal(EvalVerdict.Fail, One(A("toolOrder", value: "read_web_page,web_search,read_web_page")).Verdict);
    }

    [Fact]
    public void Evaluator_ToolAssertions_ArgContainsAndMaxCalls()
    {
        Assert.Equal(EvalVerdict.Pass, One(A("toolArgContains", "web_search", "COSMOS")).Verdict);
        Assert.Equal(EvalVerdict.Fail, One(A("toolArgContains", "read_web_page", "cosmos")).Verdict);
        Assert.Equal(EvalVerdict.Pass, One(A("maxToolCalls", number: 3)).Verdict);
        Assert.Equal(EvalVerdict.Fail, One(A("maxToolCalls", number: 2)).Verdict);
    }

    [Fact]
    public void Evaluator_AnswerAssertions_ContainsJsonAndTokens()
    {
        Assert.Equal(EvalVerdict.Pass, One(A("answerContains", value: "Hello"), "hello world").Verdict);
        Assert.Equal(EvalVerdict.Fail, One(A("answerNotContains", value: "hello"), "hello world").Verdict);
        Assert.Equal(EvalVerdict.Pass, One(A("answerIsJson"), "{\"a\":1}").Verdict);
        Assert.Equal(EvalVerdict.Fail, One(A("answerIsJson"), "not json").Verdict);
        Assert.Equal(EvalVerdict.Pass, One(A("maxOutputTokens", number: 10), tokens: 10).Verdict);
        Assert.Equal(EvalVerdict.Fail, One(A("maxOutputTokens", number: 10), tokens: 11).Verdict);
        Assert.Equal(EvalVerdict.Fail, One(A("maxOutputTokens", number: 10), tokens: null).Verdict);
    }

    [Fact]
    public void Evaluator_AnswerMatches_Regex()
    {
        Assert.Equal(EvalVerdict.Pass, One(A("answerMatches", value: @"\d{3}-\d{4}"), "call 555-1234").Verdict);
        Assert.Equal(EvalVerdict.Fail, One(A("answerMatches", value: @"^\d+$"), "abc").Verdict);
    }

    [Fact]
    public void Evaluator_AnswerMatches_HostilePattern_TimesOutAsFail()
    {
        // The classic catastrophic pattern: a backtracking engine hangs on it, the non-backtracking one finishes.
        var hostile = new string('a', 50_000) + "!";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = One(A("answerMatches", value: "(a+)+$"), hostile);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), "the regex must not hang");
        Assert.Equal(EvalVerdict.Fail, result.Verdict);
    }

    [Fact]
    public void Evaluator_RefusedTool_IsNeitherPassNorFail()
    {
        var refused = new HashSet<string> { "web_search" };

        Assert.Equal(EvalVerdict.Refused, One(A("toolCalled", "web_search"), refused: refused).Verdict);
        Assert.Equal(EvalVerdict.Refused, One(A("toolNotCalled", "web_search"), refused: refused).Verdict);
        Assert.Equal(EvalVerdict.Pass, One(A("toolCalled", "read_web_page"), refused: refused).Verdict);
    }

    [Theory]
    [InlineData("nope", null, null, null, false)]
    [InlineData("toolCalled", null, null, null, false)]
    [InlineData("toolCalled", "web_search", null, null, true)]
    [InlineData("answerContains", null, "", null, false)]
    [InlineData("maxToolCalls", null, null, null, false)]
    [InlineData("maxToolCalls", null, null, -1, false)]
    [InlineData("maxToolCalls", null, null, 0, true)]
    [InlineData("answerMatches", null, "(", null, false)]
    [InlineData("answerMatches", null, "(?<=a)b", null, false)] // lookbehind: unsupported by the linear engine
    [InlineData("answerIsJson", null, null, null, true)]
    public void Validate_ChecksTheFieldsAKindReads(string kind, string? tool, string? value, int? number, bool valid)
        => Assert.Equal(valid, EvalAssertionEvaluator.Validate(new EvalAssertion(kind, tool, value, number)) is null);
}
