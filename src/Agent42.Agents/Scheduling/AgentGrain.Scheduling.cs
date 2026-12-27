using System.ComponentModel;
using Microsoft.Extensions.Logging;

namespace Agent42.Agents;

/// <summary>
/// The scheduling tools (<c>schedule_prompt</c> and its cancels), which register durable Orleans
/// reminders. The reminder CALLBACK is not here: <c>ReceiveReminder</c> is a run entry and stays in the core
/// part beside <c>ChatAsync</c> and <c>EnqueuePromptAsync</c>; only the clock-time tick decision
/// (<see cref="ClockOccurrenceShouldRunAsync"/>) lives here.
/// Scheduling is refused for an ephemeral chat (ADR 0034) — a durable reminder would later fire the
/// persisting, pushing reminder path. The refusal reads the run's <see cref="TurnContext"/> (ADR 0106).
/// </summary>
public sealed partial class AgentGrain
{
    public Task<IReadOnlyList<ReminderInfo>> GetScheduledPromptsAsync()
        => Task.FromResult<IReadOnlyList<ReminderInfo>>(
            [.. _state.State.ScheduledPrompts.Values.OrderBy(r => r.CreatedAt)]);

    /// <summary>
    /// Agent tool: schedules an Orleans reminder for this conversation. Exposed to the
    /// model as <c>schedule_prompt</c>; see <c>Skills/scheduledprompt/SKILL.md</c> for guidance.
    /// Two mutually exclusive modes: relative (<c>dueInMinutes</c> + <c>repeatEveryMinutes</c>, the original) and
    /// clock-time (<c>at</c> + optional <c>repeat</c>/<c>every</c>/<c>daysOfWeek</c>, in the user's stored zone).
    /// </summary>
    private async Task<string> SchedulePromptAsync(
        [Description("A short, stable identifier for the reminder, e.g. 'stand-up'. Reusing a name updates the existing reminder.")] string name,
        [Description("The prompt that is sent to the agent when the reminder fires, e.g. 'Remind the user to stand up and stretch.'")] string prompt,
        [Description("Relative mode: minutes from now until the reminder first fires. Must be at least 1. Use together with repeatEveryMinutes, never with 'at'.")] double? dueInMinutes = null,
        [Description("Relative mode: minutes between repeats after the first firing. Must be at least 1.")] double? repeatEveryMinutes = null,
        [Description("Clock-time mode: the local date and time of the first occurrence in the user's own timezone, as yyyy-MM-ddTHH:mm (e.g. 2026-12-02T07:30). Must be in the future. Use get_date to resolve 'tomorrow'.")] string? at = null,
        [Description("Clock-time mode: once (default, a true one-shot), daily, weekdays (Mon-Fri), weekly or monthly.")] string? repeat = null,
        [Description("Clock-time mode: repeat every N days/weeks/months (default 1, max 100). Must be 1 for once and weekdays.")] int? every = null,
        [Description("Clock-time mode, weekly only: comma-separated days, e.g. 'mon,wed,fri'. Defaults to the weekday of 'at'.")] string? daysOfWeek = null)
    {
        return await ScheduleAsync(
            name, prompt, new(dueInMinutes, repeatEveryMinutes, at, repeat, every, daysOfWeek), app: null);
    }

    private sealed record Timing(
        double? DueInMinutes, double? RepeatEveryMinutes, string? At, string? Repeat, int? Every, string? DaysOfWeek);

