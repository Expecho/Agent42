using Agent42.Agents;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agent42.Backend;

/// <summary>
/// User apps (ADR 0182). Both hosts call this BEFORE <c>AddAgent42Silo()</c>. With <c>Apps:Enabled</c> false nothing is
/// registered, which IS the kill switch: every consumer resolves <see cref="IAppService"/> optionally.
/// </summary>
public static class AppsRegistration
{
    public static IServiceCollection AddUserApps(this IServiceCollection services, IConfiguration configuration)
    {
        if (!configuration.GetValue("Apps:Enabled", true))
        {
            return services;
        }

        services.TryAddSingleton<IAppRunner>(_ => new DotnetAppRunner(new AppRunnerOptions()));
        services.TryAddSingleton<IAppSecretProtector, AppSecretProtector>();
        services.TryAddSingleton<IAppService, AppService>();
        services.TryAddSingleton<IAppScheduleRunner, AppScheduleRunner>();
        services.TryAddSingleton(new AppBuilderOptions());
        // Resolves IAppBuildSession optionally: the Backend's comes with the Copilot runtime, DevHost registers a canned one.
        services.TryAddSingleton<IAppBuilder, AppBuilderService>();
        return services;
    }
}
