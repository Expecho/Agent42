using System.Runtime.CompilerServices;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>
/// The completion seam of <see cref="ChatTurnRunner.StartAsync"/> (ADR 0165, AC18): normal end, a stop, a throw and a host stop each
/// report the right terminal value exactly once, and a caller that passes no callback behaves as before.
/// </summary>
public sealed class ChatTurnRunnerTests
{
    private sealed class FakeLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => _stopping.Cancel();

        public void Dispose() => _stopping.Dispose();
    }

    private static (ChatTurnRunner Runner, FakeLifetime Lifetime) Create()
    {
        var options = ChatTurnTestOptions.Fast();
        var stores = new ChatTurnStores(new InMemoryChatTurnBlobs(), options, TimeProvider.System);
        var registry = new ChatTurnRegistry(options, TimeProvider.System);
        var tail = new ChatTurnTail(registry, stores, options, TimeProvider.System);
        var lifetime = new FakeLifetime();
        return (new ChatTurnRunner(
            stores, registry, tail, options, new EnvironmentReplicaIdentity(), TimeProvider.System, lifetime, NullLoggerFactory.Instance), lifetime);
    }

    private static async IAsyncEnumerable<AgentStreamEvent> Normal()
    {
        yield return new AgentStreamEvent(AgentStreamEventType.TextDelta, Text: "hi");
        await Task.Yield();
        yield return new AgentStreamEvent(AgentStreamEventType.Done);
    }

    private static async IAsyncEnumerable<AgentStreamEvent> Stopped()
    {
        yield return new AgentStreamEvent(AgentStreamEventType.TextDelta, Text: "part");
        await Task.Yield();
        yield return new AgentStreamEvent(AgentStreamEventType.Done, Stopped: true);
    }

    private static async IAsyncEnumerable<AgentStreamEvent> Throws()
    {
        yield return new AgentStreamEvent(AgentStreamEventType.TextDelta, Text: "x");
        await Task.Yield();
        throw new InvalidOperationException("the grain broke");
    }

    private static async IAsyncEnumerable<AgentStreamEvent> BlocksUntilCancelled([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return new AgentStreamEvent(AgentStreamEventType.TextDelta, Text: "first");
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    // Starts the turn with a callback that records every call, then waits for the runner to count the turn as finished.
    private static async Task<List<PumpedTurnEnd>> RunAsync(ChatTurnRunner runner, IAsyncEnumerable<AgentStreamEvent> source)
    {
        var calls = new List<PumpedTurnEnd>();
        await runner.StartAsync("u", "c", ephemeral: false, source, end =>
        {
            lock (calls)
            {
                calls.Add(end);
            }

            return Task.CompletedTask;
        });
        await runner.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);
        return calls;
    }

    [Fact]
    public async Task Completion_NormalEnd_ReportsCompletedNotStopped_Once()
    {
        var (runner, lifetime) = Create();
        using var _ = lifetime;

        var calls = await RunAsync(runner, Normal());

        Assert.Equal(new PumpedTurnEnd(ChatTurnStatus.Completed, Stopped: false), Assert.Single(calls));
    }

    [Fact]
    public async Task Completion_Stop_ReportsCompletedWithStopped_Once()
    {
        var (runner, lifetime) = Create();
        using var _ = lifetime;

        var calls = await RunAsync(runner, Stopped());

        Assert.Equal(new PumpedTurnEnd(ChatTurnStatus.Completed, Stopped: true), Assert.Single(calls));
    }

    [Fact]
    public async Task Completion_GrainThrows_ReportsFailed_Once()
    {
        var (runner, lifetime) = Create();
        using var _ = lifetime;

        var calls = await RunAsync(runner, Throws());

        Assert.Equal(ChatTurnStatus.Failed, Assert.Single(calls).Status);
    }

    [Fact]
    public async Task Completion_HostStop_ReportsInterrupted_Once_AndShutdownWaitsForTheCallback()
    {
        var (runner, lifetime) = Create();
        using var _ = lifetime;
        var calls = new List<PumpedTurnEnd>();
        var release = new TaskCompletionSource();
        var finished = false;

        await runner.StartAsync("u", "c", ephemeral: false, BlocksUntilCancelled(), async end =>
        {
            calls.Add(end);
            await release.Task;
            finished = true;
        });
        lifetime.StopApplication();
        var stopping = runner.StopAsync(CancellationToken.None);
        await TestWait.WaitForAsync(() => Task.FromResult(calls.Count), n => n == 1, "the completion callback");

        Assert.False(stopping.IsCompleted); // shutdown waits for the callback: the service finalises there
        release.SetResult();
        await stopping;

        Assert.True(finished);
        Assert.Equal(ChatTurnStatus.Interrupted, Assert.Single(calls).Status);
    }

    [Fact]
    public async Task Completion_ACallbackThatThrows_IsLogged_AndDoesNotWedgeTheRunner()
    {
        var (runner, lifetime) = Create();
        using var _ = lifetime;

        await runner.StartAsync("u", "c", ephemeral: false, Normal(), _ => throw new InvalidOperationException("callback bug"));
        await runner.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);

        Assert.Equal(0, runner.RunningTurns);
    }

    [Fact]
    public async Task OldCallers_PassNothing_AndBehaveAsBefore()
    {
        var (runner, lifetime) = Create();
        using var _ = lifetime;

        var started = await runner.StartAsync("u", "c", ephemeral: false, Normal());
        await runner.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);

        Assert.False(string.IsNullOrEmpty(started.TurnId));
        Assert.Equal(0, runner.RunningTurns);
    }
}
