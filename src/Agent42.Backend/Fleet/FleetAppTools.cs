using System.ComponentModel;
using Agent42.Agents;
using Microsoft.Extensions.AI;

namespace Agent42.Backend;

/// <summary>
/// The user's approved apps for one fleet task (ADR 0182): call only, and only the <c>app:{name}</c> keys the task's
/// selection lists explicitly. The run budget lives on this instance, shared by every agent of the task.
/// </summary>
public sealed class FleetAppTools
{
    public const int MaxRunsPerTask = 20;

    private readonly IAppService _apps;
    private readonly string _userId;
    private readonly ILogger _logger;
    private int _runs;

    public FleetAppTools(
        IAppService apps, IEnumerable<UserApp> userApps, IReadOnlyCollection<string> selection, string userId, ILogger logger)
    {
        (_apps, _userId, _logger) = (apps, userId, logger);
        Tools = [.. userApps
            .Where(a => a.Approved is not null && selection.Contains(ToolCatalog.AppKey(a.Name)))
            .Select(a => Function(a.Name, a.Approved!))];
    }

    public IReadOnlyList<AIFunction> Tools { get; }

    private AIFunction Function(string name, AppVersion version)
    {
        var hash = version.Hash;
        async Task<string> RunAsync([Description("The app's input.")] string input, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _runs) > MaxRunsPerTask)
            {
                return $"This task has used its {MaxRunsPerTask} app runs.";
            }

            try
            {
                return AppToolLimits.Frame(name, await _apps.RunAsync(_userId, name, input ?? "", hash, cancellationToken));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Running the app {App} failed.", name);
                return $"I could not run the app '{name}'.";
            }
        }

        return AIFunctionFactory.Create(
            RunAsync, name: AppToolLimits.RunPrefix + name,
            description: $"Run the user's own approved app '{name}': {version.Description} Input: {version.InputSchema}");
    }
}