    // Shared by schedule_prompt and schedule_app (ADR 0182), so both have the same refusals and recurrence.
    private async Task<string> ScheduleAsync(string name, string prompt, Timing timing, AppJob? app)
    {
        var (dueInMinutes, repeatEveryMinutes, at, repeat, every, daysOfWeek) = timing;

        // Scheduling is unavailable in an ephemeral chat (ADR 0034): a durable Orleans reminder would fire
        // ReceiveReminder, which persists the session and sends the away-reply Web Push (ADR 0028) — both
        // break the incognito guarantee. Refuse before registering anything, so nothing durable is created.
        if (TurnContext.CurrentOrClosed.Ephemeral)
        {
            return "Scheduling isn't available in an ephemeral (incognito) chat, because a reminder would " +
                "have to persist this conversation to fire. Turn off incognito to schedule reminders.";
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return "The reminder needs a short name.";
        }

        if (name.StartsWith("__", StringComparison.Ordinal))
        {
            return "That reminder name is reserved. Pick another short name.";
        }

        if (string.IsNullOrWhiteSpace(prompt))
        {
            return "The reminder needs a prompt to send to the agent when it fires.";
        }

        var clockMode = !string.IsNullOrWhiteSpace(at) || !string.IsNullOrWhiteSpace(repeat)
            || every is not null || !string.IsNullOrWhiteSpace(daysOfWeek);
        var relativeMode = dueInMinutes is not null || repeatEveryMinutes is not null;
        if (clockMode && relativeMode)
        {
            return "Use either relative timing (dueInMinutes + repeatEveryMinutes) or clock timing " +
                "(at, repeat, every, daysOfWeek), not both.";
        }

        if (!clockMode && !relativeMode)
        {
            return "Say when: either dueInMinutes + repeatEveryMinutes (relative), or at (a local date and time) " +
                "with an optional repeat (clock time).";
        }

        return clockMode
            ? await ScheduleClockPromptAsync(name, prompt, timing, app)
            : await ScheduleRelativePromptAsync(name, prompt, timing, app);
    }

    // The original interval reminder, unchanged: an Orleans reminder with a fixed period.
    private async Task<string> ScheduleRelativePromptAsync(
        string name, string prompt, Timing timing, AppJob? app)
    {
        var (dueInMinutes, repeatEveryMinutes) = (timing.DueInMinutes, timing.RepeatEveryMinutes);
        if (dueInMinutes is null || repeatEveryMinutes is null)
        {
            return "Relative timing needs both dueInMinutes and repeatEveryMinutes.";
        }

        if (dueInMinutes < 1 || repeatEveryMinutes < 1)
        {
            return "Orleans reminders fire at most once per minute, so both the initial " +
                "delay and the repeat interval must be at least 1 minute.";
        }

        await this.RegisterOrUpdateReminder(
            name,
            TimeSpan.FromMinutes(dueInMinutes.Value),
            TimeSpan.FromMinutes(repeatEveryMinutes.Value), CancellationToken.None);

        _state.State.ScheduledPrompts[name] = new ReminderInfo(
            name, prompt, dueInMinutes.Value, repeatEveryMinutes.Value, DateTimeOffset.UtcNow, TimesFired: 0,
            AppName: app?.App, AppInput: app?.Input);
        await _state.WriteStateAsync(CancellationToken.None);

        _logger.LogInformation(
            "Agent grain {GrainKey} scheduled reminder '{Reminder}' (first in {Due} min, every {Period} min)",
            this.GetPrimaryKeyString(), name, dueInMinutes, repeatEveryMinutes);

        return $"Reminder '{name}' scheduled: first firing in {dueInMinutes} minute(s), " +
            $"repeating every {repeatEveryMinutes} minute(s).";
    }

