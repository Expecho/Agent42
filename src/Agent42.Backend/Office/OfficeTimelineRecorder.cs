using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// Turns what an avatar shows into timeline entries (ADR 0184) and writes them in batches. In-process and best effort (rule 12):
/// a full buffer drops entries and a failed write loses that batch, so it never slows or fails a producer.
/// </summary>
public sealed class OfficeTimelineRecorder(
    IGrainFactory grains,
    ILogger<OfficeTimelineRecorder> logger,
    TimeProvider time,
    TimeSpan? flushEvery = null) : BackgroundService, IHostedLifecycleService
{
    /// <summary>The most entries waiting for a flush, across all users.</summary>
    public const int MaxPending = 2000;

    private readonly TimeSpan _flushEvery = flushEvery ?? TimeSpan.FromSeconds(15);
    private readonly Lock _gate = new();
    private Dictionary<string, List<OfficeTimelineEntry>> _pending = new(StringComparer.Ordinal);
    private int _count;

    /// <summary>The entry a change of what an avatar shows stands for, or null. A state that merely expires is not a change.</summary>
    public static string? EventFor(OfficeSignal? before, OfficeSignal after)
    {
        var was = before?.State;
        if (after.AvatarKind == OfficeAvatarKinds.Room || was == after.State)
        {
            return null;
        }

        if (after.State == OfficeStates.Waiting)
        {
            return OfficeTimelineEvents.Waiting;
        }

        // A canvas write has no end, so only its questions are moments.
        return after.AvatarKind is OfficeAvatarKinds.Canvas or OfficeAvatarKinds.CanvasActor ? null : ProgressEvent(was, after.State);
    }

    /// <summary>Records the change, when it is one worth keeping.</summary>
    public void Observe(string userId, OfficeSignal? before, OfficeSignal after)
    {
        if (EventFor(before, after) is not { } what)
        {
            return;
        }

        var entry = new OfficeTimelineEntry(time.GetUtcNow(), after.AvatarId, after.AvatarKind, after.Name, what, after.Client, after.Label, after.Ref);
        lock (_gate)
        {
            if (_count >= MaxPending)
            {
                return;
            }

            if (!_pending.TryGetValue(userId, out var list))
            {
                _pending[userId] = list = [];
            }

            list.Add(entry);
            _count++;
        }
    }

    /// <summary>Drops what is still waiting for a user who just cleared their timeline.</summary>
    public void Discard(string userId)
    {
        lock (_gate)
        {
            if (_pending.Remove(userId, out var list))
            {
                _count -= list.Count;
            }
        }
    }

    /// <summary>Writes everything waiting, one grain call per user.</summary>
    public async Task FlushAsync()
    {
        Dictionary<string, List<OfficeTimelineEntry>> batch;
        lock (_gate)
        {
            (batch, _pending, _count) = (_pending, new(StringComparer.Ordinal), 0);
        }

        foreach (var (userId, entries) in batch)
        {
            try
            {
                await grains.GetGrain<IOfficeTimelineGrain>(userId).AppendAsync(entries);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Office timeline write failed; {Count} entries lost.", entries.Count);
            }
        }
    }

    // StoppingAsync runs before any hosted service stops, so the silo can still take the last batch.
    public Task StoppingAsync(CancellationToken cancellationToken) => FlushAsync();

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_flushEvery);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await FlushAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down: StoppingAsync has already written the rest.
        }
    }

    // Waiting counts as neither busy nor at rest: an answered question is not a new start.
    private static string? ProgressEvent(string? was, string now)
    {
        if (now == OfficeStates.Alert)
        {
            return OfficeTimelineEvents.Failed;
        }

        if (IsBusy(now))
        {
            return IsBusy(was) || was == OfficeStates.Waiting ? null : OfficeTimelineEvents.Started;
        }

        return IsBusy(was) || was == OfficeStates.Waiting ? OfficeTimelineEvents.Finished : null;
    }

    private static bool IsBusy(string? state)
        => state is OfficeStates.Working or OfficeStates.Thinking or OfficeStates.Reviewing or OfficeStates.Away;
}
