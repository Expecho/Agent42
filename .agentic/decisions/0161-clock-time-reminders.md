---
id: 0161
date: 2026-12-01
status: accepted
tags: [scheduling, reminders, orleans, timezone, profile, tools, no-migration]
supersedes: []
amends: []
extends: [0005, 0021, 0034, 0106, 0140]
amended_by: []
---

# Clock-time reminders: a per-user timezone, calendar recurrence, a true one-shot

## Context
`schedule_prompt` took "N minutes from now, repeating every M minutes". A user could not say "every weekday at 07:30" or
"remind me tomorrow at 15:00": the model had to turn that into minutes using `get_date`, which returned **server** time, and a
fixed period drifts across DST. There was also no one-shot (the skill told the model to use a huge interval and warn the user).

Orleans reminders have a fixed period (one-minute floor), always recur, and **a missed tick is not replayed**. Measured on
Orleans 10.4.2 (the repo's pin) with a throwaway spike, in-memory reminder service, `MinimumReminderPeriod` lowered to 1 s and a
process-static `IReminderTable`:
- Re-registering the same name inside `ReceiveReminder` (due 2 s / period 5 s, then due 8 s / period 60 s inside tick 1) ticked at
  2.0 s and 10.0 s only: one tick at the new due time, no stray tick from the old period.
- Unregistering inside `ReceiveReminder` (due 2 s / period 4 s, unregistered in tick 2) ticked at 2.0 s and 6.0 s and never again.
- A silo down across the due time (due 20 s / period 30 s, stopped at 3.7 s, restarted at 27.0 s) had **no catch-up tick**: the next
  tick was the next `StartAt + N * Period` boundary (50.5 s).
- The source agrees (`LocalReminderService`, v10.4.2): `CalculateNextTickTime` returns `StartAt` if `now <= StartAt`, else the next
  period boundary; `Update` bumps `_scheduleVersion`, which discards the old schedule.

## Decision
1. **Timezone = a stored per-user setting**, `UserProfile.TimeZone` (`[Id(5)]`, an IANA id, null = never set). The browser fills it
   silently the first time it is empty; Settings > Preferences edits it. An unknown id on save **keeps the stored zone** (the endpoint
   does `current with {...}`, so storing null would let a bad client value erase a good zone). Rejected: the model passes an id
   (works only with a browser attached, useless from chat apps and `/api/agent-run`).
2. **One tool, extended.** `schedule_prompt` keeps `name`, `prompt`, `dueInMinutes`, `repeatEveryMinutes` (now optional) and gains
   `at`, `repeat`, `every`, `daysOfWeek`. No new tool name, so `ToolCatalog` and the `scheduling` key are untouched (no "lands OFF"
   problem). Two mutually exclusive modes; the tool says exactly what is wrong when they are mixed or neither is given.
3. **Recurrence** = `once` (a true one-shot, the default), `daily`, `weekdays`, `weekly` (+ days), `monthly`, each with `every` N
   (max 100; 1 for `once`/`weekdays`). Rejected: cron (a parser dependency, and models write cron badly).
4. **A reminder freezes its zone at schedule time.** Changing the profile zone later affects only new reminders.
5. **Calendar maths** lives in `ReminderSchedule` (pure). A nonexistent local time (spring-forward gap) resolves to the first valid
   instant after the gap, an ambiguous one (fall-back) to the first occurrence; monthly on the 29th-31st clamps without moving the
   anchor day; "every N" counts from the local date of the first occurrence. The next occurrence is computed from the schedule, never
   from "now", so it does not drift.
6. **Orleans registration = `dueTime` to the next occurrence, `period` = a 60-minute heartbeat** (`SchedulingLimits`). Orleans ticks
   only at `StartAt + N * Period` and the handler re-registers with a new `StartAt` at every due tick, so the hourly boundaries are
   never reached while the app is up: **the heartbeat costs nothing in steady state**. It fires only after a missed due time or a
   failed handler, which makes an outage recover within about an hour.
7. **The tick is idempotent and state-driven**, deciding on the persisted `ReminderInfo.NextDueUtc` and `_timeProvider`, not on
   `TickStatus` (tests pass `default`): before the due time it does nothing (no model, no usage, no push). A recurring reminder is
   re-registered and persisted **before** the run (at-most-once per occurrence: a crash between the two loses that one occurrence). A
   one-shot stays registered until its turn has **succeeded**, so a failed turn is retried by the next heartbeat inside the grace window.
8. **Late fire:** an occurrence at most **120 minutes** late runs; a later one is skipped (a warning log; a recurring reminder moves
   on, a one-shot is dropped), with no model, push, webhook or chat delivery. A grain with no model also skips the occurrence, but the
   schedule still advances (or the reminder would re-fire every heartbeat).
9. **The post-run write merges only `TimesFired`.** `RunReminderAsync` used to write `info with { TimesFired + 1 }` from the entry
   captured at the top; with the due time persisted before the run that would overwrite the advanced `NextDueUtc` and re-insert a
   removed one-shot. It re-reads the entry and does nothing if it is gone.
10. **`get_date` is zone-aware** (the user's local time and zone id when one is stored, today's `DateTime.Now` otherwise), read fresh
    per call. The fleet analyzer's own `get_date` is unchanged.
11. **State shape (rule 2).** `ReminderInfo` gains trailing `[Id(6)] ReminderSchedule? Schedule` and `[Id(7)] DateTimeOffset?
    NextDueUtc`, null for a legacy reminder, which takes the unchanged path. `ReminderSchedule` is a flat-namespace
    `[GenerateSerializer]` record with an alias and only primitives. No migration.

## Relation to ADR 0034
Not an amendment. Its "Scheduling is refused" sentence is unchanged: the incognito refusal is still the first statement of the tool,
so a clock-time reminder, like a relative one, is never created in an incognito chat.

## Consequences
- A one-shot that falls inside an outage longer than 120 minutes is silently lost (logged only). Accepted.
- A recurring reminder loses one occurrence if the process dies between the advance and the run.
- A host without a tz database falls back to UTC at fire time (logged); scheduling refuses with a clear message. The shipped runtime
  image has `/usr/share/zoneinfo` (checked on `mcr.microsoft.com/dotnet/aspnet:11.0`).
- Single replica (rule 12): two replicas cannot both activate one grain, so the idempotent tick has no real race.
