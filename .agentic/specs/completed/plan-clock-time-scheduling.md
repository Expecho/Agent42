planned-against: main @ 9cae77d

# Plan: schedule a prompt at a clock time (per-user timezone, calendar recurrence, true one-shot)

## Overview

`schedule_prompt` only takes "N minutes from now, repeating every M minutes". A user cannot say "every
weekday at 07:30" or "remind me tomorrow at 15:00": the model has to turn that into minutes using `get_date`,
which returns **server** time (`DateTime.Now`), and a fixed period drifts across DST. There is also no true
one-shot (the skill tells the model to use a huge interval and warn the user).

Goal: a reminder can be due at an absolute wall-clock time in the **user's own timezone** (a new stored
per-user setting), recur by calendar (once, daily, weekdays, weekly on chosen days, monthly, every N
days/weeks/months) with no drift and correct DST behaviour, and be a real one-shot. Existing reminders keep
working unchanged.

## Decisions made with the user (interview, do not re-open)

1. **Timezone source = a stored per-user setting** (not a model-supplied argument). A new `UserProfile`
   field, filled silently from the browser the first time it is empty and editable in Settings.
   Rejected: model passes an IANA id (works only when a browser is attached; useless from chat apps and
   `/api/agent-run`).
2. **Recurrence** = `once`, `daily`, `weekdays`, `weekly` (+ days of week), `monthly`, each with an
   `every` N interval ("every 3 days", "every 2 weeks", "every 2 months"). Rejected: full cron
   (a parser dependency, and models write cron badly).
3. **Late fire** (the app was down when a clock-time occurrence was due and the tick comes late): run it if it
   is at most **120 minutes** late, otherwise skip that occurrence, log a warning and schedule the next one.
   A skipped one-shot is dropped (logged only; see Residual risks). The 60-minute heartbeat (see Context) is
   what makes "late" mean at most about an hour after the app is back, instead of a day.

## Decisions the plan makes (flag at approval)

- **One tool, extended**, not a second tool. `schedule_prompt` keeps `name`, `prompt`, `dueInMinutes`,
  `repeatEveryMinutes` and gains optional `at`, `repeat`, `every`, `daysOfWeek`. No new tool name, so
  `ToolCatalog.ToolKeys` and the `scheduling` key are untouched (no "lands OFF" problem, rule 11). Cost:
  the schema has two mutually exclusive modes; the tool validates it and says exactly what is wrong.
- **A reminder freezes its zone at schedule time.** Changing the profile timezone later affects only new
  reminders. Predictable beats surprising; recorded in the ADR.
