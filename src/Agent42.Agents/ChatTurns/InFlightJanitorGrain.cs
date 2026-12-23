using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;

namespace Agent42.Agents;

/// <summary>The janitor's one key and its backstop reminder (ADR 0175).</summary>
public static class InFlightJanitorLimits
{
    public const string Key = "janitor";
    public const string ReminderName = "__inflight";

    /// <summary>How often the backstop scan runs when no membership change poked the janitor.</summary>
    public static readonly TimeSpan ReminderPeriod = TimeSpan.FromMinutes(2);
}

/// <summary>
/// Settles work whose owner replica is gone (ADR 0175). ONE activation (the key is fixed), so there is no election: Orleans' single
/// activation is the single recoverer. Each silo's membership listener pokes it with a replica that went Dead; a reminder is the correctness
/// backstop because a poke is not durable. Work it settles is written <c>Interrupted</c>, never re-run here.
/// </summary>
[Alias("Agent42.Agents.IInFlightJanitorGrain")]
public interface IInFlightJanitorGrain : IGrainWithStringKey
{
    /// <summary>Registers the backstop reminder (idempotent). Called by every silo at start.</summary>
    [Alias("EnsureAsync")]
    Task EnsureAsync();

    /// <summary>A replica went Dead: settle its work now, without waiting for its heartbeat to age. Returns how many items were settled.</summary>
    [Alias("ReplicaDeadAsync")]
    Task<int> ReplicaDeadAsync(string replicaName);

    /// <summary>One scan on the heartbeat rule alone, awaited. What the reminder starts in the background; exposed so a test can drive it.</summary>
    [Alias("ScanAsync")]
    Task<int> ScanAsync();
}

public sealed class InFlightJanitorGrain(ILogger<InFlightJanitorGrain> logger)
    : Grain, IInFlightJanitorGrain, IRemindable
{
    private static readonly IReadOnlySet<string> NoneDead = new HashSet<string>();

    // Absent in a host with no chat-turn store: then there is nothing to settle (the /api/speech optional-resolution pattern).
    private InFlightRecovery? Recovery => ServiceProvider.GetService<InFlightRecovery>();

    public async Task EnsureAsync()
        => await this.RegisterOrUpdateReminder(InFlightJanitorLimits.ReminderName, InFlightJanitorLimits.ReminderPeriod, InFlightJanitorLimits.ReminderPeriod);

    public Task<int> ReplicaDeadAsync(string replicaName)
        => RecoverAsync(new HashSet<string>(StringComparer.Ordinal) { replicaName });

    public Task<int> ScanAsync() => RecoverAsync(NoneDead);

    /// <summary>
    /// A tick only STARTS the scan and returns (the canvas sweep shape, gotcha "A reminder tick must not await work that calls back"): a
    /// finaliser may touch grains, and an awaited call back into this one would deadlock the tick.
    /// </summary>
    public Task ReceiveReminder(string reminderName, TickStatus status)
    {
        if (reminderName == InFlightJanitorLimits.ReminderName)
        {
            _ = Task.Run(async () => await RecoverAsync(NoneDead));
        }

        return Task.CompletedTask;
    }

    private async Task<int> RecoverAsync(IReadOnlySet<string> dead)
    {
        if (Recovery is not { } recovery)
        {
            return 0;
        }

        try
        {
            var settled = await recovery.RecoverAsync(dead, CancellationToken.None);
            if (settled > 0)
            {
                logger.LogWarning("In-flight janitor settled {Count} item(s) whose owner was gone", settled);
            }

            return settled;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The in-flight janitor failed; the next pass retries");
            return 0;
        }
    }
}
