using System.Runtime.CompilerServices;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;

namespace Agent42.Tests;

/// <summary>
/// ADR 0174, the graceful interrupt: the barrier runs at the silo's <c>Active</c> stage where grain calls still work, which a
/// hosted service registered before <c>UseOrleans</c> (every one in <c>Program.cs</c>) cannot do (spike S6).
/// </summary>
public sealed class InFlightLifecycleTests
{
    private sealed class FakeWork(string name, Func<CancellationToken, Task> body) : IInFlightWork
    {
        public string Name => name;

        public int Calls { get; private set; }

        public Task InterruptAndWaitAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return body(cancellationToken);
        }
    }

    // The same order as Program.cs: the hosted service and the in-flight work first, the silo after.
    private static IHost Silo(Action<IServiceCollection> before, int budgetSeconds = 20)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Shutdown:InterruptBudgetSeconds"] = budgetSeconds.ToString() });
        builder.Services.AddInFlightShutdown(builder.Configuration);
        before(builder.Services);
        builder.UseOrleans(silo => silo.UseLocalhostClustering(PostgresSilo.FreePort(), PostgresSilo.FreePort()));
        return builder.Build();
    }

    private sealed class GrainCallOnStop(IServiceProvider services, List<string> log) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            try
            {
                await services.GetRequiredService<IGrainFactory>().GetGrain<IClusterProbeGrain>("x").WhoAsync().WaitAsync(TimeSpan.FromSeconds(5));
                log.Add("hosted: ok");
            }
            catch (Exception ex)
            {
                log.Add("hosted: " + ex.GetType().Name);
            }
        }
    }

    [Fact]
    public async Task SiloShutdown_DrainsInFlightWork_WhileGrainCallsStillWork()
    {
        var log = new List<string>();
        var work = new FakeWork("fake", _ => Task.CompletedTask);
        IGrainFactory? grains = null;
        var grainCallWork = new FakeWork("grain-call", async ct =>
        {
            await grains!.GetGrain<IClusterProbeGrain>("x").WhoAsync().WaitAsync(ct);
            log.Add("barrier: grain call ok");
        });
        using var host = Silo(s =>
        {
            s.AddSingleton<IInFlightWork>(work);
            s.AddSingleton<IInFlightWork>(grainCallWork);
            s.AddHostedService(sp => new GrainCallOnStop(sp, log));
        });
        await host.StartAsync();
        grains = host.Services.GetRequiredService<IGrainFactory>();

        await host.StopAsync();

        Assert.Contains("barrier: grain call ok", log); // the Active-stage barrier can call a grain
        Assert.Contains("hosted: SiloUnavailableException", log); // and the old shape cannot: it stops after the silo
        Assert.Equal(1, work.Calls);
        Assert.Equal(1, grainCallWork.Calls);
    }

    [Fact]
    public async Task Barrier_BudgetExhausted_LogsAndTheSiloStillStops()
    {
        var hang = new FakeWork("hangs", ct => Task.Delay(Timeout.InfiniteTimeSpan, ct));
        using var host = Silo(s => s.AddSingleton<IInFlightWork>(hang), budgetSeconds: 1);
        await host.StartAsync();

        var started = DateTime.UtcNow;
        await host.StopAsync();

        Assert.Equal(1, hang.Calls);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15), "the barrier must give up at its budget");
    }

    [Fact]
    public async Task Barrier_OneWorkFailing_DoesNotStopTheOthers()
    {
        var failing = new FakeWork("fails", _ => throw new InvalidOperationException("boom"));
        var fine = new FakeWork("fine", _ => Task.CompletedTask);
        using var host = Silo(s =>
        {
            s.AddSingleton<IInFlightWork>(failing);
            s.AddSingleton<IInFlightWork>(fine);
        });
        await host.StartAsync();

        await host.StopAsync();

        Assert.Equal(1, failing.Calls);
        Assert.Equal(1, fine.Calls);
    }

    [Fact]
    public async Task ChatTurn_InFlightAtShutdown_IsWrittenAsInterrupted_ThroughTheBarrier()
    {
        var options = ChatTurnTestOptions.Fast();
        var stores = new ChatTurnStores(new InMemoryChatTurnBlobs(), options, TimeProvider.System);
        var registry = new ChatTurnRegistry(options, TimeProvider.System);
        var lifetime = new StopSignal();
        var runner = new ChatTurnRunner(
            stores, registry, new ChatTurnTail(registry, stores, options, TimeProvider.System), options,
            new EnvironmentReplicaIdentity(), TimeProvider.System, lifetime, NullLoggerFactory.Instance);
        var started = await runner.StartAsync("u", "c", ephemeral: false, Blocks());
        using var host = Silo(s => s.AddSingleton<IInFlightWork>(runner));
        await host.StartAsync();

        lifetime.StopApplication(); // SIGTERM: the pumps are cancelled first
        await host.StopAsync(); // then the barrier waits for their last writes

        var meta = await stores.Durable.GetMetaAsync("u", "c", started.TurnId);
        Assert.Equal(ChatTurnStatus.Interrupted, meta!.Status); // WRITTEN, not just read as stale
        Assert.Equal(0, runner.RunningTurns);
    }

    [Fact]
    public void Registration_ChatTurnsAndFleet_AreInFlightWork_AndTheHostGetsTimeToWrite()
    {
        var config = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddInFlightShutdown(config);

        using var provider = services.BuildServiceProvider();
        Assert.Equal(TimeSpan.FromSeconds(50), provider.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout);
        Assert.Equal(TimeSpan.FromSeconds(20), provider.GetRequiredService<InFlightShutdownOptions>().Budget);
        Assert.Contains(services, d => d.ServiceType == typeof(ILifecycleParticipant<ISiloLifecycle>));

        var chat = new ServiceCollection();
        chat.AddChatTurns(config);
        Assert.Contains(chat, d => d.ServiceType == typeof(IInFlightWork));
        Assert.Contains(typeof(IInFlightWork), typeof(ChatTurnRunner).GetInterfaces());
        Assert.Contains(typeof(IInFlightWork), typeof(FleetTaskService).GetInterfaces());
    }

    private static async IAsyncEnumerable<AgentStreamEvent> Blocks([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return new AgentStreamEvent(AgentStreamEventType.TextDelta, Text: "first");
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    private sealed class StopSignal : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => _stopping.Cancel();
    }
}
