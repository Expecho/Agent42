using System.ComponentModel;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Agent42.Agents;

/// <summary>
/// The chat's fleet tools (ADR 0115): <c>start_fleet_task</c> starts an agent fleet task tied to this conversation,
/// and <c>get_fleet_task</c> reads one. The fleet runs in-process in the Backend (ADR 0097), reached through the
/// <see cref="IFleetLauncher"/> port. When the task finishes, the result comes back through
/// <c>AgentGrain.ReceiveFleetResultAsync</c> as a background turn.
///
/// <para>Three refusals, all inside the tool and read from the run's <see cref="TurnContext"/> (ADR 0106), never from
/// a field: an incognito turn (a task outlives the turn and would leave a trace, the <c>schedule_prompt</c> rule), a
/// fleet-result turn (the loop guard), and a second start in one turn.</para>
///
/// <para>Built per grain activation with <c>new</c> (ADR 0106's pattern, extended by ADR 0147); public only
/// because this repo has no <c>InternalsVisibleTo</c>. <paramref name="modelId"/> is a delegate because the grain's model
/// can change after activation; everything else is fixed for the activation.</para>
/// </summary>
public sealed class FleetTools(
    IFleetLauncher fleet, ILogger logger, string grainKey, string userId, string conversationId, Func<string> modelId)
{
    // The descriptions are the policy the model obeys (rule 11); they live in FleetToolLimits so a test can pin them.
    public AITool[] Functions() =>
    [
        AIFunctionFactory.Create(StartFleetTaskAsync, name: FleetToolLimits.StartToolName, description: FleetToolLimits.StartDescription),
        AIFunctionFactory.Create(GetFleetTaskAsync, name: FleetToolLimits.GetToolName, description: FleetToolLimits.GetDescription),
        AIFunctionFactory.Create(ListFleetTaskHistoryAsync, name: FleetToolLimits.HistoryToolName, description: FleetToolLimits.HistoryDescription),
        AIFunctionFactory.Create(ReadFleetTaskEventsAsync, name: FleetToolLimits.EventsToolName, description: FleetToolLimits.EventsDescription),
        AIFunctionFactory.Create(ReadFleetTaskFilesAsync, name: FleetToolLimits.FilesToolName, description: FleetToolLimits.FilesDescription),
        AIFunctionFactory.Create(ReadFleetTaskCanvasAsync, name: FleetToolLimits.CanvasToolName, description: FleetToolLimits.CanvasDescription),
    ];

    private async Task<string> StartFleetTaskAsync(
        [Description("The whole job for the fleet, with everything the team needs to know: it can't see this conversation.")] string task,
        [Description("Optional: the id of an earlier fleet task that finished well, to continue in its workspace.")] string? followUpOf = null)
    {
        if (string.IsNullOrWhiteSpace(task))
        {
            return "Describe the job for the fleet in 'task'.";
        }

        if (task.Length > FleetToolLimits.MaxTaskChars)
        {
            return $"The task is too long; keep it under {FleetToolLimits.MaxTaskChars.ToString("N0", CultureInfo.InvariantCulture)} characters.";
        }

        if (FleetStartRefusal() is { } refusal)
        {
            return refusal;
        }

        try
        {
            return await StartFleetTaskCoreAsync(task.Trim(), string.IsNullOrWhiteSpace(followUpOf) ? null : followUpOf.Trim());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A tool must never brick the turn (the ReadDocumentAsync shape).
            logger.LogError(ex, "Agent grain {GrainKey} failed to start a fleet task", grainKey);
            return $"I could not start the fleet task: {ex.Message}";
        }
    }

    private async Task<string> StartFleetTaskCoreAsync(string task, string? followUpOf)
    {
        var current = modelId();
        var model = string.IsNullOrEmpty(current) ? null : current;
        var (taskId, error) = await fleet.StartAsync(userId, conversationId, task, model, followUpOf);
        if (taskId is null)
        {
            return $"The fleet task did not start: {error ?? "no reason was given"}";
        }

        TurnContext.CurrentOrClosed.RecordFleetStart();
        return $"Started fleet task {taskId}. The user can follow it at {FleetToolLimits.TaskLink(taskId)}. "
            + "It runs on its own, without asking anything. You'll get the result in this conversation when it finishes; "
            + "don't poll for it. Tell the user it started, with the link.";
    }

    // The run's refusals, in order: incognito, the loop guard, then the per-turn cap. Outside a run the context is
    // Closed, which is ephemeral, so the tool fails closed.
    public static string? FleetStartRefusal()
    {
        var context = TurnContext.CurrentOrClosed;
        if (context.Ephemeral)
        {
            return "Fleet tasks can't be started in an incognito chat: the task would outlive it. Ask the user to start "
                + "it from a normal chat.";
        }

        // A background run (ADR 0165) cannot start a fleet task: its tool set is the user's minus run_in_background and fleet.
        if (context.BackgroundRun)
        {
            return "This is a background run, which can't start a fleet task. Do the job here, or say what the fleet would need to do.";
        }

        if (context.FleetResultTurn)
        {
            return "This turn delivers a fleet task's result, so it can't start another fleet task. Report the result "
                + "to the user, and let them ask for more.";
        }

        return context.FleetStarts >= FleetToolLimits.MaxStartsPerTurn
            ? $"You already started {FleetToolLimits.MaxStartsPerTurn} fleet task this turn, the limit. Tell the user, "
                + "and start the next one on their next message if they want it."
            : null;
    }

    private async Task<string> GetFleetTaskAsync([Description("The id start_fleet_task returned.")] string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return "Pass the id that start_fleet_task returned.";
        }

        try
        {
            // Ownership: the launcher reads the task of THIS conversation's user only, so another user's id reads as
            // not found.
            return await fleet.GetAsync(userId, taskId.Trim()) is { } record
                ? FormatFleetTask(record)
                : $"No fleet task with id '{taskId.Trim()}' was found.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Agent grain {GrainKey} failed to read fleet task {TaskId}", grainKey, taskId);
            return $"I could not read the fleet task: {ex.Message}";
        }
    }

    // The read tools (ADR 0158): the port scopes by this grain's user id, never a model argument, and returns capped,
    // data-framed text. They are reads, so no start budget or loop guard applies.
    private Task<string> ListFleetTaskHistoryAsync(
        [Description("Optional words to look for in the task's request and result.")] string? search = null,
        [Description("Optional status filter: running, done, failed, stopped or interrupted.")] string? status = null,
        [Description("How many tasks, newest first. Default 10, at most 25.")] int? limit = null)
        => FleetReadCallAsync(FleetToolLimits.HistoryToolName, () => fleet.SearchAsync(
            userId, conversationId, search, status, FleetToolLimits.ClampHistory(limit ?? 0)));

    private Task<string> ReadFleetTaskEventsAsync(
        [Description("The fleet task id, from list_fleet_task_history or the fleet page.")] string taskId,
        [Description("Optional comma-separated event types to keep, e.g. 'agent.text,verdict'.")] string? types = null,
        [Description("Only events with a seq above this. Default 0; use the seq the previous page named.")] long? afterSeq = null,
        [Description("Events per page. Default 20, at most 40.")] int? limit = null)
        => FleetTaskReadAsync(FleetToolLimits.EventsToolName, taskId, id => fleet.ReadEventsAsync(
            userId, id, types, afterSeq ?? 0,
            FleetAnalyzerLimits.Clamp(limit, FleetToolLimits.DefaultChatEventLimit, FleetToolLimits.MaxChatEventLimit)));

    private Task<string> ReadFleetTaskFilesAsync(
        [Description("The fleet task id, from list_fleet_task_history or the fleet page.")] string taskId,
        [Description("A workspace file path to read. Leave empty to list the files.")] string? path = null)
        => FleetTaskReadAsync(FleetToolLimits.FilesToolName, taskId, id => fleet.ReadWorkspaceAsync(userId, id, path));

    private Task<string> ReadFleetTaskCanvasAsync(
        [Description("The fleet task id, from list_fleet_task_history or the fleet page.")] string taskId,
        [Description("A canvas page name to read. Leave empty to list the pages.")] string? page = null)
        => FleetTaskReadAsync(FleetToolLimits.CanvasToolName, taskId, id => fleet.ReadCanvasAsync(userId, id, page));

    private Task<string> FleetTaskReadAsync(string tool, string taskId, Func<string, Task<string>> call)
        => string.IsNullOrWhiteSpace(taskId)
            ? Task.FromResult("Pass the fleet task id.")
            : FleetReadCallAsync(tool, () => call(taskId.Trim()));

    // A tool must never brick the turn (the ReadDocumentAsync shape): any failure is text for the model.
    private async Task<string> FleetReadCallAsync(string tool, Func<Task<string>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Agent grain {GrainKey} failed in fleet tool {Tool}", grainKey, tool);
            return $"{tool} failed: {ex.Message}";
        }
    }

    private static string FormatFleetTask(FleetTaskRecord record)
    {
        var text = new StringBuilder()
            .Append($"Fleet task {record.Id}: {record.Status}. Tokens: {record.Tokens.ToString("N0", CultureInfo.InvariantCulture)}. Agents: {record.Agents}. ")
            .Append($"Page: {FleetToolLimits.TaskLink(record.Id)}\n")
            .Append($"Task: {FleetToolLimits.Cut(record.Request, record.Id)}\n");
        // The reason and the result are fleet output: both go inside the data frame, never raw.
        if (record.Reason is { Length: > 0 } reason)
        {
            text.Append("Reason:\n").Append(FleetToolLimits.WrapAsData(reason, record.Id)).Append('\n');
        }

        if (record.Result is { } result)
        {
            text.Append("Result:\n").Append(FleetToolLimits.WrapAsData(result, record.Id));
        }

        return text.ToString();
    }
}
