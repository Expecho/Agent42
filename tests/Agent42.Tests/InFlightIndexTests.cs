using System.Collections.Concurrent;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;
using Orleans.TestingHost;

namespace Agent42.Tests;

/// <summary>
/// The in-flight index and the janitor (ADR 0175): markers follow a turn's life, an orphaned turn is rewritten by compare-and-set, the
/// recovery settles what is orphaned and nothing that lives, and a killed silo's work is interrupted exactly once on the survivor.
/// </summary>
public sealed class InFlightIndexTests
{
    private static readonly ChatTurnOptions Options = new() { StaleAfter = TimeSpan.FromSeconds(45) };

    private static ChatTurnStore NewStore(IChatTurnBlobs? blobs = null, TimeProvider? time = null)
        => new(blobs ?? new InMemoryChatTurnBlobs(), Options, time ?? TimeProvider.System);

    private static readonly IReadOnlySet<string> NoneDead = new HashSet<string>();

    [Fact]
    public async Task Marker_IsWrittenAtStart_AndRemovedWhenTheTurnEnds()
    {
        var store = NewStore();
        var meta = await store.StartAsync("u", "c", "t1", "replica-a");

        var started = Assert.Single(await store.Markers.ListAsync());
        Assert.Equal((InFlightKinds.ChatTurn, "u", "c", "t1", "replica-a"), (started.Kind, started.UserId, started.ConversationId, started.Id, started.OwnerReplicaId));

        await store.UpdateMetaAsync("u", "c", meta with { Status = ChatTurnStatus.Completed, EndedUtc = DateTimeOffset.UtcNow });
        Assert.Empty(await store.Markers.ListAsync());
    }

    [Fact]
    public async Task Marker_StaysWhileTheTurnOnlyHeartbeats()
    {
        var store = NewStore();
        var meta = await store.StartAsync("u", "c", "t1", "replica-a");

        await store.UpdateMetaAsync("u", "c", meta with { LastHeartbeatUtc = DateTimeOffset.UtcNow });

        Assert.Single(await store.Markers.ListAsync());
    }

    [Fact]
    public async Task InterruptIfOrphaned_DeadOwner_RewritesTheTurn_AndALiveOneIsLeftAlone()
    {
        var store = NewStore();
        await store.StartAsync("u", "c", "dead-turn", "replica-dead");
        await store.StartAsync("u", "c", "live-turn", "replica-live");
        var dead = new HashSet<string> { "replica-dead" };

        Assert.True(await store.InterruptIfOrphanedAsync("u", "c", "dead-turn", dead));
        Assert.False(await store.InterruptIfOrphanedAsync("u", "c", "live-turn", dead));

        var interrupted = (await store.GetMetaAsync("u", "c", "dead-turn"))!;
        Assert.Equal(ChatTurnStatus.Interrupted, interrupted.Status);
        Assert.NotNull(interrupted.EndedUtc);
        Assert.Equal(ChatTurnStatus.Running, (await store.GetMetaAsync("u", "c", "live-turn"))!.Status);
    }

    [Fact]
    public async Task InterruptIfOrphaned_StaleHeartbeat_IsEnoughWithoutMembership()
    {
        var time = new ManualTimeProvider();
        var store = NewStore(time: time);
        await store.StartAsync("u", "c", "t1", "replica-a");

        Assert.False(await store.InterruptIfOrphanedAsync("u", "c", "t1", NoneDead));
        time.Advance(TimeSpan.FromSeconds(46));
        Assert.True(await store.InterruptIfOrphanedAsync("u", "c", "t1", NoneDead));
    }

