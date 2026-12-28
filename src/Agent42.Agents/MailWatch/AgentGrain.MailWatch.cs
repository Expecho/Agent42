using System.ComponentModel;
using System.Globalization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Agent42.Agents;

/// <summary>
/// Gmail follow-up watches (ADR 0162): the four model tools and the reserved <c>__mailwatch</c> reminder tick. The tick
/// polls the user's Gmail MCP server in CODE and starts a model turn only when there is news. That turn runs in this
/// conversation, may draft a reply and can never send (<see cref="TurnContext.DraftOnly"/>).
///
/// <para>The tick is dispatched from <c>ReceiveReminder</c> before <c>PublishUsageApplication</c>, like the retention
/// sweep. It skips while a run is in flight, polls nothing when no model can run (news must not be consumed and lost),
/// mutates <c>MailWatches</c> only after every await of a watch's poll (an <c>AlwaysInterleave</c> state write may run
/// mid-tick), and persists BEFORE the turn: a crash loses one notification, never duplicates it.</para>
/// </summary>
public sealed partial class AgentGrain
{
    /// <summary>The model tools of a watch, when a Gmail-shaped server is selected for this conversation (an empty list otherwise: zero prompt tokens).</summary>
    private List<AITool> MailWatchTools(ModelCapabilities capabilities, HashSet<string> enabled)
    {
        if (SelectedGmailServers(capabilities, enabled).Count == 0)
        {
            return [];
        }

        return
        [
            AIFunctionFactory.Create(
                WatchEmailThreadAsync,
                name: "watch_email_thread",
                description: "Keep an eye on ONE Gmail thread after this conversation ends. When someone else replies, " +
                    "you are woken in this conversation with the new mail and 'goal', and may DRAFT a reply (never send; the " +
                    "user reviews drafts). After send_email/draft_email returns a threadId, call this when the user wants " +
                    "replies handled. Checks every 4+ hours; the watch expires (default 7 days)."),
            AIFunctionFactory.Create(
                WatchEmailAsync,
                name: "watch_email",
                description: "Keep an eye on Gmail for mail matching a Gmail search query (e.g. 'from:bob subject:invoice') after " +
                    "this conversation ends. When new matching mail arrives you are woken in this conversation with it and " +
                    "'goal', and may DRAFT a reply (never send). Checks every 4+ hours; the watch expires (default 7 days)."),
            AIFunctionFactory.Create(
                ListEmailWatchesAsync,
                name: "list_email_watches",
                description: "List this conversation's email watches: name, what it follows, goal, expiry and turns used."),
            AIFunctionFactory.Create(
                CancelEmailWatchAsync,
                name: "cancel_email_watch",
                description: "Cancel one email watch of this conversation by its name."),
        ];
    }

    // The Gmail-shaped servers with the tools this conversation SELECTED (ADR 0021/0026): a server whose reading tools the
    // user deselected is not watchable.
    private List<McpServerTools> SelectedGmailServers(ModelCapabilities capabilities, HashSet<string> enabled)
        => [.. _toolSelection.SelectedMcpTools(SelectionContext(), capabilities, enabled)
            .GroupBy(p => p.Server.ServerId, StringComparer.Ordinal)
            .Select(g => g.First().Server with { Tools = [.. g.Select(p => p.Tool)] })
            .Where(MailWatchServers.IsGmailShaped)];

    private List<McpServerTools> CurrentGmailServers()
        => SelectedGmailServers(_chatClientFactory.GetCapabilities(_modelId), EffectiveEnabledTools().ToHashSet(StringComparer.Ordinal));

    private Task<string> WatchEmailThreadAsync(
        [Description("The Gmail threadId to follow (as returned by search_email, read_thread, send_email or draft_email).")] string threadId,
        [Description("What to do when a reply arrives, e.g. 'draft a polite answer to any question and tell me'.")] string goal,
        [Description("Short stable name for the watch. Reusing a name replaces it.")] string? name = null,
        [Description("Minutes between checks (240 to 1440, default 240).")] int? checkEveryMinutes = null,
        [Description("Days until the watch expires (1 to 30, default 7).")] int? expiresInDays = null)
        => CreateMailWatchAsync(MailWatchKind.Thread, threadId, null, goal, name, checkEveryMinutes, expiresInDays);