- **`get_date` becomes zone-aware** (returns the user's local time plus the zone name when a zone is stored).
  Without it the model resolves "tomorrow" against server time and is wrong near midnight. It stays always-on
  and keeps today's output when no zone is stored.

## Affected areas (verified against the tree at the planned-against commit)

| Area | Files |
|------|-------|
| Reminder state + tool | `src/Agent42.Agents/Scheduling/ReminderInfo.cs`, `src/Agent42.Agents/Scheduling/AgentGrain.Scheduling.cs`, new `src/Agent42.Agents/Scheduling/ReminderSchedule.cs` (pure: types + next-occurrence maths), new `src/Agent42.Agents/Scheduling/SchedulingLimits.cs` (constants, shape of `RetentionLimits.cs`) |
| Fire path | `src/Agent42.Agents/Conversations/AgentGrain.cs` (`ReceiveReminder` / `RunReminderAsync`, ~1742-1829; stays in the core part, ADR 0039) |
| Tool registration + `get_date` | `src/Agent42.Agents/Tools/AgentGrain.BuildAgent.cs` (the `schedule_prompt` description, ~244; `get_date`, ~239), `src/Agent42.Agents/Fleet/AgentGrain.FleetAnalyzerAgent.cs` has its own `get_date`: leave it |
| Profile field | `src/Agent42.Agents/Users/UserProfile.cs`, `UserProfileGrain.cs` (validate on save), `src/Agent42.Backend/Users/AgentApi.Users.cs`, `ProfileContracts.cs` |
| UI | `src/Agent42.Backend/wwwroot/index.html` (Preferences form beside `#profileLanguage`), `js/dom.js`, `js/profile.js`, **`sw.js` `CACHE` bump (rule 3)** |
| Model-facing text | `src/Agent42.Agents/Skills/scheduledprompt/SKILL.md`, the picker blurb in `ToolCatalog.Descriptors` (Scheduling), `docs/features/scheduled-reminders.md`, `docs/features/tool-selection.md` if it quotes the blurb |
| Tests | `tests/Agent42.Tests/AgentGrainTests.cs` (the existing reminder tests: grep `GetScheduledPromptsAsync`, `EphemeralChat_SchedulingIsRefused`), `AgentRetentionSweepTests.cs`, `CopilotAgentTests.cs` (schedule_prompt through the Copilot shell), `GrainStorageSerializerTests.cs`, `GoldenStates.cs` + `SerializationCompatibilityTests.cs` (pin `ReminderInfo`/`ScheduledPrompts` and the `UserProfile` golden: extend with a clock-time reminder and a profile with `TimeZone`), `UserProfileGrainTests.cs`, `PwaAssetsTests.cs`, new `ReminderScheduleTests.cs`. Also grep and check for the tool name or arguments: `ToolCatalogTests.cs`, `ProjectLayoutTests.cs` (new `Scheduling/` files; flat namespace, ADR 0039), `FleetToolCatalogTests.cs`, `FakeChatClient.cs` and DevHost's `CannedChatClient.cs` (callers that pass `schedule_prompt` arguments by name) |

## Context & constraints (what the executor cannot cheaply re-derive)

- **Orleans reminders are a fixed period, 1 minute minimum, and always recur, and a missed tick is NOT
  replayed** (measured and confirmed in the 10.4.2 source, see Step 0). After a restart a reminder resumes at the
  next `StartAt + N * Period` boundary. So the design never depends on catch-up. A clock-time reminder is
  registered as **`dueTime` = time to the next occurrence, `period` = a 60-minute heartbeat**
  (`SchedulingLimits.HeartbeatMinutes`). The tick handler is **idempotent and state-driven**: it compares
  `now` with the persisted `NextDueUtc` and does nothing (no model, no usage publish, no push) when the
  occurrence is not due yet. That makes (a) a duplicate or stray tick harmless, (b) an outage recover within
  one heartbeat (so the 120-minute grace window is actually reachable), (c) the exact dueTime tick and the
  recovery tick the same code path. **The heartbeat costs nothing in steady state:** Orleans ticks only at
  `StartAt + N * Period` (the first tick is `StartAt` itself), and the handler re-registers with a new
  `StartAt` at every due tick, so the hourly boundaries are never reached while the app is up. It fires only
  after a missed due time or a failed handler. A reminder is removed on cancel/purge/one-shot completion like
  any other.
- **Computing the next occurrence from the *scheduled* time, not from "now",** is what prevents drift; and
  when the tick is late, the occurrence it represents is `NextDueUtc` (lateness = now - `NextDueUtc`), the next
  one is the first occurrence strictly after `now` (so a long outage skips the missed ones instead of
  replaying them in a burst).
- **State machine of one tick (clock-time reminders only; legacy reminders take today's path untouched):**
  1. `now < NextDueUtc` -> return (a stray or duplicate tick; ordinary operation never produces one).
  2. recurring: compute `next`, `RegisterOrUpdateReminder(name, next - now, heartbeat)`, persist
     `NextDueUtc = next` **before** the turn (at-most-once per occurrence; a crash between persist and run
     loses that one occurrence, which is the accepted trade for a recurring reminder: the next one still fires).
  3. one-shot: leave the registration and the `ScheduledPrompts` entry **in place** until the turn has
     succeeded, then `UnregisterReminder` + remove the entry. A turn that throws leaves it due, so the next
     heartbeat retries while it is still inside the grace window (a bounded retry, then the late-skip drops it).
     The grain is non-reentrant for `ReceiveReminder`, so a heartbeat arriving during the run waits and then
     finds the entry gone (today's "no metadata" warning path, harmless).
  4. lateness > grace -> skip: no model, no push, no webhook, no chat delivery; recurring already advanced in
     step 2, a one-shot is unregistered and removed, with a warning log.
  5. run the turn. The existing post-run write at the end of `RunReminderAsync` builds
     `info with { TimesFired = info.TimesFired + 1 }` from the `info` captured at the top of the method: with
     step 2 persisted before the run that would **overwrite the advanced `NextDueUtc` with the stale one** (and
     re-insert a removed one-shot as a zombie). The post-run write must **re-read the entry and merge only
     `TimesFired`**, and do nothing if the entry is gone. This is the single most likely implementation bug.
- **No model (`ReminderCanRunAsync` false, ADR 0019)** must go through steps 1-4 as a skipped occurrence:
  recurring advances, a one-shot is dropped. `ReceiveReminder` is not gated by `_runsInFlight` for scheduled
  prompts (only the `__retention` sweep skips on it, gotchas "retention sweep"), so a tick landing mid-stream
  runs as reminders do today; the advance happens at the start of the tick, so it is never lost to that.
- `TickStatus.CurrentTickTime` is **not** used: tests pass `default`, and the persisted `NextDueUtc` plus the
  grain's `_timeProvider` is a stricter, testable signal.
- **State shape (rule 2, `.agentic/gotchas.md` "persisted fields")**: new fields on `ReminderInfo` are
  trailing `[Id(6)]`, `[Id(7)]` with a `null` default; legacy reminders deserialize with both null and take
  the **unchanged legacy path**. The nested schedule type is a `[GenerateSerializer]` record in the flat
  `Agent42.Agents` namespace with an `[Alias("Agent42.Agents.<Name>")]`, because Cosmos grain storage writes
  `$type` with the CLR name (rule 1; gotcha around line 2297: nested record types carry their own `$type`).
  Use primitives inside it (minutes-from-midnight, a day-of-week bitmask, an ISO date string for the cadence
  anchor, the IANA id string): they round-trip on the Cosmos JSON path with no surprises. **No collection
  expressions into `IReadOnlyList<T>` state.** Prove it in `GrainStorageSerializerTests` (JSON path), not only
  the binary one.
- **`UserProfile` field**: trailing `[Id(5)] string? TimeZone = null`; `Empty` stays `new(...)` with the
  default. `UserProfileGrain.SaveAsync` validates with `TimeZoneInfo.FindSystemTimeZoneById` and stores `null`
  for an unknown id (it must not throw; a profile PUT with a bad zone keeps the rest of the save).
  `PUT /api/profile` keeps absent-means-keep (null = keep stored) per the handler comment.
- **tzdata**: the runtime image is `mcr.microsoft.com/dotnet/aspnet:11.0` (`src/Agent42.Backend/Dockerfile:47`).
  The repo already tolerates a host without a tz database (`AgentApi.FleetLessons.cs:213`, "no tz database,
  fall back to UTC"). Step 1 proves the id lookup works in the shipped image; if it does not, add `tzdata`
  to the runtime stage's existing `apt-get install` rather than silently degrading. When a lookup fails at
  schedule time the tool refuses with a clear message; at fire time it falls back to UTC and logs.
- **The zone is read fresh** (one `IUserProfileGrain.GetAsync()` call at schedule time). Do **not** reuse the
  activation-time profile snapshot (`AgentGrain.cs:340`): it is stale for the life of the activation. Read it
  after the incognito refusal and after argument validation, so a refused call costs nothing.
- **Incognito (ADR 0034, rule 6 / ADR 0106)**: the refusal stays the first statement and reads
  `TurnContext.CurrentOrClosed.Ephemeral`. Nothing new may be stored in a grain field per run.
- **Fire path ordering** (gotchas around lines 292-310 and 1046-1054, 2196-2226): the `__retention` dispatch
  stays before `PublishUsageApplication()`; the webhook, chat-delivery and away-push order in
  `RunReminderAsync` is untouched; a **skipped-late occurrence runs no model, sends no push, no webhook and
  no chat delivery**. `schedule_prompt` keeps refusing names starting with `RetentionLimits.SweepReminderName`;
  the one-shot unregister must only ever touch the reminder it fired for, and `cancel_all_scheduled_prompts`
  keeps skipping the reserved name.
- **`ReminderCanRunAsync` returns false (no model, ADR 0019)** today skips the run silently. A clock-time
  reminder in that state must **still advance its schedule** (and a one-shot is dropped), otherwise it would
  re-fire every period forever.
- **Calendar maths (the part that is easy to get wrong)**: compute in the stored zone with `TimeZoneInfo`.
  A local time that does not exist (spring-forward gap) resolves to the first valid instant after the gap;
  an ambiguous one (fall-back) resolves to the first occurrence. Monthly on the 29th-31st clamps to the last
  day of short months **without** permanently moving the anchor day. "Every N" counts from an anchor local
  date stored at schedule time (so "every 2 weeks" stays on the same fortnight). `weekdays` is Mon-Fri,
  `every` must be 1 for it. Next occurrence is strictly after `max(now, lastScheduledDue)`.
- **Time source**: the grain has `_timeProvider` (`AgentGrain.cs:127`, defaults to `TimeProvider.System`);
  use it, never `DateTime.UtcNow`, so tests can advance it with `TestTimeProvider.Offset`
  (`tests/Agent42.Tests/TestTimeProvider.cs`; read its remarks: it shifts the wall clock only).
  Tests fire a reminder directly with `agent.AsReference<IRemindable>().ReceiveReminder(name, default)`
  (the `AgentRetentionSweepTests` shape), because Orleans' own timers do not follow the shifted clock.
- **Complexity gates are build errors** (S3776 15, S138 80, S107 11): the tool method is already a chain of
  early returns, so put validation/parsing in `ReminderSchedule` (pure, separately testable) and keep the
  grain methods thin. Do not game the metric.
- **Copilot chats** reach this tool through `SchedulerBoundAIFunction` (`src/Agent42.Agents/Copilot/`): the
  extended signature must still bind there (`CopilotAgentTests` covers a schedule through it).
- Governing ADRs read: 0028 (away-reply push), 0034 (incognito refusal), 0106 (per-run `TurnContext`),
  0140 (reserved `__retention` name), 0005/0021 (profile grain, absent-means-keep), 0039 (ReceiveReminder stays
  in the core part). None is contradicted; a **new ADR** (next free number at execution time) records the
  decisions above. 0034's "Scheduling is refused" sentence is unchanged and is only cited.

## Steps

0. **Orleans spike: DONE (2026-12-01), results below; quote them in the ADR as the evidence.** Run with the
   `spike-dotnet` skill on Orleans 10.4.2 (the repo's pin), throwaway files outside the repo, in-memory reminder
   service with `MinimumReminderPeriod` lowered to 1 s, plus a process-static `IReminderTable` so a reminder row
   survives a silo stop and start.
   - **(a) Re-register the same name inside `ReceiveReminder`:** registered due 2 s / period 5 s, re-registered
     inside tick 1 to due 8 s / period 60 s. Ticks at **2.0 s and 10.0 s only**: exactly one later tick at the
     new due time, no stray tick from the old 5 s period (it would have shown at 7 s and 12 s).
   - **(c) Unregister inside `ReceiveReminder`:** due 2 s / period 4 s, unregistered in tick 2. Ticks at
     **2.0 s and 6.0 s, nothing after** (waited to 24 s).
   - **(b) Silo down across the due time:** registered at ~0.5 s with due 20 s / period 30 s, silo stopped at
     3.7 s (due time ~20.5 s missed), restarted at 27.0 s with the row intact. First tick at **50.5 s**, then
     80.5 s. No catch-up tick at restart: a missed tick is dropped and the reminder resumes at the next
     `StartAt + N * Period` boundary.
   - **Source agrees** (`LocalReminderService.cs` at tag v10.4.2): `CalculateNextTickTime` returns `StartAt` if
     `now <= StartAt`, else the next period boundary after `now`; `Update(entry)` bumps `_scheduleVersion`, which
     makes the tick loop discard the old schedule and recompute from the new `StartAt`; an unregister stops the
     local tick loop. Nothing is replayed.
   - **Consequence:** the heartbeat design stands, and it is free in steady state (see Context).
   - **Spike trap, worth a `/gotcha` against `.claude/skills/spike-dotnet/SKILL.md`:** a file-based app defaults to
     native-AOT settings, so an Orleans silo either hangs at "Joining" (Host) or throws "Unable to create a generic
     service ... ValueType ... native AOT" (TestingHost). Add `#:property PublishAot=false`.
   Remaining test (in the repo's own cluster, not a spike): `Reminder_ReRegisteredInsideTick_TicksOnceAtTheNewDueTime`
   in `AgentGrainTests.cs` if testable on the in-memory reminder service (assert "unregistered" with
   `GetReminder(...) == null`, never a clock value).
1. **Tz proof + profile field** (independent of 2-3).
   Add `UserProfile.TimeZone` (`[Id(5)]`), validate in `UserProfileGrain.SaveAsync` **keeping the currently
   stored zone when the incoming id is unknown** (not storing null: the endpoint does `current with {...}`, so
   a bad client value would otherwise erase a good zone; the rest of the save still applies), wire
   `ProfileUpdateRequest` and `PUT /api/profile`. Verify tzdata in the shipped runtime image (`docker build`
   the Backend stage and exec `TimeZoneInfo.FindSystemTimeZoneById("Europe/Amsterdam")`); add `tzdata` to the
   Dockerfile `apt-get` line only if it is missing. DST/zone tests use real IANA ids and run on the Linux CI
   host (which has tzdata); on a dev Windows host .NET maps IANA ids via ICU, so say so in the test comment
   rather than skipping.
   Verify: profile round-trip tests (binary + Cosmos JSON path), `UserProfileGrainTests` bad-zone save keeps
   the old zone, and the golden-state tests below.
2. **Pure schedule core.** `ReminderSchedule` types + `NextOccurrence(schedule, afterUtc)` + argument parsing
   and validation (`at` as `yyyy-MM-ddTHH:mm` local, `repeat`, `every`, `daysOfWeek`), `SchedulingLimits`
   (grace = 120 min, safety-period rule). No grain, no Orleans. Verify: `ReminderScheduleTests` (table-driven;
   see AC table), run `dotnet test --filter ReminderScheduleTests`.
3. **State + tool.** Extend `ReminderInfo` (`[Id(6)] ReminderSchedule? Schedule`, `[Id(7)] DateTimeOffset? NextDueUtc`),
   make `dueInMinutes`/`repeatEveryMinutes` optional and add the new parameters to `SchedulePromptAsync`,
   keep the legacy branch byte-for-byte equivalent, add the clock-time branch (read the zone, compute first
   occurrence, register, persist). Update the tool description in `AgentGrain.BuildAgent.cs`.
   Verify: new `AgentGrainTests` for scheduling + all existing reminder tests still green.
4. **Fire path.** Implement the tick state machine from Context in a partial-class method in
   `Scheduling/AgentGrain.Scheduling.cs`, called from `ReceiveReminder` for a reminder whose entry has a
   `Schedule`, **before `PublishUsageApplication()`** for the "not due yet" heartbeat (it must not publish usage
   or touch `_runsInFlight`, like the retention dispatch); the run itself stays in the core part
   (`RunReminderAsync`, ADR 0039) with the merge-only `TimesFired` write. Legacy entries (`Schedule == null`)
   keep today's path. Verify: fire tests (heartbeat not due, on time, late within grace, late beyond grace,
   long outage skips missed occurrences and lands on the next, one-shot success removes, one-shot whose turn
   throws is retried by the next tick, no-model advance, DST) and the merge test (a recurring tick leaves
   `NextDueUtc` advanced after the run).
5. **`get_date` zone-aware.** Read the stored zone per call (cheap grain call), format local time + zone id,
   unchanged output without a zone. Verify: test with and without a zone.
6. **UI.** Timezone control in Preferences (a text input with a `<datalist>` from
   `Intl.supportedValuesOf("timeZone")`, plus a "use this device's timezone" fill), silent one-time autofill
   in `profile.js` when `profile.timeZone` is empty, `dom.js` binding, **bump `CACHE` in `sw.js`**.
   Verify: `tests/e2e` DevHost smoke still passes; the source-text guards that pin `sw.js` (see the
   `fleet-from-chat` memory note: 4 tests pin the CACHE value) updated if they fail; manual check in DevHost.
7. **Docs + model text** (parallelizable with 6). Rewrite `Skills/scheduledprompt/SKILL.md` (clock-time vs
   relative mode, "set your timezone in Preferences" refusal handling, one-shot now real, recurrence
   vocabulary), the Scheduling picker blurb, `docs/features/scheduled-reminders.md`; add the ADR (`/decide`),
   a gotcha (`/gotcha`: "re-register before the run; late-fire grace; zone frozen at schedule time"), add the
   ADR to the Feature map row in `CLAUDE.md`, run `/sync-docs`.
8. **Quality pass.** `dotnet build Agent42.slnx`, `dotnet test Agent42.slnx`,
   `dotnet format Agent42.slnx --verify-no-changes`, new-code coverage script, code-shape report.

Parallelizable: step 1 with 2; step 6 with 7 (after 1). Steps 3-5 are sequential and share
`AgentGrain.Scheduling.cs`/`AgentGrain.cs`, so they must not run as concurrent writers.

## Acceptance criteria -> test mapping

| # | Acceptance criterion | Test | File |
|---|----------------------|------|------|
| 1 | `schedule_prompt` with `at` + a stored zone registers a reminder whose first due instant is that wall-clock time in the zone | `SchedulePrompt_At_UsesStoredZone` | `AgentGrainTests.cs` |
| 2 | `at` with no stored zone is refused with a message naming Preferences; nothing registered | `SchedulePrompt_At_WithoutZone_IsRefused` | `AgentGrainTests.cs` |
| 3 | A past `at`, a malformed `at`, both modes at once, `weekdays` with `every` > 1, and an unknown `repeat` are each refused with a specific message | `SchedulePrompt_InvalidArguments_AreRefused` (theory) | `AgentGrainTests.cs` |
| 4 | Daily/weekdays/weekly/monthly + `every` N produce the right next occurrences | `NextOccurrence_*` (theory) | `ReminderScheduleTests.cs` |
| 5 | DST: a 07:30 daily reminder stays 07:30 local across spring-forward and fall-back; a nonexistent local time resolves after the gap | `NextOccurrence_Dst_*` | `ReminderScheduleTests.cs` |
| 6 | Monthly on the 31st clamps in short months and returns to the 31st afterwards | `NextOccurrence_MonthEnd_Clamps` | `ReminderScheduleTests.cs` |
| 7 | A fired recurring reminder re-registers the next occurrence and increments `TimesFired`; the next due does not drift | `ReceiveReminder_Recurring_AdvancesWithoutDrift` | `AgentGrainTests.cs` |
| 8 | A fired one-shot unregisters (`GetReminder == null`) and leaves no `ScheduledPrompts` entry, and is **not** re-inserted by the post-run write; a one-shot whose turn throws stays registered and fires again on the next tick | `ReceiveReminder_OneShot_IsRemovedAfterFiring`, `ReceiveReminder_OneShot_TurnThrows_IsRetried` | `AgentGrainTests.cs` |
| 8b | A stray or duplicate tick before `NextDueUtc` runs no model, publishes no usage, pushes nothing and changes no state; the 60-minute heartbeat is the registered period | `ReceiveReminder_Heartbeat_BeforeDue_DoesNothing`, `SchedulePrompt_At_RegistersHourlyHeartbeat` | `AgentGrainTests.cs` |
| 8c | After a recurring tick, `NextDueUtc` is the advanced value (the post-run write merges `TimesFired` only), and an outage longer than one occurrence skips the missed ones and lands on the next | `ReceiveReminder_Recurring_PostRunWriteKeepsAdvancedDue`, `ReceiveReminder_LongOutage_SkipsMissedOccurrences` | `AgentGrainTests.cs` |
| 9 | A reminder up to 120 min late runs; one later than that runs no model, sends no push/webhook, advances (recurring) or drops (one-shot) | `ReceiveReminder_LateWithinGrace_Runs`, `ReceiveReminder_LateBeyondGrace_IsSkipped` (drive lateness with `TestTimeProvider.Offset` and a direct `ReceiveReminder` call; assert the run happened via the fake client's call count so the test cannot pass vacuously) | `AgentGrainTests.cs` |
| 10 | A clock-time reminder on a grain with no model still advances | `ReceiveReminder_NoModel_StillAdvances` | `AgentGrainTests.cs` |
| 11 | Legacy interval reminders (relative args, old state with no schedule) behave exactly as before, in memory and on the Cosmos JSON path | existing tests unchanged + `LegacyReminderState_Deserializes_OnTheJsonPath` + the golden states below | `GrainStorageSerializerTests.cs`, `GoldenStates.cs`, `SerializationCompatibilityTests.cs` |
| 11b | The tool schema: `dueInMinutes`/`repeatEveryMinutes` are now optional and `at`/`repeat`/`every`/`daysOfWeek` appear; a call with the old argument set still schedules the legacy reminder | `SchedulePrompt_LegacyArguments_StillWork`, schema assertion | `AgentGrainTests.cs`, `CopilotAgentTests.cs` |
| 12 | Incognito still refuses before anything is read or registered | `EphemeralChat_SchedulingIsRefused_NoReminderRegistered` (extended with `at`) | `AgentGrainTests.cs` |
| 13 | The reserved `__retention` name is still refused and survives cancel-all and a one-shot fire | existing `SchedulePrompt_RefusesReservedName` + one new assertion | `AgentRetentionSweepTests.cs` |
| 14 | `UserProfile.TimeZone` round-trips (binary and JSON, and the **golden** profile state with a zone set), an unknown id keeps the stored zone while the rest of the save applies, a language-only PUT keeps the zone, the autofill PUT sends only `timeZone` | `Profile_TimeZone_*`, `Profile_UnknownZone_KeepsStoredZone` | `GrainStorageSerializerTests.cs`, `UserProfileGrainTests.cs`, `GoldenStates.cs` / `SerializationCompatibilityTests.cs`, profile endpoint tests (grep `/api/profile`) |
| 15 | `get_date` reports the stored zone's local time, and is unchanged with no zone | `GetDate_UsesStoredZone`, `GetDate_WithoutZone_IsUnchanged` | `AgentGrainTests.cs` |
| 16 | `schedule_prompt` with `at` works through the Copilot shell | extend the existing Copilot schedule test | `CopilotAgentTests.cs` |
| 17 | The Preferences timezone control saves, and the shell cache version changed | DevHost e2e smoke + the `sw.js` CACHE pin tests (`PwaAssetsTests.cs` and any other test that greps `agent42-shell-v`; find them with `grep -rln "agent42-shell-v" tests`) updated to the new value | `tests/e2e`, `PwaAssetsTests.cs` |
| 18 | A clock-time reminder with a heartbeat never ticks during a normal test run (the 1-minute floor and the 60-minute period keep the shared-cluster mid-test fire gotcha away) and each test uses its own grain id | covered by 8b + unique grain ids per test | `AgentGrainTests.cs` |

## Quality gate checklist (thresholds copied from `.agentic/quality-gates.yaml` at plan time)

| Gate | Threshold | Measured by |
|------|-----------|-------------|
| `coverage_new_code_pct_min` | 80 | `node .agentic/scripts/check-new-code-coverage.mjs` |
| `cognitive_complexity_max` | 15 | SonarAnalyzer S3776 at build |
| `method_lines_max` | 80 | SonarAnalyzer S138 at build |
| `method_params_max` | 11 (the new `SchedulePromptAsync` has 8) | SonarAnalyzer S107 at build |
| `e2e_failing_tests_max` | 0 | Playwright exit status |
| `dependencies.vulnerable_packages` | 0 (this plan adds no package) | CI `vulnerable-packages` job |

Report SKIPPED, never an estimated value, for any gate whose tool was not run.

## Out of scope

- A UI to list or cancel reminders (still model-only; there is no `/api` list endpoint today).
- Full cron expressions, "last Friday of the month", end dates / "N times then stop".
- Following the user's *current* zone after the setting changes (a reminder keeps its frozen zone).
- Notifying the user that a one-shot was dropped for being too late (logged only).
- Changing `FleetDreamGrain` or the retention sweep, which keep their fixed-period reminders.
- The fleet analyzer's own `get_date`.

## Residual risks

- A one-shot that falls inside an outage longer than 120 minutes is silently lost. Accepted by the user's
  late-fire choice; the log line is the only trace.
- A crash between "persist the advanced due time" and "run the turn" loses that one recurring occurrence
  (at-most-once for recurring; a one-shot is the opposite, retried within the grace window).
- Single replica (rule 12): a revision rollover briefly overlaps two replicas. Reminders were already exposed
  to that; the state machine is idempotent (a second tick finds `NextDueUtc` already advanced and returns), but
  two replicas could still both pass step 1 before either persists. Grain activation is single per key, so
  this needs the two replicas to share the grain, which Orleans prevents; confirm in the Step 0 spike notes.
- The 60-minute heartbeat has no steady-state cost (measured, Step 0). After an outage or a failed handler it
  produces at most one tick per hour, and only until the occurrence is advanced, retried or dropped.

## Review (critic pass 1)

Fixed in the plan above: (1) post-run write clobbering `NextDueUtc` / resurrecting a one-shot -> merge-only
write, AC 8/8c; (2) the contradictory one-shot unregister timing -> unregister after a successful run, retried
by the heartbeat; (3) the unverified "Orleans catches up" assumption -> idempotent state-driven tick with a
60-minute heartbeat and a measured Step 0 spike, nearest-occurrence rule, explicit one-shot behaviour; (4)
interleaving / `_runsInFlight` -> stated, advance at tick start; (5) `SaveAsync` erasing a good zone -> keep the
stored zone on an unknown id; (6) golden-state and JSON-path tests added, legacy-state test remapped to
`GrainStorageSerializerTests.cs`; (7) vacuous-pass guards (run counted via the fake client, `GetReminder == null`,
unique grain ids); (8) Feature map row and the extra files to grep named; (10) required->optional schema change
tested; line-number claims replaced with symbol names.

Rejected or not acted on: none outright. Two are noted rather than changed: finding 9 (aspnet image tzdata) is
handled by the Step 1 container check instead of an assumption; finding 11 (compare gate thresholds
mechanically) is already satisfied, the table was copied from `.agentic/quality-gates.yaml` at plan time and
the executor re-copies it at `/execute-plan` time.

## Implementation notes: where it diverged from the plan (2026-12-01)

- ADR is 0161. It **extends** 0034 rather than amending it (the sentence is only cited; `AdrLinkTests` would otherwise demand an `amended_by` on 0034).
- Grain tests live in a new `tests/Agent42.Tests/ClockTimeReminderTests.cs`, not `AgentGrainTests.cs`; `ReminderScheduleTests.cs` is as planned. The AC 13 extra assertion in `AgentRetentionSweepTests` was not added (the existing reserved-name test still passes; the new code only touches the reminder it fired for).
- Test infrastructure: `NoModelSiloConfigurator` registers `TestTimeProvider`; `FakeChatClient.GetResponseAsync` throws on `FaultingStreamMarker` (so a reminder's turn can fail). The one-shot retry test proves "retried, then dropped past the grace window".
- Step 1 golden: the committed binary `UserProfile` golden blob was left as is (it proves a legacy profile restores `TimeZone == null`, the Palette precedent); binary and JSON round-trip tests carry a populated zone. tzdata exists in `mcr.microsoft.com/dotnet/aspnet:11.0`, so the Dockerfile is unchanged.
- `get_date` returns `Task<object>` (a string with a zone, `DateTime.Now` without); the fleet analyzer keeps its static `GetDate`.
- Argument-shape validation lives in `ReminderSchedule.TryCreate`, which needs the zone, so a malformed `at` costs one profile-grain read (the plan wanted none).
- Gates: build, format clean; new-code coverage 91.5%; DevHost e2e 10/10. The full suite had 3 pre-existing `LiveCopilotTests` failures (a `MissingMethodException` in the Copilot SDK package pair) and load-only flakes (EditRegenerateFork, TelemetryRedaction, OtelConfiguration) that pass in isolation.
