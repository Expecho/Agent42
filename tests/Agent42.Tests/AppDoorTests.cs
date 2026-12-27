using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>Stored-agent doors and the fleet (ADR 0182): only an explicitly listed app can be called, none can be written.</summary>
public sealed class AppDoorTests(AppsClusterFixture fixture) : AppGrainTests(fixture)
{
    private async Task<IAgentGrain> AgentChatAsync(string user, params string[] tools)
    {
        await ApproveAsync(user);
        var chat = Chat(user);
        await chat.BindAgentAsync(new AgentBinding("a", "Door", "Help.", TestSiloConfigurator.DefaultModel, tools));
        return chat;
    }

    private static bool Ran(string input) => AppsClusterFixture.Runner.Requests.Any(r => r.Input == input);

    [Fact] // agent-run, inbound email and webhooks enqueue
    public async Task An_enqueued_prompt_runs_a_listed_app_only()
    {
        var listed = await AgentChatAsync("door-queue", ToolCatalog.AppKey("greet"));
        var unlisted = await AgentChatAsync("door-queue-no", ToolCatalog.WebSearch);

        await listed.EnqueuePromptAsync(FakeChatClient.CallToolPrompt("app_greet", new { input = "queued" }), null);
        await unlisted.EnqueuePromptAsync(FakeChatClient.CallToolPrompt("app_greet", new { input = "unlisted" }), null);

        // One-way calls: the history read waits behind each turn, but the turn may still be starting.
        for (var i = 0; i < 100 && (!Ran("queued") || (await unlisted.GetHistoryAsync()).Count < 2); i++)
        {
            await Task.Delay(50);
        }

        Assert.True(Ran("queued"));
        Assert.False(Ran("unlisted"));
    }

    [Fact] // chat apps and the agent MCP server drain a non-interactive turn
    public async Task A_non_interactive_turn_runs_a_listed_app_and_authors_nothing()
    {
        var chat = await AgentChatAsync("door-mcp", ToolCatalog.AppKey("greet"), ToolCatalog.AppBuilder);

        await ReplyAsync(chat, FakeChatClient.CallToolPrompt("app_greet", new { input = "over-mcp" }), interactive: false);
        var reply = await ReplyAsync(
            chat, FakeChatClient.CallToolPrompt(AppToolLimits.BuildName, new { name = "x", specification = "y" }),
            interactive: false);

        Assert.True(Ran("over-mcp"));
        Assert.DoesNotContain(AppsClusterFixture.Builder.Requests, r => r.UserId == "door-mcp");
        Assert.Contains("normal chat", reply);
    }

    [Fact]
    public async Task The_fleet_offers_listed_apps_only()
    {
        await ApproveAsync("door-fleet");
        var services = Cluster.GetSiloServiceProvider(Cluster.Primary.SiloAddress);
        var catalog = new FleetToolCatalog(
            Cluster.GrainFactory, NullLogger<FleetToolCatalog>.Instance, apps: services.GetRequiredService<IAppService>());

        async Task<List<string>> NamesAsync(params string[] selection) =>
            [.. (await catalog.BuildAsync("door-fleet", "task", selection, interaction: null!, default))
                .Select(t => t.Name)];

        Assert.Equal(["app_greet"], await NamesAsync(ToolCatalog.AppKey("greet"), ToolCatalog.AppBuilder));
        Assert.Empty(await NamesAsync(ToolCatalog.AppBuilder));
    }
}
