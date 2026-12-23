using System.Text.Json;
using System.Threading.Channels;
using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Agent42.Tests;

/// <summary>
/// The local bridge with the helper's socket on ANOTHER replica (ADR 0180, plan step 14): a channel opens through the owner's mailbox and carries JSON-RPC
/// both ways in order, a socket lost or closed on the owner faults the consumer's channel, a dead consumer does not pin the owner's channels, and a
/// revocation asked on any replica closes the socket wherever it is. Two silos stand for two replicas; the helper's socket is a fake connection.
/// </summary>
public sealed class ReplicaBridgeTests(SharedClusterFixture fixture) : SharedClusterTests(fixture)
{
    private const string Hash = "bridge-hash-";

    private sealed class FakeChannel : ITransport
    {
        private readonly Channel<JsonRpcMessage> _toClient = Channel.CreateUnbounded<JsonRpcMessage>();

        public List<JsonRpcMessage> FromClient { get; } = [];

        public bool Disposed { get; private set; }

        public string? SessionId => null;

        public ChannelReader<JsonRpcMessage> MessageReader => _toClient.Reader;

        public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
        {
            lock (FromClient)
            {
                FromClient.Add(message);
            }

            return Task.CompletedTask;
        }

        public void HelperSays(JsonRpcMessage message) => _toClient.Writer.TryWrite(message);

        public void HelperClosesChannel() => _toClient.Writer.TryComplete();

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            _toClient.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeSocket : ILocalBridgeConnection
    {
        public List<FakeChannel> Channels { get; } = [];

        public string? ClosedWith { get; private set; }

        public Task<ITransport> OpenChannelAsync(CancellationToken cancellationToken)
        {
            var channel = new FakeChannel();
            Channels.Add(channel);
            return Task.FromResult<ITransport>(channel);
        }

        public Task CloseAsync(string reason)
        {
            ClosedWith = reason;
            foreach (var channel in Channels)
            {
                channel.HelperClosesChannel(); // a real session faults every channel when it closes
            }

            return Task.CompletedTask;
        }
    }

    private T OnSilo<T>(int index) where T : notnull => Cluster.GetSiloServiceProvider(Cluster.Silos[index].SiloAddress).GetRequiredService<T>();

    private async Task ActivateOwnMailboxesAsync()
    {
        foreach (var silo in Cluster.Silos)
        {
            await Cluster.GetSiloServiceProvider(silo.SiloAddress).GetRequiredService<IGrainFactory>().GetGrain<IReplicaMailboxGrain>(silo.Name).PingAsync();
        }

        foreach (var index in new[] { 0, 1 })
        {
            OnSilo<ReplicaBroadcast>(index).ForgetFailures();
        }
    }

    private static JsonRpcRequest Request(string method) => new() { Method = method, Id = new RequestId("1") };

    private static async Task<JsonRpcMessage> ReadAsync(ITransport transport)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await transport.MessageReader.ReadAsync(cts.Token);
    }

    [Fact]
    public async Task Bridge_CallOnNonOwner_ReachesTheOwnersSocket_AndTheAnswerComesBack_InOrder()
    {
        await ActivateOwnMailboxesAsync();
        var hash = Hash + Guid.NewGuid().ToString("N");
        var socket = new FakeSocket();
        OnSilo<LocalBridgeRegistry>(1).Register("u", "srv", hash, socket);

        await using var transport = await OnSilo<ReplicaBridgeClient>(0).OpenAsync(hash, CancellationToken.None) ?? throw new InvalidOperationException("no channel");
        await transport.SendMessageAsync(Request("tools/list"));

        var channel = Assert.Single(socket.Channels);
        await TestWait.WaitUntilAsync(() => { lock (channel.FromClient) { return channel.FromClient.Count == 1; } }, "the request to reach the owner's channel");
        Assert.Equal("tools/list", Assert.IsType<JsonRpcRequest>(channel.FromClient[0]).Method);

        for (var i = 1; i <= 5; i++)
        {
            channel.HelperSays(new JsonRpcNotification { Method = "n" + i });
        }

        for (var i = 1; i <= 5; i++)
        {
            Assert.Equal("n" + i, Assert.IsType<JsonRpcNotification>(await ReadAsync(transport)).Method);
        }
    }

