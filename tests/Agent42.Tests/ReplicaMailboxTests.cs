using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>
/// The replica mailbox and what rides on it (ADR 0176, plan step 12): a call from any replica reaches the OWNER of a running fleet task for stop,
/// answer and the live event stream, a mailbox refuses to exist anywhere but on its owner (spike S2's ghost-mailbox trap), a task another replica
/// runs is never deleted or double-counted, and one dream per user holds across replicas. The two silos of the test cluster stand for two replicas.
/// </summary>
public sealed class ReplicaMailboxTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private const string User = "alice";

    private readonly FleetStore _store = new(new InMemoryFleetBlobs());

    private string[] SiloNames => [.. Cluster.Silos.Select(s => s.Name)];

    private IReadOnlyList<string> Calls
        => [.. Cluster.Silos.SelectMany(s => Cluster.GetSiloServiceProvider(s.SiloAddress).GetRequiredService<FakeReplicaWorkEndpoint>().Calls)];

    private void EachEndpoint(Action<FakeReplicaWorkEndpoint> set)
    {
        foreach (var silo in Cluster.Silos)
        {
            set(Cluster.GetSiloServiceProvider(silo.SiloAddress).GetRequiredService<FakeReplicaWorkEndpoint>());
        }
    }

    // What each replica does at startup (ReplicaMailboxTrigger): its own silo activates its own mailbox, which is what places it there.
    private async Task ActivateOwnMailboxesAsync()
    {
        foreach (var silo in Cluster.Silos)
        {
            var grains = Cluster.GetSiloServiceProvider(silo.SiloAddress).GetRequiredService<IGrainFactory>();
            await grains.GetGrain<IReplicaMailboxGrain>(silo.Name).PingAsync();
        }
    }

    // A service that is "replica-b", beside whichever silo name a record names as its owner.
    private FleetTaskService ServiceAsReplicaB()
        => new(
            _store, new FleetOptions { MaxConcurrentTasks = 5 },
            new SingleUserChatClientFactoryProvider(new SingleChatClientFactory(new FakeChatClient(), FleetRunHarness.ModelA)),
            new FleetTaskServiceTests.FixedCatalogs(), NullLogger<FleetTaskService>.Instance,
            replica: new FixedReplicaIdentity("replica-b"), grains: Cluster.GrainFactory);

    private async Task<FleetTaskRecord> RunningOn(string owner, string id = "t1", TimeSpan? heartbeatAge = null)
    {
        var record = new FleetTaskRecord
        {
            Id = id,
            UserId = User,
            Request = "r",
            WorkspaceId = "w-" + id,
            PlannerModel = FleetRunHarness.ModelA,
            Status = FleetTaskStatus.Running,
            StartedAt = DateTimeOffset.UtcNow,
            OwnerReplicaId = owner,
            LastHeartbeatUtc = DateTimeOffset.UtcNow - (heartbeatAge ?? TimeSpan.FromSeconds(3)),
        };
        await _store.SaveTaskAsync(record);
        return record;
    }

    [Fact]
    public async Task Mailbox_LivesOnItsOwner_AndReachesItsEndpoint()
    {
        await ActivateOwnMailboxesAsync();
        foreach (var name in SiloNames)
        {
            Assert.Equal(ReplicaCallOutcome.Ok, await Cluster.GrainFactory.GetGrain<IReplicaMailboxGrain>(name).FleetStopAsync(User, "t-" + name));
        }

        // Each call was served by the endpoint of the silo the mailbox is named after, whichever silo the call came from.
        foreach (var name in SiloNames)
        {
            Assert.Contains($"{name}:stop:{User}:t-{name}", Calls);
        }
    }

    [Fact]
    public async Task Mailbox_ForAReplicaThatIsNotASilo_RefusesToActivate_RatherThanBecomeAGhost()
    {
        var ghost = Cluster.GrainFactory.GetGrain<IReplicaMailboxGrain>("replica-that-died");

        await Assert.ThrowsAnyAsync<Exception>(() => ghost.PingAsync());

        Assert.Empty(Calls);
    }

    [Fact]
    public async Task Stop_OnATaskAnotherReplicaRuns_GoesToItsOwner()
    {
        await ActivateOwnMailboxesAsync();
        var owner = SiloNames[0];
        await RunningOn(owner);

        var outcome = await ServiceAsReplicaB().StopAsync(User, "t1");

        Assert.Equal(FleetOutcome.Ok, outcome);
        Assert.Equal([$"{owner}:stop:{User}:t1"], Calls);
    }

    [Fact]
    public async Task Answer_OnATaskAnotherReplicaRuns_GoesToItsOwner_AndItsRefusalIsAConflict()
    {
        await ActivateOwnMailboxesAsync();
        var owner = SiloNames[^1];
        await RunningOn(owner);
        var service = ServiceAsReplicaB();

        Assert.Equal(FleetOutcome.Ok, await service.AnswerAsync(User, "t1", "yes", 2));
        EachEndpoint(e => e.Outcome = ReplicaCallOutcome.Conflict);
        Assert.Equal(FleetOutcome.Conflict, await service.AnswerAsync(User, "t1", "yes", 2));

        Assert.Equal(2, Calls.Count(c => c == $"{owner}:answer:{User}:t1:yes:2"));
    }

    [Fact]
    public async Task Stop_WhenTheOwnerIsGone_IsAConflict_AndNothingIsSwallowed()
    {
        await RunningOn("replica-that-died");

        Assert.Equal(FleetOutcome.Conflict, await ServiceAsReplicaB().StopAsync(User, "t1"));

        Assert.Empty(Calls);
    }

    [Fact]
    public async Task Stop_OnAStaleTask_IsNotForwarded()
    {
        await RunningOn(SiloNames[0], heartbeatAge: TimeSpan.FromMinutes(10));

        Assert.Equal(FleetOutcome.Conflict, await ServiceAsReplicaB().StopAsync(User, "t1"));

        Assert.Empty(Calls); // the read settled it as interrupted: nothing is running to stop
    }

    [Fact]
    public async Task Subscribe_FollowsTheOwnersLiveLog()
    {
        await ActivateOwnMailboxesAsync();
        var owner = SiloNames[0];
        await RunningOn(owner);
        EachEndpoint(e => e.Lines = ["{\"type\":\"a\"}", "{\"type\":\"b\"}"]);

        var stream = await ServiceAsReplicaB().SubscribeAsync(User, "t1");

        Assert.Equal(["{\"type\":\"a\"}", "{\"type\":\"b\"}"], await ToListAsync(stream!));
        Assert.Contains($"{owner}:subscribe:{User}:t1", Calls);
    }

    // An idle follower must not hold the owner's mailbox: a stop from another tab is served while a stream waits, and cancelling the
    // request ends the stream on the owner too.
    [Fact]
    public async Task Subscribe_OfAnIdleStream_DoesNotBlockAStop_AndCancelsOnTheOwner()
    {
        await ActivateOwnMailboxesAsync();
        var owner = SiloNames[0];
        await RunningOn(owner);
        EachEndpoint(e => { e.Lines = ["{\"type\":\"a\"}"]; e.HoldOpen = true; });
        var service = ServiceAsReplicaB();
        using var cancel = new CancellationTokenSource();

        var stream = await service.SubscribeAsync(User, "t1", cancel.Token);
        await using var enumerator = stream!.GetAsyncEnumerator(cancel.Token);
        Assert.True(await enumerator.MoveNextAsync());
        var waiting = enumerator.MoveNextAsync().AsTask(); // idle: the owner has nothing more to say

        var stopped = await service.StopAsync(User, "t1").WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(FleetOutcome.Ok, stopped);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        await TestWait.WaitUntilAsync(
            () => Cluster.Silos.Any(s => Cluster.GetSiloServiceProvider(s.SiloAddress).GetRequiredService<FakeReplicaWorkEndpoint>().StreamCancelled),
            "the owner's stream to be cancelled");
    }

    [Fact]
    public async Task Subscribe_WhenTheOwnerIsGone_ServesTheStoredLog()
    {
        await RunningOn("replica-that-died");
        await _store.AppendEventsAsync(User, "t1", "{\"seq\":1,\"type\":\"stored\"}\n");

        var stream = await ServiceAsReplicaB().SubscribeAsync(User, "t1");

        Assert.Equal(["{\"seq\":1,\"type\":\"stored\"}"], await ToListAsync(stream!));
        Assert.Empty(Calls);
    }

    [Fact]
    public async Task Delete_OfATaskAnotherReplicaRuns_IsAConflict_AndKeepsTheRecord()
    {
        await RunningOn(SiloNames[0]);

        Assert.Equal(FleetOutcome.Conflict, await ServiceAsReplicaB().DeleteAsync(User, "t1"));

        Assert.Equal(FleetTaskStatus.Running, (await _store.GetTaskAsync(User, "t1"))!.Status);
    }

    private sealed class FixedReplicaIdentity(string id) : IReplicaIdentity
    {
        public string ReplicaId => id;
    }

    // 01:30 UTC, inside the default nightly window.
    private sealed class NightClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 10, 1, 30, 0, TimeSpan.Zero);
    }

    private static async Task<List<string>> ToListAsync(IAsyncEnumerable<string> lines)
    {
        var all = new List<string>();
        await foreach (var line in lines)
        {
            all.Add(line);
        }

        return all;
    }

    // ---- the dream claim: one dream per user across replicas ----

    private IFleetDreamClaimGrain Claim(string user) => Cluster.GrainFactory.GetGrain<IFleetDreamClaimGrain>(user);

    [Fact]
    public async Task DreamClaim_IsExclusive_PerUser_AndReleasedOnlyByItsOwner()
    {
        var claim = Claim("claim-user");

        Assert.True(await claim.TryClaimAsync("replica-a", TimeSpan.FromMinutes(5)));
        Assert.True(await claim.TryClaimAsync("replica-a", TimeSpan.FromMinutes(5))); // a retry by the holder
        Assert.False(await claim.TryClaimAsync("replica-b", TimeSpan.FromMinutes(5)));
        Assert.True(await Claim("another-user").TryClaimAsync("replica-b", TimeSpan.FromMinutes(5)));

        await claim.ReleaseAsync("replica-b"); // not the holder: nothing happens
        Assert.Equal("replica-a", await claim.OwnerAsync());

        await claim.ReleaseAsync("replica-a");
        Assert.Null(await claim.OwnerAsync());
        Assert.True(await claim.TryClaimAsync("replica-b", TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task Dream_OnARestartedReplica_DoesNotSeeItsOwnLeftoverClaimAsARunningDream()
    {
        // The claim a dead process held under the SAME replica id (a restart that keeps the name) is not a dream running now.
        Assert.True(await Claim("restart-user").TryClaimAsync("replica-a", TimeSpan.FromMinutes(5)));
        var store = new FleetStore(new InMemoryFleetBlobs());
        var service = new FleetLessonService(
            store, new FleetOptions(), new SingleUserChatClientFactoryProvider(new SingleChatClientFactory(new FakeChatClient(), LessonCatalogs.ModelA)),
            new LessonCatalogs(), NullLogger<FleetLessonService>.Instance, grains: Cluster.GrainFactory, replica: new FixedReplicaIdentity("replica-a"));

        Assert.False(await service.IsRunningAsync("restart-user"));
        Assert.True(await new FleetLessonService(
            store, new FleetOptions(), new SingleUserChatClientFactoryProvider(new SingleChatClientFactory(new FakeChatClient(), LessonCatalogs.ModelA)),
            new LessonCatalogs(), NullLogger<FleetLessonService>.Instance, grains: Cluster.GrainFactory, replica: new FixedReplicaIdentity("replica-b")).IsRunningAsync("restart-user"));
    }

    [Fact]
    public async Task DreamClaim_OfADeadReplica_ExpiresOnItsOwn()
    {
        var claim = Claim("claim-expiry-user");
        Assert.True(await claim.TryClaimAsync("replica-dead", TimeSpan.FromMinutes(5)));
        Assert.False(await claim.TryClaimAsync("replica-b", TimeSpan.FromMinutes(5)));

        Fixture.AdvanceClock(TimeSpan.FromMinutes(6));

        Assert.Null(await claim.OwnerAsync());
        Assert.True(await claim.TryClaimAsync("replica-b", TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task Dream_OnTwoReplicas_RunsOnce_AndTheOtherSeesItRunning()
    {
        var blobs = new InMemoryFleetBlobs();
        var store = new FleetStore(blobs);
        var time = new NightClock();
        var catalogs = new LessonCatalogs();
        var gate = new TaskCompletionSource();
        var client = new ScriptedDreamClient(c => c.Number == 1 ? ScriptedDreamClient.Submit(ScriptedDreamClient.Proposed("Stage the work.", c.Tasks.Take(2).Select(t => t.Id))) : ScriptedDreamClient.Say("done")) { Gate = gate };
        FleetLessonService Replica(string id) => new(
            store, new FleetOptions(), new SingleUserChatClientFactoryProvider(new SingleChatClientFactory(client, LessonCatalogs.ModelA)),
            catalogs, NullLogger<FleetLessonService>.Instance, time, grains: Cluster.GrainFactory, replica: new FixedReplicaIdentity(id));
        for (var i = 0; i < 4; i++)
        {
            await store.SaveTaskAsync(new FleetTaskRecord
            {
                Id = "t" + i,
                UserId = User,
                Request = "r" + i,
                WorkspaceId = "w" + i,
                PlannerModel = LessonCatalogs.ModelA,
                Status = FleetTaskStatus.Done,
                StartedAt = time.GetUtcNow().AddHours(-4),
                FinishedAt = time.GetUtcNow().AddHours(-3).AddMinutes(-i),
            });
        }

        var doc = await store.GetLessonsAsync(User);
        await store.SetLessonsAsync(User, doc with { Settings = doc.Settings with { Enabled = true } });
        var a = Replica("replica-a");
        var b = Replica("replica-b");

        var first = a.RunManualAsync(User, null, new UserTelemetryContext(User, "alice", null, null, null, null));
        await TestWait.WaitUntilAsync(() => client.Calls == 1);
        var second = await b.RunManualAsync(User, null, new UserTelemetryContext(User, "alice", null, null, null, null));
        var tick = await b.TickAsync(User);

        Assert.Equal(FleetDreamResultKind.Busy, second.Kind);
        Assert.Equal(FleetDreamTick.Skipped, tick);
        Assert.True(await b.IsRunningAsync(User)); // seen from the replica that does not run it
        // ...and its running entry is not rewritten as interrupted by the replica that does not run it.
        Assert.DoesNotContain(FleetDreamStatus.Interrupted, (await b.GetAsync(User)).Runs.Select(r => r.Status));

        gate.SetResult();
        Assert.Equal(FleetDreamResultKind.Ran, (await first).Kind);
        Assert.False(await b.IsRunningAsync(User));
    }
}