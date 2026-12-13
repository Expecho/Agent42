using System.Collections.Concurrent;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// <see cref="ICanvasSweeper"/> over <see cref="CanvasService"/> (ADR 0166 amendment, plan 3 item B). The reminder tick asks, this
/// runs the sweep on its own task so the index grain's mailbox is free when the sweep calls back into it. At most one sweep runs per
/// user: a tick that lands while the previous one still runs is dropped (in-process, single replica, rule 12). Never runs a model.
/// </summary>
public sealed class CanvasSweeper(CanvasService service, ILogger<CanvasSweeper> logger) : ICanvasSweeper
{
    private readonly ConcurrentDictionary<string, Task> _running = new(StringComparer.Ordinal);

    public void StartSweep(string userId)
    {
        var started = new TaskCompletionSource();
        if (!_running.TryAdd(userId, started.Task))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var deleted = await service.SweepIdleAsync(userId);
                if (deleted > 0)
                {
                    logger.LogInformation("The canvas retention sweep removed {Count} canvas(es) for a user.", deleted);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The canvas retention sweep failed.");
            }
            finally
            {
                _running.TryRemove(userId, out _);
                started.SetResult();
            }
        });
    }

    /// <summary>The user's sweep in flight, or a completed task. For tests that need to wait for a tick-started sweep.</summary>
    public Task WhenIdleAsync(string userId) => _running.TryGetValue(userId, out var task) ? task : Task.CompletedTask;
}