    private Task<string> WatchEmailAsync(
        [Description("A Gmail search query, e.g. 'from:bob@example.com'. Only mail arriving after the watch starts counts; sent mail and drafts are ignored.")] string query,
        [Description("What to do when matching mail arrives, e.g. 'summarise it and draft a reply if it asks a question'.")] string goal,
        [Description("Short stable name for the watch. Reusing a name replaces it.")] string? name = null,
        [Description("Minutes between checks (240 to 1440, default 240).")] int? checkEveryMinutes = null,
        [Description("Days until the watch expires (1 to 30, default 7).")] int? expiresInDays = null)
        => CreateMailWatchAsync(MailWatchKind.Query, null, query, goal, name, checkEveryMinutes, expiresInDays);

    private async Task<string> CreateMailWatchAsync(
        MailWatchKind kind, string? threadId, string? query, string goal, string? name, int? checkEveryMinutes, int? expiresInDays)
    {
        if (MailWatchRefusal(kind, threadId, query, goal, name) is { } refusal)
        {
            return refusal;
        }

        var target = kind == MailWatchKind.Thread ? threadId! : query!;
        var watchName = string.IsNullOrWhiteSpace(name) ? DefaultWatchName(kind, target) : name.Trim();
        if (_state.State.MailWatches.Count(w => w.Name != watchName) >= MailWatchLimits.MaxWatchesPerConversation)
        {
            return $"This conversation already has {MailWatchLimits.MaxWatchesPerConversation} email watches. Cancel one first.";
        }

        // Two mail servers cannot both be enabled in one chat: their tools share names (read_thread, search_email, ...) and
        // the framework refuses a request with duplicate tool names. So there is at most one, and no 'server' argument.
        if (CurrentGmailServers() is not [var chosen])
        {
            return "No single enabled mail server is available for watches in this conversation.";
        }

        var now = _timeProvider.GetUtcNow();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(MailWatchLimits.TickBudgetSeconds));
        var baseline = await MailWatchPoller.BaselineAsync(kind, threadId, query, now, MailWatchServers.InvokerFor(chosen), cts.Token);
        if (!baseline.Ok)
        {
            return $"I couldn't read the mailbox, so no watch was created: {baseline.Failure}";
        }

        var checkEvery = Math.Clamp(checkEveryMinutes ?? MailWatchLimits.DefaultCheckEveryMinutes, MailWatchLimits.MinCheckEveryMinutes, MailWatchLimits.MaxCheckEveryMinutes);
        var days = Math.Clamp(expiresInDays ?? MailWatchLimits.DefaultExpiresInDays, 1, MailWatchLimits.MaxExpiresInDays);
        var watch = new MailWatch
        {
            Name = watchName,
            Kind = kind,
            ServerId = chosen.ServerId,
            ThreadId = threadId,
            Query = query,
            Goal = goal.Trim(),
            CheckEveryMinutes = checkEvery,
            CreatedUtc = now,
            ExpiresUtc = now.AddDays(days),
            NextCheckUtc = now.AddMinutes(checkEvery),
            SeenMessageIds = [.. baseline.Value!.TakeLast(MailWatchLimits.SeenIdsCap)],
        };

        var wasEmpty = _state.State.MailWatches.Count == 0;
        _state.State.MailWatches.RemoveAll(w => w.Name == watchName);
        _state.State.MailWatches.Add(watch);
        if (wasEmpty)
        {
            await this.RegisterOrUpdateReminder(
                MailWatchLimits.ReminderName, TimeSpan.FromMinutes(1), TimeSpan.FromHours(MailWatchLimits.TickPeriodHours), CancellationToken.None);
        }

        await _state.WriteStateAsync(CancellationToken.None);
        _logger.LogInformation(
            "Agent grain {GrainKey} created {Kind} mail watch '{Watch}' on {Server}", this.GetPrimaryKeyString(), kind, watchName, chosen.ServerId);