    [Fact]
    public async Task Bridge_ResponsesAndErrors_RoundTrip_AndAnEvictFaultsTheOpenRemoteChannel()
    {
        await ActivateOwnMailboxesAsync();
        var hash = Hash + Guid.NewGuid().ToString("N");
        var socket = new FakeSocket();
        var registry = OnSilo<LocalBridgeRegistry>(1);
        registry.Register("rt-user", "srv", hash, socket);
        await using var transport = await OnSilo<ReplicaBridgeClient>(0).OpenAsync(hash, CancellationToken.None) ?? throw new InvalidOperationException("no channel");

        socket.Channels[0].HelperSays(new JsonRpcResponse { Id = new RequestId("1"), Result = JsonSerializer.SerializeToNode(new { ok = true }) });
        socket.Channels[0].HelperSays(new JsonRpcError { Id = new RequestId("2"), Error = new JsonRpcErrorDetail { Code = -32601, Message = "nope" } });

        Assert.IsType<JsonRpcResponse>(await ReadAsync(transport));
        Assert.Equal(-32601, Assert.IsType<JsonRpcError>(await ReadAsync(transport)).Error.Code);

        await OnSilo<ReplicaBridgeClient>(0).EvictPeersAsync("rt-user", "srv", "revoked");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<Exception>(async () => await transport.MessageReader.ReadAsync(cts.Token));
        await TestWait.WaitUntilAsync(() => OnSilo<ReplicaBridgeEndpoint>(1).OpenCount == 0, "the owner to forget the channel");
    }

    [Fact]
    public async Task Bridge_NoReplicaHoldsTheSocket_IsNull()
    {
        await ActivateOwnMailboxesAsync();

        Assert.Null(await OnSilo<ReplicaBridgeClient>(0).OpenAsync(Hash + "nobody", CancellationToken.None));
    }

