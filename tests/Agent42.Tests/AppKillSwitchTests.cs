using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agent42.Tests;

/// <summary>Apps off (ADR 0182): nothing is registered, and the shared cluster (which registers none) offers no tool.</summary>
public sealed class AppKillSwitchTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    [Fact]
    public void Apps_off_registers_nothing()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Apps:Enabled"] = "false" })
            .Build();

        Assert.Empty(new ServiceCollection().AddUserApps(configuration));
    }

    [Fact]
    public async Task Without_the_services_a_chat_has_no_app_tool_even_when_selected()
    {
        var chat = Cluster.GrainFactory.GetGrain<IAgentGrain>("apps-off/c");
        await chat.SetEnabledToolsAsync([ToolCatalog.AppBuilder, ToolCatalog.AppKey("greet")]);

        var reply = new System.Text.StringBuilder();
        await foreach (var evt in chat.ChatAsync("hi", null))
        {
            reply.Append(evt.Text);
        }

        Assert.DoesNotContain("app_greet", reply.ToString());
        Assert.DoesNotContain(AppToolLimits.BuildName, reply.ToString());
        Assert.DoesNotContain(AppToolLimits.ScheduleName, reply.ToString());
    }
}

/// <summary>A host that registers no app services answers 404 on the app endpoints.</summary>
public sealed class AppKillSwitchApiTests(SharedApiFixture fixture) : SharedClusterTests<SharedApiFixture>(fixture)
{
    [Fact]
    public async Task The_app_endpoints_answer_404()
    {
        using var response = await Fixture.Client.GetAsync("/api/apps");

        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }
}
