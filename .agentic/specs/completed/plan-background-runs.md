# Plan: single-agent background runs

planned-against: main @ 9ed426a

## Overview

Let a chat detach ONE prompt to run server-side as a normal single-agent turn (no fleet team, no planner/judge), then
post the result back into the originating chat and push a notification. Works with every provider (nothing about model
calls changes, `store:false` stays, ADR 0014 untouched). Why now: a fleet task is a team, which is heavy for "run this
one prompt for 20 minutes and tell me"; chat turns have no max duration, no stop for detached runs and no status.

Decisions made with the user (interview, 2026-12-12):

1. **Run location: a separate linked chat.** The run gets its OWN new conversation seeded with the task text; only the
   result goes back to the origin chat. (Fork rejected: `CreateForkAsync` refuses while a run is in flight, and the
   `run_in_background` tool is called from inside one. A fresh, self-contained task string is the same contract as
   `start_fleet_task`'s `task`.)
2. **Entry points: both** a model-invoked selectable tool `run_in_background` AND a composer "run in background" toggle.
3. **Limits in v1:** max duration, user stop button, tool-call/iteration cap, PLUS one running run per user and a small
   global cap (mirrors fleet; the user ticked the first three, the concurrency rule is the plan's addition: without it
   one user can fan out unbounded detached turns; flag it in the review if the user objects).
4. **Restart/rollover:** the run is marked `interrupted` and a short notice is posted to the origin chat. Never
   auto re-driven (it would run tools twice, ADR 0153).

## Affected areas (verified against the tree at 9ed426a)

- `src/Agent42.Agents/Fleet/{FleetTools,FleetToolLimits,IFleetLauncher}.cs` and `Agents/Tools/{ToolCatalog,AgentGrain.BuildAgent}.cs`:
  exemplar for a model-invoked "start something detached" selectable tool (ADR 0115). New sibling folder
  `src/Agent42.Agents/BackgroundRuns/`.
- `src/Agent42.Agents/Conversations/{TurnContext,AgentGrain,IAgentGrain,AgentGrainState}.cs`: new `TurnContext` flavour,
  `ReceiveBackgroundResultAsync` (copy of `ReceiveFleetResultAsync`), a trailing persisted `BackgroundRun` record on the
  run's own grain state.
- `src/Agent42.Backend/Conversations/{ChatTurnRunner,ChatTurnPump,ChatTurnRegistry}.cs`: the detached-pump shape to copy
  or call. `src/Agent42.Backend/ChatGateway/ChatTurnPipeline.Turn.cs:~166`: existing proof that `agentGrain.ChatAsync`
  runs with no browser attached.
- `src/Agent42.Backend/Fleet/{FleetConversationNotifier,FleetTaskNotifier}.cs`: delivery + constant-text push shape.
- `src/Agent42.Backend/Api/AgentApi.cs` + a new `AgentApi.BackgroundRuns.cs` partial (registered in `MapAgentApi`, see
  gotcha on `AgentApiReachabilityTests`).
- Registration: `Agent42SiloRegistration.cs` / `Agent42ApiRegistration.cs` (rule 7).
- Frontend: `wwwroot/js/{send,conversations,thread,main,dom}.js`, `wwwroot/index.html`, `wwwroot/sw.js` (CACHE bump, rule 3).
- Docs: new ADR 0165, `docs/features/` page, `docs/features/tool-selection.md`, CLAUDE.md feature map + rule 12 list.

## Context & constraints (what the executor cannot cheaply re-derive)

- **Closest runtime shape is `ChatTurnRunner`, not the fleet and not `EnqueuePromptAsync`.** Findings (scout, evidence in
  parentheses): `EnqueuePromptAsync`/`RunBackgroundTurnAsync` is `[OneWay]`, publishes no stop handle and has no status
  (`AgentGrain.cs:544-612`, `IAgentGrain.cs` stop-handle remarks), so it can neither be stopped nor observed. A turn
  started through `ChatTurnRunner.StartAsync` (`ChatTurnRunner.cs:20-80`) runs on `ApplicationStopping` not
  `RequestAborted`, gets a store-backed status (`running|completed|interrupted|failed`), a heartbeat (stale after 45 s,
  `ChatTurnOptions.StaleAfter`), a `TurnFeed` for live viewing, and the front end ALREADY shows a running turn when the
  conversation is opened (`conversations.js:58-96`, ADR 0153 D13).
- **DECISION (review B1): the child turn is a new `TurnContext` flavour, `ForBackgroundRun()`, that is NEITHER the
  gateway's `interactive:false` NOR a plain interactive turn.** `PublishStopHandle` publishes `_turnCts` only for an
  interactive turn (`AgentGrain` `PublishStopHandle`, remarks on `_turnCts`), so `interactive:false` would make the Stop
  button AND the duration watchdog's `StopAsync()` silent no-ops. A plain interactive turn would also run follow-up
  suggestions (an extra, unread model call), the hosted-search switch, pre-turn MCP notices/re-resolve and MCP
  reauth/elicitation, none of which has a reader. So: `ForBackgroundRun()` = `Interactive:false` semantics (no client-tool
  broker, no suggestions, no elicitation, no hosted-search switch) PLUS "publishes the stop handle" (the publish
  condition becomes `Interactive || BackgroundRun`; still by identity, never stealing an existing handle). The flag must
  reach `TurnContext.ForChat`, which `ChatAsync` builds itself, so `IAgentGrain.ChatAsync` (and its `[Alias]`/signature)
  gains a parameter: that is a grain-interface change, listed in Affected areas and Step 3, and every `ChatAsync` caller
  and fake must be updated.
- **DECISION (review B2): `ChatTurnRunner` gets a completion seam.** `StartAsync` returns only `StartedTurn`; the pump's
  terminal status is internal and a user/watchdog stop ends the stream normally, so it reports `Completed`. Add a
  completion callback (or a `Task<TurnEnd>` on `StartedTurn`) carrying `Completed|Failed|Interrupted` AND whether the turn
  was stopped (the stream's stopped marker / `outcome.Stopped`: Step 0 finds the exact signal). Without it AC8/AC9 are
  untestable. Dedicated step (Step 4b) with tests.
- **Fleet cannot do single-agent mode** (`FleetPrompts.cs:86-87`: the planner must submit a team; `NoTeamResult` fails the
  task). Rejected: adding a no-team mode to `FleetTaskService`. It would put a second semantics into a 2k-line service
  and inherit its Blob store/SSE for no gain.
- **No existing duration or iteration cap on a chat run** (scout grep: no `CancelAfter`, no `MaximumIterationsPerRequest`
  on the chat agent; the only values are in `FleetDreamer.cs:121` and `ResearchLimits`). The framework default for the
  chat agent is UNVERIFIED: Step 2 measures it before choosing a number.
- **A turn with no browser must fail closed on client-tool pauses.** The chat gateway already drives `ChatAsync` with no
  browser (`ChatTurnPipeline.Turn.cs:~161-167`, `interactive:false`, and its comment says why): copy how it passes
  `clientTools`. Per-run state lives on `TurnContext`, never a grain field (gotcha "Per-run state is a `TurnContext`",
  ADR 0106).
- **The child's tool set (review M5):** the user's default selection MINUS `background` and `fleet`. The run cannot start
  a background run (loop guard) and cannot start a fleet task (add a `BackgroundRun` refusal beside `FleetResultTurn` in
  `FleetTools.FleetStartRefusal()`). Copilot-kind agents/chats are REFUSED by the service (a scope note is not a guard:
  Copilot shell/file tools are auto-approved). The child's model is bound the way a new chat binds it (first-turn
  `model` argument, persona snapshot as a new chat); the origin's current model is used when the user's catalog still has
  it, else the user default, as `FleetLauncher` does.
- **Caps are independent budgets (review M2/M3):** background runs, fleet tasks (`Fleet:MaxConcurrentTasks` = 2, one per
  user) and gateway turns (`MaxConcurrentTurns` = 8) do NOT share a limiter; say so in the ADR. Defaults, set in Step 2:
  `MaxConcurrentRuns` = 2, `MaxDurationMinutes` = 30, per-user = 1. During an ACA rollover overlap two replicas allow
  2x the caps: accepted and stated in the ADR (same posture as the chat gateway's overlap note, ADR 0111). No Blob
  lease: unlike the gateway's outbound connection the state is per-grain and durable, and finalisation is idempotent.
- **Rule 12 (single replica) applies and must be extended**, not worked around: the registry of running background runs,
  the per-user/global counters and the duration watchdog are in-process. Crash recovery cannot rely on in-process state,
  hence the reminder backstop below.
- **A tool's return value is persisted** (rule 5, ADR 0004): the `run_in_background` tool returns a short confirmation
  (run id, link), never content. The result delivered to the origin is framed and truncated like
  `FleetToolLimits.FrameResult` (12,000 chars): treat it as untrusted data, tagged `<background-result>`.
- **Loop guards:** refuse in incognito (`TurnContext.Ephemeral`; an incognito chat has no persisted child to link) and
  refuse inside a background-run turn and inside a background-result turn (no nesting, no ping-pong). Per-turn cap of 1
  start, as `FleetToolLimits.MaxStartsPerTurn`.
- **Push text is constant, never content** (`FleetTaskNotifier.cs:13-17`): "Background run finished", deep link to the
  child chat. Origin result turn's away-reply push is already suppressed when `PushesSent != 0`; keep ONE push per run.
- **Egress:** no new third party sees content (same providers as the origin chat), so this is NOT an ADR 0013
  extension. State that explicitly in the ADR.
- **Persisted fields (rule 2):** `BackgroundRun` on `AgentGrainState` is a trailing `[Id(n)]` with a default (null),
  no migration; prove it on the Cosmos JSON path in `GrainStorageSerializerTests`. No collection expression into an
  `IReadOnlyList<T>` in grain state (gotcha `.agentic/gotchas.md:3133`).
- **Selectable-tool key lands OFF for anyone who ever pressed Save, ON for `null`** (rule 11, ADR 0021). Append the key
  last in `ToolCatalog`; the rule the model reads is the tool DESCRIPTION, not a SKILL.md.
- **sw.js:** this MR touches `wwwroot/js/`, so bump `CACHE` (currently `agent42-shell-v106` at plan time) and update the
  five tests that pin the name (`AgentRetentionAssetsTests`, `ClientToolsAssetsTests`, `PwaAssetsTests`,
  `ResearchAssetsTests`, `SearchAssetsTests`: `grep -rl "agent42-shell-v" tests`). A new module unreachable from `main.js`
  is invisible to every guard (rule 3 / gotcha).
- **CRLF trap:** do NOT rewrite whole files with a scripted pass; `sed -i`/scripted rewrites convert CRLF to LF and
  `dotnet format` then fails on every line (gotcha `.agentic/gotchas.md:2091`). Use Edit.
- **Branch protection:** work on `feature/background-runs`; the protect-main hook judges the chain's FIRST command, so
  run `git checkout -b` as its own call. Never `git add` a bare directory when the index may already hold unrelated
  staged files (this repo's index is shared): add explicit paths and check `git diff --cached --stat` before committing.
- Governing ADRs: 0021 (selectable tools), 0022 (`agent-run`), 0097/0152/0154 (fleet limits, restart behaviour, pushes),
  0106 (TurnContext), 0115 (fleet from chat, the delivery model), 0153 (resumable turns), 0158. Next free ADR is 0165.

## Design (the shape the steps implement)

```
run_in_background(task) / composer toggle
        |
BackgroundRunService (Backend singleton; in-process registry; per-user + global caps; rule 12)
   1. refuse: incognito, nested, over cap, ChatTurns:Enabled off
   2. mint childId; write BackgroundRun{Origin, StartedUtc, Status=Running} on the child grain
   3. ChatTurnRunner.StartAsync(user, childId, source = childGrain.ChatAsync(task, no client tools))
   4. watchdog: CancelAfter(MaxDuration) -> childGrain.StopAsync()  (same Stop the button uses)
   5. register reserved reminder `__bgrun` on the child (due = MaxDuration + grace)   <- crash backstop
        |
pump completes -> completion hook (Completed|Failed|Stopped|Interrupted)
   -> update BackgroundRun status
   -> originGrain.ReceiveBackgroundResultAsync(runId, framed result | short notice)   [OneWay, like fleet]
   -> one constant-text push -> link to the child chat
```

Crash/rollover backstop (review B3): the `__bgrun` reminder fires on the child grain after the deadline
(`MaxDuration` + grace; so a crash at minute 1 of 30 is reported only at the deadline: state that latency in the ADR
and the docs). The check is NOT "the in-process registry does not hold it" (a tick can land on a silo whose registry is
empty while the run is live on the other replica during a rollover). It reads the DURABLE turn state through
`StoreReader`: the run is finalised `Interrupted` only if `BackgroundRun.Status` is `Running` AND the turn's store status
is terminal or its heartbeat is older than `ChatTurnOptions.StaleAfter` (45 s). Idempotent: a tick on a terminal run is a
no-op, and the tick UNREGISTERS ITSELF (so no external unregister call or new grain method is needed on the normal
path; `PurgeAsync` already unregisters reminders for a deleted child). Pattern: `__mailwatch`
(`MailWatchLimits.ReminderName`, `AgentGrain.MailWatch.cs`), dispatched in `ReceiveReminder` next to the retention-sweep
and mail-watch dispatch, BEFORE `ClockOccurrenceShouldRunAsync` / usage publishing and the generic prompt path.
This DIVERGES from ADR 0115 ("a task interrupted by a restart never notifies") and ADR 0097 decision 3 (no startup
scan). It is not a scan, but it does notify after a restart, so ADR 0165 states the divergence and Step 1 amends 0115.

## Steps

Each step: tests alongside, run the narrowest test first, then `dotnet build Agent42.slnx`.

**Step 0. Branch + spike (blocking, small).** `git checkout -b feature/background-runs` (own call). Read
`ChatTurnPipeline.Turn.cs` around `ChatAsync(` to record exactly how the gateway calls the grain with no browser
(`clientTools`, `ephemeral`, `interactive`), `ChatTurnRunner.StartAsync`'s `source` parameter, and WHICH stream event or
`outcome.Stopped` signal distinguishes a stopped turn from a completed one (needed by Step 4b). Confirm `tools/Agent42.DevHost`
has (or can get) a canned-LLM path that completes a run (needed by AC17); if it cannot, add a DevHost step to Step 8.
Use the `spike-dotnet` skill ONLY if a claim cannot be settled by reading. Verify: written findings appended under
"Spike results"; if a finding contradicts a DECISION above, stop and re-plan.

**Step 1. ADR 0165 (`/decide`).** Record: single-agent background runs; separate linked chat; reuse of `ChatTurnRunner`
with a completion seam; the `ForBackgroundRun` turn flavour and why neither `interactive` value fits; the child's tool
set and the Copilot refusal; limits and the independent-budgets/2x-overlap statement and why no lease; restart semantics
(mark interrupted + notice + durable-heartbeat reminder backstop, no re-drive, reporting latency); NOT an ADR 0013
extension (same providers) but the framed result is untrusted data fed to an origin chat that has tools (same exposure
as fleet results, ADR 0115); rule 12 extended; fleet single-agent mode rejected. **Amend ADR 0115** (`amended_by`: its
"an interrupted task never notifies" does not hold for background runs; 0115 itself is unchanged for fleet) and note the
0097-decision-3 non-conflict. Verify: `QualityGateTests`/doc-path integrity test passes.

**Step 2. Limits + options (parallelizable with Step 3).** `BackgroundRunOptions` (section `BackgroundRuns`):
`MaxDurationMinutes` = 30, `MaxConcurrentRuns` = 2 (global), per-user fixed at 1, `MaxToolIterations`, `Enabled`.
Resolve the framework default iteration cap for the chat agent first (where `FunctionInvokingChatClient` is composed:
grep `BuildAgent.cs` / `ComposeAgent`, do NOT recall it) and pick `MaxToolIterations` from that measurement. The FICC sits
BELOW the agent and its `MaximumIterationsPerRequest` is a property of the client instance, not per call, so the
mechanism is a small delegating chat client (or function-call counter) that reads `TurnContext.CurrentOrClosed`
(rule 6) per call and stops the loop only when `BackgroundRun` is set; never change the limit for ordinary chats.
Verify: `BackgroundRunLimitsTests.cs` (NEW file, owned by this step): over the cap the run ends with a visible
"stopped at the tool-call limit" notice; an ordinary chat turn is unaffected; record in the ADR whether the cap ends
as `Stopped`.

**Step 3. Run state + TurnContext (parallelizable with Step 2).** `BackgroundRun` record (`OriginConversationId`,
`StartedUtc`, `FinishedUtc`, `Status`, `Reason`) as a trailing `[Id(n)]` on `AgentGrainState`;
`TurnContext.ForBackgroundRun()` and `ForBackgroundResult()` (flags `BackgroundRun`, `BackgroundResultTurn`, both
refuse `run_in_background`; `BackgroundRun` declines client-tool pauses, suggestions, elicitation, publishes the stop
handle; `BackgroundResultTurn` suppresses the away-reply push, see Step 5). Change `IAgentGrain.ChatAsync` (new
parameter + `[Alias]` kept stable) and EVERY caller/fake (`grep -rn "ChatAsync(" src tests`); the stop-handle publish
condition becomes `Interactive || BackgroundRun`. Verify: `GrainStorageSerializerTests` (Cosmos JSON path round-trip
with and without the field), `TurnContextTests`, and a grain test that `StopAsync` cancels a `BackgroundRun` turn and
that no suggestion/elicitation/client-tool pause stalls it.

**Step 4. Tool + catalog.** `BackgroundRunTools` + `BackgroundRunToolLimits` (`StartToolName = "run_in_background"`,
`MaxTaskChars`, `MaxResultChars` 12,000, framing, descriptions) + `IBackgroundRunLauncher` port with a declining
default (copy `DisabledFleetLauncher`). Add key `background` last in `ToolCatalog` (constant,
`AllSelectableToolKeys`, catalog row, tool-name map) and wire into `AgentGrain.BuildAgent.cs` beside `FleetTools()`.
Refusals: incognito, nested, `MaxStartsPerTurn` = 1, loop guard. Return value = id + link only. Verify:
`ToolCatalogTests` (key order, OFF-after-Save / ON-for-null), a `BackgroundRunToolTests` mirroring `FleetToolTests`
(use a fake launcher like `FakeFleetLauncher`).

**Step 4b. Completion seam in `ChatTurnRunner` (review B2; before Step 5).** Files: `ChatTurnRunner.cs`,
`ChatTurnPump.cs` (+ `StartedTurn`). Add the completion callback / task with `Completed|Failed|Interrupted` plus a
`Stopped` flag derived from the stream's stopped marker (Step 0 identifies the exact signal; do not infer). Existing
callers pass nothing and behave identically. Verify: `ChatTurnRunnerTests` (existing file/area: check `grep -l ChatTurnRunner tests`)
plus new cases: normal end, stop, throw, host stop each yield the right terminal value exactly once.

**Step 5. `BackgroundRunService` + completion + delivery (the core).** Singleton in `src/Agent42.Backend/BackgroundRuns/`:
registry, caps, `StartAsync` (flow in Design; refuses incognito, nested, Copilot-kind, over cap, `ChatTurns:Enabled`
off), watchdog (`CancelAfter(MaxDuration)` then `childGrain.StopAsync()`), completion handler from Step 4b, shutdown
(mark every running run `Interrupted`, post notice best-effort; specify and test the ORDER against
`ChatTurnRunner.StopAsync`, which also waits for pumps: the service finalises from the runner's completion callback so
the two cannot race), `IAgentGrain.ReceiveBackgroundResultAsync` (`[OneWay]`, copy of `ReceiveFleetResultAsync`, drops
when the origin is deleted, runs `RunBackgroundTurnAsync(..., TurnContext.ForBackgroundResult())`). **Push (review M1):**
`ForBackgroundResult()` suppresses the away-reply push (`SendAwayReplyPushAsync` is gated on `PushesSent == 0`, so set
that gate from the context, do not fake a count) and the service sends the ONE constant-text push linking the child
chat (`FleetTaskNotifier` pattern, no content). Registration per rule 7 (`AddAgent42Silo()` grain-side port,
Backend for the service; hosts that cannot run it keep the declining default). Verify: `BackgroundRunServiceTests`
(start→complete→origin result; cap refusals; watchdog stops; user stop; host-stop marks interrupted and does NOT
throw), `BackgroundRunDeliveryTests` (origin gets exactly one result turn, exactly one push, the origin's own away-reply
push is suppressed; deleted origin drops).

**Step 5b. Run index (review M4).** A per-user `IBackgroundRunRegistryGrain` (exemplar `AgentRegistryGrain`; state =
capped list of `{runId, conversationId, originConversationId, title, status, startedUtc}`, newest first, cap 50, trailing
`[Id(n)]` fields, no collection expression into `IReadOnlyList<T>` grain state). The service writes it on start and on
finalise (and the reminder tick does too). It backs `GET /api/chat/background` and the origin's "running in background"
row after F5; the in-process registry is only a cap/watchdog accelerator. Verify: `BackgroundRunRegistryGrainTests`
(shape: `UserProfileGrainTests` / `SharedClusterTests`), Cosmos JSON round-trip in `GrainStorageSerializerTests`.

**Step 6. Crash backstop.** Reserved `__bgrun` reminder on the child grain, registered by the service at start (due =
`MaxDuration` + grace); dispatch in `ReceiveReminder` as described in Design (before the clock gate and the generic
prompt path); decision reads the DURABLE turn store (`StoreReader` status + heartbeat), never the in-process registry;
idempotent finalise; the tick unregisters itself. Verify: `BackgroundRunReminderTests` (stale heartbeat + Running →
Interrupted + one origin notice; FRESH heartbeat while registry empty → no-op, i.e. the rollover case; second tick
no-op; tick after normal completion no-op; never runs a model turn).

**Step 7. HTTP surface.** `AgentApi.BackgroundRuns.cs`: `POST /api/chat/background` (body: message, optional
`originConversationId`, optional model; creates the child id server-side; returns `{runId, conversationId}` or 409/429
on caps; 503 when disabled) and `GET /api/chat/background` (the user's runs from the Step 5b registry grain, for the sidebar marker and the origin's
row). The child is created the way a new chat is (first-turn model, persona snapshot). Stop reuses the existing stop
endpoint on the child conversation. Register in `MapAgentApi`. Verify:
`AgentApiReachabilityTests` (must catch an unmapped partial), `BackgroundRunsApiTests` via `SharedApiFixture` (shape:
`McpServersApiTests`). Not an Easy Auth `excludedPaths` entry; do not touch `container-app.bicep`.

**Step 8. Frontend (after Steps 5-7).** Composer toggle in `index.html`/`dom.js`/`send.js`: when on, `send()` POSTs to
`/api/chat/background` instead of the streaming chat POST, clears the composer and shows the origin chat unchanged plus
a "Running in background: open" row; sidebar marks a child chat while its turn is running (reuse the existing
passive-watch path, `conversations.js:58-96`); the Stop button works because opening the child chat shows a running
turn. Keep it a feature module reachable from `main.js` (composition root, ADR 0041); the toggle is disabled for
incognito and when `/api/models` says the feature is off. Bump `sw.js` CACHE and the five pinning tests. Verify: the
existing `*AssetsTests`, a new `BackgroundRunAssetsTests` source-text guard, and one Playwright DevHost smoke
(`tests/e2e`): toggle on, send, child chat appears, origin receives the result. DevHost needs a canned-LLM path that
completes the run (check `tools/Agent42.DevHost`).

**Step 9. Docs + knowledge.** `docs/features/background-runs.md`, update `docs/features/tool-selection.md` (key list),
CLAUDE.md feature-map row and the rule 12 inventory (registry, counters, watchdog). `/gotcha` for any trap hit (candidates:
detached turn + client-tool broker; `[OneWay]` result delivery on a deleted origin). `/sync-docs`. Verify: doc-path
integrity test, `dotnet format Agent42.slnx --verify-no-changes`.

Parallelizable: Steps 2 and 3. Everything else is ordered. If dispatching `step-implementer`s concurrently, use
worktree isolation.

## Acceptance criteria → test mapping

| AC | Test | File |
|----|------|------|
| AC1 Model can start a run; tool returns id + link only, never content | `StartReturnsIdAndLinkOnly` | `BackgroundRunToolTests.cs` |
| AC2 Refused in incognito, nested, second start in one turn | `Refuses_*` | `BackgroundRunToolTests.cs` |
| AC3 Key `background` appended last, ON for null, OFF after Save | `BackgroundKey_*` | `ToolCatalogTests.cs` |
| AC4 Run executes in a NEW linked chat, origin history untouched until the result | `RunsInSeparateChat` | `BackgroundRunServiceTests.cs` |
| AC5 Result posted to origin exactly once, framed + truncated to 12,000 chars | `DeliversFramedResultOnce` | `BackgroundRunDeliveryTests.cs` |
| AC6 Exactly one constant-text push, no content in the payload | `PushIsConstantTextOnce` | `BackgroundRunDeliveryTests.cs` |
| AC7 Per-user cap 1 and global cap refuse with a clear status | `Caps_Refuse` | `BackgroundRunServiceTests.cs` |
| AC8 Max duration stops the run and tells the origin | `Watchdog_StopsAtDeadline` | `BackgroundRunServiceTests.cs` |
| AC9 User Stop ends the run and tells the origin | `UserStop_NotifiesOrigin` | `BackgroundRunServiceTests.cs` |
| AC10 Tool-iteration cap applies to background runs only | `IterationCap_OnlyBackground` | `BackgroundRunLimitsTests.cs` |
| AC11 Graceful shutdown marks Interrupted, posts a notice, never throws | `HostStop_MarksInterrupted` | `BackgroundRunServiceTests.cs` |
| AC12 Crash backstop finalises a stale Running run once, idempotently, without a model turn | `Reminder_*` | `BackgroundRunReminderTests.cs` |
| AC13 New persisted field round-trips on the Cosmos JSON path with and without the field | `BackgroundRun_RoundTrips` | `GrainStorageSerializerTests.cs` |
| AC14 Client-tool pauses, suggestions and elicitation never stall a background run; Stop cancels it | `ClientToolsDeclined`, `StopCancelsBackgroundRun` | `BackgroundRunTurnTests.cs` (grain test, shape `SharedClusterTests`) |
| AC18 Completion seam reports Completed/Failed/Interrupted and Stopped exactly once; old callers unchanged | `Completion_*` | `ChatTurnRunnerTests.cs` |
| AC19 Child cannot start a fleet task or a background run; Copilot-kind refused | `Child_Refuses_*` | `BackgroundRunToolTests.cs`, `FleetToolTests.cs` |
| AC20 Run index survives restart, capped at 50, backs the list endpoint | `Registry_*` | `BackgroundRunRegistryGrainTests.cs` |
| AC15 Endpoints mapped and reachable; caps → 429/409; disabled → 503 | `BackgroundRunsApiTests`, `AgentApiReachabilityTests` | `BackgroundRunsApiTests.cs`, `AgentApiReachabilityTests.cs` |
| AC16 Composer toggle sends detached, SW CACHE bumped and pinned | `BackgroundRunAssetsTests`, five pinning tests | `BackgroundRunAssetsTests.cs` + existing |
| AC17 End-to-end in the browser: toggle → child chat → result in origin | Playwright DevHost spec | `tests/e2e/` |

## Quality gate checklist (copied from `.agentic/quality-gates.yaml` at plan time)

| Gate | Threshold | Measured by |
|------|-----------|-------------|
| New-code coverage | >= 80 % | `node .agentic/scripts/check-new-code-coverage.mjs` |
| Cognitive complexity | <= 15 | SonarAnalyzer S3776, at `dotnet build` |
| Method length | <= 80 lines of code | SonarAnalyzer S138, at `dotnet build` |
| Method parameters | <= 11 | SonarAnalyzer S107, at `dotnet build` |
| E2E failing tests | 0 | Playwright exit status (CI `e2e-devhost`, `e2e-selfhost`, `smoke`) |
| Vulnerable packages | 0 | `vulnerable-packages` CI job |

Never write an "Actual" number from memory: report SKIPPED if a tool did not run. Also run `dotnet test Agent42.slnx`
and `dotnet format Agent42.slnx --verify-no-changes`. No new package is expected; if one is needed, resolve it with
`dotnet add package` (rule 4).

## Out of scope

- Provider-side background mode (OpenAI/Azure `background: true`): needs `store: true`, conflicts with ADR 0014.
- Re-driving or resuming an interrupted run (ADR 0153).
- Forking the origin's history into the child (refused mid-run today); a v2 can seed the toggle path from a fork when the
  origin is idle.
- Scheduled/recurring background runs (reminders already exist), multi-agent runs (fleet), Copilot-kind agents.
- Multi-replica correctness (rule 12 stays).
- Android app UI.

## Spike results

Step 0 (2026-12-12, branch `feature/background-runs` from main @ 9ed426a, drift check clean):

- **Gateway call shape** (`ChatTurnPipeline.Turn.cs` `DrainAsync`): `agentGrain.ChatAsync(prompt, model, attachments, ephemeral: false,
  interactive: false, userDriven: true)`, no `clientTools` (so no broker; `OpenClientToolBroker(interactive, clientTools)` returns null).
- **`ChatTurnRunner.StartAsync(userId, conversationId, ephemeral, source)`** takes the not-yet-enumerated grain stream; the pump
  (`ChatTurnPump.DrainAsync`) returns `Completed` on a normal end (a user stop included), `Interrupted` on host stopping, `Failed` on a throw.
- **Stopped signal**: the terminal `Done` event carries `Stopped: true` (`AgentStreamEvent.Stopped`, `tokens.ToDoneEvent(outcome.Stopped)`,
  `AgentGrain.cs` ~805); `outcome.Stopped` is set when the model pull throws `OperationCanceledException`. The pump observes it on the event.
- **DevHost** already registers `AddChatTurnsInMemory`, so the runner exists there; the canned chat client completes a turn (AC17 path viable).
- No finding contradicts a DECISION.

## Review

Critic verdict on the first draft: NOT ready (3 blockers, 5 majors). Handling (all accepted; none rejected):

- **B1** (`interactive` never chosen; each value breaks a requirement): accepted. New decision in Context: a
  `ForBackgroundRun()` flavour with interactive-off semantics that still publishes the stop handle; `ChatAsync` gains a
  parameter (grain interface change listed in Affected areas, Step 3, AC14).
- **B2** (`ChatTurnRunner` has no completion hook; a stop reports `Completed`): accepted. Context decision + new Step 4b
  and AC18.
- **B3** (backstop checks the per-process registry; diverges from ADR 0115 undeclared): accepted. Backstop now reads the
  durable `StoreReader` heartbeat/status, self-unregisters, states its reporting latency, and Step 1 amends ADR 0115.
  Test added for the rollover case (fresh heartbeat, empty registry, no-op).
- **M1** (double push, untrusted result into a tool-bearing chat): accepted. `ForBackgroundResult()` suppresses the
  away-reply push; ADR states the untrusted-data exposure (same as fleet).
- **M2/M3** (caps vs fleet/gateway, rollover overlap, shutdown ordering, no lease): accepted. Independent budgets with
  defaults, 2x-overlap accepted in the ADR, shutdown finalises from the runner's completion callback, no lease justified.
- **M4** (no run index): accepted. Step 5b adds a per-user registry grain; AC20.
- **M5** (child tool set, Copilot refusal): accepted. Child tool set = user default minus `background`/`fleet`;
  service refuses Copilot-kind; AC19.
- **m1** missing test file/DevHost hedge/mechanism: accepted (Step 2 owns `BackgroundRunLimitsTests.cs`, AC14 has one
  file, Step 0 verifies DevHost, Step 2 specifies the per-call delegating-client mechanism). **m2** line-number
  citations drift: partly accepted (new citations use entry titles; older ones are marked approximate, the executor
  re-greps). **m3** child model/persona binding: accepted (Context + Step 7). **m4/m6**: no change needed.
- Not re-verified by the critic: the quality-gate numbers. They were copied from `.agentic/quality-gates.yaml` at plan
  time (read in this session); the executor re-reads the file in Step 0 of `/execute-plan` anyway.

A second critic pass on the revised spec is advisable before approval if the user wants one.

## Divergences from the plan (executor, 2026-12-12)

Everything in Steps 0-9 shipped. Where the code differs from the text above, the code wins:

- **`ChatAsync` parameter.** `int? backgroundRunMaxToolIterations`, not a bool: null for every ordinary caller, a value marks the run AND carries its
  cap, so the grain needs no option dependency (Step 2 asked for a per-call delegating client reading `TurnContext`, which is what
  `BackgroundRunChatClient` is; the cap value rides the context). ADR 0165 records it. Measured default of the framework's own cap: 40
  (`FunctionInvokingChatClient.MaximumIterationsPerRequest` doc), so the shipped `MaxToolIterations` is 25. A capped run ends `Completed` with a
  visible notice appended to its reply, not `Stopped`.
- **Grain port.** `IBackgroundRunLauncher` is an OPTIONAL trailing `AgentGrain` constructor parameter (default `DisabledBackgroundRunLauncher`), so no
  test silo or host needed a registration and `SiloRegistrationTests` is unchanged. It gained `ReconcileAsync` (the backstop's decision lives in the
  Backend, where the durable turn store is) and `BackgroundRunLaunchResult` gained a typed `BackgroundRunRefusal` so the HTTP layer maps statuses
  without matching text.
- **`__bgrun` reminder.** Registered by `StartBackgroundRunAsync` on the child grain (the service cannot register grain reminders), first due at the
  deadline, period 5 minutes. It unregisters itself when the run is terminal rather than after its first tick, because a tick that finds a still-live run
  (the rollover case) must come back. The tick runs no model turn. Divergence from ADR 0115 ("an interrupted task never notifies") is in ADR 0165.
- **Completion seam type** is `PumpedTurnEnd` (`TurnEnd` already existed for the tail reader). `ChatTurnRunner.StartAsync` takes `Func<PumpedTurnEnd, Task>`;
  the callback runs inside the tracked task, so shutdown waits for it.
- **`ask_agent` strips the `background` key** (beside `fleet`, ADR 0070), added by the executor: a key holder must not start the owner's tools running
  unattended. Not in the plan.
- **Feature folders.** `BackgroundRuns/` in both projects is a new top-level folder, which `ProjectLayoutTests.FeatureFolderSet` pins: the test lists and
  ADR 0039/0040 were updated (precedent: ADR 0162 `MailWatch/`), and ADR 0165 `amends` them.
- **Child tool set** is enforced by refusal inside `run_in_background` and `start_fleet_task` (the agent is composed once per activation, so a per-run
  tool list is not available), not by a filtered selection.
- **Frontend is smaller than Step 8 described.** The composer toggle and the live "Running in the background ... Open" row ship. The sidebar running
  marker and the origin chat's post-F5 row do NOT (the child is already listed as "Background: ..."; the run index and `GET /api/chat/background` exist
  for a follow-up to use). There is no `/api/models` feature flag: with `BackgroundRuns:Enabled` off the toggle answers with the server's 503 message.
  Attachments are refused with a message (the endpoint takes none). A new chat with no turns yet has no stored origin, so its result is not delivered
  (the child chat and the push still are).
- **A stale assertion on main was fixed in this branch:** `ModelRouterAssetsTests.LoadModels_PinsAuto_...` pinned a line #354 had refactored
  (`applyDefaultModel`), so main failed it. Assertion updated to the current line.
- **Tests.** AC10 is `BackgroundRunLimitsTests`; the `Reconcile_*` cases (AC12) live in `BackgroundRunServiceTests` beside the finalisation they share,
  with `BackgroundRunReminderTests` covering the grain's inert dispatch. AC17 is the `run in background` spec in `tests/e2e/devhost.spec.mjs`
  (passes against DevHost).
