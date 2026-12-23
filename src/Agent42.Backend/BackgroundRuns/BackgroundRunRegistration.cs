using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// Registers single-agent background runs (ADR 0165): the options and the service, which is also the grain's
/// <see cref="IBackgroundRunLauncher"/> port. Both hosts (Backend and DevHost) call it AFTER <c>AddChatTurns*</c> (the service pumps through the
/// resumable-turn runner) and BEFORE <c>AddAgent42Silo()</c>. A host without it leaves the grain on its declining default. Lifted out of
/// <c>Program.cs</c> the way <see cref="FleetRegistration"/> was (ADR 0050, rule 9).
/// </summary>
public static class BackgroundRunRegistration
{
    public static IServiceCollection AddBackgroundRuns(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(configuration.GetSection(BackgroundRunOptions.SectionName).Get<BackgroundRunOptions>() ?? new BackgroundRunOptions());
        services.AddSingleton<BackgroundRunService>();
        services.AddSingleton<IBackgroundRunLauncher>(sp => sp.GetRequiredService<BackgroundRunService>());
        // The janitor re-drives an interrupted run through it (ADR 0175).
        services.AddSingleton<IInFlightFinalizer>(sp => sp.GetRequiredService<BackgroundRunService>());
        return services;
    }
}