    [Fact]
    public async Task Bridge_HelperClosesTheChannelOnTheOwner_FaultsTheConsumer()
    {
        await ActivateOwnMailboxesAsync();
        var hash = Hash + Guid.NewGuid().ToString("N");
        var socket = new FakeSocket();
        OnSilo<LocalBridgeRegistry>(1).Register("u", "srv", hash, socket);
        await using var transport = await OnSilo<ReplicaBridgeClient>(0).OpenAsync(hash, CancellationToken.None) ?? throw new InvalidOperationException("no channel");

        socket.Channels[0].HelperClosesChannel();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<Exception>(async () => await transport.MessageReader.ReadAsync(cts.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.SendMessageAsync(Request("x")));
    }

    [Fact]
    public async Task Bridge_ConsumerDisposing_ClosesTheOwnersChannel()
    {
        await ActivateOwnMailboxesAsync();
        var hash = Hash + Guid.NewGuid().ToString("N");
        var socket = new FakeSocket();
        OnSilo<LocalBridgeRegistry>(1).Register("u", "srv", hash, socket);
        var transport = await OnSilo<ReplicaBridgeClient>(0).OpenAsync(hash, CancellationToken.None) ?? throw new InvalidOperationException("no channel");

        await transport.DisposeAsync();

        await TestWait.WaitUntilAsync(() => socket.Channels[0].Disposed, "the owner's channel to close");
        Assert.Equal(0, OnSilo<ReplicaBridgeEndpoint>(1).OpenCount);
    }

    // R8, the security property: a revocation asked on a replica that does NOT hold the socket closes it on the one that does.
    [Fact]
    public async Task Bridge_EvictOnNonOwner_ClosesTheSocketWhereverItIs()
    {
        await ActivateOwnMailboxesAsync();
        var hash = Hash + Guid.NewGuid().ToString("N");
        var socket = new FakeSocket();
        var registry = OnSilo<LocalBridgeRegistry>(1);
        registry.Register("evict-user", "srv", hash, socket);

        await OnSilo<ReplicaBridgeClient>(0).EvictPeersAsync("evict-user", "srv", "key regenerated");

        Assert.Equal("key regenerated", socket.ClosedWith);
        Assert.Null(registry.FindByKeyHash(hash));
    }

    [Fact]
    public async Task Bridge_SweepClosesChannelsOfAConsumerThatLeftTheCluster()
    {
        await ActivateOwnMailboxesAsync();
        var hash = Hash + Guid.NewGuid().ToString("N");
        var socket = new FakeSocket();
        OnSilo<LocalBridgeRegistry>(1).Register("u", "srv", hash, socket);
        var endpoint = OnSilo<ReplicaBridgeEndpoint>(1);

        var handle = await endpoint.OpenAsync(hash, "a-replica-that-is-gone", CancellationToken.None);
        Assert.NotEqual(0, handle);
        await endpoint.SweepAsync();
        Assert.False(socket.Channels[0].Disposed); // one miss is not enough: the consumer may only just have joined
        await endpoint.SweepAsync();

        Assert.True(socket.Channels[0].Disposed);
        Assert.Equal(0, endpoint.OpenCount);
    }

    // The helper may speak before the consumer has registered its transport: nothing it says is lost.
    [Fact]
    public async Task Bridge_HelperSpeaksFirst_IsNotLost()
    {
        await ActivateOwnMailboxesAsync();
        var hash = Hash + Guid.NewGuid().ToString("N");
        var socket = new SpeakingSocket();
        OnSilo<LocalBridgeRegistry>(1).Register("u", "srv", hash, socket);

        await using var transport = await OnSilo<ReplicaBridgeClient>(0).OpenAsync(hash, CancellationToken.None) ?? throw new InvalidOperationException("no channel");

        Assert.Equal("hello", Assert.IsType<JsonRpcNotification>(await ReadAsync(transport)).Method);
    }

    private sealed class SpeakingSocket : ILocalBridgeConnection
    {
        public Task<ITransport> OpenChannelAsync(CancellationToken cancellationToken)
        {
            var channel = new FakeChannel();
            channel.HelperSays(new JsonRpcNotification { Method = "hello" });
            return Task.FromResult<ITransport>(channel);
        }

        public Task CloseAsync(string reason) => Task.CompletedTask;
    }

    [Fact]
    public async Task Bridge_OwnerRefusesWhatIsNotAnOpenChannelOrAMessage()
    {
        var endpoint = OnSilo<ReplicaBridgeEndpoint>(1);
        var hash = Hash + Guid.NewGuid().ToString("N");
        OnSilo<LocalBridgeRegistry>(1).Register("u", "srv", hash, new FakeSocket());
        var handle = await endpoint.OpenAsync(hash, Cluster.Silos[0].Name, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => endpoint.SendAsync(handle + 1, "{}", CancellationToken.None)); // unknown channel
        await Assert.ThrowsAnyAsync<Exception>(() => endpoint.SendAsync(handle, "null", CancellationToken.None)); // not a message
        await endpoint.CloseAsync(handle + 1); // unknown: nothing to do
        await endpoint.CloseAsync(handle);
        Assert.Equal(0, endpoint.OpenCount);
    }

    [Fact]
    public async Task Bridge_ConsumerSideEdges_UnknownHandles_Overflow_AndClose()
    {
        var client = OnSilo<ReplicaBridgeClient>(0);
        var message = JsonSerializer.Serialize<JsonRpcMessage>(new JsonRpcNotification { Method = "x" }, McpJsonUtilities.DefaultOptions);

        // Messages for handles nobody opened are held briefly, bounded per handle and in all, and a close forgets them. None of it may throw.
        var thrown = Record.Exception(() =>
        {
            for (var i = 0; i < 150; i++)
            {
                client.Deliver(900001, message);
            }

            for (var handle = 910000; handle < 910100; handle++)
            {
                client.Deliver(handle, message);
            }

            client.Closed(900001, "gone");
            client.Closed(424242, "never opened"); // unknown: ignored
        });

        Assert.Null(thrown);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Bridge_EvictPeers_WithoutAClusterOrWithABrokenOne_NeverThrows()
    {
        var logging = new ServiceCollection().AddLogging().BuildServiceProvider().GetRequiredService<ILoggerFactory>();

        // No grain factory at all.
        await new ReplicaBridgeClient(new ServiceCollection().BuildServiceProvider(), logging).EvictPeersAsync("u", "s", "r");
        Assert.Null(await new ReplicaBridgeClient(new ServiceCollection().BuildServiceProvider(), logging).OpenAsync("h", CancellationToken.None));

        // A broadcast that cannot list its peers (no membership service in this provider).
        var broken = new ServiceCollection().AddLogging().AddSingleton(Cluster.GrainFactory).AddSingleton<ReplicaBroadcast>().BuildServiceProvider();
        await new ReplicaBridgeClient(broken, logging).EvictPeersAsync("u", "s", "r");
    }

    [Fact]
    public async Task Bridge_EndpointLifecycle_StartsAndStops()
    {
        var registry = new LocalBridgeRegistry();
        var endpoint = new ReplicaBridgeEndpoint(registry, new ServiceCollection().BuildServiceProvider(), NullLogger<ReplicaBridgeEndpoint>.Instance);

        await endpoint.StartAsync(CancellationToken.None);
        await endpoint.SweepAsync(); // no membership service: nothing to compare against
        await endpoint.StopAsync(CancellationToken.None);
        Assert.Equal(0, await endpoint.OpenAsync("nobody", "x", CancellationToken.None));
    }

    [Fact]
    public async Task AddLocalBridge_RegistersTheCrossReplicaParts_AndTheFactoryUsesThem()
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(TimeProvider.System);
        services.AddSingleton<IMcpConnectionFactory>(new ThrowingInnerFactory());
        services.AddLocalBridge();
        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<ReplicaBridgeEndpoint>());
        Assert.Same(provider.GetRequiredService<ReplicaBridgeClient>(), provider.GetRequiredService<IReplicaBridgeSink>());
        Assert.IsType<LocalBridgeConnectionFactory>(provider.GetRequiredService<IMcpConnectionFactory>());
        var server = new StoredMcpServer("b1", "bridge", "", nameof(McpAuthMode.LocalBridge), true, BridgeKeyHash: "no-such-hash");
        await Assert.ThrowsAsync<LocalBridgeNotConnectedException>(
            () => provider.GetRequiredService<IMcpConnectionFactory>().ConnectAsync(server, new McpConnectionSecrets(null, null), CancellationToken.None));
    }

    private sealed class ThrowingInnerFactory : IMcpConnectionFactory
    {
        public Task<McpServerConnection> ConnectAsync(StoredMcpServer server, McpConnectionSecrets secrets, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
