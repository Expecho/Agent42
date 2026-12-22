using System.Collections.Concurrent;
using Agent42.Agents;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;
using Orleans.TestingHost;

namespace Agent42.Tests;

public interface ICrossSiloReminderGrain : IGrainWithStringKey
{
    Task<string> WhereAsync();

    Task ArmAsync();
}

public sealed class CrossSiloReminderGrain(Orleans.Runtime.ILocalSiloDetails silo) : Grain, ICrossSiloReminderGrain, IRemindable
{
    /// <summary>Tick times per grain key, across silos of the in-process cluster.</summary>
    public static readonly ConcurrentDictionary<string, ConcurrentQueue<(DateTime At, string Silo)>> Ticks = new();

    public Task<string> WhereAsync() => Task.FromResult(silo.Name);

    public async Task ArmAsync() => await this.RegisterOrUpdateReminder("t", TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));

    public Task ReceiveReminder(string reminderName, TickStatus status)
    {
        Ticks.GetOrAdd(this.GetPrimaryKeyString(), _ => new()).Enqueue((DateTime.UtcNow, silo.Name));
        return Task.CompletedTask;
    }
}

public sealed class FastReminderSiloConfigurator : ISiloConfigurator
{
    public void Configure(ISiloBuilder siloBuilder)
    {
        new TestSiloConfigurator().Configure(siloBuilder); // the app's grains need AddAgent42Silo (ProjectLayoutTests)
        siloBuilder.Configure<ReminderOptions>(o => o.MinimumReminderPeriod = TimeSpan.FromSeconds(1));
    }
}

/// <summary>
/// ADR 0174 over a 2-silo <see cref="TestCluster"/>: what a real cluster must keep doing when the caller and the grain sit on
/// different silos, and when a silo goes away. Each scenario runs from BOTH silos' own grain factories, so one of them is always the
/// silo that does NOT host the grain.
/// </summary>
public sealed class CrossSiloTests
{
    private static async Task<TestCluster> NewClusterAsync<TConfigurator>() where TConfigurator : ISiloConfigurator, new()
    {
        var builder = new TestClusterBuilder(2);
        builder.Options.ConfigureFileLogging = false;
        builder.AddSiloBuilderConfigurator<TConfigurator>();
        var cluster = builder.Build();
        await cluster.DeployAsync();
        return cluster;
    }

    private static IGrainFactory FactoryOf(SiloHandle silo) => ((InProcessSiloHandle)silo).SiloHost.Services.GetRequiredService<IGrainFactory>();

    private static async Task<string> HoldOnClientToolAsync(IAsyncEnumerator<AgentStreamEvent> stream)
    {
        while (await stream.MoveNextAsync())
        {
            if (stream.Current.ClientTool == true)
            {
                return stream.Current.ToolCallId!;
            }
        }

        throw new InvalidOperationException("The turn ended without calling a client tool.");
    }

    [Fact]
    public async Task CrossSilo_StreamClientToolAndStop()
    {
        await using var cluster = await NewClusterAsync<TestSiloConfigurator>();
        var (first, second) = (FactoryOf(cluster.Silos[0]), FactoryOf(cluster.Silos[1]));

        foreach (var (caller, other, key) in new[] { (first, second, "cross-a"), (second, first, "cross-b") })
        {
            // A plain streaming turn from `caller`.
            var events = new List<AgentStreamEvent>();
            await foreach (var evt in caller.GetGrain<IAgentGrain>($"{key}/stream").ChatAsync("hello", null))
            {
                events.Add(evt);
            }

            Assert.Contains(events, e => e.Type == AgentStreamEventType.TextDelta);
            Assert.Equal(AgentStreamEventType.Done, events[^1].Type);

            // A client tool: the stream is read through `caller`, the browser's answer is submitted through `other`.
            var prompt = FakeChatClient.CallToolPrompt(ClientToolLimits.ConfirmAction, new { action = "Hold the turn" });
            await using (var stream = caller.GetGrain<IAgentGrain>($"{key}/tool").ChatAsync(prompt, null, clientTools: [ClientToolLimits.ConfirmAction]).GetAsyncEnumerator())
            {
                var callId = await HoldOnClientToolAsync(stream);
                Assert.True(await other.GetGrain<IAgentGrain>($"{key}/tool").SubmitClientToolResultAsync(callId, """{"approved":true}"""));
                while (await stream.MoveNextAsync())
                {
                }
            }

            // Stop, requested through `other`, while the turn is held on a client tool read through `caller`.
            await using (var stream = caller.GetGrain<IAgentGrain>($"{key}/stop").ChatAsync(prompt, null, clientTools: [ClientToolLimits.ConfirmAction]).GetAsyncEnumerator())
            {
                await HoldOnClientToolAsync(stream);
                await other.GetGrain<IAgentGrain>($"{key}/stop").StopAsync();
                var drained = Task.Run(async () =>
                {
                    while (await stream.MoveNextAsync())
                    {
                    }
                });
                Assert.Same(drained, await Task.WhenAny(drained, Task.Delay(TimeSpan.FromSeconds(20))));
            }
        }
    }

    [Fact]
    public async Task CrossSilo_Reminder_FiresOnSurvivor()
    {
        await using var cluster = await NewClusterAsync<FastReminderSiloConfigurator>();
        var secondary = cluster.Silos.Single(s => s.Name != cluster.Primary.Name);
        var keys = new List<string>();
        for (var i = 0; i < 30 && keys.Count < 3; i++)
        {
            var grain = cluster.GrainFactory.GetGrain<ICrossSiloReminderGrain>($"xs-{i}");
            if (await grain.WhereAsync() == secondary.Name)
            {
                keys.Add($"xs-{i}");
                await grain.ArmAsync();
            }
        }

        Assert.NotEmpty(keys);
        await Task.Delay(TimeSpan.FromSeconds(5));

        await cluster.StopSiloAsync(secondary);

        // Late is tolerated (the survivor re-activates the grain on its range takeover), and so is a double: assert "fires again", not "exactly once".
        foreach (var key in keys)
        {
            await TestWait.WaitUntilAsync(
                () => CrossSiloReminderGrain.Ticks[key].Any(t => t.Silo == cluster.Primary.Name),
                $"the reminder of {key} to fire on the survivor", TimeSpan.FromSeconds(60));
        }
    }
}
