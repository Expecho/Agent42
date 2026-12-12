using System.ComponentModel;
using System.Globalization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Agent42.Agents;

/// <summary>
/// The chat's background-run tool (ADR 0165): <c>run_in_background</c> detaches one prompt to run in its own chat. The run is driven
/// in-process in the Backend, reached through the <see cref="IBackgroundRunLauncher"/> port; its result comes back through
/// <c>AgentGrain.ReceiveBackgroundResultAsync</c> as a background turn. The return value is a short confirmation with the run id, never content
/// (a tool result is persisted, ADR 0004).
///
/// <para>The refusals are read from the run's <see cref="TurnContext"/> (ADR 0106), never from a field: an incognito turn (the run is a
/// persisted chat), a background run or result turn (the loop guard), and a second start in one turn.</para>
///
/// <para>Built per grain activation with <c>new</c> (the <see cref="FleetTools"/> shape). <paramref name="modelId"/> is a delegate because the
/// grain's model can change after activation.</para>
/// </summary>
public sealed class BackgroundRunTools(
    IBackgroundRunLauncher launcher, ILogger logger, string grainKey, string userId, string conversationId, Func<string> modelId)
{
    public AITool[] Functions() =>
    [
        AIFunctionFactory.Create(RunInBackgroundAsync, name: BackgroundRunToolLimits.StartToolName, description: BackgroundRunToolLimits.StartDescription),
    ];

    private async Task<string> RunInBackgroundAsync(
        [Description("The whole job, with everything it needs: it runs as a fresh chat and can't see this conversation.")] string task)
    {
        if (string.IsNullOrWhiteSpace(task))
        {
            return "Describe the job in 'task'.";
        }

        if (task.Length > BackgroundRunToolLimits.MaxTaskChars)
        {
            return $"The task is too long; keep it under {BackgroundRunToolLimits.MaxTaskChars.ToString("N0", CultureInfo.InvariantCulture)} characters.";
        }

        if (StartRefusal() is { } refusal)
        {
            return refusal;
        }

        try
        {
            var current = modelId();
            var result = await launcher.StartAsync(userId, conversationId, task.Trim(), string.IsNullOrEmpty(current) ? null : current);
            if (result.RunId is null)
            {
                return $"The background run did not start: {result.Error ?? "no reason was given"}";
            }

            TurnContext.CurrentOrClosed.RecordBackgroundStart();
            return $"Started background run {result.RunId}. It runs as its own chat, without asking anything. You'll get the result in this "
                + "conversation when it finishes; don't poll for it. Tell the user it started.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A tool must never brick the turn (the FleetTools shape).
            logger.LogError(ex, "Agent grain {GrainKey} failed to start a background run", grainKey);
            return $"I could not start the background run: {ex.Message}";
        }
    }

    // In order: incognito, the loop guard, then the per-turn cap. Outside a run the context is Closed (ephemeral), so the tool fails closed.
    public static string? StartRefusal()
    {
        var context = TurnContext.CurrentOrClosed;
        if (context.Ephemeral)
        {
            return "Background runs can't be started in an incognito chat: the run is a saved chat. Ask the user to start it from a normal chat.";
        }

        if (context.BackgroundRun || context.BackgroundResultTurn)
        {
            return "This turn is itself a background run or delivers one's result, so it can't start another. "
                + "Do the job here, or report the result to the user.";
        }

        return context.BackgroundStarts >= BackgroundRunToolLimits.MaxStartsPerTurn
            ? $"You already started {BackgroundRunToolLimits.MaxStartsPerTurn} background run this turn, the limit. Tell the user."
            : null;
    }
}
