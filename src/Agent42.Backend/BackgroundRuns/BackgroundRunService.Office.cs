using Agent42.Agents;

namespace Agent42.Backend;

public sealed partial class BackgroundRunService
{
    /// <summary>
    /// A background run is its own avatar <c>bg:{runId}</c> (ADR 0173), never the stored agent's: this service alone sets <c>away</c> at start and
    /// idle or alert at finish, and the run's chat turn (tagged in <see cref="BeginAsync"/>) only relabels it. Fixed labels: the run's
    /// <c>Title</c> is task text and is never forwarded. The port never throws into a run.
    /// </summary>
    private void ReportOffice(string userId, string runId, string state, string station, string label)
    {
        if (office is null)
        {
            return;
        }

        try
        {
            office.Report(userId, new OfficeSignal(
                OfficeIds.Background(runId), OfficeAvatarKinds.Background, "Background run", state, station, label, OfficeIds.Chat(runId)));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The office could not be told about background run {RunId}", runId);
        }
    }

    private void ReportOfficeFinish(string userId, string runId, string status)
    {
        var failed = status is BackgroundRunStatus.Failed or BackgroundRunStatus.Interrupted;
        var word = status is BackgroundRunStatus.Completed or BackgroundRunStatus.Failed or BackgroundRunStatus.Stopped or BackgroundRunStatus.Interrupted
            ? status
            : "finished";
        ReportOffice(userId, runId, failed ? OfficeStates.Alert : OfficeStates.Idle, OfficeStations.Desk, word);
    }
}