    // A reminder due at a wall-clock time in the user's stored zone (frozen into the reminder). Registered with
    // dueTime = time to the first occurrence and a heartbeat period (see SchedulingLimits); the tick is state-driven.
    private async Task<string> ScheduleClockPromptAsync(string name, string prompt, Timing timing, AppJob? app)
    {
        // Read fresh: the activation-time profile snapshot is stale for the life of the activation.
        var zoneId = (await GrainFactory.GetGrain<IUserProfileGrain>(_userId).GetAsync()).TimeZone;
        if (string.IsNullOrWhiteSpace(zoneId))
        {
            return "I don't know the user's timezone yet, so I can't schedule a clock time. Ask them to set it " +
                "in Preferences (Settings > Preferences > Timezone), or use relative timing " +
                "(dueInMinutes + repeatEveryMinutes) instead.";
        }

        var now = _timeProvider.GetUtcNow();
        if (!ReminderSchedule.TryCreate(zoneId, timing.At, timing.Repeat, timing.Every, timing.DaysOfWeek, now, out var schedule, out var error))
        {
            return error;
        }

        var first = schedule!.NextOccurrence(now);
        if (first is null)
        {
            return "That schedule has no future occurrence.";
        }

        await this.RegisterOrUpdateReminder(
            name,
            SchedulingLimits.DueTimeFor(first.Value, now),
            TimeSpan.FromMinutes(SchedulingLimits.HeartbeatMinutes), CancellationToken.None);

        _state.State.ScheduledPrompts[name] = new ReminderInfo(
            name, prompt, 0, 0, now, TimesFired: 0, Schedule: schedule, NextDueUtc: first,
            AppName: app?.App, AppInput: app?.Input);
        await _state.WriteStateAsync(CancellationToken.None);

        _logger.LogInformation(
            "Agent grain {GrainKey} scheduled clock reminder '{Reminder}' ({Schedule}), first at {First:o}",
            this.GetPrimaryKeyString(), name, schedule.Describe(), first);

        return $"Reminder '{name}' scheduled: {schedule.Describe()}; first on {schedule.FormatLocal(first.Value)}.";
    }

    /// <summary>
    /// The state-driven tick of a clock-time reminder: decides whether this tick runs the prompt. Idempotent — a tick
    /// before <see cref="ReminderInfo.NextDueUtc"/> (a stray or duplicate one) does nothing. A recurring reminder is
    /// re-registered for its next occurrence and persisted BEFORE the run (at-most-once per occurrence); a one-shot
    /// stays registered until its turn has succeeded, so a failed run is retried by the next heartbeat inside the
    /// grace window. A late-beyond-grace occurrence, or one with no model to run on, is skipped.
    /// </summary>
    private async Task<bool> ClockOccurrenceShouldRunAsync(string reminderName, ReminderInfo info)
    {
        var schedule = info.Schedule!;
        var now = _timeProvider.GetUtcNow();
        var due = info.NextDueUtc ?? now;
        if (now < due)
        {
            return false;
        }

        if (!schedule.ZoneAvailable)
        {
            _logger.LogWarning(
                "Reminder '{Reminder}' on {GrainKey}: timezone {Zone} is not available on this host; using UTC.",
                reminderName, this.GetPrimaryKeyString(), schedule.TimeZoneId);
        }

        if (!schedule.IsOnce)
        {
            var next = schedule.NextOccurrence(now);
            if (next is null)
            {
                await DropClockReminderAsync(reminderName);
                return false;
            }

            await this.RegisterOrUpdateReminder(
                reminderName,
                SchedulingLimits.DueTimeFor(next.Value, now),
                TimeSpan.FromMinutes(SchedulingLimits.HeartbeatMinutes), CancellationToken.None);
            _state.State.ScheduledPrompts[reminderName] = info with { NextDueUtc = next };
            await _state.WriteStateAsync(CancellationToken.None);
        }

        var late = now - due > TimeSpan.FromMinutes(SchedulingLimits.GraceMinutes);
        // An app needs no model to run.
        if (!late && (info.AppName is not null || await ReminderCanRunAsync(reminderName)))
        {
            return true;
        }

        _logger.LogWarning(
            "Reminder '{Reminder}' on {GrainKey} skipped an occurrence due {Due:o} ({Why}).",
            reminderName, this.GetPrimaryKeyString(), due, late ? "too late" : "no model");
        if (schedule.IsOnce)
        {
            await DropClockReminderAsync(reminderName);
        }

        return false;
    }

    // Removes a clock-time reminder: the registration first, then the entry, so a crash between the two leaves a
    // harmless orphan entry rather than a registration that ticks forever with no metadata.
    private async Task DropClockReminderAsync(string name)
    {
        var reminder = await this.GetReminder(name, CancellationToken.None);
        if (reminder is not null)
        {
            await this.UnregisterReminder(reminder, CancellationToken.None);
        }

        _state.State.ScheduledPrompts.Remove(name);
        await _state.WriteStateAsync(CancellationToken.None);
    }

