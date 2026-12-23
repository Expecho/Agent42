using Agent42.Agents;
using Agent42.Backend;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>
/// The chat gateway with more than one replica (ADR 0179, plan step 13): a save, delete or delivery that lands on a replica WITHOUT the lease reaches
/// the one that holds it; the holder reconciles with the persisted directory; Signal is refused beside more than one replica. Two silos stand for two
/// replicas, each with its own control and its own gateway service, sharing one lease authority.
/// </summary>
public sealed class ChatGatewayReplicasTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private static readonly ChatGatewayTimings Fast = new(TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(40), TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(300));

    // The fake lease renews every few milliseconds, so reconcile would repair everything at once and hide whether the broadcast works.
    private static readonly ChatGatewayTimings NoReconcile = Fast with { Reconcile = false };
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    private readonly IChatGatewaySecretProtector _protector = new ChatGatewaySecretProtector(
        new EphemeralDataProtectionProvider(), NullLogger<ChatGatewaySecretProtector>.Instance);

    private sealed class Replica(ChatGatewayService service, ClusterChatGatewayControl control, FakeChatPlatformAdapter adapter, IServiceProvider siloServices) : IAsyncDisposable
    {
        public ChatGatewayService Service { get; } = service;

        public ClusterChatGatewayControl Control { get; } = control;

        public FakeChatPlatformAdapter Adapter { get; } = adapter;

        public IServiceProvider SiloServices { get; } = siloServices;

        public List<(string UserId, ChatDelivery Delivery)> Delivered { get; } = [];

        public async ValueTask DisposeAsync() => await Service.StopAsync(CancellationToken.None);
    }

    private sealed class NullInboundSink : IChatInboundSink
    {
        public Task AcceptAsync(ChatConnectionRuntime runtime, ChatInboundMessage message, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private IUserChatConnectionsGrain Store(string userId) => Cluster.GrainFactory.GetGrain<IUserChatConnectionsGrain>(userId);

    private async Task<(string UserId, string ConnectionId)> NewConnectionAsync(string? userId = null)
    {
        userId ??= "gwr-user-" + Guid.NewGuid().ToString("N");
        var created = await Store(userId).CreateAsync(ChatPlatformKind.Telegram, new ChatConnectionSettings { Name = "x" }, Now);
        await Store(userId).SetCredentialsAsync(created!.Id, _protector.Protect(new ChatCredentials("token-" + created.Id)),
            new ChatBotIdentity(FakeChatPlatformAdapter.BotUserId, FakeChatPlatformAdapter.BotUserName), Now);
        return (userId, created.Id);
    }

    // What each replica does at startup: its own silo activates its own mailbox.
    private async Task ActivateOwnMailboxesAsync()
    {
        foreach (var silo in Cluster.Silos)
        {
            await Cluster.GetSiloServiceProvider(silo.SiloAddress).GetRequiredService<IGrainFactory>().GetGrain<IReplicaMailboxGrain>(silo.Name).PingAsync();
        }
    }

    private async Task<Replica> StartReplicaAsync(int silo, FakeLeaseAuthority authority, ChatGatewayTimings? timings = null)
    {
        var services = Cluster.GetSiloServiceProvider(Cluster.Silos[silo].SiloAddress);
        services.GetRequiredService<ReplicaBroadcast>().ForgetFailures();
        var adapter = new FakeChatPlatformAdapter();
        var service = new ChatGatewayService(
            Cluster.GrainFactory, [adapter], _protector, new NullInboundSink(), new FakeChatGatewayLease(authority, null),
            [], new ChatSessionRegistry(), TimeProvider.System, NullLogger<ChatGatewayService>.Instance, timings ?? Fast);
        Replica? replica = null;
        var control = new ClusterChatGatewayControl(
            service, services, TimeProvider.System, NullLogger<ClusterChatGatewayControl>.Instance,
            (user, delivery) =>
            {
                lock (replica!.Delivered)
                {
                    replica.Delivered.Add((user, delivery));
                }

                return Task.CompletedTask;
            });
        replica = new Replica(service, control, adapter, services);
        await service.StartAsync(CancellationToken.None);
        return replica;
    }

    // R5: a connection saved while the lease is held ELSEWHERE is started by the holder, from the persisted directory, without being told.
    [Fact]
    public async Task Gateway_SaveOnNonHolder_AppliedByHolder()
    {
        await ActivateOwnMailboxesAsync();
        var authority = new FakeLeaseAuthority();
        await using var holder = await StartReplicaAsync(0, authority, NoReconcile);
        await TestWait.WaitUntilAsync(() => holder.Service.HoldsLease);
        await using var other = await StartReplicaAsync(1, authority, NoReconcile);

        var (userId, connectionId) = await NewConnectionAsync();
        await other.Control.RestartAsync(userId, connectionId); // the API call, served by the replica without the lease

        await TestWait.WaitUntilAsync(() => holder.Service.IsLive(connectionId), "the holder to start the saved connection");
        Assert.False(other.Service.IsLive(connectionId));
        Assert.Empty(other.Adapter.Sessions);
        // The replica that served the call reports it live once the holder says so.
        holder.Control.PublishLive();
        await TestWait.WaitUntilAsync(() => other.Control.IsLive(connectionId), "the live report to reach the other replica");
    }

    // The broadcast is best effort: a save nobody was told about is still picked up by the holder's reconcile, and a deleted connection is stopped.
    [Fact]
    public async Task Holder_Reconciles_WithTheDirectory_WithoutAMessage()
    {
        var authority = new FakeLeaseAuthority();
        await using var holder = await StartReplicaAsync(0, authority);
        await TestWait.WaitUntilAsync(() => holder.Service.HoldsLease);

        var (userId, connectionId) = await NewConnectionAsync();
        await TestWait.WaitUntilAsync(() => holder.Service.IsLive(connectionId), "the reconcile to start a connection nobody announced");

        await Store(userId).DeleteAsync(connectionId);
        await TestWait.WaitUntilAsync(() => !holder.Service.IsLive(connectionId), "the reconcile to stop a deleted connection");
        Assert.True(holder.Adapter.SessionFor(connectionId)!.Disposed);
    }

    [Fact]
    public async Task Stop_OnNonHolder_StopsTheHoldersSession()
    {
        await ActivateOwnMailboxesAsync();
        var authority = new FakeLeaseAuthority();
        await using var holder = await StartReplicaAsync(0, authority, NoReconcile);
        await TestWait.WaitUntilAsync(() => holder.Service.HoldsLease);
        await using var other = await StartReplicaAsync(1, authority, NoReconcile);
        var (userId, connectionId) = await NewConnectionAsync();
        await holder.Control.RestartAsync(userId, connectionId);
        await TestWait.WaitUntilAsync(() => holder.Service.IsLive(connectionId));

        await Store(userId).DeleteAsync(connectionId); // as the API does: the connection leaves the directory, then the stop is asked for
        await other.Control.StopAsync(connectionId);

        await TestWait.WaitUntilAsync(() => !holder.Service.IsLive(connectionId), "the holder to stop the session");
        Assert.False(holder.Service.IsLive(connectionId));
    }

    // R6: a delivery raised on a replica without sessions goes to the holder, and only the holder sends it.
    [Fact]
    public async Task Delivery_FromNonHolder_ReachesHolder()
    {
        await ActivateOwnMailboxesAsync();
        var authority = new FakeLeaseAuthority();
        await using var holder = await StartReplicaAsync(0, authority, NoReconcile);
        await TestWait.WaitUntilAsync(() => holder.Service.HoldsLease);
        await using var other = await StartReplicaAsync(1, authority, NoReconcile);
        var provider = new ServiceCollection().AddSingleton(other.Control).BuildServiceProvider();
        var sender = new ChatDeliverySender(
            Cluster.GrainFactory, new ChatSessionRegistry(), new ChatReplyStreamer(TimeProvider.System, NullLogger<ChatReplyStreamer>.Instance),
            [other.Adapter], NullLogger<ChatDeliverySender>.Instance, provider);
        var delivery = new ChatDelivery("conv-1", null, ChatDeliveryKind.Notification, "Title", "Body");

        await sender.DeliverAsync("gwr-user-d", delivery);

        await TestWait.WaitUntilAsync(() => { lock (holder.Delivered) { return holder.Delivered.Count == 1; } }, "the delivery to reach the holder");
        Assert.Equal(("gwr-user-d", "conv-1"), (holder.Delivered[0].UserId, holder.Delivered[0].Delivery.ConversationId));
        Assert.Empty(other.Delivered);
    }

    [Fact]
    public void Signal_RefusesMultiReplica()
    {
        static IConfiguration Config(bool signal, string? max) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ChatGateway:Signal:Enabled"] = signal.ToString(),
            ["Scale:MaxReplicas"] = max,
        }).Build();

        var ex = Assert.Throws<InvalidOperationException>(() => SignalReplicaAssert.Check(Config(true, "3")));
        Assert.Contains("single replica", ex.Message, StringComparison.Ordinal);
        SignalReplicaAssert.Check(Config(true, "1"));
        SignalReplicaAssert.Check(Config(true, null)); // unset is one
        SignalReplicaAssert.Check(Config(false, "5")); // Signal off: any number
    }
}