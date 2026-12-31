using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// Single-agent background runs (ADR 0165): detaches ONE prompt to run as an ordinary chat turn in a NEW conversation, pumped by the
/// resumable-turn runner (ADR 0153) so it is stoppable, observable and rejoinable like any chat, and posts only its result back to the
/// originating chat with one constant-text push. Registered as the grain's <see cref="IBackgroundRunLauncher"/> port.
///
/// <para><b>Rule 12 (per replica) is extended here</b>: the registry of running runs, the per-user and global counters and the duration
/// watchdog are in-process. A crash is covered by the run conversation's <c>__bgrun</c> reminder, which calls
/// <see cref="ReconcileAsync"/> and decides from the DURABLE turn state, never from this registry.</para>
///
/// <para><b>Finalisation is idempotent and has one owner per outcome</b>: the runner's completion callback (normal end, user stop,
/// watchdog stop, failure and a graceful host stop, which it reports as interrupted before it counts the turn finished, so a shutdown waits
/// for it), or the reminder backstop. Whichever gets there first moves the run's own record from running to terminal; the one call
/// that does so delivers the result, so the origin is told exactly once.</para>
/// </summary>
public sealed partial class BackgroundRunService(
    ChatTurnRunner runner, IGrainFactory grains, IUserModelCatalogProvider catalogs, IPushNotificationSender push,
    BackgroundRunOptions options, TimeProvider time, ILogger<BackgroundRunService> logger, IOfficeActivity? office = null,
    InFlightMarkers? markers = null, IReplicaIdentity? replica = null, ILogbookWriter? logbook = null) : IBackgroundRunLauncher, IInFlightFinalizer
{
    public const string PushTitle = "Agent 42";
    public const string DonePushText = "Background run finished";
    public const string NotFinishedPushText = "Background run stopped before it finished";
    public const string RedrivePushText = "Background run restarted after an interruption";

    private const int MaxTitleChars = 80;
    private const int PartialChars = 4_000;

    private readonly object _gate = new();
    private readonly Dictionary<string, RunHandle> _running = new(StringComparer.Ordinal);

    /// <summary>Runs this process is driving right now (tests and caps).</summary>
    public int RunningRuns
    {
        get
        {
            lock (_gate)
            {
                return _running.Count;
            }
        }
    }

    public async Task<BackgroundRunLaunchResult> StartAsync(
        string userId, string originConversationId, string task, string? model, CancellationToken cancellationToken = default)
    {
        if (!options.Enabled || !runner.Enabled)
        {
            return new BackgroundRunLaunchResult(null, "Background runs are switched off here.", BackgroundRunRefusal.Disabled);
        }

        if (await OriginRefusalAsync(userId, originConversationId) is { } refusal)
        {
            return new BackgroundRunLaunchResult(null, refusal, BackgroundRunRefusal.NotAllowed);
        }

        var handle = new RunHandle(userId, Guid.NewGuid().ToString("N"));
        var (capRefusal, kind) = await TryReserveAsync(handle);
        if (capRefusal is not null)
        {
            return new BackgroundRunLaunchResult(null, capRefusal, kind);
        }

        try
        {
            var usableModel = await UsableModelAsync(userId, model, cancellationToken);
            await BeginAsync(handle, originConversationId, task, usableModel, cancellationToken);
            return new BackgroundRunLaunchResult(handle.RunId, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Nothing was started, or it could not be recorded: release the slot and tell the model, never throw into its turn.
            await ReleaseAsync(handle);
            logger.LogError(ex, "Background run {RunId} could not start", handle.RunId);
            // The record may already exist: end it quietly (no origin notice, no push) so the reminder backstop never reports a run the model was told never started.
            await TryAsync(async () => await grains.GetGrain<IAgentGrain>($"{handle.UserId}/{handle.RunId}").FinishBackgroundRunAsync(BackgroundRunStatus.Failed, "it could not be started", time.GetUtcNow()), handle.RunId, "close its record");
            return new BackgroundRunLaunchResult(null, "the run could not be started.");
        }
    }

    // A Copilot chat is refused (ADR 0165): its shell and file tools are auto-approved, which an unattended run must not inherit.
    private async Task<string?> OriginRefusalAsync(string userId, string originConversationId)
    {
        if (string.IsNullOrEmpty(originConversationId))
        {
            return null;
        }

        var binding = await grains.GetGrain<IAgentGrain>($"{userId}/{originConversationId}").GetAgentBindingAsync();
        return AgentKinds.IsCopilot(binding?.Kind)
            ? "Background runs aren't available from a Copilot chat or agent."
            : null;
    }

    // The caps hold across replicas (ADR 0177): the process-local reservation first, then a lease for the user and one of N slot leases in the
    // cluster. Taken BEFORE anything is started. A run's leases are held by its run id, so a re-drive of a dead replica's run re-takes its own.
    private async Task<(string? Text, BackgroundRunRefusal Kind)> TryReserveAsync(RunHandle handle)
    {
        var local = TryReserve(handle);
        if (local.Text is not null)
        {
            return local;
        }

        var cluster = await TryReserveClusterAsync(handle);
        if (cluster.Text is not null)
        {
            lock (_gate)
            {
                _running.Remove(handle.RunId);
            }
        }

        return cluster;
    }

    private IClusterLeaseGrain UserLease(string userId) => grains.GetGrain<IClusterLeaseGrain>("bgrun-user:" + userId);

    private IClusterLeaseGrain SlotLease(int slot) => grains.GetGrain<IClusterLeaseGrain>("bgrun-slot:" + slot);

    // Long enough for the run and the backstop that settles it; a replica that dies holding it frees the slot when it expires.
    private TimeSpan LeaseTtl => options.Deadline + TimeSpan.FromMinutes(2);

    private async Task<(string? Text, BackgroundRunRefusal Kind)> TryReserveClusterAsync(RunHandle handle)
    {
        if (!await UserLease(handle.UserId).TryAcquireAsync(handle.RunId, LeaseTtl))
        {
            return ("You already have a background run going. Wait for it to finish, or stop it, first.", BackgroundRunRefusal.UserBusy);
        }

        // A re-drive: the first attempt's replica is gone and its slot lease is still held under this run id. Free it, so the run does not
        // occupy two slots until the old one expires.
        for (var slot = 0; handle.AttemptsUsed > 0 && slot < options.MaxConcurrentRuns; slot++)
        {
            await SlotLease(slot).ReleaseAsync(handle.RunId);
        }

        for (var slot = 0; slot < options.MaxConcurrentRuns; slot++)
        {
            if (await SlotLease(slot).TryAcquireAsync(handle.RunId, LeaseTtl))
            {
                handle.Slot = slot;
                return (null, BackgroundRunRefusal.Failed);
            }
        }

        await UserLease(handle.UserId).ReleaseAsync(handle.RunId);
        return ("Too many background runs are going right now. Try again in a few minutes.", BackgroundRunRefusal.AtCapacity);
    }

    private async Task ReleaseLeasesAsync(RunHandle handle)
    {
        try
        {
            await UserLease(handle.UserId).ReleaseAsync(handle.RunId);
            if (handle.Slot >= 0)
            {
                await SlotLease(handle.Slot).ReleaseAsync(handle.RunId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Background run {RunId}: its cluster leases could not be released; they expire by themselves", handle.RunId);
        }
    }

    // One running run per user, and a small global cap. Reserved under the lock BEFORE anything is started, so two starts cannot both pass.
    private (string? Text, BackgroundRunRefusal Kind) TryReserve(RunHandle handle)
    {
        lock (_gate)
        {
            if (_running.Values.Any(r => r.UserId == handle.UserId))
            {
                return ("You already have a background run going. Wait for it to finish, or stop it, first.", BackgroundRunRefusal.UserBusy);
            }

            if (_running.Count >= options.MaxConcurrentRuns)
            {
                return ("Too many background runs are going right now. Try again in a few minutes.", BackgroundRunRefusal.AtCapacity);
            }

            _running[handle.RunId] = handle;
            return (null, BackgroundRunRefusal.Failed);
        }
    }

    // The run leaves the process registry only AFTER its cluster leases are released, so "no run here" also means "its slots are free": a
    // start right after the last run ends is not refused by a lease that was still being given back.
    private async Task ReleaseAsync(RunHandle handle)
    {
        await ReleaseLeasesAsync(handle);
        lock (_gate)
        {
            _running.Remove(handle.RunId);
        }

        handle.Dispose();
    }

    // The origin's model when the user's catalog still has it and it can run in an ordinary chat (not a Copilot-only model), else none, so
    // the new chat binds the user's default as a new chat does.
    private async Task<string?> UsableModelAsync(string userId, string? model, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(model))
        {
            return null;
        }

        var catalog = await (await catalogs.GetForUserAsync(userId, cancellationToken)).GetAsync(cancellationToken);
        return catalog.Models.Any(m => m.Id.Equals(model, StringComparison.Ordinal) && m is { SupportsTools: true, CopilotOnly: false })
            ? model
            : null;
    }

    private async Task BeginAsync(RunHandle handle, string originConversationId, string task, string? model, CancellationToken cancellationToken)
    {
        var started = time.GetUtcNow();
        var key = $"{handle.UserId}/{handle.RunId}";
        var child = grains.GetGrain<IAgentGrain>(key);
        var title = task.Length <= MaxTitleChars ? task : task[..MaxTitleChars];

        // Listed like any chat, so the user can find it, open it, stop it. The index touch is the sidebar row.
        await grains.GetGrain<IConversationIndexGrain>(handle.UserId).TouchAsync(handle.RunId, "Background: " + title);
        await child.StartBackgroundRunAsync(new BackgroundRunRecord
        {
            RunId = handle.RunId,
            OriginConversationId = originConversationId,
            StartedUtc = started,
            DeadlineUtc = started + options.Deadline,
        });
        await UpsertIndexAsync(handle.UserId, new BackgroundRunIndexEntry
        {
            RunId = handle.RunId,
            OriginConversationId = originConversationId,
            Title = title,
            StartedUtc = started,
        });

        handle.StartWatchdog(options.MaxDuration, time, () => StopOnDeadlineAsync(handle, child));
        ReportOffice(handle.UserId, handle.RunId, OfficeStates.Away, OfficeStations.Door, "Background run");
        await TryAsync(() => markers?.PutAsync(MarkerOf(handle.UserId, handle.RunId), CancellationToken.None) ?? Task.CompletedTask, handle.RunId, "write its in-flight marker");
        await runner.StartAsync(
            handle.UserId, handle.RunId, ephemeral: false,
            child.ChatAsync(task, model, ephemeral: false, interactive: false, backgroundRunMaxToolIterations: options.MaxToolIterations),
            end => OnCompletedAsync(handle, end), OfficeTurnTag.Background(handle.RunId), prompt: task);
    }

    private async Task StopOnDeadlineAsync(RunHandle handle, IAgentGrain child)
    {
        handle.TimedOut = true;
        try
        {
            // The same stop the button uses (the run publishes the stop handle, ADR 0165).
            await child.StopAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Background run {RunId} could not be stopped at its deadline", handle.RunId);
        }
    }

    // The runner's completion callback: maps how the turn ended to a run status and finalises. A graceful host stop arrives here as
    // Interrupted, before the runner counts the turn finished.
    private async Task OnCompletedAsync(RunHandle handle, PumpedTurnEnd end)
    {
        try
        {
            var (status, reason) = Classify(end, handle.TimedOut);
            if (status == BackgroundRunStatus.Interrupted && WillBeRedriven(handle))
            {
                return; // left running on purpose (ADR 0175): the janitor re-drives it from a live replica, or finalises it if that is not safe
            }

            await FinalizeAsync(handle.UserId, handle.RunId, status, reason, CancellationToken.None);
        }
        finally
        {
            await ReleaseAsync(handle);
        }
    }

    private static (string Status, string? Reason) Classify(PumpedTurnEnd end, bool timedOut) => end switch
    {
        { Status: ChatTurnStatus.Interrupted } => (BackgroundRunStatus.Interrupted, "the server restarted while it ran"),
        { Status: ChatTurnStatus.Failed } => (BackgroundRunStatus.Failed, "the model call failed"),
        { Stopped: true } when timedOut => (BackgroundRunStatus.Stopped, "it reached its time limit"),
        { Stopped: true } => (BackgroundRunStatus.Stopped, "it was stopped"),
        _ => (BackgroundRunStatus.Completed, null),
    };

    /// <summary>
    /// Moves the run to a terminal status and tells the origin, once. The record's own idempotent transition is the gate: a second caller (the
    /// callback and the backstop can race) gets null back and does nothing. Each side effect is best-effort and independent, so a failed
    /// push never loses the result and a shutting-down silo never throws.
    /// </summary>
    public async Task FinalizeAsync(string userId, string runId, string status, string? reason, CancellationToken cancellationToken)
    {
        var child = grains.GetGrain<IAgentGrain>($"{userId}/{runId}");
        BackgroundRunRecord? run;
        try
        {
            run = await child.FinishBackgroundRunAsync(status, reason, time.GetUtcNow());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The record could not be written (a silo going down): the reminder backstop finalises it later.
            logger.LogWarning(ex, "Background run {RunId} could not be finalised now", runId);
            return;
        }

        if (run is null)
        {
            return;
        }

        await TryAsync(() => markers?.RemoveAsync(MarkerOf(userId, runId), CancellationToken.None) ?? Task.CompletedTask, runId, "remove its in-flight marker");
        ReportOfficeFinish(userId, runId, status);
        var lastText = await LastAssistantTextAsync(child, runId);
        await TryAsync(() => LogRunAsync(userId, run, lastText), runId, "write its logbook entry");
        await TryAsync(() => UpsertIndexAsync(userId, IndexRow(run)), runId, "update its index row");
        await DeliverAsync(userId, run, lastText);
        await TryAsync(() => push.SendAsync(
            userId, new PushMessage(PushTitle, status == BackgroundRunStatus.Completed ? DonePushText : NotFinishedPushText, runId), cancellationToken: cancellationToken),
            runId, "send its push");
    }

    private static BackgroundRunIndexEntry IndexRow(BackgroundRunRecord run) => new()
    {
        RunId = run.RunId,
        OriginConversationId = run.OriginConversationId,
        Status = run.Status,
        StartedUtc = run.StartedUtc,
        FinishedUtc = run.FinishedUtc,
        Title = "",
    };

    // The index row keeps its title: read it back so a finalise never blanks it.
    private async Task UpsertIndexAsync(string userId, BackgroundRunIndexEntry entry)
    {
        var registry = grains.GetGrain<IBackgroundRunRegistryGrain>(userId);
        if (entry.Title.Length == 0 && (await registry.ListAsync()).FirstOrDefault(r => r.RunId == entry.RunId) is { } existing)
        {
            entry.Title = existing.Title;
        }

        await registry.UpsertAsync(entry);
    }

    private async Task DeliverAsync(string userId, BackgroundRunRecord run, string? lastText)
    {
        if (string.IsNullOrEmpty(run.OriginConversationId))
        {
            return;
        }

        var message = run.Status == BackgroundRunStatus.Completed
            ? BackgroundRunToolLimits.FrameResult(run.RunId, run.Status, lastText ?? "The run finished without a reply.")
            : BackgroundRunToolLimits.FrameResult(run.RunId, run.Status, NotFinishedText(run, lastText));
        await TryAsync(
            () => grains.GetGrain<IAgentGrain>($"{userId}/{run.OriginConversationId}").ReceiveBackgroundResultAsync(run.RunId, message),
            run.RunId, "deliver its result");
    }

    private static string NotFinishedText(BackgroundRunRecord run, string? partial)
        => $"The run did not finish: {run.Reason ?? "no reason was given"}."
            + (string.IsNullOrWhiteSpace(partial) ? "" : "\nWhat it had written so far:\n" + (partial.Length <= PartialChars ? partial : partial[..PartialChars]));

    private async Task<string?> LastAssistantTextAsync(IAgentGrain child, string runId)
    {
        try
        {
            return (await child.GetHistoryAsync()).LastOrDefault(t => t.Role == "assistant")?.Text;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Background run {RunId}: its reply could not be read", runId);
            return null;
        }
    }

    private async Task TryAsync(Func<Task> step, string runId, string what)
    {
        try
        {
            await step();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Background run {RunId}: could not {Step}", runId, what);
        }
    }

    public async Task ReconcileAsync(string userId, string runId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_running.ContainsKey(runId))
            {
                return; // driven by this process: its completion callback finalises it
            }
        }

        var child = grains.GetGrain<IAgentGrain>($"{userId}/{runId}");
        if (await child.GetBackgroundRunAsync() is not { Status: BackgroundRunStatus.Running } run)
        {
            return;
        }

        // The DURABLE state, never the registry above: on the other replica during a rollover this process holds nothing, yet the run is live.
        // StatusOf already reports a heartbeat older than ChatTurnOptions.StaleAfter as interrupted.
        var active = await runner.GetActiveAsync(userId, runId, ephemeral: false, cancellationToken);
        if (active is { Status: ChatTurnStatus.Running })
        {
            return;
        }

        if (active is { Status: ChatTurnStatus.Interrupted }
            && await TryRedriveAsync(userId, run, active.TurnId, cancellationToken) is not RedriveResult.NotEligible)
        {
            return; // started, or deferred (a slot or a claim was taken by someone else): the run stays running and the next pass looks again
        }

        var (status, reason) = active?.Status switch
        {
            ChatTurnStatus.Completed => (BackgroundRunStatus.Completed, (string?)null),
            ChatTurnStatus.Failed => (BackgroundRunStatus.Failed, "the model call failed"),
            _ => (BackgroundRunStatus.Interrupted, "the server restarted while it ran"),
        };
        await FinalizeAsync(userId, runId, status, reason, cancellationToken);
    }

    private sealed class RunHandle(string userId, string runId) : IDisposable
    {
        private readonly CancellationTokenSource _watchdog = new();

        public string UserId { get; } = userId;

        public string RunId { get; } = runId;

        public volatile bool TimedOut;

        /// <summary>How many automatic re-drives this run had when this handle started (ADR 0175): 0 for the first go. Compared with <c>MaxRedrives</c> to decide whether a graceful stop leaves it for a re-drive.</summary>
        public int AttemptsUsed { get; init; }

        /// <summary>The cluster slot lease this run holds (ADR 0177), or -1 before one is taken.</summary>
        public int Slot { get; set; } = -1;

        public void StartWatchdog(TimeSpan after, TimeProvider time, Func<Task> onDeadline)
        {
            // The token is read NOW: once the run ends the source is disposed, and reading it then would throw.
            var token = _watchdog.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(after, time, token);
                    await onDeadline();
                }
                catch (OperationCanceledException)
                {
                    // The run ended first.
                }
            }, token);
        }

        public void Dispose()
        {
            _watchdog.Cancel();
            _watchdog.Dispose();
        }
    }
}