    /// <summary>
    /// The write after a reminder's turn: re-reads the entry and merges ONLY <c>TimesFired</c>, because the tick
    /// advanced <c>NextDueUtc</c> before the run and an old copy would overwrite it (and re-insert a removed one-shot).
    /// A one-shot that has now succeeded is unregistered and removed. The caller persists the state.
    /// </summary>
    private async Task RecordReminderFiredAsync(string name)
    {
        if (!_state.State.ScheduledPrompts.TryGetValue(name, out var current))
        {
            return;
        }

        if (current.Schedule is { IsOnce: true })
        {
            var reminder = await this.GetReminder(name, CancellationToken.None);
            if (reminder is not null)
            {
                await this.UnregisterReminder(reminder, CancellationToken.None);
            }

            _state.State.ScheduledPrompts.Remove(name);
            return;
        }

        _state.State.ScheduledPrompts[name] = current with { TimesFired = current.TimesFired + 1 };
    }

    /// <summary>
    /// Agent tool: cancels a single scheduled reminder by name. Exposed to the model as
    /// <c>cancel_scheduled_prompt</c>; see <c>Skills/scheduledprompt/SKILL.md</c> for guidance.
    /// </summary>
    private async Task<string> CancelScheduledPromptAsync(
        [Description("The name of the reminder to cancel — the same short identifier used when it was scheduled.")] string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Tell me which reminder to cancel by its name.";
        }

        if (!_state.State.ScheduledPrompts.ContainsKey(name))
        {
            return $"There is no scheduled reminder named '{name}' in this conversation.";
        }

        // The durable reminder keeps ticking unless it is explicitly unregistered —
        // clearing the state entry alone would leave it firing (see PurgeAsync).
        var reminder = await this.GetReminder(name, CancellationToken.None);
        if (reminder is not null)
        {
            await this.UnregisterReminder(reminder, CancellationToken.None);
        }

        _state.State.ScheduledPrompts.Remove(name);
        await _state.WriteStateAsync(CancellationToken.None);

        _logger.LogInformation(
            "Agent grain {GrainKey} cancelled reminder '{Reminder}'",
            this.GetPrimaryKeyString(), name);

        return $"Reminder '{name}' cancelled.";
    }

    /// <summary>
    /// Agent tool: cancels every scheduled reminder for this conversation. Exposed to the
    /// model as <c>cancel_all_scheduled_prompts</c>; see <c>Skills/scheduledprompt/SKILL.md</c>.
    /// </summary>
    private async Task<string> CancelAllScheduledPromptsAsync()
    {
        if (_state.State.ScheduledPrompts.Count == 0)
        {
            return "There are no scheduled reminders to cancel in this conversation.";
        }

        var count = _state.State.ScheduledPrompts.Count;

        // Durable reminders must each be unregistered explicitly, or they keep firing
        // after the state is cleared (same reason PurgeAsync iterates them).
        // Except the retention sweep (ADR 0140), the mail-watch tick (ADR 0162) and a background run's crash backstop (ADR 0165): they are not the model's to cancel.
        foreach (var reminder in await this.GetReminders(CancellationToken.None))
        {
            if (reminder.ReminderName != RetentionLimits.SweepReminderName && reminder.ReminderName != MailWatchLimits.ReminderName
                && reminder.ReminderName != BackgroundRunLimits.ReminderName)
            {
                await this.UnregisterReminder(reminder, CancellationToken.None);
            }
        }

        _state.State.ScheduledPrompts.Clear();
        await _state.WriteStateAsync(CancellationToken.None);

        _logger.LogInformation(
            "Agent grain {GrainKey} cancelled all {Count} scheduled reminder(s)",
            this.GetPrimaryKeyString(), count);

        return $"Cancelled {count} scheduled reminder(s).";
    }
}
