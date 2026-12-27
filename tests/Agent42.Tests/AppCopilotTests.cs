using Agent42.Agents;
using Microsoft.Extensions.DependencyInjection;

namespace Agent42.Tests;

public sealed class AppCopilotTests(AppsClusterFixture fixture) : AppGrainTests(fixture)
{
    [Fact]
    public async Task A_copilot_chat_gets_the_app_but_cannot_schedule_it()
    {
        await ApproveAsync("pilot");
        var chat = Chat("pilot");
        await chat.BindAgentAsync(new AgentBinding(
            "copilot-agent", "Pilot", "You fly.", TestSiloConfigurator.DefaultModel,
            [ToolCatalog.AppBuilder, ToolCatalog.AppKey("greet")], AgentKinds.Copilot));

        await ReplyAsync(chat, "hi");

        var request = Cluster.Silos
            .SelectMany(s => Cluster.GetSiloServiceProvider(s.SiloAddress)
                .GetRequiredService<RecordingCopilotAgentFactory>().RequestsFor("c"))
            .Last(r => r.UserId == "pilot");
        var names = request.Tools.Select(t => t.Name).ToList();
        Assert.Contains("app_greet", names);
        Assert.Contains("build_app", names);
        Assert.DoesNotContain(AppToolLimits.ScheduleName, names);
    }
}
