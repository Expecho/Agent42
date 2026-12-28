using Agent42.Agents;

namespace Agent42.Backend;

public sealed partial class BackgroundRunService
{
    // The logbook entry of a finished run (ADR 0185). The title is only on the registry row.
    private async Task LogRunAsync(string userId, BackgroundRunRecord run, string? lastText)
    {
        if (logbook is null)
        {
            return;
        }

        var row = (await grains.GetGrain<IBackgroundRunRegistryGrain>(userId).ListAsync()).FirstOrDefault(r => r.RunId == run.RunId);
        var outcome = run.Status switch
        {
            BackgroundRunStatus.Completed => LogbookOutcomes.Done,
            BackgroundRunStatus.Stopped => LogbookOutcomes.Stopped,
            BackgroundRunStatus.Interrupted => LogbookOutcomes.Interrupted,
            _ => LogbookOutcomes.Failed,
        };
        await logbook.WriteAsync(userId, new LogbookWork(
            LogbookKinds.Background, $"background:{run.RunId}", "background", "Background run", row?.Title,
            string.IsNullOrWhiteSpace(lastText) ? run.Reason ?? "No reply." : lastText, outcome)
        {
            SourceConversationId = run.RunId,
            StartedAt = run.StartedUtc,
            FinishedAt = run.FinishedUtc,
            Links = [new LogbookLink("Conversation", $"/?c={Uri.EscapeDataString(run.RunId)}")],
        });
    }
}
