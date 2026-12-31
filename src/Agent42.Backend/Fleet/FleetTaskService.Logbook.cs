using Agent42.Agents;

namespace Agent42.Backend;

public sealed partial class FleetTaskService
{
    // The logbook entry of a task that has ended (ADR 0185), from every place that settles one. The writer never throws.
    private Task LogTaskAsync(FleetTaskRecord task) => logbook is null ? Task.CompletedTask : logbook.WriteAsync(task.UserId, WorkOf(task));

    private static LogbookWork WorkOf(FleetTaskRecord task)
    {
        List<LogbookLink> links = [new("Fleet task", FleetPushTools.TaskUrl(task.Id))];
        if (task.OriginConversationId is { } origin)
        {
            links.Add(new LogbookLink("Started from", $"/?c={Uri.EscapeDataString(origin)}"));
        }

        if (task.RecoveredFrom is { } recovered)
        {
            links.Add(new LogbookLink("Recovers", FleetPushTools.TaskUrl(recovered)));
        }

        // No SourceConversationId: deleting the chat that started it leaves the task, so its entry stays too.
        return new LogbookWork(LogbookKinds.Fleet, $"fleet:{task.Id}", "fleet", "Fleet", task.Request, task.Result ?? task.Reason, OutcomeOf(task.Status))
        {
            SourceTaskId = task.Id,
            StartedAt = task.StartedAt,
            FinishedAt = task.FinishedAt,
            Links = links,
        };
    }

    private static string OutcomeOf(string status) => status switch
    {
        FleetTaskStatus.Done => LogbookOutcomes.Done,
        FleetTaskStatus.Stopped => LogbookOutcomes.Stopped,
        FleetTaskStatus.Interrupted => LogbookOutcomes.Interrupted,
        _ => LogbookOutcomes.Failed,
    };
}
