using Orleans;
using Orleans.Runtime;

namespace Agent42.Backend;

/// <summary>
/// Work that is in flight in this process and must be written down as <i>Interrupted</i> before the silo stops (ADR 0174): chat
/// turns (and, through their completion callback, background runs) and fleet tasks.
/// </summary>
public interface IInFlightWork
{
    /// <summary>A short name for the shutdown log.</summary>
    string Name { get; }

    /// <summary>
    /// Interrupts whatever is running (idempotent: the host may already have cancelled it at <c>ApplicationStopping</c>) and
    /// completes once every item has written its terminal record, or when <paramref name="cancellationToken"/> fires.
    /// </summary>
    Task InterruptAndWaitAsync(CancellationToken cancellationToken);
}

/// <summary>Shutdown budget for <see cref="InFlightShutdownParticipant"/> (<c>Shutdown:InterruptBudgetSeconds</c>).</summary>
public sealed record InFlightShutdownOptions
{
    public const string SectionName = "Shutdown";

    /// <summary>How long the barrier waits for the Interrupted writes. Must fit the platform grace period (ADR 0174).</summary>
    public int InterruptBudgetSeconds { get; init; } = 20;

    public TimeSpan Budget => TimeSpan.FromSeconds(Math.Max(1, InterruptBudgetSeconds));
}

/// <summary>
/// The barrier of the graceful <b>interrupt</b> (not a drain: nothing lets a live turn finish). Subscribed at
/// <see cref="ServiceLifecycleStage.Active"/>, the last stage at which grain calls still work (spike S6): stages stop in descending
/// order, and from <c>ApplicationServices</c> down the silo has left the placement set. Hosted services registered before
/// <c>UseOrleans</c> stop AFTER the silo, so their own <c>StopAsync</c> cannot call a grain; this participant can.
///
/// <para>Best effort and bounded: a failure or an exhausted budget is logged and the silo still stops. Whatever was not written
/// reads as interrupted anyway, from its stale heartbeat (ADR 0153).</para>
/// </summary>
public sealed class InFlightShutdownParticipant(
    IEnumerable<IInFlightWork> work, InFlightShutdownOptions options, ILogger<InFlightShutdownParticipant> logger)
    : ILifecycleParticipant<ISiloLifecycle>
{
    public void Participate(ISiloLifecycle lifecycle)
        => lifecycle.Subscribe(nameof(InFlightShutdownParticipant), ServiceLifecycleStage.Active, _ => Task.CompletedTask, OnStopAsync);

    public async Task OnStopAsync(CancellationToken siloStopping)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(siloStopping);
        budget.CancelAfter(options.Budget);
        await Task.WhenAll(work.Select(w => DrainAsync(w, budget.Token)));
    }

    private async Task DrainAsync(IInFlightWork item, CancellationToken cancellationToken)
    {
        try
        {
            await item.InterruptAndWaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Shutdown: {Work} did not finish writing its interrupted records within {Budget}", item.Name, options.Budget);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Shutdown: {Work} failed while writing its interrupted records", item.Name);
        }
    }
}

public static class InFlightShutdownRegistration
{
    /// <summary>
    /// Registers the barrier and the host's shutdown timeout. <c>HostOptions.ShutdownTimeout</c> defaults to 30 s, the same as the
    /// platform's default grace (spike S1/S6), which would leave the host no head room: it is set from
    /// <c>Shutdown:HostTimeoutSeconds</c> (default 50), a few seconds under the 60 s <c>terminationGracePeriodSeconds</c>.
    /// </summary>
    public static IServiceCollection AddInFlightShutdown(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(InFlightShutdownOptions.SectionName).Get<InFlightShutdownOptions>() ?? new InFlightShutdownOptions();
        services.AddSingleton(options);
        services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>, InFlightShutdownParticipant>();
        services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(configuration.GetValue("Shutdown:HostTimeoutSeconds", 50)));
        return services;
    }
}
