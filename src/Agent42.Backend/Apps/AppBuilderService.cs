using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Backend;

public sealed record AppBuilderOptions
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(15);
    public int MaxToolCalls { get; init; } = 60;
}

/// <summary>
/// Runs a build outside the grain (ADR 0182): the session writes the files, then the HOST re-runs the tests in a fresh
/// workspace of its own and stores a draft only if they pass. One build at a time per replica.
/// </summary>
public sealed partial class AppBuilderService(
    IGrainFactory grains, IAppRunner runner, IServiceProvider services, AppBuilderOptions options,
    ILogger<AppBuilderService> logger) : IAppBuilder
{
    private const int MaxSpecChars = 4000;

    private readonly SemaphoreSlim _slot = new(1, 1);

    /// <summary>The running (or last) build; it never faults.</summary>
    public Task LastBuild { get; private set; } = Task.CompletedTask;

    public async Task<string?> StartAsync(AppBuildRequest request)
    {
        var session = services.GetService<IAppBuildSession>();
        if (session is null)
        {
            return "This server can't build apps.";
        }

        if (await RefusalAsync(request) is { } refusal)
        {
            return refusal;
        }

        if (session.Refusal(request.ChatClientFactory, request.Model) is { } unusable)
        {
            return unusable;
        }

        if (!_slot.Wait(0))
        {
            return "Another app is being built right now. Try again in a few minutes.";
        }

        // Nothing of the turn (its context, its trace, its request context) belongs to the build.
        using (ExecutionContext.SuppressFlow())
        {
            LastBuild = Task.Run(() => BuildAsync(session, request));
        }

        return null;
    }

    private async Task<string?> RefusalAsync(AppBuildRequest request)
    {
        if (!AppNames.IsApp(request.Name))
        {
            return "An app name is a lower-case letter followed by up to 39 lower-case letters, digits or underscores.";
        }

        if (request.Spec.Length is 0 or > MaxSpecChars)
        {
            return $"Describe the app in at most {MaxSpecChars} characters.";
        }

        var snapshot = await grains.GetGrain<IUserAppsGrain>(request.UserId).GetAsync();
        return snapshot.Apps.Count >= AppLimits.MaxApps && snapshot.Apps.TrueForAll(a => a.Name != request.Name)
            ? $"You already have {AppLimits.MaxApps} apps. Delete one first."
            : null;
    }

    private async Task BuildAsync(IAppBuildSession session, AppBuildRequest request)
    {
        var apps = grains.GetGrain<IUserAppsGrain>(request.UserId);
        try
        {
            using var deadline = new CancellationTokenSource(options.Timeout);
            var (version, error) = await WriteAsync(session, request, apps, deadline.Token);
            error = version is null ? error : await apps.SaveDraftAsync(request.Name, version);
            if (error is not null)
            {
                await apps.RecordBuildErrorAsync(request.Name, error);
            }

            await NotifyAsync(request, error is null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Building the app {App} failed.", request.Name);
            await RecordFailureAsync(apps, request, ex);
        }
        finally
        {
            _slot.Release();
        }
    }

    private async Task<(AppVersion? Version, string? Error)> WriteAsync(
        IAppBuildSession session, AppBuildRequest request, IUserAppsGrain apps, CancellationToken cancellationToken)
    {
        using var workspace = new AppWorkspace();
        var app = await apps.GetAppAsync(request.Name);
        var existing = app?.Pending ?? app?.Approved;
        await AppScaffold.WriteAsync(workspace.Root, existing?.Code, existing?.Tests, cancellationToken);

        await session.RunAsync(
            new AppBuildSessionRequest(
                workspace.Root, AppBuilderPrompt.Instructions,
                AppBuilderPrompt.For(request.Name, request.Spec, existing is not null),
                request.Model, request.ChatClientFactory, options.MaxToolCalls),
            cancellationToken);

        var (version, problem) = await ReadAsync(workspace.Root, cancellationToken);
        if (version is null)
        {
            return (null, problem);
        }

        var tested = await runner.TestAsync(
            version.Code, version.Tests, AppBuilderPrompt.FakeSecrets(version.SecretNames), cancellationToken);
        return tested.Succeeded
            ? (version with { TestOutput = tested.Output }, null)
            : (null, $"The tests did not pass ({tested.Status}).\n{tested.Error}\n{tested.Output}".Trim());
    }

    private async Task RecordFailureAsync(IUserAppsGrain apps, AppBuildRequest request, Exception failure)
    {
        try
        {
            await apps.RecordBuildErrorAsync(request.Name, failure is OperationCanceledException
                ? "The build took too long."
                : "The build session failed.");
            await NotifyAsync(request, built: false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Recording the failed build of {App} failed.", request.Name);
        }
    }

    private async Task NotifyAsync(AppBuildRequest request, bool built)
    {
        if (services.GetService<IPushNotificationSender>() is { } push)
        {
            // Constant text: nothing the builder wrote reaches a notification.
            var body = built ? "An app is ready for review in Settings > Apps." : "An app build failed. See Settings > Apps.";
            await push.SendAsync(request.UserId, new PushMessage("Agent42", body, request.ConversationId ?? ""));
        }
    }
}
