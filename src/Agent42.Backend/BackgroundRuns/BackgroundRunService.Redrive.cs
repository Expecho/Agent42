using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// The automatic re-drive of an interrupted background run (ADR 0175, amending ADR 0165), kept apart from the run's start and finish. The janitor
/// (via <see cref="IInFlightFinalizer"/>) and the <c>__bgrun</c> backstop both land in <see cref="ReconcileAsync"/>, which re-drives at most
/// <see cref="BackgroundRunOptions.MaxRedrives"/> times and only when the interrupted turn's log shows read-only tools alone.
/// </summary>
public sealed partial class BackgroundRunService
{
    string IInFlightFinalizer.Kind => InFlightKinds.BackgroundRun;

    /// <summary>The janitor's call: reconcile, then report whether the run is still running (the marker stays) or settled (it goes).</summary>
    async Task<InFlightOutcome> IInFlightFinalizer.FinalizeAsync(InFlightMarker marker, IReadOnlySet<string> deadReplicas, CancellationToken cancellationToken)
    {
        await ReconcileAsync(marker.UserId, marker.Id, cancellationToken);
        return await grains.GetGrain<IAgentGrain>($"{marker.UserId}/{marker.Id}").GetBackgroundRunAsync() is { Status: BackgroundRunStatus.Running }
            ? InFlightOutcome.Live
            : InFlightOutcome.Settled;
    }

    private InFlightMarker MarkerOf(string userId, string runId)
        => new(InFlightKinds.BackgroundRun, userId, runId, runId, replica?.ReplicaId ?? "local", time.GetUtcNow());

    // A graceful stop leaves the run running when a live replica can still re-drive it: there is a marker store to find it by, re-driving is on, and this was
    // the run's first go. Without a marker store nothing would ever look at it again, so it ends Interrupted at once, as before.
    private bool WillBeRedriven(RunHandle handle) => markers is not null && handle.AttemptsUsed < options.MaxRedrives;

    private enum RedriveResult
    {
        /// <summary>The run should end Interrupted: re-driving is off or used up, or the log is not safe to repeat.</summary>
        NotEligible,

        /// <summary>A new turn is running.</summary>
        Started,

        /// <summary>Eligible, but not now: the user's slot is taken, or another caller won the claim. The run stays running and the janitor looks again.</summary>
        Deferred,
    }

    private async Task<RedriveResult> TryRedriveAsync(string userId, BackgroundRunRecord run, string turnId, CancellationToken cancellationToken)
    {
        if (options.MaxRedrives <= run.Attempts
            || await runner.ContinuationAsync(userId, run.RunId, turnId, ephemeral: false, cancellationToken) is not { Outcome: ContinueOutcome.Ok } seed
            || !ChatTurnContinuation.RedriveSafe(seed.Log))
        {
            return RedriveResult.NotEligible;
        }

        // The user's slot, taken before the claim so a refusal does not spend the attempt.
        var handle = new RunHandle(userId, run.RunId) { AttemptsUsed = run.Attempts + 1 };
        if ((await TryReserveAsync(handle)).Text is not null)
        {
            handle.Dispose();
            return RedriveResult.Deferred;
        }

        try
        {
            var child = grains.GetGrain<IAgentGrain>($"{userId}/{run.RunId}");
            if (!await child.TryClaimBackgroundRedriveAsync(options.MaxRedrives))
            {
                await ReleaseAsync(handle);
                return RedriveResult.Deferred;
            }

            handle.StartWatchdog(options.MaxDuration, time, () => StopOnDeadlineAsync(handle, child));
            await runner.StartAsync(
                userId, run.RunId, ephemeral: false,
                child.ChatAsync(seed.Message!, null, ephemeral: false, interactive: false, backgroundRunMaxToolIterations: options.MaxToolIterations),
                end => OnCompletedAsync(handle, end), OfficeTurnTag.Background(run.RunId), prompt: seed.OriginalPrompt);

            // A marker of THIS replica for the re-driven attempt, so recovery does not depend on the first attempt's marker surviving.
            await TryAsync(() => markers?.PutAsync(MarkerOf(userId, run.RunId), CancellationToken.None) ?? Task.CompletedTask, run.RunId, "write its in-flight marker");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Background run {RunId} could not be re-driven", run.RunId);
            await ReleaseAsync(handle);
            return RedriveResult.NotEligible;
        }

        await TryAsync(() => push.SendAsync(userId, new PushMessage(PushTitle, RedrivePushText, run.RunId), cancellationToken: cancellationToken), run.RunId, "send its re-drive push");
        return RedriveResult.Started;
    }
}