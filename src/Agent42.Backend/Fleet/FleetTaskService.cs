using System.Collections.Concurrent;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>What the page asks for when it starts a task: with attached files, and the task whose files a Run again
/// copies into the new workspace (ADR 0101). <paramref name="OriginConversationId"/> is set only by a chat's
/// <c>start_fleet_task</c> (ADR 0115), never by the page. <paramref name="Clarify"/> asks the user questions about
/// the task before it is planned (ADR 0118); a task with an origin never does. <paramref name="SelfReview"/> lets the agent
/// that writes a team's result check it and fix gaps (ADR 0119); a task with an origin never does either.
/// <paramref name="RecoverOf"/> starts a new task from an unfinished one of the user's (ADR 0152): it takes that task's
/// request, model, token cap, tools and self-review, shares its workspace, and ignores the other task settings.</summary>
public sealed record FleetSubmit(
    string Task, string? FollowUpOf = null, string? Model = null, long? MaxTokens = null, IReadOnlyList<string>? EnabledTools = null,
    IReadOnlyList<FleetInputFile>? Files = null, string? CopyInputsOf = null, string? OriginConversationId = null, bool Clarify = false,
    bool SelfReview = false, string? RecoverOf = null);

/// <summary>How a stop, answer or delete went.</summary>
public enum FleetOutcome { Ok, NotFound, Conflict }

