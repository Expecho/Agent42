namespace Agent42.Tests;

/// <summary>The Evals tab of the agent dialog (ADR 0172): the module is in the service worker's all-or-nothing SHELL, CACHE was bumped, and the markup the module reads exists.</summary>
public sealed class AgentEvalsAssetsTests
{
    private static readonly string Wwwroot = Path.Combine(StaticAssetsServerFixture.ResolveBackendDir(), "wwwroot");

    private static string Read(string relative) => File.ReadAllText(Path.Combine(Wwwroot, relative));

    [Fact]
    public void Module_IsInShell_AndReachableFromMain()
    {
        Assert.Contains("\"/js/agentevals.js\"", Read("sw.js"), StringComparison.Ordinal);
        Assert.Contains("agentevals.js", Read("js/main.js"), StringComparison.Ordinal);
        Assert.Contains("agentevals.js", Read("js/agents.js"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("agentEvalsUnsaved")]
    [InlineData("agentEvalsSection")]
    [InlineData("agentEvalsList")]
    [InlineData("agentEvalsEditor")]
    [InlineData("agentEvalsAddBtn")]
    [InlineData("agentEvalsRunBtn")]
    [InlineData("agentEvalsEstimate")]
    [InlineData("agentEvalsStatus")]
    [InlineData("agentEvalsResults")]
    [InlineData("tabAgentEvals")]
    [InlineData("panelAgentEvals")]
    public void Markup_HasTheElementTheModuleReads(string id)
        => Assert.Contains($"id=\"{id}\"", Read("index.html"), StringComparison.Ordinal);

    // Server strings (prompts, tool arguments, answers) must reach the page as text, never as markup.
    [Fact]
    public void Module_NeverParsesHtml()
    {
        var js = Read("js/agentevals.js");

        Assert.DoesNotContain("innerHTML", js, StringComparison.Ordinal);
        Assert.DoesNotContain("insertAdjacentHTML", js, StringComparison.Ordinal);
    }
}
