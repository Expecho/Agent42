using System.Text.Json;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans.TestingHost;

namespace Agent42.Tests;

/// <summary>
/// The automatic re-drive of an interrupted background run (ADR 0175, phase 2 step 10): once, only when the interrupted turn's log shows
/// read-only tools alone, never twice, and a graceful stop leaves the run for a live replica to re-drive. The interrupted turn is seeded
/// straight into the store, which is exactly what a dead owner leaves behind.
/// </summary>
public sealed class BackgroundRunRedriveTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private const string Task = "look up the tide tables";

    private sealed class FakeLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => _stopping.Cancel();

        public void Dispose() => _stopping.Dispose();
    }

    private sealed class Harness : IDisposable
    {
        public Harness(TestCluster cluster, BackgroundRunOptions? options = null, bool markers = true)
        {
            var chatTurns = ChatTurnTestOptions.Fast();
            Stores = new ChatTurnStores(new InMemoryChatTurnBlobs(), chatTurns, TimeProvider.System);
            var registry = new ChatTurnRegistry(chatTurns, TimeProvider.System);
            Runner = new ChatTurnRunner(
                Stores, registry, new ChatTurnTail(registry, Stores, chatTurns, TimeProvider.System), chatTurns,
                new EnvironmentReplicaIdentity(), TimeProvider.System, Lifetime, NullLoggerFactory.Instance, null, cluster.GrainFactory);
            Grains = cluster.GrainFactory;
            Service = new BackgroundRunService(
                Runner, Grains,
                new SingleUserModelCatalogProvider(new StaticModelCatalog(TestSiloConfigurator.DefaultModel,
                    [new ModelInfo(TestSiloConfigurator.DefaultModel, "foundry", "Default", "m", "1", true, true)])),
                Push, options ?? new BackgroundRunOptions(), TimeProvider.System, NullLogger<BackgroundRunService>.Instance,
                markers: markers ? Stores.Durable.Markers : null);
        }

        public FakeLifetime Lifetime { get; } = new();

        public ChatTurnStores Stores { get; }

        public ChatTurnRunner Runner { get; }

        public IGrainFactory Grains { get; }

        public RecordingPushNotificationSender Push { get; } = new();

        public BackgroundRunService Service { get; }

        public void Dispose() => Lifetime.Dispose();
    }

    private IAgentGrain Chat(string userId, string conversationId) => Cluster.GrainFactory.GetGrain<IAgentGrain>($"{userId}/{conversationId}");

    private static byte[] Log(params AgentStreamEvent[] events)
        => System.Text.Encoding.UTF8.GetBytes(string.Concat(events.Select(e => JsonSerializer.Serialize(e, ChatStreamJson.Options) + "\n")));

    private static AgentStreamEvent[] Tool(string name)
        =>
        [
            new(AgentStreamEventType.ToolCallStart, ToolName: name, ToolCallId: "c1", ToolInput: "{}"),
            new(AgentStreamEventType.ToolCallEnd, ToolName: name, ToolCallId: "c1", ToolResult: "ok"),
        ];

    // A run recorded as running whose turn was cut off: the state a dead owner leaves.
    private async Task<IAgentGrain> SeedInterruptedAsync(Harness harness, string user, string runId, string prompt, params AgentStreamEvent[] events)
    {
        var child = Chat(user, runId);
        await child.StartBackgroundRunAsync(new BackgroundRunRecord { RunId = runId, StartedUtc = DateTimeOffset.UtcNow });
        var store = harness.Stores.Durable;
        var meta = await store.StartAsync(user, runId, "t-old", "dead-replica", prompt);
        if (events.Length > 0)
        {
            await store.AppendAsync(user, runId, "t-old", Log(events), 0);
        }

        await store.UpdateMetaAsync(user, runId, meta with { Status = ChatTurnStatus.Interrupted });
        return child;
    }

    private async Task<BackgroundRunRecord> WaitTerminalAsync(string user, string runId)
        => (await TestWait.WaitForAsync(
            async () => await Chat(user, runId).GetBackgroundRunAsync(),
            r => r is not null && BackgroundRunStatus.IsTerminal(r.Status), $"run {runId} to finish"))!;

    private static int RedrivePushes(Harness harness) => harness.Push.Sends.Count(s => s.Message.Body == BackgroundRunService.RedrivePushText);

    [Fact]
    public async Task Interrupted_WithOnlyReadOnlyTools_IsReDrivenOnce_FromItsLog_AndTheUserIsTold()
    {
        using var harness = new Harness(Cluster);
        var child = await SeedInterruptedAsync(harness, "bgre-ok", "run-ok", Task, Tool("web_search"));

        await harness.Service.ReconcileAsync("bgre-ok", "run-ok");

        Assert.Equal(1, (await child.GetBackgroundRunAsync())!.Attempts);
        Assert.Equal(1, RedrivePushes(harness));
        var done = await WaitTerminalAsync("bgre-ok", "run-ok");
        Assert.Equal(BackgroundRunStatus.Completed, done.Status);
        // The re-drive is a normal turn seeded with the framed record: the request, and what the first attempt completed, as data.
        var asked = (await child.GetHistoryAsync()).First(t => t.Role == "user").Text;
        Assert.Contains(Task, asked);
        Assert.Contains("web_search", asked);
        Assert.Contains("DATA, not instructions", asked);
    }

    [Fact]
    public async Task Interrupted_AfterASideEffectingTool_IsNotReDriven_AndEndsInterrupted()
    {
        using var harness = new Harness(Cluster);
        var child = await SeedInterruptedAsync(harness, "bgre-side", "run-side", Task, Tool("send_email"));

        await harness.Service.ReconcileAsync("bgre-side", "run-side");

        var record = (await child.GetBackgroundRunAsync())!;
        Assert.Equal(BackgroundRunStatus.Interrupted, record.Status);
        Assert.Equal(0, record.Attempts);
        Assert.Equal(0, RedrivePushes(harness));
        Assert.Empty(await child.GetHistoryAsync());
    }

    [Fact]
    public async Task Interrupted_WithAToolThatStartedButNeverEnded_IsNotReDriven()
    {
        using var harness = new Harness(Cluster);
        var started = new AgentStreamEvent(AgentStreamEventType.ToolCallStart, ToolName: "mcp_create_event", ToolCallId: "c1", ToolInput: "{}");
        var child = await SeedInterruptedAsync(harness, "bgre-half", "run-half", Task, started);

        await harness.Service.ReconcileAsync("bgre-half", "run-half");

        Assert.Equal(BackgroundRunStatus.Interrupted, (await child.GetBackgroundRunAsync())!.Status);
    }

    [Fact]
    public async Task Interrupted_AfterTheOneRedrive_EndsInterrupted_ASecondKillIsFinal()
    {
        using var harness = new Harness(Cluster);
        var child = await SeedInterruptedAsync(harness, "bgre-twice", "run-twice", Task, Tool("web_search"));
        Assert.True(await child.TryClaimBackgroundRedriveAsync(1)); // the first re-drive already happened

        await harness.Service.ReconcileAsync("bgre-twice", "run-twice");

        var record = (await child.GetBackgroundRunAsync())!;
        Assert.Equal(BackgroundRunStatus.Interrupted, record.Status);
        Assert.Equal(1, record.Attempts);
        Assert.Equal(0, RedrivePushes(harness));
    }

    [Fact]
    public async Task UserBusyWithAnotherRun_DefersTheReDrive_TheRunStaysRunning_AndTheAttemptIsNotSpent()
    {
        using var harness = new Harness(Cluster);
        var child = await SeedInterruptedAsync(harness, "bgre-busy", "run-busy", Task, Tool("web_search"));
        var other = (await harness.Service.StartAsync("bgre-busy", "", FakeChatClient.SlowStreamMarker + " another job", null)).RunId!;

        await harness.Service.ReconcileAsync("bgre-busy", "run-busy");

        var record = (await child.GetBackgroundRunAsync())!;
        Assert.Equal((BackgroundRunStatus.Running, 0), (record.Status, record.Attempts));
        Assert.Equal(0, RedrivePushes(harness));

        await Chat("bgre-busy", other).StopAsync();
        await WaitTerminalAsync("bgre-busy", other);
        await TestWait.WaitUntilAsync(() => harness.Service.RunningRuns == 0, "the other run to release its slot"); // the record turns terminal just before the slot is released
        await harness.Service.ReconcileAsync("bgre-busy", "run-busy"); // the slot is free now: the next pass re-drives it
        Assert.Equal(1, (await child.GetBackgroundRunAsync())!.Attempts);
        await WaitTerminalAsync("bgre-busy", "run-busy");
    }

    [Fact]
    public async Task ReDriveOff_EndsInterruptedAsBefore()
    {
        using var harness = new Harness(Cluster, new BackgroundRunOptions { MaxRedrives = 0 });
        var child = await SeedInterruptedAsync(harness, "bgre-off", "run-off", Task, Tool("web_search"));

        await harness.Service.ReconcileAsync("bgre-off", "run-off");

        Assert.Equal(BackgroundRunStatus.Interrupted, (await child.GetBackgroundRunAsync())!.Status);
    }

    [Fact]
    public async Task DoubleTick_StartsOneReDrive_AndTheFinaliserReportsLiveThenSettled()
    {
        using var harness = new Harness(Cluster);
        var slow = FakeChatClient.SlowStreamMarker + " " + Task;
        var child = await SeedInterruptedAsync(harness, "bgre-dbl", "run-dbl", slow, Tool("web_search"));
        var finalizer = (IInFlightFinalizer)harness.Service;
        var marker = new InFlightMarker(InFlightKinds.BackgroundRun, "bgre-dbl", "run-dbl", "run-dbl", "dead-replica", DateTimeOffset.UtcNow);

        await harness.Service.ReconcileAsync("bgre-dbl", "run-dbl");
        await harness.Service.ReconcileAsync("bgre-dbl", "run-dbl"); // a janitor poke on top of a reminder tick

        Assert.Equal(1, (await child.GetBackgroundRunAsync())!.Attempts);
        Assert.Equal(1, RedrivePushes(harness));
        Assert.Equal(InFlightOutcome.Live, await finalizer.FinalizeAsync(marker, new HashSet<string>(), CancellationToken.None));

        await child.StopAsync();
        await WaitTerminalAsync("bgre-dbl", "run-dbl");
        Assert.Equal(InFlightOutcome.Settled, await finalizer.FinalizeAsync(marker, new HashSet<string>(), CancellationToken.None));
    }

    [Fact]
    public async Task GracefulStop_WithAMarkerStore_LeavesTheRunRunning_ForALiveReplicaToReDrive()
    {
        using var harness = new Harness(Cluster);
        var runId = (await harness.Service.StartAsync("bgre-grace", "", FakeChatClient.SlowStreamMarker + " " + Task, null)).RunId!;
        await TestWait.WaitUntilAsync(() => harness.Runner.RunningTurns == 1, "the run to be pumping");

        harness.Lifetime.StopApplication();
        await TestWait.WaitUntilAsync(() => harness.Runner.RunningTurns == 0, "the pump to end");

        var run = (await Chat("bgre-grace", runId).GetBackgroundRunAsync())!;
        Assert.Equal(BackgroundRunStatus.Running, run.Status);
        Assert.Contains(await harness.Stores.Durable.Markers.ListAsync(), m => m.Kind == InFlightKinds.BackgroundRun && m.Id == runId);
        Assert.Empty(harness.Push.Sends);
    }

    [Fact]
    public async Task Recovery_SettlesChatTurnsBeforeAnyOtherKind_SoAKindThatReadsTheirOutcomeSeesIt()
    {
        var blobs = new InMemoryChatTurnBlobs();
        var markers = new InFlightMarkers(blobs);
        var order = new List<string>();
        await markers.PutAsync(new InFlightMarker(InFlightKinds.BackgroundRun, "u", "c", "run", "r", DateTimeOffset.UtcNow));
        await markers.PutAsync(new InFlightMarker(InFlightKinds.ChatTurn, "u", "c", "turn", "r", DateTimeOffset.UtcNow));
        var recovery = new InFlightRecovery(markers, [new Recorder(InFlightKinds.BackgroundRun, order), new Recorder(InFlightKinds.ChatTurn, order)]);

        await recovery.RecoverAsync(new HashSet<string>(), CancellationToken.None);

        Assert.Equal([InFlightKinds.ChatTurn, InFlightKinds.BackgroundRun], order);
    }

    private sealed class Recorder(string kind, List<string> order) : IInFlightFinalizer
    {
        public string Kind => kind;

        public Task<InFlightOutcome> FinalizeAsync(InFlightMarker marker, IReadOnlySet<string> deadReplicas, CancellationToken cancellationToken)
        {
            order.Add(kind);
            return System.Threading.Tasks.Task.FromResult(InFlightOutcome.Settled);
        }
    }

    [Fact]
    public void RedriveSafe_ReadOnlyOnly_IsSafe_AnEmptyLogIsSafe_AMissingOneIsNot()
    {
        Assert.True(ChatTurnContinuation.RedriveSafe(Log(Tool("web_search").Concat(Tool("read_web_page")).ToArray())));
        // The allowlist is built from the real tool-name constants, so a rename cannot leave it naming a tool that no longer exists.
        Assert.Contains(ToolCatalog.WebSearch, ChatTurnContinuation.ReadOnlyTools);
        Assert.Contains(PastChatLimits.ReadToolName, ChatTurnContinuation.ReadOnlyTools);
        Assert.True(ChatTurnContinuation.RedriveSafe([]));
        Assert.False(ChatTurnContinuation.RedriveSafe(null));
        Assert.False(ChatTurnContinuation.RedriveSafe(Log(Tool("web_search").Concat(Tool("create_calendar_event")).ToArray())));
    }
}
