using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agent42.Backend;

/// <summary>
/// Registers the virtual office's presence hub (ADR 0173). Both hosts call it after <c>AddCanvasService()</c>; it is a host call
/// rather than part of <c>AddAgent42Api()</c> because a host that never calls it (a test silo) must keep working: every producer
/// takes <see cref="IOfficeActivity"/> as an optional dependency and treats null as a no-op.
/// </summary>
public static class OfficeRegistration
{
    /// <summary>One in-process hub (rule 12), also exposed as the producers' port.</summary>
    public static void AddOffice(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        // The stored timeline (ADR 0184): the hub hands it each local change, and it writes them in batches.
        services.TryAddSingleton(sp => new OfficeTimelineRecorder(
            sp.GetRequiredService<IGrainFactory>(), sp.GetRequiredService<ILogger<OfficeTimelineRecorder>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<IConfiguration>()?.GetValue<int?>("Office:TimelineFlushMs") is > 0 and var ms ? TimeSpan.FromMilliseconds(ms) : null));
        services.AddHostedService(sp => sp.GetRequiredService<OfficeTimelineRecorder>());
        services.TryAddSingleton<OfficePresenceHub>();
        services.TryAddSingleton<IOfficeActivity>(sp => sp.GetRequiredService<OfficePresenceHub>());
        // The grain's and the chat gateway's port for runs no chat pump carries (ADR 0184).
        services.TryAddSingleton<Agent42.Agents.IRunPresence, RunPresence>();
    }
}
