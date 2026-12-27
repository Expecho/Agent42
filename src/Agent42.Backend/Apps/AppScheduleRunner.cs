using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// Runs a fired app reminder off the grain call (ADR 0182) and reports back only what is worth telling: output of a
/// successful run, or the first failure since the last success.
/// </summary>
public sealed class AppScheduleRunner(
    IAppService apps, IGrainFactory grains, ILogger<AppScheduleRunner> logger) : IAppScheduleRunner
{
    // The runner itself waits for the one-at-a-time gate, so this covers a long build ahead of the run.
    private const int BusyAttempts = 10;

    // A chat busy with a turn is asked again; after this the report is dropped.
    private const int ReportAttempts = 20;

    /// <summary>The pause before a busy chat is asked again.</summary>
    public TimeSpan ReportRetryDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The latest hand-off, for tests.</summary>
    public Task LastRun { get; private set; } = Task.CompletedTask;

    public void Start(ScheduledAppRun run)
    {
        // The tick's request context must not follow the run.
        using (ExecutionContext.SuppressFlow())
        {
            LastRun = Task.Run(() => RunAsync(run));
        }
    }

    private async Task RunAsync(ScheduledAppRun run)
    {
        var (app, input) = run.Job;
        try
        {
            var result = await apps.RunAsync(run.UserId, app, input);
            for (var attempt = 1; result.Status == AppRunStatus.Busy && attempt < BusyAttempts; attempt++)
            {
                result = await apps.RunAsync(run.UserId, app, input);
            }

            var failed = !result.Succeeded;
            var firstFailure = await grains.GetGrain<IUserAppsGrain>(run.UserId).RecordScheduledRunAsync(app, failed);

            // A deleted app has no record, so its failure is reported nowhere; the reminder stays until cancelled.
            if (failed ? !firstFailure : string.IsNullOrWhiteSpace(result.Output))
            {
                return;
            }

            await ReportAsync(run, new AppReport(run.ReminderName, app, AppToolLimits.Frame(app, result)));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The scheduled run of app {App} failed.", app);
        }
    }

    private async Task ReportAsync(ScheduledAppRun run, AppReport report)
    {
        var chat = grains.GetGrain<IAgentGrain>(run.GrainKey);
        for (var attempt = 1; !await chat.ReportAppRunAsync(report); attempt++)
        {
            if (attempt == ReportAttempts)
            {
                logger.LogWarning("The report of app {App} was dropped: its chat stayed busy.", report.App);
                return;
            }

            await Task.Delay(ReportRetryDelay);
        }
    }
}
