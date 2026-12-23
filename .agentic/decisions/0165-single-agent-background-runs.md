---
id: 0165
date: 2026-12-12
status: accepted
tags: [background-runs, agents, tools, selection, chat-turns, push, turn-context, restart, untrusted, no-migration]
supersedes: []
extends: [0021, 0106, 0115, 0153]
amends: [0115, 0039, 0040]
amended_by: [0175]
---

# A chat can detach one prompt to run as a single-agent background run in its own linked chat

> **Amended by [ADR 0175](0175-in-flight-index-and-janitor.md) (2026-12-23): an interrupted run is now re-driven ONCE.** Decision 5 ("never re-drive") and the rejected "auto re-driving would run tools twice" no longer hold as written: when the interrupted turn's log shows read-only tools alone (an allowlist; any other tool, or one that started and never ended, blocks it), a live replica starts one new turn seeded from that log (the Continue framing, as data) and pushes a constant notice. A second interruption, or any side-effecting tool, still ends the run Interrupted as described below.

## Context
A fleet task (ADR 0097/0115) is a team: planner, workers, judge. That is heavy for "run this one prompt for 20 minutes and
tell me". A chat turn has no maximum duration, a detached one (`EnqueuePromptAsync`, ADR 0022) has no stop handle and no
status, and a person cannot watch it. Decided with the user on 2026-12-12.

## Decision
**A background run is a normal single-agent chat turn in a NEW conversation, started server-side, with only its result
posted back to the originating chat.** Entry points: the selectable tool `run_in_background(task)` (key `background`,
appended last in `ToolCatalog`) and a composer toggle that POSTs `/api/chat/background`.

1. **Runtime = `ChatTurnRunner` (ADR 0153), with a completion seam.** The run is pumped by the same detached pump as a browser turn,
   so it gets the store-backed status, heartbeat, live `TurnFeed` and the "a running turn shows when the chat is opened" front end
   for free. `ChatTurnRunner.StartAsync` gains an optional completion callback carrying `Completed|Failed|Interrupted` and whether
   the turn was stopped (the terminal `Done` event's `Stopped` flag). Existing callers pass nothing.
2. **A third turn flavour: `TurnContext.ForChat(..., backgroundRunMaxToolIterations)`** (no separate factory; `ForBackgroundResult()` is the result turn's). Neither `interactive: true` (it would run follow-up suggestions, the
   hosted-search switch, MCP reauth notices and elicitation, none of which has a reader) nor the gateway's `interactive: false` (the
   stop handle `_turnCts` is published only for an interactive turn, so Stop and the duration watchdog would be silent no-ops). It has
   the non-interactive semantics AND publishes the stop handle (`Interactive || BackgroundRun`). `IAgentGrain.ChatAsync` gains a
   trailing `int? backgroundRunMaxToolIterations` parameter: null for every ordinary caller, a value marks the run AND carries its cap, so
   the grain needs no option dependency (grain interface change; every caller keeps compiling through the default).
3. **The child's tools are the user's selection MINUS `background` and `fleet`, enforced by refusal inside those tools** (the agent is composed once per activation, so the model still sees them but can never use them). It cannot start a background run or a fleet task
   (loop guard). **Copilot-kind chats and agents are refused** (their shell/file tools are auto-approved, ADR 0107, so an unattended
   run is not acceptable). The child's model is bound as a new chat binds it.
4. **Limits (v1):** `BackgroundRuns:MaxDurationMinutes` = 30 (a watchdog calls the same `StopAsync` as the Stop button),
   `MaxToolIterations` = 25 (a per-call cap for background runs only; the framework's own cap is 40, so this is the one that applies; past it the tools are removed, the model answers with what it has and a notice is appended, and the run ends `Completed`, not `Stopped`), one running run per user, `MaxConcurrentRuns` = 2 globally.
   **These are independent budgets**: they do not share a limiter with fleet tasks (`Fleet:MaxConcurrentTasks`) or gateway turns
   (`MaxConcurrentTurns`). During an ACA revision rollover two replicas overlap and allow 2x the caps: accepted, the same posture as
   ADR 0111. **No Blob lease**: unlike the gateway's outbound connection the state is per grain and durable, and finalisation is idempotent.
5. **Restart semantics: mark interrupted, tell the origin, never re-drive** (re-driving would run tools twice, ADR 0153). A graceful
   shutdown finalises from the runner's completion callback. A crash is covered by a reserved `__bgrun` reminder on the child grain
   (pattern `__mailwatch`, ADR 0162): it fires after `MaxDuration` plus a grace, reads the DURABLE turn state (`StoreReader` status and
   heartbeat, never the in-process registry, which is empty on the other replica during a rollover) and finalises `Interrupted` only if
   the run is still `Running` and the turn is terminal or its heartbeat is older than 45 s. It is idempotent, runs no model turn and
   unregisters itself. **Reporting latency after a crash is up to the deadline**, not the crash moment.
6. **Delivery = `IAgentGrain.ReceiveBackgroundResultAsync` (`[OneWay]`, a copy of `ReceiveFleetResultAsync`).** The result is framed
   (`<background-result>`) and cut to 12,000 chars, and is **untrusted data fed to an origin chat that has tools**: the same exposure as
   a fleet result (ADR 0115), with the same mitigation (the result turn is marked, so it cannot start another run). ONE constant-text push
   ("Background run finished", deep link to the child chat, never content); the origin result turn's away-reply push is suppressed.
7. **A per-user run index grain** (capped at 50, newest first) backs `GET /api/chat/background` and the origin's "running in background"
   row after F5.
8. **Not an ADR 0013 extension:** the same providers see the same content as in the origin chat; no new third party.
9. **Rule 12 (single replica) is extended**: the in-process run registry, the per-user/global counters and the duration watchdog are
   in-process.

## Alternatives considered
- **A fleet "single agent" mode** — the planner must submit a team (`NoTeamResult` fails the task); a no-team mode would put a second
  semantics into a 2k-line service and inherit its Blob store/SSE for no gain.
- **`EnqueuePromptAsync` as the runner** — `[OneWay]`, no stop handle, no status: it can neither be stopped nor observed.
- **A fork of the origin** — `CreateForkAsync` refuses while a run is in flight and the tool is called from inside one. v2 can seed the
  toggle path from a fork when the origin is idle.
- **Provider-side background mode** — needs `store: true`, which conflicts with ADR 0014.
- **A startup scan to recover interrupted runs** (ADR 0097 decision 3) — the reminder is not a scan; it is per-run and durable.
- **Auto re-driving an interrupted run** — would run tools twice.

## Consequences
- A person can hand off one long prompt, watch it as a normal chat, stop it, and get the result back in the origin chat plus one push.
- **ADR 0115's "a task interrupted by a restart never notifies" does not hold for background runs**; it is unchanged for fleet tasks.
  ADR 0097 decision 3 (no startup scan) is not in conflict: the backstop is a reminder, not a scan.
- A grain interface change (`ChatAsync`) and a runner change (`ChatTurnRunner` completion seam).
- Caps are advisory under a rollover overlap (2x) and a crash is reported only at the deadline.
- Spec: `.agentic/specs/completed/plan-background-runs.md`.
