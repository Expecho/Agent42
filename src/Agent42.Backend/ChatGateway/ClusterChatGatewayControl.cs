using System.Collections.Concurrent;
using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// <see cref="IChatGatewayControl"/> across replicas (ADR 0179, plan R5/R6). Only the replica that holds the gateway lease runs sessions, so a
/// save, delete or delivery that lands on any OTHER replica has to reach it. Over the broadcast of ADR 0178:
/// <list type="bullet">
/// <item><b>Control.</b> A restart or stop runs locally and is broadcast; on the holder it takes effect, elsewhere the local service is a no-op
/// (its restart starts nothing off the lease). A lost message is repaired by the holder's reconcile on each lease renewal, which compares the
/// persisted connection directory with the running sessions.</item>
/// <item><b>Live state.</b> The holder broadcasts which connections have a live session (every <see cref="PublishEvery"/> and after each change);
/// every replica answers <see cref="IsLive"/> from its own sessions or that last report while it is fresh.</item>
/// <item><b>Delivery.</b> <see cref="ChatDeliverySender"/> off the holder broadcasts the delivery; the holder, and only the holder, sends it.</item>
/// </list>
/// <see cref="HoldsLease"/> stays local: the Signal daemon answers on the holder only, and Signal is refused with more than one replica anyway.
/// </summary>
public sealed class ClusterChatGatewayControl : BackgroundService, IChatGatewayControl
{
    public const string ControlKind = "gateway-control";
    public const string LiveKind = "gateway-live";
    public const string DeliverKind = "gateway-deliver";

    private static readonly TimeSpan PublishEvery = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(35);

    private readonly ChatGatewayService _local;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _time;
    private readonly ILogger<ClusterChatGatewayControl> _logger;
    private readonly ReplicaBroadcast? _broadcast;
    private readonly Func<string, ChatDelivery, Task>? _deliverHere;
    private readonly ConcurrentDictionary<string, (HashSet<string> Live, DateTimeOffset At)> _remote = new(StringComparer.Ordinal);

    /// <summary>With <paramref name="deliverHere"/> a delivery that reaches the lease holder goes there; otherwise to the host's <see cref="ChatDeliverySender"/>.</summary>
    public ClusterChatGatewayControl(
        ChatGatewayService local, IServiceProvider services, TimeProvider time, ILogger<ClusterChatGatewayControl> logger,
        Func<string, ChatDelivery, Task>? deliverHere = null)
    {
        _deliverHere = deliverHere;
        _local = local;
        _services = services;
        _time = time;
        _logger = logger;
        _broadcast = services.GetService<ReplicaBroadcast>();
        _broadcast?.Register(ControlKind, OnControl);
        _broadcast?.Register(LiveKind, OnLive);
        _broadcast?.Register(DeliverKind, OnDeliver);
    }

    /// <inheritdoc />
    public bool HoldsLease => _local.HoldsLease;

    /// <inheritdoc />
    public async Task RestartAsync(string userId, string connectionId, CancellationToken cancellationToken = default)
    {
        await _local.RestartAsync(userId, connectionId, cancellationToken);
        _broadcast?.Send(ControlKind, "restart", JsonSerializer.Serialize(new ControlMessage(userId, connectionId)));
    }

    /// <inheritdoc />
    public async Task StopAsync(string connectionId, CancellationToken cancellationToken = default)
    {
        await _local.StopAsync(connectionId, cancellationToken);
        _broadcast?.Send(ControlKind, "stop", JsonSerializer.Serialize(new ControlMessage("", connectionId)));
    }

    /// <inheritdoc />
    public bool IsLive(string connectionId)
    {
        if (_local.IsLive(connectionId))
        {
            return true;
        }

        var now = _time.GetUtcNow();
        return _remote.Values.Any(r => now - r.At < FreshFor && r.Live.Contains(connectionId));
    }

    /// <summary>Hands a delivery to the replica that holds the gateway lease; on any other replica it is not sent from here.</summary>
    public void Forward(string userId, ChatDelivery delivery)
        => _broadcast?.Send(DeliverKind, userId, JsonSerializer.Serialize(delivery));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PublishEvery, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                PublishLive();
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    /// <summary>Tells the other replicas which connections have a live session here. A replica without the lease says nothing.</summary>
    public void PublishLive()
    {
        if (_local.HoldsLease)
        {
            _broadcast?.Send(LiveKind, ReplicaName.Current, JsonSerializer.Serialize(_local.LiveConnections()));
        }
    }

    private void OnControl(string op, string payload)
    {
        if (JsonSerializer.Deserialize<ControlMessage>(payload) is not { } message)
        {
            return;
        }

        // Fire and forget: the broadcast's receiver must not wait on a session restart.
        _ = Task.Run(async () =>
        {
            try
            {
                if (op == "stop")
                {
                    await _local.StopAsync(message.ConnectionId);
                }
                else
                {
                    await _local.RestartAsync(message.UserId, message.ConnectionId);
                }

                PublishLive();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "A chat gateway {Op} from another replica could not be applied", op);
            }
        });
    }

    private void OnLive(string replica, string payload)
    {
        if (JsonSerializer.Deserialize<string[]>(payload) is { } live)
        {
            _remote[replica] = ([.. live], _time.GetUtcNow());
        }
    }

    private void OnDeliver(string userId, string payload)
    {
        if (!_local.HoldsLease || JsonSerializer.Deserialize<ChatDelivery>(payload) is not { } delivery)
        {
            return;
        }

        if (_deliverHere is not null)
        {
            _ = _deliverHere(userId, delivery);
        }
        else if (_services.GetService<IChatDeliverySender>() is ChatDeliverySender sender)
        {
            _ = sender.DeliverNowAsync(userId, delivery, CancellationToken.None);
        }
    }

    private sealed record ControlMessage(string UserId, string ConnectionId);
}