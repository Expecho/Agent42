using Agent42.Agents;

namespace Agent42.Tests;

public sealed class AppSelectionTests(AppsClusterFixture fixture) : AppGrainTests(fixture)
{
    [Fact]
    public async Task A_null_selection_gets_no_app_and_an_explicit_key_does()
    {
        await ApproveAsync("select-null");
        var chat = Chat("select-null");

        var all = await ReplyAsync(chat, "hi");
        await chat.SetEnabledToolsAsync([ToolCatalog.AppBuilder, ToolCatalog.AppKey("greet")]);
        var picked = await ReplyAsync(chat, "hi");

        Assert.Contains("build_app", all);
        Assert.DoesNotContain("app_greet", all);
        Assert.Contains("app_greet", picked);
    }

    [Fact]
    public async Task The_picker_projection_never_adds_an_app_key()
    {
        await ApproveAsync("select-projection");

        var enabled = await Chat("select-projection").GetEnabledToolsAsync();

        Assert.DoesNotContain(enabled, ToolCatalog.IsAppKey);
    }

    [Fact]
    public void Evals_drop_apps_and_the_agent_door_keeps_only_listed_ones()
    {
        string[] keys = [ToolCatalog.WebSearch, ToolCatalog.AppBuilder, ToolCatalog.AppKey("greet")];

        Assert.Equal([ToolCatalog.WebSearch], AgentToolNarrowing.ForEval(keys, null));
        Assert.Equal([ToolCatalog.WebSearch, ToolCatalog.AppKey("greet")], AgentToolNarrowing.WithoutOwnerScopedTools(keys));
        Assert.DoesNotContain(AgentToolNarrowing.WithoutOwnerScopedTools(null), ToolCatalog.IsAppKey);
    }

    [Fact]
    public void Sanitize_keeps_app_keys() =>
        Assert.Equal(
            [ToolCatalog.WebSearch, "app:greet"], ToolCatalog.Sanitize(["app:greet", "nonsense", ToolCatalog.WebSearch]));
}