    [Fact]
    public async Task InterruptIfOrphaned_OfRacingFinalisers_WritesExactlyOnce_AndNeverOverACompletedTurn()
    {
        var store = NewStore();
        await store.StartAsync("u", "c", "t1", "replica-dead");
        var dead = new HashSet<string> { "replica-dead" };

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.InterruptIfOrphanedAsync("u", "c", "t1", dead)));

        Assert.Single(results, r => r);

        await store.StartAsync("u", "c", "t2", "replica-dead");
        var meta = (await store.GetMetaAsync("u", "c", "t2"))!;
        await store.UpdateMetaAsync("u", "c", meta with { Status = ChatTurnStatus.Completed });
        Assert.False(await store.InterruptIfOrphanedAsync("u", "c", "t2", dead));
        Assert.Equal(ChatTurnStatus.Completed, (await store.GetMetaAsync("u", "c", "t2"))!.Status);
    }

    [Fact]
    public async Task Recovery_SettlesOrphans_KeepsLiveMarkers_AndClearsLeftoversOfFinishedWork()
    {
        var store = NewStore();
        await store.StartAsync("u", "c", "orphan", "replica-dead");
        await store.StartAsync("u", "c", "alive", "replica-live");
        await store.StartAsync("u", "c2", "finished", "replica-dead");
        var finished = (await store.GetMetaAsync("u", "c2", "finished"))!;
        await store.WriteMetaAsync("u", "c2", finished with { Status = ChatTurnStatus.Completed }); // the marker removal did not happen
        var recovery = new InFlightRecovery(store.Markers, [new ChatTurnFinalizer(store)]);

        var settled = await recovery.RecoverAsync(new HashSet<string> { "replica-dead" }, CancellationToken.None);

        Assert.Equal(2, settled);
        Assert.Equal(ChatTurnStatus.Interrupted, (await store.GetMetaAsync("u", "c", "orphan"))!.Status);
        var left = Assert.Single(await store.Markers.ListAsync());
        Assert.Equal("alive", left.Id);
        Assert.Equal(0, await recovery.RecoverAsync(new HashSet<string> { "replica-dead" }, CancellationToken.None));
    }

    [Fact]
    public async Task Recovery_LeavesAMarkerOfAnUnknownKind()
    {
        var store = NewStore();
        await store.Markers.PutAsync(new InFlightMarker("future-kind", "u", "", "x", "replica-dead", DateTimeOffset.UtcNow));
        var recovery = new InFlightRecovery(store.Markers, [new ChatTurnFinalizer(store)]);

        Assert.Equal(0, await recovery.RecoverAsync(new HashSet<string> { "replica-dead" }, CancellationToken.None));
        Assert.Single(await store.Markers.ListAsync());
    }

    // ---- 2 silos: a killed owner's work is interrupted once on the survivor ----

    /// <summary>The store the test silos share, as the real silos share Azure Blob. Static because each silo builds its own container.</summary>
    internal static class SharedIndex
    {
        public static CountingBlobs Blobs { get; set; } = new(new InMemoryChatTurnBlobs());

        /// <summary>Makes the finaliser throw, as a store that is down would.</summary>
        public static volatile bool FailFinalizer;
    }

    private sealed class FlakyFinalizer(IInFlightFinalizer inner) : IInFlightFinalizer
    {
        public string Kind => inner.Kind;

        public Task<InFlightOutcome> FinalizeAsync(InFlightMarker marker, IReadOnlySet<string> deadReplicas, CancellationToken cancellationToken)
            => SharedIndex.FailFinalizer ? throw new IOException("store down") : inner.FinalizeAsync(marker, deadReplicas, cancellationToken);
    }

    internal sealed class CountingBlobs(IChatTurnBlobs inner) : IChatTurnBlobs
    {
        private int _casWrites;

        public int CasWrites => Volatile.Read(ref _casWrites);

        public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken = default) => inner.GetAsync(key, cancellationToken);

        public Task<long?> GetLengthAsync(string key, CancellationToken cancellationToken = default) => inner.GetLengthAsync(key, cancellationToken);

        public Task<ChatTurnSlice?> GetRangeAsync(string key, long offset, CancellationToken cancellationToken = default) => inner.GetRangeAsync(key, offset, cancellationToken);

        public Task<ChatTurnVersioned?> GetVersionedAsync(string key, CancellationToken cancellationToken = default) => inner.GetVersionedAsync(key, cancellationToken);

        public async Task<bool> PutIfVersionAsync(string key, byte[] content, string version, CancellationToken cancellationToken = default)
        {
            var written = await inner.PutIfVersionAsync(key, content, version, cancellationToken);
            if (written)
            {
                Interlocked.Increment(ref _casWrites);
            }

            return written;
        }

        public Task PutAsync(string key, byte[] content, CancellationToken cancellationToken = default) => inner.PutAsync(key, content, cancellationToken);

        public Task CreateAsync(string key, CancellationToken cancellationToken = default) => inner.CreateAsync(key, cancellationToken);

        public Task<ChatTurnAppendResult> AppendAsync(string key, byte[] content, long expectedOffset, CancellationToken cancellationToken = default)
            => inner.AppendAsync(key, content, expectedOffset, cancellationToken);

        public Task<IReadOnlyList<ChatTurnBlobItem>> ListAsync(string prefix, CancellationToken cancellationToken = default) => inner.ListAsync(prefix, cancellationToken);

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) => inner.DeleteAsync(key, cancellationToken);
    }

    public sealed class JanitorSiloConfigurator : ISiloConfigurator
    {
        public void Configure(ISiloBuilder siloBuilder)
        {
            new TestSiloConfigurator().Configure(siloBuilder); // the app's grains need AddAgent42Silo (ProjectLayoutTests)
            siloBuilder.ConfigureServices(services =>
            {
                var store = new ChatTurnStore(SharedIndex.Blobs, Options, TimeProvider.System);
                services.AddSingleton(store.Markers);
                services.AddSingleton<IInFlightFinalizer>(new FlakyFinalizer(new ChatTurnFinalizer(store)));
                services.AddSingleton<InFlightRecovery>();
                services.AddHostedService<InFlightJanitorTrigger>();
            });
        }
    }

    [Fact]
    public async Task KilledSilo_WorkIsInterruptedExactlyOnce_OnTheSurvivor()
    {
        SharedIndex.Blobs = new CountingBlobs(new InMemoryChatTurnBlobs());
        var builder = new TestClusterBuilder(2);
        builder.Options.ConfigureFileLogging = false;
        builder.AddSiloBuilderConfigurator<JanitorSiloConfigurator>();
        await using var cluster = builder.Build();
        await cluster.DeployAsync();
        var secondary = cluster.Silos.Single(s => s.Name != cluster.Primary.Name);
        var store = new ChatTurnStore(SharedIndex.Blobs, Options, TimeProvider.System);
        await store.StartAsync("u", "c", "owned-by-secondary", secondary.Name);
        await store.StartAsync("u", "c", "owned-by-primary", cluster.Primary.Name);

        await cluster.KillSiloAsync(secondary);

        await TestWait.WaitUntilAsync(
            async () => (await store.GetMetaAsync("u", "c", "owned-by-secondary"))!.Status == ChatTurnStatus.Interrupted,
            "the survivor's janitor interrupting the dead silo's turn", TimeSpan.FromSeconds(120));
        var janitor = cluster.GrainFactory.GetGrain<IInFlightJanitorGrain>(InFlightJanitorLimits.Key);
        Assert.Equal(0, await janitor.ScanAsync());
        Assert.Equal(1, SharedIndex.Blobs.CasWrites);
        Assert.Equal(ChatTurnStatus.Running, (await store.GetMetaAsync("u", "c", "owned-by-primary"))!.Status);
        Assert.Equal("owned-by-primary", Assert.Single(await store.Markers.ListAsync()).Id);
    }

    [Fact]
    public async Task Janitor_SurvivesAFailingStore_AndTheReminderTickStartsAScan()
    {
        SharedIndex.Blobs = new CountingBlobs(new InMemoryChatTurnBlobs());
        SharedIndex.FailFinalizer = true;
        var builder = new TestClusterBuilder(1);
        builder.Options.ConfigureFileLogging = false;
        builder.AddSiloBuilderConfigurator<JanitorSiloConfigurator>();
        await using var cluster = builder.Build();
        await cluster.DeployAsync();
        var store = new ChatTurnStore(SharedIndex.Blobs, Options, TimeProvider.System);
        await store.StartAsync("u", "c", "t1", "replica-gone");
        var janitor = cluster.GrainFactory.GetGrain<IInFlightJanitorGrain>(InFlightJanitorLimits.Key);

        try
        {
            Assert.Equal(0, await janitor.ReplicaDeadAsync("replica-gone"));
            Assert.Equal(ChatTurnStatus.Running, (await store.GetMetaAsync("u", "c", "t1"))!.Status);

            SharedIndex.FailFinalizer = false;
            await janitor.AsReference<IRemindable>().ReceiveReminder(InFlightJanitorLimits.ReminderName, default);
            await janitor.AsReference<IRemindable>().ReceiveReminder("another-reminder", default);
            await store.StartAsync("u", "c", "t2", "replica-gone");
            // The tick's background scan may settle t1 first or this call may: either way both end up interrupted, once each.
            Assert.True(await janitor.ReplicaDeadAsync("replica-gone") >= 1);
            await TestWait.WaitUntilAsync(
                async () => (await store.GetMetaAsync("u", "c", "t1"))!.Status == ChatTurnStatus.Interrupted
                    && (await store.GetMetaAsync("u", "c", "t2"))!.Status == ChatTurnStatus.Interrupted,
                "both turns interrupted after the store came back");
            Assert.Equal(2, SharedIndex.Blobs.CasWrites);
        }
        finally
        {
            SharedIndex.FailFinalizer = false;
        }
    }

    [Fact]
    public async Task Janitor_WithoutAChatTurnStore_HasNothingToSettle()
    {
        var builder = new TestClusterBuilder(1);
        builder.Options.ConfigureFileLogging = false;
        builder.AddSiloBuilderConfigurator<TestSiloConfigurator>();
        await using var cluster = builder.Build();
        await cluster.DeployAsync();
        var janitor = cluster.GrainFactory.GetGrain<IInFlightJanitorGrain>(InFlightJanitorLimits.Key);

        await janitor.EnsureAsync();

        Assert.Equal(0, await janitor.ReplicaDeadAsync("anyone"));
        Assert.Equal(0, await janitor.ScanAsync());
    }
}