/// <summary>
/// Runs agent fleet tasks in-process (ADR 0097), NOT in a grain: each task runs on a background <see cref="Task"/>,
/// and its state, result and event log are persisted in <see cref="IFleetStore"/>. The registry of running tasks, their
/// open questions and their live subscribers is in-process, which is per replica and reached through the replica mailbox (CLAUDE.md rule 12, ADR 0176).
/// Each user runs at most one task, and <c>Fleet:MaxConcurrentTasks</c> caps all users together. A task stored as
/// running that is not in the registry (the app restarted) is rewritten as <c>interrupted</c> when it is read. On
/// shutdown the running tasks are cancelled and persisted as <c>interrupted</c>, best effort.
/// </summary>
public sealed partial class FleetTaskService(
    IFleetStore store,
    FleetOptions options,
    IUserChatClientFactoryProvider chatClients,
    IUserModelCatalogProvider catalogs,
    ILogger<FleetTaskService> logger,
    FleetToolCatalog? tools = null,
    FleetCopilotHost? copilot = null,
    TimeProvider? time = null,
    IDocumentIndex? documents = null,
    DocumentIngestionService? ingestion = null,
    IFleetCompletionNotifier? notifier = null,
    IPushNotificationSender? push = null,
    FleetLessonService? lessons = null,
    FleetSettingsService? settings = null,
    IOfficeActivity? office = null,
    IReplicaIdentity? replica = null,
    InFlightMarkers? markers = null,
    IGrainFactory? grains = null,
    ILogbookWriter? logbook = null) : IHostedService, IInFlightWork, IInFlightFinalizer, IReplicaWorkEndpoint
{
    /// <summary>The usage dashboard's application dimension for fleet tokens (ADR 0031).</summary>
    public const string ApplicationName = "Agent42 fleet";

    private readonly ConcurrentDictionary<string, RunningFleetTask> _running = new(StringComparer.Ordinal);
    private readonly Lock _submitGate = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly FleetTaskNotifier? _taskNotifier = push is null ? null : new FleetTaskNotifier(push, logger);
    private volatile bool _stopping;

    public FleetOptions Options => options;

    /// <summary>Whether Copilot fleet agents can run here: the kill switch is on and the runtime is installed.</summary>
    public bool CopilotAvailable => copilot?.Available == true;

    /// <summary>Starts a task. Returns its id, or why it can't start.</summary>
    public async Task<(string? TaskId, string? Error)> SubmitAsync(
        string userId, FleetSubmit request, UserTelemetryContext? telemetry = null, CancellationToken cancellationToken = default)
    {
        var (previous, recovering, resolved, previousError) = await ResolvePreviousAsync(userId, request, cancellationToken);
        if (previousError is not null)
        {
            return (null, previousError);
        }

        request = resolved;
        if (string.IsNullOrWhiteSpace(request.Task))
        {
            return (null, "The task is empty.");
        }

        var maxTokens = request.MaxTokens ?? options.DefaultMaxTokensPerTask;
        if (maxTokens <= 0 || maxTokens > options.MaxTokensPerTaskLimit)
        {
            return (null, $"The token cap must be between 1 and {options.MaxTokensPerTaskLimit:N0}.");
        }

        var catalog = await (await catalogs.GetForUserAsync(userId, cancellationToken)).GetAsync(cancellationToken);
        var models = catalog.Models.Where(IsToolCapable).ToList();
        // A GitHub Copilot model (ADR 0108) is never the task's model, only a Copilot agent's: it rides along to the run
        // for the Copilot factory and the planner prompt, after the check below.
        var copilotOnly = catalog.Models.Where(m => m.CopilotOnly && m.SupportsTools).ToList();
        // The user's overrides (ADR 0135), resolved ONCE: the budget below and the whole run use this snapshot, so a save
        // mid-submit or mid-run changes the next task, never this one.
        var effective = await ResolveOptionsAsync(userId, cancellationToken);
        var model = ChooseModel(request.Model, effective.DefaultModel, catalog.Default, models);
        if (!models.Any(m => m.Id.Equals(model, StringComparison.Ordinal)))
        {
            return (null, "Pick one of your models that supports tools.");
        }

        var (inputs, inputError) = await PrepareInputsAsync(userId, request, previous, cancellationToken);
        if (inputs is null || inputError is not null)
        {
            return (null, inputError);
        }

        var record = new FleetTaskRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = userId,
            Request = request.Task.Trim(),
            FollowUpOf = recovering ? null : previous?.Id,
            RecoveredFrom = recovering ? previous?.Id : null,
            Clarify = request.Clarify && string.IsNullOrWhiteSpace(request.OriginConversationId),
            SelfReview = request.SelfReview && string.IsNullOrWhiteSpace(request.OriginConversationId),
            OriginConversationId = string.IsNullOrWhiteSpace(request.OriginConversationId) ? null : request.OriginConversationId,
            WorkspaceId = previous?.WorkspaceId ?? Guid.NewGuid().ToString("N"),
            PlannerModel = model,
            StartedAt = _time.GetUtcNow(),
            OwnerReplicaId = ReplicaId,
            LastHeartbeatUtc = _time.GetUtcNow(),
            MaxTokens = maxTokens,
            EnabledTools = ToolCatalog.Sanitize(request.EnabledTools),
            Notes = previous?.Notes ?? new Dictionary<string, string>(),
            Inputs = [.. inputs.Select(i => i.Name)],
            Documents = previous?.Documents ?? [],
            TextCopies = previous?.TextCopies ?? [],
        };

        var elsewhere = await CountOtherReplicasAsync(userId, cancellationToken);
        if (Register(record, effective, elsewhere) is { } refusal)
        {
            return (null, refusal);
        }

        var task = _running[record.Id];
        try
        {
            await StoreInputsAsync(record, inputs, cancellationToken);
            await store.SaveTaskAsync(record, cancellationToken);
            await MarkInFlightAsync(record);
        }
        catch
        {
            _running.TryRemove(record.Id, out _);
            task.Dispose();
            await DiscardInputsQuietlyAsync(record, ownWorkspace: previous is null);
            throw;
        }

        // Not the POST's ExecutionContext: the run sets its own telemetry identity, and must not be parented under,
        // or cancelled with, the request that started it.
        using (ExecutionContext.SuppressFlow())
        {
            task.Completion = Task.Run(() => RunAsync(task, [.. models, .. copilotOnly], previous, telemetry ?? new UserTelemetryContext(userId, null, null, null, null, null)), cancellationToken: CancellationToken.None);
        }

        return (record.Id, null);
    }

    // The task whose workspace this one shares: a follow-up's finished task, or a recover's unfinished one (ADR 0152). A recover
    // is resolved INTO previous, the shared-workspace role, so every sharing rule in SubmitAsync, above all the failed-start
    // cleanup, treats the dead task's workspace as not this task's to delete. A recover re-runs with its own request, model,
    // cap, tools and self-review, and is never an origin task and never clarifies: the digest is model output, and an origin
    // task auto-approves Copilot shell and MCP writes (ADR 0115). With neither field, the request comes back unchanged.
    private async Task<(FleetTaskRecord? Previous, bool Recovering, FleetSubmit Request, string? Error)> ResolvePreviousAsync(
        string userId, FleetSubmit request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.RecoverOf))
        {
            if (string.IsNullOrWhiteSpace(request.FollowUpOf))
            {
                return (null, false, request, null);
            }

            return await GetAsync(userId, request.FollowUpOf, cancellationToken) is { CanFollowUp: true } followed
                ? (followed, false, request, null)
                : (null, false, request, "Only a task of yours that finished well can be followed up.");
        }

        if (!string.IsNullOrWhiteSpace(request.FollowUpOf) || !string.IsNullOrWhiteSpace(request.CopyInputsOf))
        {
            return (null, true, request, "A recovery shares the files of the task it recovers, so it can't follow up or copy files too.");
        }

        if (await GetAsync(userId, request.RecoverOf, cancellationToken) is not { CanRecover: true } source)
        {
            return (null, true, request, "Only a task of yours that did not finish can be recovered.");
        }

        return (source, true, new FleetSubmit(
            source.Request, Model: source.PlannerModel, MaxTokens: source.MaxTokens, EnabledTools: source.EnabledTools,
            SelfReview: source.SelfReview, RecoverOf: source.Id), null);
    }

    // The operator's options with this user's overrides on top; the operator's own when the host has no settings service.
    public async Task<FleetOptions> ResolveOptionsAsync(string userId, CancellationToken cancellationToken)
        => settings is null ? options : await settings.ResolveAsync(userId, cancellationToken);

    // Takes the registry slot, or says why not. Under one lock, so two submits on THIS replica can't both pass the caps. The caps also count
    // what OTHER replicas run (ADR 0176); two replicas submitting at the same instant can still each pass, by at most one task each.
    private string? Register(FleetTaskRecord record, FleetOptions effective, OtherReplicas elsewhere)
    {
        lock (_submitGate)
        {
            if (_stopping)
            {
                return "The app is shutting down, try again in a moment.";
            }

            if (elsewhere.UserBusy || _running.Values.Any(t => t.Record.UserId == record.UserId))
            {
                return "A task is already running, stop it or wait until it's done.";
            }

            if (_running.Count + elsewhere.Tasks >= options.MaxConcurrentTasks)
            {
                return "The fleet is busy with other tasks, try again later.";
            }

            var budget = new FleetBudget(record.MaxTokens, effective.MaxAgentsPerTask, effective.BudgetSoftLimit, effective.MaxConcurrentSubTeamsPerLevel, effective.MaxTeamDepth);
            var log = new FleetEventLog(store, record.UserId, record.Id, options.MaxEventLogBytes, _time, OfficeObserver(record), logger);
            // A task started from a chat has nobody on the page to answer it (ADR 0115): it never opens a question.
            IFleetInteraction interaction = record.OriginConversationId is null ? new FleetQuestions(log, () => NotifyNeedsInput(record)) : new DecliningFleetInteraction(log);
            _running[record.Id] = new RunningFleetTask(record, budget, log, interaction, effective);
            return null;
        }
    }

    // Tells the user's devices a task is waiting for an answer. Fire and forget: the sender never throws and bounds itself.
    // The text is generic on purpose, so no task content goes to the push service (ADR 0013).
    private void NotifyNeedsInput(FleetTaskRecord record)
    {
        if (push is not null)
        {
            _ = push.SendAsync(record.UserId, new PushMessage("Agent 42 fleet", "A fleet task is waiting for your answer.", ""));
        }
    }

    /// <summary>The user's task, with a lost running task rewritten as interrupted; null when it is not theirs.</summary>
    public async Task<FleetTaskRecord?> GetAsync(string userId, string taskId, CancellationToken cancellationToken = default)
        => await store.GetTaskAsync(userId, taskId, cancellationToken) is { } record
            ? await NormalizeAsync(record, cancellationToken)
            : null;

    /// <summary>The user's tasks, newest first, with lost running tasks rewritten as interrupted.</summary>
    public async Task<IReadOnlyList<FleetTaskRecord>> ListAsync(string userId, CancellationToken cancellationToken = default)
    {
        var tasks = new List<FleetTaskRecord>();
        foreach (var record in await store.ListTasksAsync(userId, cancellationToken))
        {
            tasks.Add(await NormalizeAsync(record, cancellationToken));
        }

        return tasks;
    }

    public async Task<FleetOutcome> StopAsync(string userId, string taskId, CancellationToken cancellationToken = default)
    {
        if (RunningOf(userId, taskId) is not null)
        {
            return await StopFleetTaskHereAsync(userId, taskId, cancellationToken) == ReplicaCallOutcome.Ok ? FleetOutcome.Ok : FleetOutcome.Conflict;
        }

        if (await GetAsync(userId, taskId, cancellationToken) is not { } record)
        {
            return FleetOutcome.NotFound;
        }

        // Running on another replica (ADR 0176): its owner is the only one that can cancel it, so the call goes to its mailbox.
        return OwnerMailbox(record) is { } mailbox
            ? await ForwardAsync(record, () => mailbox.FleetStopAsync(userId, taskId))
            : FleetOutcome.Conflict;
    }

    public async Task<FleetOutcome> AnswerAsync(string userId, string taskId, string answer, int? questionId = null, CancellationToken cancellationToken = default)
    {
        if (RunningOf(userId, taskId) is not null)
        {
            return await AnswerFleetTaskHereAsync(userId, taskId, answer, questionId, cancellationToken) == ReplicaCallOutcome.Ok ? FleetOutcome.Ok : FleetOutcome.Conflict;
        }

        if (await GetAsync(userId, taskId, cancellationToken) is not { } record)
        {
            return FleetOutcome.NotFound;
        }

        return OwnerMailbox(record) is { } mailbox
            ? await ForwardAsync(record, () => mailbox.FleetAnswerAsync(userId, taskId, answer, questionId))
            : FleetOutcome.Conflict;
    }

    public async Task<FleetOutcome> DeleteAsync(string userId, string taskId, CancellationToken cancellationToken = default)
    {
        if (RunningOf(userId, taskId) is not null)
        {
            return FleetOutcome.Conflict;
        }

        if (await GetAsync(userId, taskId, cancellationToken) is not { } record)
        {
            return FleetOutcome.NotFound;
        }

        // Still Running after the read-time normalisation: another replica runs it and is alive. Deleting its record, events and workspace
        // under it is the one thing a stop must come first for.
        if (record.Status == FleetTaskStatus.Running)
        {
            return FleetOutcome.Conflict;
        }

        await DeleteDocumentsIfLastAsync(record, cancellationToken);
        await store.DeleteTaskAsync(userId, taskId, cancellationToken);
        return FleetOutcome.Ok;
    }

    /// <summary>
    /// The task's events as JSON lines: the persisted log, then, while it runs, live, with no gap or duplicate between
    /// the two (see <see cref="FleetEventLog"/>). Null when the task is not the user's.
    /// </summary>
    public async Task<IAsyncEnumerable<string>?> SubscribeAsync(string userId, string taskId, CancellationToken cancellationToken = default)
    {
        // A task that runs on another replica is followed through that replica's mailbox (ADR 0176): its live log exists only there. If the
        // owner cannot be reached the stored log is still the answer, so the page shows what happened and the janitor settles the rest.
        if (RunningOf(userId, taskId) is null
            && await GetAsync(userId, taskId, cancellationToken) is { } stored
            && OwnerMailbox(stored) is { } mailbox
            && await IsReachableAsync(mailbox, stored))
        {
            return Forward(mailbox, userId, taskId, cancellationToken);
        }

        return await SubscribeFleetTaskHereAsync(userId, taskId, cancellationToken);
    }

    // The owner's stream, with the request's cancellation carried to the owner so an idle follower does not hold its subscription open.
    private static async IAsyncEnumerable<string> Forward(
        IReplicaMailboxGrain mailbox, string userId, string taskId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var line in mailbox.FleetSubscribeAsync(userId, taskId, cancellationToken).WithCancellation(cancellationToken))
        {
            yield return line;
        }
    }

    /// <summary>The same as <see cref="SubscribeAsync"/>, on this process only: what the owner's mailbox serves.</summary>
    public async Task<IAsyncEnumerable<string>?> SubscribeFleetTaskHereAsync(string userId, string taskId, CancellationToken cancellationToken)
    {
        // Subscribe BEFORE reading the store, so nothing published in between is missed.
        var running = RunningOf(userId, taskId);
        var subscription = running?.Log.Subscribe();
        if (subscription is null && await GetAsync(userId, taskId, cancellationToken) is null)
        {
            return null;
        }

        return Replay(userId, taskId, subscription, cancellationToken);
    }

    /// <inheritdoc />
    public Task<ReplicaCallOutcome> StopFleetTaskHereAsync(string userId, string taskId, CancellationToken cancellationToken)
    {
        if (RunningOf(userId, taskId) is not { } task)
        {
            return Task.FromResult(ReplicaCallOutcome.NotFound);
        }

        task.Budget.Cancel(FleetBudget.UserStopReason);
        return Task.FromResult(ReplicaCallOutcome.Ok);
    }

    /// <inheritdoc />
    public Task<ReplicaCallOutcome> AnswerFleetTaskHereAsync(string userId, string taskId, string answer, int? questionId, CancellationToken cancellationToken)
    {
        if (RunningOf(userId, taskId) is not { } task)
        {
            return Task.FromResult(ReplicaCallOutcome.NotFound);
        }

        // An auto task (ADR 0115) has no question slot, so there is nothing to answer.
        return Task.FromResult(task.Questions is FleetQuestions questions && questions.Answer(answer, questionId) ? ReplicaCallOutcome.Ok : ReplicaCallOutcome.Conflict);
    }

    // The mailbox of the replica that owns this task, only when it is another live replica's running task and this host has a silo.
    private IReplicaMailboxGrain? OwnerMailbox(FleetTaskRecord record)
        => grains is not null && record.Status == FleetTaskStatus.Running && OwnedByLiveOtherReplica(record)
            ? grains.GetGrain<IReplicaMailboxGrain>(record.OwnerReplicaId!)
            : null;

    // A forwarded call. The owner's refusal to activate (it is gone) or any transport failure reads as Conflict: nothing was done, and the
    // janitor settles a task whose owner is dead.
    private async Task<FleetOutcome> ForwardAsync(FleetTaskRecord record, Func<Task<ReplicaCallOutcome>> call)
    {
        try
        {
            return await call() == ReplicaCallOutcome.Ok ? FleetOutcome.Ok : FleetOutcome.Conflict;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Fleet task {TaskId}: its owner replica {Owner} could not be reached", record.Id, record.OwnerReplicaId);
            return FleetOutcome.Conflict;
        }
    }

    private async Task<bool> IsReachableAsync(IReplicaMailboxGrain mailbox, FleetTaskRecord record)
    {
        try
        {
            await mailbox.PingAsync();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Fleet task {TaskId}: its owner replica {Owner} could not be reached, serving the stored log", record.Id, record.OwnerReplicaId);
            return false;
        }
    }

    /// <summary>What other replicas are running (ADR 0176): whether this user already has a live task elsewhere, and how many tasks run there.</summary>
    private readonly record struct OtherReplicas(bool UserBusy, int Tasks);

    // The user's tasks come from the store (a Running record with a fresh heartbeat on another replica), the global count from the in-flight
    // markers every replica writes for its tasks. A marker whose owner died lingers until the janitor settles it (two minutes), which only
    // errs on the cautious side.
    private async Task<OtherReplicas> CountOtherReplicasAsync(string userId, CancellationToken cancellationToken)
    {
        var userBusy = (await store.ListTasksAsync(userId, cancellationToken)).Any(t => t.Status == FleetTaskStatus.Running && OwnedByLiveOtherReplica(t));
        var tasks = markers is null
            ? 0
            : (await markers.ListAsync(cancellationToken)).Count(m => m.Kind == InFlightKinds.FleetTask && m.OwnerReplicaId != ReplicaId);
        return new OtherReplicas(userBusy, tasks);
    }

    private async IAsyncEnumerable<string> Replay(
        string userId, string taskId, FleetEventLog.Subscription? subscription,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var stored = await store.ReadEventsAsync(userId, taskId, cancellationToken);
        await foreach (var line in FleetEventLog.ReplayAsync(stored, subscription, cancellationToken))
        {
            yield return line;
        }
    }

    /// <summary>The user's edited prompts.</summary>
    public async Task<FleetPromptSet> GetPromptsAsync(string userId, CancellationToken cancellationToken = default)
        => new(await store.GetPromptsAsync(userId, cancellationToken));

    /// <summary>Sets a prompt, or resets it to the default when <paramref name="text"/> is null. False for an unknown key.</summary>
    public async Task<bool> SetPromptAsync(string userId, string key, string? text, CancellationToken cancellationToken = default)
    {
        if (FleetPrompts.Find(key) is null)
        {
            return false;
        }

        var overrides = await store.GetPromptsAsync(userId, cancellationToken);
        await store.SetPromptsAsync(userId, FleetPrompts.WithOverride(overrides, key, text), cancellationToken);
        return true;
    }

    /// <summary>The store, for workspace downloads.</summary>
    public IFleetStore Store => store;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    string IInFlightWork.Name => "fleet tasks";

    /// <summary>The same cancel-and-wait as the host's stop, run earlier at the silo's Active stage (ADR 0174). Idempotent.</summary>
    Task IInFlightWork.InterruptAndWaitAsync(CancellationToken cancellationToken) => StopAsync(cancellationToken);

    /// <summary>Cancels the running tasks and waits for them to persist themselves as interrupted, best effort.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping = true;
        var running = _running.Values.ToList();
        foreach (var task in running)
        {
            task.Budget.Cancel("the app is shutting down");
        }

        try
        {
            await Task.WhenAll(running.Select(t => t.Completion)).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Fleet shutdown: {Count} task(s) did not finish persisting in time", running.Count(t => !t.Completion.IsCompleted));
        }
    }

    private string ReplicaId => replica?.ReplicaId ?? ReplicaName.Current;

    private bool OwnedByLiveOtherReplica(FleetTaskRecord record)
        => record.OwnerReplicaId is { Length: > 0 } owner
            && owner != ReplicaId
            && !InFlightOwnership.IsHeartbeatStale(record.LastHeartbeatUtc, _time.GetUtcNow(), options.OwnerStaleAfter);

    private RunningFleetTask? RunningOf(string userId, string taskId)
        => _running.TryGetValue(taskId, out var task) && task.Record.UserId == userId ? task : null;

    private async Task<FleetTaskRecord> NormalizeAsync(FleetTaskRecord record, CancellationToken cancellationToken)
    {
        if (record.Status != FleetTaskStatus.Running || _running.ContainsKey(record.Id))
        {
            return record;
        }

        // Re-read: the record may be from before a task's final save. A finishing task saves BEFORE it leaves the
        // registry, so once it is out of the registry the store has its final state, and a stale read must not
        // overwrite that with interrupted.
        var current = await store.GetTaskAsync(record.UserId, record.Id, cancellationToken);
        if (current is not { Status: FleetTaskStatus.Running })
        {
            return current ?? record;
        }

        // Running on ANOTHER replica with a fresh heartbeat: it is live, just not in THIS process's registry. Rewriting it would end a
        // healthy task (ADR 0175, Fleet_ReadOnOtherReplica_DoesNotInterruptLiveTask).
        if (OwnedByLiveOtherReplica(current))
        {
            return current;
        }

        var interrupted = InterruptedCopy(current, record.FinishedAt);
        await store.SaveTaskAsync(interrupted, cancellationToken);
        await LogTaskAsync(interrupted);
        return interrupted;
    }

    private FleetTaskRecord InterruptedCopy(FleetTaskRecord current, DateTimeOffset? finishedAt) => current with
    {
        Status = FleetTaskStatus.Interrupted,
        Reason = current.OwnerReplicaId is null ? "The app restarted while this task ran." : "The replica running this task stopped responding.",
        FinishedAt = finishedAt ?? _time.GetUtcNow(),
    };

    /// <inheritdoc />
    string IInFlightFinalizer.Kind => InFlightKinds.FleetTask;

    /// <summary>
    /// The janitor's settle of a fleet task whose owner is gone (ADR 0175): never a task this process runs, and only one whose owner is named
    /// dead or whose heartbeat is stale. Not a compare-and-set (the fleet store has no conditional write), which is safe because the janitor is a
    /// single activation and the owner is gone by the rule above; the read-time rewrite of <see cref="NormalizeAsync"/> is the same write.
    /// </summary>
    public async Task<InFlightOutcome> FinalizeAsync(InFlightMarker marker, IReadOnlySet<string> deadReplicas, CancellationToken cancellationToken)
    {
        if (_running.ContainsKey(marker.Id))
        {
            return InFlightOutcome.Live;
        }

        if (await store.GetTaskAsync(marker.UserId, marker.Id, cancellationToken) is not { } record)
        {
            return InFlightOutcome.Settled;
        }

        if (record.Status != FleetTaskStatus.Running)
        {
            // The owner died between the final save and removing its marker, so the entry may be missing too. The same key, so never a second one.
            await LogTaskAsync(record);
            return InFlightOutcome.Settled;
        }

        var owner = record.OwnerReplicaId ?? marker.OwnerReplicaId;
        if (!deadReplicas.Contains(owner) && !InFlightOwnership.IsHeartbeatStale(record.LastHeartbeatUtc, _time.GetUtcNow(), options.OwnerStaleAfter))
        {
            return InFlightOutcome.Live;
        }

        var interrupted = InterruptedCopy(record, null);
        await store.SaveTaskAsync(interrupted, cancellationToken);
        await LogTaskAsync(interrupted);
        return InFlightOutcome.Settled;
    }

    private InFlightMarker MarkerOf(FleetTaskRecord record) => new(InFlightKinds.FleetTask, record.UserId, "", record.Id, ReplicaId, record.StartedAt);

    // Best effort both ways: a missing marker only means the janitor cannot find this task, and the read-time rewrite still covers it.
    private async Task MarkInFlightAsync(FleetTaskRecord record)
    {
        if (markers is null)
        {
            return;
        }

        try
        {
            await markers.PutAsync(MarkerOf(record));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Fleet task {TaskId}: its in-flight marker could not be written", record.Id);
        }
    }

    private async Task UnmarkInFlightAsync(FleetTaskRecord record)
    {
        if (markers is null)
        {
            return;
        }

        try
        {
            await markers.RemoveAsync(MarkerOf(record));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Fleet task {TaskId}: its in-flight marker could not be removed", record.Id);
        }
    }

    /// <summary>
    /// A model the fleet can run on a chat client (planner, judge, manager, ordinary agents): one that takes tools and is
    /// a chat model. A GitHub Copilot model is not (ADR 0108): it runs only as a Copilot agent's <c>copilot/&lt;id&gt;</c>.
    /// </summary>
    /// <summary>The request's model, else the user's fleet default while the catalog still offers it (a stale one must not
    /// fail the task), else the catalog default.</summary>
    private static string ChooseModel(string? requested, string fleetDefault, string catalogDefault, IReadOnlyList<ModelInfo> models)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            return requested;
        }

        return models.Any(m => m.Id.Equals(fleetDefault, StringComparison.Ordinal)) ? fleetDefault : catalogDefault;
    }

    public static bool IsToolCapable(ModelInfo model)
        => model.SupportsTools && !model.SupportsEmbeddings && !model.SupportsSpeech && !model.SupportsTranscription && !model.SupportsImageGeneration
            && !model.CopilotOnly;

    private sealed class RunningFleetTask(FleetTaskRecord record, FleetBudget budget, FleetEventLog log, IFleetInteraction questions, FleetOptions effective) : IDisposable
    {
        /// <summary>The operator's options with the user's overrides applied (ADR 0135), fixed when the task started.</summary>
        public FleetOptions Options { get; } = effective;

        // Replaced once, by the run-start ingest (ADR 0101), before anything else reads it for the run.
        public FleetTaskRecord Record { get; set; } = record;
        public FleetBudget Budget { get; } = budget;
        public FleetEventLog Log { get; } = log;
        public IFleetInteraction Questions { get; } = questions;

        /// <summary>Started from a chat (ADR 0115): every question is answered automatically.</summary>
        public bool AutoApprove => Record.OriginConversationId is not null;
        public Task Completion { get; set; } = Task.CompletedTask;

        /// <summary>The model's own pushes in this task (ADR 0154); the generic "finished" push yields to them.</summary>
        public FleetPushCounter Pushes { get; } = new();

        public FleetStuckWatch Stuck { get; } = new();

        /// <summary>The best-effort recording of the lessons the planners got (ADR 0124), awaited briefly when the task finishes.</summary>
        public Task Applications { get; set; } = Task.CompletedTask;

        public void Dispose() => Budget.Dispose();
    }
}
