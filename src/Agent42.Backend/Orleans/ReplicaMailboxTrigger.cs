using Agent42.Agents;
using Orleans.Runtime;

namespace Agent42.Backend;

/// <summary>
/// Activates this replica's mailbox (ADR 0176, spike S2): the grain is keyed by the replica's name and placed on the silo that first calls it, so
/// the owner calls it once at startup, and from then on a call from any replica reaches this one. Retries until the silo takes grain calls (a
/// hosted service starts before that). A host whose silo name is not the replica id (the Aspire resource's own clustering, a test silo) has
/// no cross-replica routing and skips it: the mailbox grain would refuse to activate there anyway.
/// </summary>
public sealed class ReplicaMailboxTrigger(IServiceProvider services, ILogger<ReplicaMailboxTrigger> logger) : BackgroundService
{
    private static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (services.GetService<IGrainFactory>() is not { } grains
            || services.GetService<ILocalSiloDetails>() is not { } silo
            || services.GetService<IReplicaIdentity>() is not { } replica
            || !string.Equals(silo.Name, replica.ReplicaId, StringComparison.Ordinal))
        {
            return;
        }

        var mailbox = grains.GetGrain<IReplicaMailboxGrain>(replica.ReplicaId);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await mailbox.PingAsync();
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "The replica mailbox is not reachable yet");
                await Task.Delay(RetryEvery, stoppingToken).ContinueWith(_ => { }, CancellationToken.None);
            }
        }
    }
}