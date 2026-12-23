using Microsoft.Extensions.Logging;

namespace Agent42.Agents;

/// <summary>
/// The grain side of a single-agent background run (ADR 0165): the run's own state (<c>BackgroundRun</c>) and the delivery of its
/// result into the origin chat. The run itself is an ordinary <c>ChatAsync</c> turn started by the Backend's service.
/// </summary>
public sealed partial class AgentGrain
{
    public async Task StartBackgroundRunAsync(BackgroundRunRecord record)
    {
        // Write-once: a retried start can never reset a run that has already finished.
        if (_state.State.BackgroundRun is not null)
        {
            return;
        }

        _state.State.BackgroundRun = new BackgroundRunRecord
        {
            RunId = record.RunId,
            OriginConversationId = record.OriginConversationId,
            StartedUtc = record.StartedUtc,
            Status = BackgroundRunStatus.Running,
            DeadlineUtc = record.DeadlineUtc,
        };
        await _state.WriteStateAsync(CancellationToken.None);

        // The crash backstop (ADR 0165): first due at the deadline. A reminder cannot be due sooner than a minute.
        var due = (record.DeadlineUtc ?? record.StartedUtc) - _timeProvider.GetUtcNow();
        await this.RegisterOrUpdateReminder(
            BackgroundRunLimits.ReminderName, due < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : due, BackgroundRunLimits.TickPeriod, CancellationToken.None);
    }

    /// <summary>
    /// One tick of the crash backstop. Dispatched from <c>ReceiveReminder</c> before usage is published and before the clock gate: it
    /// runs no model. A run that is no longer running ends the reminder; a running one is reconciled by the Backend against the durable
    /// turn state, and the reminder stays until the run is terminal.
    /// </summary>
    private async Task BackgroundRunTickAsync()
    {
        var run = _state.State.BackgroundRun;
        if (run is not { Status: BackgroundRunStatus.Running })
        {
            if (await this.GetReminder(BackgroundRunLimits.ReminderName, CancellationToken.None) is { } reminder)
            {
                await this.UnregisterReminder(reminder, CancellationToken.None);
            }

            return;
        }

        try
        {
            await _backgroundRunLauncher.ReconcileAsync(_userId, run.RunId, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best-effort: the next tick tries again.
            _logger.LogWarning(ex, "Agent grain {GrainKey} could not reconcile background run {RunId}", this.GetPrimaryKeyString(), run.RunId);
        }
    }

    public Task<BackgroundRunRecord?> GetBackgroundRunAsync() => Task.FromResult(_state.State.BackgroundRun);

    public async Task<BackgroundRunRecord?> FinishBackgroundRunAsync(string status, string? reason, DateTimeOffset finishedUtc)
    {
        // Idempotent: only the call that moves a RUNNING run to a terminal status gets the record back, so the caller
        // that delivers the result to the origin does it exactly once, whichever of the completion callback, the
        // watchdog and the reminder backstop gets here first.
        if (_state.State.BackgroundRun is not { Status: BackgroundRunStatus.Running } run || !BackgroundRunStatus.IsTerminal(status))
        {
            return null;
        }

        run.Status = status;
        run.Reason = reason;
        run.FinishedUtc = finishedUtc;
        await _state.WriteStateAsync(CancellationToken.None);
        return run;
    }

    public async Task<bool> TryClaimBackgroundRedriveAsync(int maxAttempts)
    {
        if (_state.State.BackgroundRun is not { Status: BackgroundRunStatus.Running } run || run.Attempts >= maxAttempts)
        {
            return false;
        }

        run.Attempts++;
        await _state.WriteStateAsync(CancellationToken.None);
        return true;
    }

    public async Task ReceiveBackgroundResultAsync(string runId, string message)
    {
        // The origin was deleted while the run went: drop the result. Running the turn would write a new record and bring
        // the conversation back (the same rule as ReceiveFleetResultAsync).
        if (!_state.RecordExists)
        {
            _logger.LogInformation(
                "Agent grain {GrainKey} dropped the result of background run {RunId}: the conversation no longer exists",
                this.GetPrimaryKeyString(), runId);
            return;
        }

        // The loop guard (ADR 0165): this turn is marked, so run_in_background refuses in it; and its away-reply push is
        // suppressed, because the service sends the one push for the run.
        await RunBackgroundTurnAsync(message, attachments: null, TurnContext.ForBackgroundResult());
    }
}
