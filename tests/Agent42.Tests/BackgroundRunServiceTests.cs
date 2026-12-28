using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans.TestingHost;

namespace Agent42.Tests;

/// <summary>
/// The single-agent background run service (ADR 0165) through a real cluster and the real resumable-turn runner: it runs in its own chat,
/// delivers the result to the origin exactly once with one constant-text push, and enforces the caps, the watchdog, the user stop and a graceful
/// shutdown. The crash backstop (<c>ReconcileAsync</c>) is covered here too, because it shares the finalisation.
/// </summary>
public sealed class BackgroundRunServiceTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private const string Alice = "bgsvc-alice";
    private const string SlowTask = FakeChatClient.SlowStreamMarker + " research the history of lighthouses";

    private sealed class FakeLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => _stopping.Cancel();

        public void Dispose() => _stopping.Dispose();
    }

    // A service over the shared cluster and a runner of its own. Pushes go to a recorder of its own, so a test sees exactly what the service sent.
    private sealed class Harness : IDisposable
    {
        public Harness(TestCluster cluster, BackgroundRunOptions? options = null, IUserModelCatalogProvider? catalogs = null, IOfficeActivity? office = null, ILogbookWriter? logbook = null)
        {
            var chatTurns = ChatTurnTestOptions.Fast();
            var stores = new ChatTurnStores(new InMemoryChatTurnBlobs(), chatTurns, TimeProvider.System);
            var registry = new ChatTurnRegistry(chatTurns, TimeProvider.System);
            Runner = new ChatTurnRunner(
                stores, registry, new ChatTurnTail(registry, stores, chatTurns, TimeProvider.System), chatTurns,
                new EnvironmentReplicaIdentity(), TimeProvider.System, Lifetime, NullLoggerFactory.Instance, office, cluster.GrainFactory);
            Office = office;
            Logbook = logbook;
            Grains = cluster.GrainFactory;
            Service = Create(options, catalogs);
        }

        public FakeLifetime Lifetime { get; } = new();

        public IOfficeActivity? Office { get; }

        public ILogbookWriter? Logbook { get; }

        public ChatTurnRunner Runner { get; }

        public IGrainFactory Grains { get; }

        public RecordingPushNotificationSender Push { get; } = new();

        public BackgroundRunService Service { get; private set; }

        // A second service over the SAME runner and store but with an empty in-process registry: the other replica during a rollover.
        public BackgroundRunService Create(BackgroundRunOptions? options = null, IUserModelCatalogProvider? catalogs = null)
        {
            Service = new BackgroundRunService(
                Runner, Grains, catalogs ?? DefaultCatalogs(), Push, options ?? new BackgroundRunOptions(), TimeProvider.System,
                NullLogger<BackgroundRunService>.Instance, Office, logbook: Logbook);
            return Service;
        }

        public void Dispose() => Lifetime.Dispose();
    }

    private static SingleUserModelCatalogProvider DefaultCatalogs()
        => new(new StaticModelCatalog(TestSiloConfigurator.DefaultModel,
        [
            new ModelInfo(TestSiloConfigurator.DefaultModel, "foundry", "Default", "m", "1", true, true),
            new ModelInfo("foundry:copilot-only", "copilot", "Copilot", "c", "1", true, true, CopilotOnly: true),
        ]));

    private IAgentGrain Chat(string userId, string conversationId) => Cluster.GrainFactory.GetGrain<IAgentGrain>($"{userId}/{conversationId}");

    // An origin that already exists (a stored record), as a chat the user has been using.
    private async Task<IAgentGrain> SeedOriginAsync(string userId, string conversationId)
    {
        var origin = Chat(userId, conversationId);
        await foreach (var _ in origin.ChatAsync("hello", null))
        {
        }

        return origin;
    }

    private async Task<BackgroundRunRecord> WaitTerminalAsync(string userId, string runId)
        => (await TestWait.WaitForAsync(
            async () => await Chat(userId, runId).GetBackgroundRunAsync(),
            r => r is not null && BackgroundRunStatus.IsTerminal(r.Status), $"run {runId} to finish"))!;

    private static int ResultTurns(IReadOnlyList<ChatTurn> history)
        => history.Count(t => t.Role == "user" && t.Text.Contains(BackgroundRunToolLimits.ResultOpenTag, StringComparison.Ordinal));

    private async Task<IReadOnlyList<ChatTurn>> WaitResultAsync(IAgentGrain origin)
        => await TestWait.WaitForAsync(() => origin.GetHistoryAsync(), h => ResultTurns(h) >= 1, "the result turn in the origin chat");

    private sealed class ThrowingCatalogs : IUserModelCatalogProvider
    {
        public Task<IModelCatalog> GetForUserAsync(string userId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("catalog unavailable");
    }

    // A start that fails after the slot is reserved gives the slot back BEFORE it answers, so the user's next start is not refused as "busy".
    [Fact]
    public async Task Start_ThatFailsAfterReserving_ReleasesTheSlotBeforeAnswering()
    {
        using var harness = new Harness(Cluster, catalogs: new ThrowingCatalogs());
        var failed = await harness.Service.StartAsync(Alice + "-release", "origin-release", "Do a thing", TestSiloConfigurator.DefaultModel);
        Assert.Null(failed.RunId);
        Assert.NotNull(failed.Error);

        var retried = await harness.Create(catalogs: DefaultCatalogs()).StartAsync(Alice + "-release", "origin-release", "Do a thing", TestSiloConfigurator.DefaultModel);
        Assert.NotEqual(BackgroundRunRefusal.UserBusy, retried.Refusal);
    }
    // ---- the virtual office (ADR 0173) ----

    [Fact]
    public async Task Office_StartAndFinish_ReportAwayThenIdle()
    {
        var office = new RecordingOffice();
        using var harness = new Harness(Cluster, office: office);
        await SeedOriginAsync(Alice, "origin-office");

        var runId = (await harness.Service.StartAsync(Alice, "origin-office", "SECRET task text", null)).RunId!;
        await WaitTerminalAsync(Alice, runId);
        await TestWait.WaitUntilAsync(() => office.Signals.Any(s => s.AvatarId == OfficeIds.Background(runId) && s.State == OfficeStates.Idle), "the finish signal");

        var signals = office.Signals.Where(s => s.AvatarId == OfficeIds.Background(runId)).ToList();
        Assert.Equal(OfficeStates.Away, signals[0].State);
        Assert.Equal("Background run", signals[0].Label);
        Assert.Equal(OfficeStations.Door, signals[0].Station);
        Assert.Equal(OfficeStates.Idle, signals[^1].State);
        Assert.Equal("completed", signals[^1].Label);
        // The run's Title is task text: it never reaches the office.
        Assert.DoesNotContain(office.Signals, s => System.Text.Json.JsonSerializer.Serialize(s).Contains("SECRET", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Office_RunTurn_DoesNotMoveTheStoredAgentAvatar()
    {
        var office = new RecordingOffice();
        using var harness = new Harness(Cluster, office: office);
        await SeedOriginAsync(Alice, "origin-office2");

        var runId = (await harness.Service.StartAsync(Alice, "origin-office2", "Do a thing", null)).RunId!;
        await WaitTerminalAsync(Alice, runId);
        await TestWait.WaitUntilAsync(() => office.Signals.Any(s => s.AvatarId == OfficeIds.Background(runId) && s.State == OfficeStates.Idle), "the finish signal");

        // Everything the run did, its turn included, is on its own avatar; no stored agent is touched.
        Assert.All(office.Signals, s =>
        {
            Assert.Equal(OfficeAvatarKinds.Background, s.AvatarKind);
            Assert.Equal(OfficeIds.Background(runId), s.AvatarId);
        });
        Assert.All(office.Signals.Where(s => s.TurnId is not null), s => Assert.Fail("a background turn must not carry a turn id"));
    }

    [Fact]
    public async Task RunsInSeparateChat()
    {
        using var harness = new Harness(Cluster);
        var origin = await SeedOriginAsync(Alice, "origin-sep");
        var before = (await origin.GetHistoryAsync()).Count;

        var started = await harness.Service.StartAsync(Alice, "origin-sep", "Summarise lighthouses", TestSiloConfigurator.DefaultModel);

        Assert.NotNull(started.RunId);
        Assert.NotEqual("origin-sep", started.RunId);
        var run = await WaitTerminalAsync(Alice, started.RunId!);
        Assert.Equal(BackgroundRunStatus.Completed, run.Status);
        Assert.Equal("origin-sep", run.OriginConversationId);
        var child = await Chat(Alice, started.RunId!).GetHistoryAsync();
        Assert.Equal("Summarise lighthouses", child[0].Text);
        Assert.Equal("assistant", child[^1].Role);
        // The origin history gained only the result turn and its reply, nothing of the run's own turns.
        var after = await WaitResultAsync(origin);
        Assert.DoesNotContain(after.Skip(before), t => t.Text == "Summarise lighthouses");
        // The run is a listed chat and is in the user's run index.
        var row = Assert.Single(await Cluster.GrainFactory.GetGrain<IBackgroundRunRegistryGrain>(Alice).ListAsync(), r => r.RunId == started.RunId);
        Assert.Equal("Summarise lighthouses", row.Title);
        Assert.Equal(BackgroundRunStatus.Completed, row.Status);
    }

    [Fact]
    public async Task DeliversFramedResultOnce()
    {
        var logbook = new RecordingLogbook();
        using var harness = new Harness(Cluster, logbook: logbook);
        var origin = await SeedOriginAsync(Alice, "origin-once");

        var runId = (await harness.Service.StartAsync(Alice, "origin-once", "Do a thing", null)).RunId!;
        await WaitTerminalAsync(Alice, runId);
        var history = await WaitResultAsync(origin);
        // A second finalise (the backstop racing the callback) must not deliver again.
        await harness.Service.FinalizeAsync(Alice, runId, BackgroundRunStatus.Interrupted, "late", CancellationToken.None);
        await harness.Service.FinalizeAsync(Alice, runId, BackgroundRunStatus.Completed, null, CancellationToken.None);
        var marker = await origin.GetHistoryAsync();

        var result = Assert.Single(history, t => t.Role == "user" && t.Text.Contains("<background-result>", StringComparison.Ordinal));
        Assert.StartsWith($"[Agent42 background run] The background run {runId}", result.Text, StringComparison.Ordinal);
        Assert.Equal(1, ResultTurns(marker));
        var (user, entry) = Assert.Single(logbook.Writes);
        Assert.Equal((Alice, "Do a thing", LogbookOutcomes.Done, runId), (user, entry.Title, entry.Outcome, entry.SourceConversationId));
        Assert.Equal(BackgroundRunStatus.Completed, (await Chat(Alice, runId).GetBackgroundRunAsync())!.Status);
    }

    [Fact]
    public async Task PushIsConstantTextOnce()
    {
        using var harness = new Harness(Cluster);
        var origin = await SeedOriginAsync(Alice, "origin-push");

        var runId = (await harness.Service.StartAsync(Alice, "origin-push", "Secret job: the password is hunter2", null)).RunId!;
        await WaitTerminalAsync(Alice, runId);
        await WaitResultAsync(origin);

        var (userId, message) = Assert.Single(harness.Push.Sends);
        Assert.Equal(Alice, userId);
        Assert.Equal(BackgroundRunService.DonePushText, message.Body);
        Assert.Equal(runId, message.ConversationId);
        Assert.DoesNotContain("hunter2", message.Title + message.Body, StringComparison.Ordinal);
        // The origin result turn's own away-reply push is suppressed: nothing reached the silos' sender.
        Assert.Empty(SiloPushes());
    }

    private List<(string UserId, PushMessage Message)> SiloPushes()
        => [.. Cluster.Silos.SelectMany(s => Cluster.GetSiloServiceProvider(s.SiloAddress).GetRequiredService<RecordingPushNotificationSender>().Sends)];

    [Fact]
    public async Task Caps_Refuse()
    {
        using var harness = new Harness(Cluster, new BackgroundRunOptions { MaxConcurrentRuns = 2 });
        var first = (await harness.Service.StartAsync("bgcap-a", "", SlowTask, null)).RunId!;

        var sameUser = await harness.Service.StartAsync("bgcap-a", "", "another", null);
        var second = (await harness.Service.StartAsync("bgcap-b", "", SlowTask, null)).RunId!;
        var overGlobal = await harness.Service.StartAsync("bgcap-c", "", "third", null);

        Assert.Null(sameUser.RunId);
        Assert.Contains("already have a background run", sameUser.Error, StringComparison.Ordinal);
        Assert.Null(overGlobal.RunId);
        Assert.Contains("Too many", overGlobal.Error, StringComparison.Ordinal);
        Assert.Equal(2, harness.Service.RunningRuns);

        await Chat("bgcap-a", first).StopAsync();
        await Chat("bgcap-b", second).StopAsync();
        await WaitTerminalAsync("bgcap-a", first);
        await WaitTerminalAsync("bgcap-b", second);
        await TestWait.WaitUntilAsync(() => harness.Service.RunningRuns == 0, "the slots to be released");
        Assert.NotNull((await harness.Service.StartAsync("bgcap-a", "", "after", null)).RunId);
    }

    // ADR 0177 (plan step 15): the caps hold across replicas. A second service over the same cluster has an empty in-process registry, like the
    // other replica; the user rule and the global cap come from the cluster leases.
    [Fact]
    public async Task BackgroundRunCaps_AcrossReplicas()
    {
        using var harness = new Harness(Cluster, new BackgroundRunOptions { MaxConcurrentRuns = 1 });
        var replicaA = harness.Service;
        var replicaB = harness.Create(new BackgroundRunOptions { MaxConcurrentRuns = 1 });
        var first = (await replicaA.StartAsync("bgx-a", "", SlowTask, null)).RunId!;

        var sameUser = await replicaB.StartAsync("bgx-a", "", "another", null);
        var overGlobal = await replicaB.StartAsync("bgx-b", "", "third", null);

        Assert.Null(sameUser.RunId);
        Assert.Equal(BackgroundRunRefusal.UserBusy, sameUser.Refusal);
        Assert.Null(overGlobal.RunId);
        Assert.Equal(BackgroundRunRefusal.AtCapacity, overGlobal.Refusal);
        Assert.Equal(0, replicaB.RunningRuns); // a refusal leaves nothing reserved on this replica

        await Chat("bgx-a", first).StopAsync();
        await WaitTerminalAsync("bgx-a", first);
        await TestWait.WaitUntilAsync(() => replicaA.RunningRuns == 0, "the slot and the user lease to be released");
        var afterwards = await replicaB.StartAsync("bgx-b", "", SlowTask, null);
        Assert.NotNull(afterwards.RunId);
        await Chat("bgx-b", afterwards.RunId!).StopAsync();
        await WaitTerminalAsync("bgx-b", afterwards.RunId!);
    }

    [Fact]
    public async Task Watchdog_StopsAtDeadline()
    {
        using var harness = new Harness(Cluster, new BackgroundRunOptions { MaxDurationMinutes = 0.02 });
        var origin = await SeedOriginAsync("bgwd-user", "origin-wd");

        // The run's reply parks after its first chunk until the watchdog's stop cancels it, so it cannot finish first.
        var gates = Cluster.Silos.Select(silo => Cluster.GetSiloServiceProvider(silo.SiloAddress).GetRequiredService<FakeChatClient>().OpenStreamGate(1)).ToList();
        var runId = (await harness.Service.StartAsync("bgwd-user", "origin-wd", "a long job", null)).RunId!;

        var run = await WaitTerminalAsync("bgwd-user", runId);
        foreach (var silo in Cluster.Silos)
        {
            Cluster.GetSiloServiceProvider(silo.SiloAddress).GetRequiredService<FakeChatClient>().CloseStreamGate();
        }

        Assert.Equal(BackgroundRunStatus.Stopped, run.Status);
        Assert.Equal("it reached its time limit", run.Reason);
        var history = await WaitResultAsync(origin);
        Assert.Contains("did not finish: it reached its time limit", history.Single(t => t.Text.Contains("<background-result>", StringComparison.Ordinal)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UserStop_NotifiesOrigin()
    {
        var logbook = new RecordingLogbook();
        using var harness = new Harness(Cluster, logbook: logbook);
        var origin = await SeedOriginAsync("bgstop-user", "origin-stop");

        // The reply parks after its first chunk, so the stop always lands on a turn that is running and cannot finish first.
        var clients = Cluster.Silos.Select(silo => Cluster.GetSiloServiceProvider(silo.SiloAddress).GetRequiredService<FakeChatClient>()).ToList();
        var gates = clients.Select(client => client.OpenStreamGate(1)).ToList();
        var runId = (await harness.Service.StartAsync("bgstop-user", "origin-stop", "a long job", null)).RunId!;
        await TestWait.WaitUntilAsync(() => gates.Any(gate => gate.Reached.Task.IsCompleted), "the run to stream its first chunk");

        await Chat("bgstop-user", runId).StopAsync();

        var run = await WaitTerminalAsync("bgstop-user", runId);
        clients.ForEach(client => client.CloseStreamGate());
        Assert.Equal(BackgroundRunStatus.Stopped, run.Status);
        Assert.Equal("it was stopped", run.Reason);
        var history = await WaitResultAsync(origin);
        Assert.Equal(LogbookOutcomes.Stopped, Assert.Single(logbook.Writes).Work.Outcome);
        Assert.Contains("did not finish: it was stopped", history.Single(t => t.Text.Contains("<background-result>", StringComparison.Ordinal)).Text, StringComparison.Ordinal);
        Assert.Equal(BackgroundRunService.NotFinishedPushText, Assert.Single(harness.Push.Sends).Message.Body);
    }

    [Fact]
    public async Task HostStop_MarksInterrupted()
    {
        var logbook = new RecordingLogbook();
        using var harness = new Harness(Cluster, logbook: logbook);
        var origin = await SeedOriginAsync("bghost-user", "origin-host");
        var runId = (await harness.Service.StartAsync("bghost-user", "origin-host", SlowTask, null)).RunId!;

        harness.Lifetime.StopApplication();
        var stop = harness.Runner.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token);
        await stop; // shutdown waits for the finalisation and never throws

        var run = await WaitTerminalAsync("bghost-user", runId);
        Assert.Equal(BackgroundRunStatus.Interrupted, run.Status);
        var history = await WaitResultAsync(origin);
        Assert.Equal(LogbookOutcomes.Interrupted, Assert.Single(logbook.Writes).Work.Outcome);
        Assert.Contains("did not finish: the server restarted", history.Single(t => t.Text.Contains("<background-result>", StringComparison.Ordinal)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ModelFailure_EndsFailed()
    {
        var logbook = new RecordingLogbook();
        using var harness = new Harness(Cluster, logbook: logbook);
        var runId = (await harness.Service.StartAsync("bgfail-user", "", FakeChatClient.FaultingStreamMarker + " go", null)).RunId!;

        var run = await WaitTerminalAsync("bgfail-user", runId);

        Assert.Equal(BackgroundRunStatus.Failed, run.Status);
        await TestWait.WaitUntilAsync(() => logbook.Writes.Count > 0, "the logbook entry");
        Assert.Equal(LogbookOutcomes.Failed, Assert.Single(logbook.Writes).Work.Outcome);
    }

    [Fact]
    public async Task Refuses_WhenDisabled_AndFromACopilotOrigin()
    {
        using var harness = new Harness(Cluster, new BackgroundRunOptions { Enabled = false });
        Assert.Contains("switched off", (await harness.Service.StartAsync("bgref-user", "", "x", null)).Error, StringComparison.Ordinal);

        harness.Create();
        var origin = Chat("bgref-user", "copilot-origin");
        await origin.BindAgentAsync(new AgentBinding("a1", "Copilot agent", "be helpful", TestSiloConfigurator.DefaultModel, Kind: AgentKinds.Copilot));
        var refused = await harness.Service.StartAsync("bgref-user", "copilot-origin", "x", null);

        Assert.Null(refused.RunId);
        Assert.Contains("Copilot", refused.Error, StringComparison.Ordinal);
        Assert.Equal(0, harness.Service.RunningRuns);
    }

    [Fact]
    public async Task DeletedOrigin_DropsTheResult_WithoutResurrectingIt()
    {
        using var harness = new Harness(Cluster);
        var origin = await SeedOriginAsync("bgdel-user", "origin-del");
        var runId = (await harness.Service.StartAsync("bgdel-user", "origin-del", SlowTask, null)).RunId!;

        await origin.PurgeAsync();
        await Chat("bgdel-user", runId).StopAsync();
        await WaitTerminalAsync("bgdel-user", runId);
        // A marker that must be processed after the one under test, then a negative assertion (no sleep-and-assert).
        await TestWait.WaitUntilAsync(() => harness.Push.Sends.Count == 1, "the run's push");

        Assert.Empty(await origin.GetHistoryAsync());
    }

    [Fact]
    public async Task Model_CopilotOnlyOrUnknown_FallsBackToTheDefault()
    {
        using var harness = new Harness(Cluster);

        var a = (await harness.Service.StartAsync("bgmodel-user", "", "x", "foundry:copilot-only")).RunId!;
        await WaitTerminalAsync("bgmodel-user", a);

        Assert.Equal(TestSiloConfigurator.DefaultModel, await Chat("bgmodel-user", a).GetSelectedModelAsync());
    }

    // ── The crash backstop (ADR 0165, Step 6) ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Reconcile_StaleRunning_IsInterrupted_WithOneOriginNotice_AndNoModelTurn()
    {
        using var harness = new Harness(Cluster);
        var origin = await SeedOriginAsync("bgrec-user", "origin-rec");
        // A run recorded as running whose turn never reached (or was swept from) the store: the crash case.
        var child = Chat("bgrec-user", "run-crashed");
        await child.StartBackgroundRunAsync(new BackgroundRunRecord { RunId = "run-crashed", OriginConversationId = "origin-rec", StartedUtc = DateTimeOffset.UtcNow });

        await harness.Service.ReconcileAsync("bgrec-user", "run-crashed");
        await harness.Service.ReconcileAsync("bgrec-user", "run-crashed"); // second tick: a no-op

        Assert.Equal(BackgroundRunStatus.Interrupted, (await child.GetBackgroundRunAsync())!.Status);
        var history = await WaitResultAsync(origin);
        Assert.Equal(1, ResultTurns(history));
        Assert.Empty(await child.GetHistoryAsync()); // the backstop ran no model turn in the run's chat
        Assert.Single(harness.Push.Sends);
    }

    [Fact]
    public async Task Reconcile_FreshHeartbeat_WithAnEmptyRegistry_IsANoOp_TheRolloverCase()
    {
        using var harness = new Harness(Cluster);
        var runId = (await harness.Service.StartAsync("bgroll-user", "", SlowTask, null)).RunId!;
        var otherReplica = harness.Create(); // same store, empty in-process registry

        await otherReplica.ReconcileAsync("bgroll-user", runId);

        Assert.Equal(BackgroundRunStatus.Running, (await Chat("bgroll-user", runId).GetBackgroundRunAsync())!.Status);
        Assert.Empty(harness.Push.Sends);
        await Chat("bgroll-user", runId).StopAsync();
        await WaitTerminalAsync("bgroll-user", runId);
    }

    [Fact]
    public async Task Reconcile_AfterNormalCompletion_IsANoOp()
    {
        using var harness = new Harness(Cluster);
        var origin = await SeedOriginAsync("bgdone-user", "origin-done");
        var runId = (await harness.Service.StartAsync("bgdone-user", "origin-done", "quick", null)).RunId!;
        await WaitTerminalAsync("bgdone-user", runId);
        await WaitResultAsync(origin);

        await harness.Create().ReconcileAsync("bgdone-user", runId);

        Assert.Equal(BackgroundRunStatus.Completed, (await Chat("bgdone-user", runId).GetBackgroundRunAsync())!.Status);
        Assert.Equal(1, ResultTurns(await origin.GetHistoryAsync()));
    }
}
