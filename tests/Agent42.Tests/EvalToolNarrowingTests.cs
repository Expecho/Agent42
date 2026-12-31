using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>The tool selection an eval runs with (ADR 0172) and the ask_agent narrowing it shares code with (ADR 0070).</summary>
public sealed class EvalToolNarrowingTests
{
    private const string Server = "0123456789abcdef0123456789abcdef";

    [Fact]
    public void ForEval_NullSelection_DropsOwnerScopedKeysAndEveryMcpKey()
    {
        var keys = AgentToolNarrowing.ForEval(null, null);

        foreach (var excluded in AgentToolNarrowing.ExcludedFromAskAgent)
        {
            Assert.DoesNotContain(excluded, keys);
        }

        Assert.DoesNotContain(ToolCatalog.Mcp, keys);
        Assert.DoesNotContain(keys, ToolCatalog.IsMcpServerKey);
        Assert.Contains(ToolCatalog.Skills, keys);
        Assert.Contains(ToolCatalog.WebSearch, keys);
    }

    [Fact]
    public void ForEval_DropsPerServerAndPerToolMcpKeys()
    {
        var keys = AgentToolNarrowing.ForEval(
            [ToolCatalog.WebSearch, ToolCatalog.McpServerKey(Server), ToolCatalog.McpToolKey(Server, "send")], null);

        Assert.Equal([ToolCatalog.WebSearch], keys);
    }

    [Fact]
    public void ForEval_OptIn_RestoresAKeyTheAgentSelected()
    {
        var tool = ToolCatalog.McpToolKey(Server, "read");
        var keys = AgentToolNarrowing.ForEval([ToolCatalog.WebSearch, tool], [tool]);

        Assert.Contains(tool, keys);
    }

    [Fact]
    public void ForEval_OptIn_NeverAddsAKeyTheAgentLacks()
    {
        var keys = AgentToolNarrowing.ForEval(
            [ToolCatalog.WebSearch, ToolCatalog.McpServerKey(Server)],
            [ToolCatalog.McpServerKey("other"), ToolCatalog.SkillKey("nope")]);

        Assert.Equal([ToolCatalog.WebSearch], keys);
    }

    [Fact]
    public void ForEval_OptIn_WildcardOrServerKeyCoversAPerToolKey()
    {
        var tool = ToolCatalog.McpToolKey(Server, "read");

        Assert.Contains(tool, AgentToolNarrowing.ForEval([ToolCatalog.Mcp], [tool]));
        Assert.Contains(tool, AgentToolNarrowing.ForEval([ToolCatalog.McpServerKey(Server)], [tool]));
        Assert.DoesNotContain(tool, AgentToolNarrowing.ForEval([ToolCatalog.McpServerKey("other")], [tool]));
    }

    [Fact]
    public void ForEval_OptIn_SkillsWildcardCoversASkillKey()
    {
        var skill = ToolCatalog.SkillKey("planner");

        Assert.Contains(skill, AgentToolNarrowing.ForEval([ToolCatalog.Skills], [skill]));
        Assert.DoesNotContain(skill, AgentToolNarrowing.ForEval([ToolCatalog.WebSearch], [skill]));
    }

    [Theory]
    [InlineData(ToolCatalog.Memory)]
    [InlineData(ToolCatalog.PushNotification)]
    [InlineData(ToolCatalog.Fleet)]
    [InlineData(ToolCatalog.Canvas)]
    [InlineData(ToolCatalog.Logbook)]
    [InlineData(ToolCatalog.Background)]
    [InlineData(ToolCatalog.PastChats)]
    [InlineData(ToolCatalog.WebSearch)]
    public void ForEval_OptIn_OwnerScopedAndStaticKeysCannotBeOptedIn(string key)
    {
        var keys = AgentToolNarrowing.ForEval(null, [key]);

        Assert.Equal(AgentToolNarrowing.ExcludedFromAskAgent.Contains(key), !keys.Contains(key));
    }

    [Fact]
    public void AskAgent_StillExcludesOwnerScopedTools()
    {
        var keys = AgentToolNarrowing.WithoutOwnerScopedTools(null);

        Assert.All(AgentToolNarrowing.ExcludedFromAskAgent, k => Assert.DoesNotContain(k, keys));
        Assert.Contains(ToolCatalog.Mcp, keys);
        Assert.Contains(ToolCatalog.Skills, keys);
    }
}