        return $"Watching ({kind.ToString().ToLowerInvariant()}) as '{watchName}': checked every {checkEvery} minutes until " +
            $"{watch.ExpiresUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}. New mail wakes this conversation; replies are drafted, never sent.";
    }

    // The refusals that need no mailbox: incognito first (like schedule_prompt, ADR 0034: a durable watch would persist and
    // push), a Copilot chat (its built-in shell and file tools cannot be restricted to drafting), missing arguments and a
    // reserved name.
    private string? MailWatchRefusal(MailWatchKind kind, string? threadId, string? query, string goal, string? name)
    {
        if (TurnContext.CurrentOrClosed.Ephemeral)
        {
            return "Email watches aren't available in an ephemeral (incognito) chat, because a watch would have to persist " +
                "this conversation to run. Turn off incognito to use them.";
        }

        if (_copilotChat)
        {
            return "Email watches aren't available in a GitHub Copilot chat. Use a normal chat.";
        }

        if (string.IsNullOrWhiteSpace(kind == MailWatchKind.Thread ? threadId : query) || string.IsNullOrWhiteSpace(goal))
        {
            return kind == MailWatchKind.Thread ? "A watch needs a threadId and a goal." : "A watch needs a query and a goal.";
        }

        return name?.Trim().StartsWith("__", StringComparison.Ordinal) == true ? "That watch name is reserved. Pick another short name." : null;
    }

    private static string DefaultWatchName(MailWatchKind kind, string target)
        => $"{(kind == MailWatchKind.Thread ? "thread" : "query")}-{(target.Length <= 8 ? target : target[..8])}";

    private Task<string> ListEmailWatchesAsync()
    {
        if (_state.State.MailWatches.Count == 0)
        {
            return Task.FromResult("There are no email watches in this conversation.");
        }

        return Task.FromResult(string.Join("\n", _state.State.MailWatches.Select(w =>
            $"- {w.Name}: {(w.Kind == MailWatchKind.Thread ? "thread " + w.ThreadId : "query '" + w.Query + "'")}; goal: {w.Goal}; " +
            $"expires {w.ExpiresUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}; turns used {w.TurnsTriggered}/{MailWatchLimits.MaxTurnsPerWatch}")));
    }

    private async Task<string> CancelEmailWatchAsync(
        [Description("The name of the watch to cancel.")] string name)
    {
        if (_state.State.MailWatches.RemoveAll(w => w.Name == name) == 0)
        {
            return $"There is no email watch named '{name}' in this conversation.";
        }

        await UnregisterMailWatchReminderIfNoneAsync();
        await _state.WriteStateAsync(CancellationToken.None);
        return $"Email watch '{name}' cancelled.";
    }

    private async Task UnregisterMailWatchReminderIfNoneAsync()
    {
        if (_state.State.MailWatches.Count > 0)
        {
            return;
        }

        var reminder = await this.GetReminder(MailWatchLimits.ReminderName, CancellationToken.None);
        if (reminder is not null)
        {
            await this.UnregisterReminder(reminder, CancellationToken.None);
        }
    }

    private Task SendMailWatchPushAsync(string body)
        => _pushSender.SendAsync(
            _userId,
            new PushMessage(_state.State.AgentName ?? "Agent 42", body, ConversationIdFromGrainKey(this.GetPrimaryKeyString())),
            cancellationToken: CancellationToken.None);

    /// <summary>One tick of the watches. Dispatched from <c>ReceiveReminder</c> before usage is published.</summary>
    private async Task MailWatchTickAsync()
    {
        // Never over an in-flight turn (ADR 0106), and with no model to run on nothing is polled: news that was marked seen
        // with nobody to act on it would be lost. A Copilot chat cannot be restricted to drafting, so it never runs one.
        if (_runsInFlight > 0 || _copilotChat || !await ReminderCanRunAsync(MailWatchLimits.ReminderName))
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        var servers = CurrentGmailServers();
        await DropEndedWatchesAsync(now, servers);
        if (_state.State.MailWatches.Count == 0)
        {
            await UnregisterMailWatchReminderIfNoneAsync();
            await _state.WriteStateAsync(CancellationToken.None);
            return;
        }

        var due = _state.State.MailWatches.Where(w => w.NextCheckUtc <= now).OrderBy(w => w.NextCheckUtc).Take(MailWatchLimits.MaxWatchesPerTick).ToList();
        var items = new List<MailWatchPromptItem>();
        using (var budget = new CancellationTokenSource(TimeSpan.FromSeconds(MailWatchLimits.TickBudgetSeconds)))
        {
            foreach (var watch in due)
            {
                var server = servers.First(s => s.ServerId == watch.ServerId);
                var outcome = await MailWatchPoller.PollAsync(watch, MailWatchServers.InvokerFor(server), now, budget.Token);
                if (outcome.Cut)
                {
                    break;
                }

                await ApplyPollOutcomeAsync(watch, outcome, items);
            }
        }

        await EnforceConversationCapAsync(items);
        await UnregisterMailWatchReminderIfNoneAsync();

        // Persist BEFORE the turn: the news is marked seen first, so it is never run twice by a tick. The turn that was about to run is written with it
        // (ADR 0175), so a turn cut off by a restart or a failure is re-run once by the janitor instead of lost.
        var prompt = items.Count > 0 ? MailWatchPrompt.Build(items) : null;
        if (prompt is not null)
        {
            // An unresolved earlier turn (it threw, and the janitor has not got to it) is folded in, never overwritten: that mail is already marked seen.
            var earlier = _state.State.PendingMailTurn;
            _state.State.PendingMailTurn = new PendingMailTurn
            {
                Prompt = earlier is null ? prompt : earlier.Prompt + "\n\n" + prompt,
                StartedUtc = now,
                Attempts = earlier?.Attempts ?? 0,
            };
        }
        await _state.WriteStateAsync(CancellationToken.None);

        if (prompt is not null)
        {
            PublishUsageApplication();
            await RunPendingMailTurnAsync(prompt);
        }
    }

    // Runs one mail-watch turn under its in-flight marker and clears the pending record when it drained. A throw leaves the record, which is the retry.
    private async Task RunPendingMailTurnAsync(string prompt)
    {
        var marker = MailWatchMarker();
        await TryMarkerAsync(m => m.PutAsync(marker, CancellationToken.None));
        if (await RunBackgroundTurnAsync(prompt, attachments: null, TurnContext.ForMailWatch(), presenceSource: "mail"))
        {
            _state.State.PendingMailTurn = null;
            await _state.WriteStateAsync(CancellationToken.None);
            await TryMarkerAsync(m => m.RemoveAsync(marker, CancellationToken.None));
        }
    }

    private InFlightMarker MailWatchMarker()
    {
        var conversationId = ConversationIdFromGrainKey(this.GetPrimaryKeyString());
        return new InFlightMarker(
            InFlightKinds.MailWatch, _userId, conversationId, conversationId,
            ServiceProvider.GetService<IReplicaIdentity>()?.ReplicaId ?? "local", _timeProvider.GetUtcNow());
    }

    // The marker store is optional (a host without the chat-turn store has no janitor): never let it break a turn.
    private async Task TryMarkerAsync(Func<InFlightMarkers, Task> step)
    {
        if (ServiceProvider.GetService<InFlightMarkers>() is not { } markers)
        {
            return;
        }

        try
        {
            await step(markers);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Agent grain {GrainKey} could not update its mail-watch marker", this.GetPrimaryKeyString());
        }
    }

    /// <summary>How long a pending mail turn must be old before it is called interrupted (it may simply be starting).</summary>
    private static readonly TimeSpan MailRedriveGrace = TimeSpan.FromSeconds(30);

    public async Task<bool> RedriveMailWatchAsync()
    {
        if (_state.State.PendingMailTurn is not { } pending)
        {
            return true;
        }

        // A turn that is running right now is alive; a young pending record is one that has not got going yet.
        if (_runsInFlight > 0 || _timeProvider.GetUtcNow() - pending.StartedUtc < MailRedriveGrace)
        {
            return false;
        }

        if (pending.Attempts >= 1)
        {
            // Cut off twice: stop, and say so. The mail is marked seen, so it will not come round again on its own.
            _state.State.PendingMailTurn = null;
            await _state.WriteStateAsync(CancellationToken.None);
            await SendMailWatchPushAsync("An email watch turn was interrupted twice and was dropped. Check your mailbox for the new mail.");
            return true;
        }

        pending.Attempts++;
        pending.StartedUtc = _timeProvider.GetUtcNow();
        await _state.WriteStateAsync(CancellationToken.None);
        await SendMailWatchPushAsync("An email watch turn was interrupted and is being retried.");
        PublishUsageApplication();

        // Started on a one-shot timer, not awaited: the janitor's call must return, and a model turn outlasts a grain call. The turn removes its own
        // marker when it ends, so the caller leaves the marker alone (false) and a later pass removes whatever is left.
        var retry = MailWatchPrompt.RetryNote + pending.Prompt;
        this.RegisterGrainTimer(
            _ => RunPendingMailTurnAsync(retry),
            new GrainTimerCreationOptions { DueTime = TimeSpan.Zero, Period = Timeout.InfiniteTimeSpan, Interleave = true, KeepAlive = true });
        return false;
    }

    // Expired, turn-capped and server-deselected watches end here (a deselected one with a push saying why).
    private async Task DropEndedWatchesAsync(DateTimeOffset now, List<McpServerTools> servers)
    {
        foreach (var watch in _state.State.MailWatches.ToList())
        {
            var reason = watch.ExpiresUtc <= now ? "expired"
                : watch.TurnsTriggered >= MailWatchLimits.MaxTurnsPerWatch ? "reached its turn limit"
                : servers.Exists(s => s.ServerId == watch.ServerId) ? null
                : "stopped because its mail server is no longer enabled for this conversation";
            if (reason is null)
            {
                continue;
            }

            _state.State.MailWatches.Remove(watch);
            _logger.LogInformation("Agent grain {GrainKey} ended mail watch '{Watch}': {Reason}", this.GetPrimaryKeyString(), watch.Name, reason);
            if (reason.StartsWith("stopped", StringComparison.Ordinal))
            {
                await SendMailWatchPushAsync($"Email watch '{watch.Name}' {reason}.");
            }
        }
    }

    // Applies one poll's outcome, AFTER the poll's awaits, to the watch as it is now (it may have been cancelled or
    // replaced while the poll ran).
    private async Task ApplyPollOutcomeAsync(MailWatch before, MailWatchPollOutcome outcome, List<MailWatchPromptItem> items)
    {
        var index = _state.State.MailWatches.FindIndex(w => w.Name == before.Name && w.CreatedUtc == before.CreatedUtc);
        if (index < 0)
        {
            return;
        }

        var after = outcome.Watch;
        if (outcome.News.Count > 0)
        {
            after = after with { TurnsTriggered = after.TurnsTriggered + 1 };
            items.Add(new MailWatchPromptItem(after, outcome.News, outcome.MayBeMore));
        }

        _state.State.MailWatches[index] = after;
        if (outcome.Failure is not null)
        {
            _logger.LogWarning(
                "Agent grain {GrainKey} mail watch '{Watch}' poll failed ({Count}): {Failure}",
                this.GetPrimaryKeyString(), before.Name, after.ConsecutiveFailures, outcome.Failure);
        }

        if (outcome.NotifyFailure)
        {
            await SendMailWatchPushAsync($"Email watch '{before.Name}' can't reach Gmail. Reconnect the mail server in Settings.");
        }
    }

    // The conversation-wide turn cap: when this tick's turn would push the total past it, the oldest-created watches with
    // news end first (their news is dropped) and the user is told.
    private async Task EnforceConversationCapAsync(List<MailWatchPromptItem> items)
    {
        while (items.Count > 0
            && _state.State.MailWatches.Sum(w => w.TurnsTriggered) > MailWatchLimits.MaxTurnsPerConversation)
        {
            var oldest = items.OrderBy(i => i.Watch.CreatedUtc).First();
            items.Remove(oldest);
            _state.State.MailWatches.RemoveAll(w => w.Name == oldest.Watch.Name && w.CreatedUtc == oldest.Watch.CreatedUtc);
            await SendMailWatchPushAsync($"Email watch '{oldest.Watch.Name}' ended: this conversation used its limit of {MailWatchLimits.MaxTurnsPerConversation} mail turns.");
        }
    }
}
