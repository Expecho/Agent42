using Agent42.Agents;
using Orleans.Runtime;

namespace Agent42.Backend;

/// <summary>
/// Wakes the in-flight janitor (ADR 0175): registers its backstop reminder, then pokes it with every replica membership reports Dead. Runs on
/// every silo; the janitor is one activation, so several pokes for one death are harmless (its finalisers are idempotent). A hosted service
/// starts before the silo can take grain calls, so it retries until the first call lands. A poke lost to a restart is covered by the reminder.
/// </summary>
public sealed class InFlightJanitorTrigger(IServiceProvider services, ILogger<InFlightJanitorTrigger> logger) : BackgroundService
{
    private static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A host with chat turns but no silo (an endpoint-only test host) has nothing to wake: resolved optionally, like the /api/speech pattern.
        if (services.GetService<IClusterMembershipService>() is not { } membership || services.GetService<IGrainFactory>() is not { } grains)
        {
            return;
        }

        var janitor = grains.GetGrain<IInFlightJanitorGrain>(InFlightJanitorLimits.Key);
        await RetryAsync(() => janitor.EnsureAsync(), stoppingToken);

        var announced = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            await foreach (var snapshot in membership.MembershipUpdates.WithCancellation(stoppingToken))
            {
                foreach (var dead in DeadNames(snapshot).Where(announced.Add))
                {
                    await RetryAsync(() => janitor.ReplicaDeadAsync(dead), stoppingToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    /// <summary>The replica names a snapshot reports Dead.</summary>
    public static IEnumerable<string> DeadNames(ClusterMembershipSnapshot snapshot)
        => snapshot.Members.Values.Where(m => m.Status == SiloStatus.Dead && !string.IsNullOrEmpty(m.Name)).Select(m => m.Name);

    private async Task RetryAsync(Func<Task> call, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await call();
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "The in-flight janitor is not reachable yet");
                await Task.Delay(RetryEvery, cancellationToken).ContinueWith(_ => { }, CancellationToken.None);
            }
        }
    }
}
