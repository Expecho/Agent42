planned-against: main @ 2d5777e

# Plan: user apps (agent-written .NET file-based apps as tools and scheduled jobs)

## Overview

An agent writes a .NET file-based app, the user reviews and approves it on a page, and it becomes a tool
(`app_{name}`) that can also run on a schedule. Apps run **inside the app container** and can use per-user
secrets. Wanted so an agent can automate something once instead of redoing it with a model each time.

## Decisions by the user (do not re-litigate)

| Topic | Decision |
|---|---|
| Where code runs | In the app container, not a sandbox. Risk accepted: app code can reach other users' data |
| Who may create/run | Every signed-in (invited) user. Not owner-only |
| Approval | A review page (Settings > Apps). Pending survives a closed browser. Any edit needs re-approval |
| Secrets | Named per user, shared across that user's apps; each app lists the names it wants |
| Scheduled output | A model turn reacts to it. That turn has **no tools**: it replies and the normal away push fires |
| Surfaces | Everywhere: chats, Copilot chats, fleet, stored agents (API, inbound email, chat apps, agent MCP) |
| Container size | Raise the backend to **0.5 CPU / 1 GiB** (after the test spike; replaces an earlier "keep") |
| Authoring | GitHub Copilot writes the app **and unit tests** (`build_app`) |

## Planner choices (the user may overrule at approval)

- **The builder executes unapproved code.** `build_app(spec)` starts a Copilot session with its built-in shell in
  a fresh local temp workspace; it writes `app.cs` and tests and builds and runs them until green. This adds no
  new capability over a Copilot chat (ADR 0107) but more turns reach it. Approval gates only what is **saved,
  scheduled and given real secrets**. The builder gets fake secret values, a minimal environment, no user tools,
  MCP or memory; its workspace is deleted afterwards. Copilot's built-in-tools kill switch also disables it.
- `build_app` runs in the background (it takes minutes) and ends in a pending draft plus the usual notification.
  It follows the same allow-list as other authoring. It replaces a `save_app_draft` tool.
- **Approval is advisory, not a boundary.** A Copilot shell, or an already approved app, can call the app on
  localhost with a forged principal header (ADR 0107) and approve drafts or overwrite secrets; self-host has no
  auth at all. Approval protects against mistakes and injected text in chats without a shell. Say so in ADR 0182,
  the docs and the review page.
- Allowed `#:` directives: only `#:package Name@exact.version`. Everything else is rejected.
- **App tools are never implied by a null (`all`) selection.** `app:{name}` must be listed explicitly, so a new
  app is off everywhere until ticked, and existing stored agents (inbound email, API key, agent MCP) gain nothing.
  This deliberately differs from ADR 0021's `null == all`; record it in ADR 0182.
- Authoring and `schedule_app` (both under the static key `app_builder`) are allowed only when
  `TurnContext` is interactive, not ephemeral, not a chat-app turn and not a fleet agent. An allow-list, not a
  list of refused turn kinds.
- **Mail-watch turns and app report turns never get apps** (ADR 0162). Evals neither.
- **No scheduling in Copilot chats** (their composition has a shell the report turn cannot strip; mail watch
  skips them for the same reason). Calling apps there works.
- Limits: 10 apps per user, 32 KB code, 10 secret names per app, secret value 8-4096 chars, app name
  `^[a-z][a-z0-9_]{0,39}$`, secret name `^[A-Z][A-Z0-9_]{0,59}$` excluding `DOTNET_*`, `PATH`, `HOME`, `TMPDIR`,
  run 60 s, build 120 s, stdout 8 KB returned (stderr 2 KB), one build or run at a time per replica.
- Kill switch `Apps:Enabled`, default on; Bicep param `appsEnabled`. Off: no tools, no endpoints, schedules skip.

## Context & constraints (investigated)

- Spike (Linux, uid `app`, one pinned package, `PublishAot=false`): at 0.25 CPU/512 MB cold build 19.9 s,
  rebuild 6.9 s, run 0.5 s; peak ~200 MB, **on top of the app's own memory**. At 0.75/1.5 GB: 5.5/1.7/0.1 s.
  Image `aspnet:11.0` 390 MB vs about 1 GB with the SDK.
- Spike: after `prctl(PR_SET_DUMPABLE, 0)`, a same-uid child cannot read the parent's `/proc/<pid>/environ` or
  `maps`; without it, it can. The flag resets on exec. `setpriv` fails, so no separate-user isolation.
- Not spiked (step 2 must prove it first): a `DOTNET_STARTUP_HOOKS` assembly that sets the app process
  non-dumpable and then reads secrets from stdin into in-process env vars.
- None of this is a boundary against app code itself (localhost forging; on self-host the same user owns the file
  store and Data Protection key ring).
- Test spike (xunit.v3 4.0.4, fresh package cache): `dotnet project convert app.cs -o converted`, a test project
  with a `ProjectReference` to it, `dotnet build`, then run the test dll. At 0.25 CPU/512 MB: convert 3.3 s,
  restore+build 40.7 s, tests 2.1 s, and the cgroup peak reached about the 512 MB limit (includes reclaimable
  cache). At 0.75/1.5 GB: 0.7 / 10.7 / 0.5 s, peak 276 MB. Both are **without** the app or the Copilot runtime
  in the container. An incremental rebuild was not measured. The converted project drops `#:` directives: copying
  `app.cs` over it again fails with CS9298, so re-convert after each edit. Testable logic lives in types in
  `app.cs`; top-level statements stay thin.
- Copilot in the backend: `src/Agent42.Backend/Fleet/FleetCopilotAgentFactory.cs`, ADR 0085/0097/0107/0108.
  Which of a user's model providers the Copilot runtime accepts is **unverified**.
- File-based apps default to AOT: the runner passes `-p:PublishAot=false`, `--disable-build-servers`,
  `-p:UseSharedCompilation=false`; runs the built dll, not `dotnet run`; writes empty `Directory.Build.props`,
  `.targets` and `Directory.Packages.props` in the build root. Same uid means shared disk: fresh directory per
  run, fresh NuGet packages folder per build, compiled output cached in the main process's memory.
- Secrets exemplar: Maps key (ADR 0167), `src/Agent42.Agents/Canvas/UserMapsConfigGrain.cs`,
  `src/Agent42.Backend/Canvas/AgentApi.MapsKey.cs`; own protector purpose as in
  `src/Agent42.Backend/Mcp/McpSecretProtector.cs`.
- Approval exemplar (persisted, approve exactly what was seen): dream proposals, ADR 0143/0146.
- Dynamic tools: `ToolCatalog.Sanitize` drops unknown prefixes (add `app:`), and `IsToolEnabled` keeps unmapped
  names, so `app_{name}` functions are added **after** that filter with their own gate, as MCP tools are
  (`src/Agent42.Agents/Tools/ToolSelection.cs`, `AgentGrain.BuildAgent.cs`).
- Tools are composed once per activation; MCP re-resolves on a version change
  (`ReResolveMcpAfterReconnectAsync`). Apps need the same trigger.
- Tool-free turns: clearing request options is not enough while a function-invoking client holds the list
  (`MailWatch/DraftOnlyMcpTool.cs`, `DropUnofferedCalls`). Memory recall/retain is switched off for untrusted
  turns in `Memory/AgentGrain.Memory.cs`.
- Schedules: `ReceiveReminder` does not interleave, so a build plus run must **not** be awaited in the tick
  (Orleans' 30 s response timeout). Exemplar for work outside the grain:
  `src/Agent42.Backend/BackgroundRuns/BackgroundRunService.cs`; framing: `BackgroundRunToolLimits.FrameResult`.
- Process start with a cleared environment: `ChatGateway/Signal/ISignalProcessLauncher.cs`.
- Gotchas (`.agentic/gotchas.md`): tool results persist (~219), tool names map to keys (~5380), `TurnContext`
  (~618). CLAUDE.md cross-cutting rules 1-3, 5-9, 11-14.

## Affected areas

- New: `src/Agent42.Agents/Apps/`, `src/Agent42.Backend/Apps/`, `src/Agent42.AppHook/` (startup hook),
  `Fleet/FleetAppTools.cs`, `wwwroot/js/apps.js`, `docs/features/user-apps.md`, ADR 0182.
- `Agent42.Agents`: `Tools/` (`ToolCatalog`, `ToolSelection`, `AgentToolNarrowing`, `AgentGrain.BuildAgent`),
  `Scheduling/`, `Conversations/` (`AgentGrain`, `TurnContext`, edit/regenerate), `Memory/`, `Copilot/`.
- `Agent42.Backend`: `Tools/AgentApi.Tools.cs`, `Fleet/FleetToolCatalog.cs`, `Api/`, `Orleans/`, `Program.cs`,
  `Dockerfile`; `wwwroot` picker (`tools.js`), stored-agent editor, `main.js`, `sw.js` (`CACHE`, `SHELL`).
- `tools/Agent42.DevHost`, `infra/main.bicep`, `infra/modules/container-app.bicep`, `compose.yaml`,
  `compose.azure.yaml`, `.env.example`, `.github/workflows/e2e-selfhost.yml`, `tests/`.

## Steps

Sequential unless marked. Each phase ends green and could be its own PR.

### Phase 1: runner and hardening

1. **Image and host guard.** Copy the SDK into the runtime stage from a target-platform SDK stage (not the
   `$BUILDPLATFORM` one); `DOTNET_EnableDiagnostics=0`, telemetry opt-out; `Program.cs` sets non-dumpable on
   Linux at startup. Verify: image builds for amd64 and arm64; a shell probe as `app` cannot read the host's
   environ or reach its diagnostics socket; add that probe to `e2e-selfhost.yml`.
   Also in `infra/main.bicep`: `containerCpu` 0.5, `containerMemory` 1Gi, and raise `signalBackendCpu/Memory`
   to 1.0 / 2Gi so Signal keeps its headroom (with SearXNG the totals stay allowed pairs). Check the gotchas and
   ADRs that quote the old sizes, and whether a repo variable overrides them. Verify: `az bicep build`; after
   deploy, a build with tests with the app and Copilot running, recording peak memory.
2. **Startup hook + runner.** Spike the hook first. `IAppRunner`/`DotnetAppRunner`: directive check, build,
   memory cache (50 MB), run with a **cleared** environment, input on stdin, secrets delivered through the hook
   (not the process environment), GC heap limit, process-tree kill, masking (raw, base64, URL and JSON-escaped)
   **before** truncation on stdout, stderr and build errors, one-at-a-time gate with a bounded wait. Masking
   catches accidents only. Verify: `AppRunnerTests` with the real SDK, plus a Linux probe that the app's environ
   and mem are unreadable.

### Phase 2: records, secrets, approval, tools

3. **State.** `IUserAppsGrain` per user: apps (approved and pending version, build error, revision) and secret
   ciphertexts. Version hash covers code, description, input schema and secret names. Verify: grain tests,
   `GrainStorageSerializerTests` JSON path.
4. **API** (parallel with 6). List, approve (by hash)/reject, test run, delete; secret names, PUT, DELETE. Mapped
   from `MapAgentApi`. Verify: `AppApiTests`, `AgentApiReachabilityTests`.
5a. **Builder.** `AppBuilderService` in `Agent42.Backend/Apps/`, outside the grain: the Copilot session above, on
   the chat's model (spike which providers work, and memory with the runtime in the container). The draft holds
   code, tests and the last test output; the **host** re-runs the tests itself before storing it, rather than
   trusting the session's report. The version hash covers the tests. Bounded by time (15 min) and tool calls; one
   build at a time. Verify: `AppBuilderTests` with a fake Copilot session, one manual run with a real model.
5b. **Tools.** `app_builder` key (appended last) with `build_app`, `list_apps`, `schedule_app`; `app:{name}`
   keys and `app_{name}(input)` functions for approved apps, gated after the static filter, re-checking the
   approved version and selection at call time; results framed untrusted and truncated; rebuild the agent when
   the apps revision changes. `Sanitize`, `GET /api/tools` descriptors, picker and stored-agent editor. Copilot
   chats via the custom-tool path (check the RPC timeout against a slow build). Verify: selection, guard, refusal
   and warm-activation tests.
6. **UI.** Settings > Apps: pending diff of code and tests (text only), test output, secrets requested, direct packages (note that they pull in
   unlisted ones), Approve/Reject/Test/Delete, secrets editor, warnings from "Planner choices". Bump `sw.js`
   CACHE. Verify: e2e devhost (draft, approve, tick in the same chat, run).

### Phase 3: schedules

7. **`schedule_app`.** Trailing `[Id(8)] AppName`, `[Id(9)] AppInput` on `ReminderInfo`; same recurrence and
   cancel tools; refused in Copilot chats. Verify: reminder tests, serializer JSON test.
8. **Tick and report.** The tick consumes the occurrence first (a one-shot is removed: at most once), then hands
   the run to a host service and returns; no model is needed to run. Empty output with exit 0: nothing. Else the
   service calls the grain back with the output: a report turn on a **bare model client** (no function
   invocation, no tools, no hosted tools, no skills/RAG/memory providers, no memory retain), output fenced as
   untrusted, `UserAuthored: false`, edit/regenerate refused for it, away push. No model: a constant-text push.
   One failure report per app until it succeeds. A restart between tick and report loses that occurrence.
   Verify: `AppScheduleTests`, including a fake model that returns a function call (nothing executes).
   Residual, document: later turns in that chat have tools and see the fenced output in history.

### Phase 4: remaining surfaces and close-out

9. **Fleet** (parallel with 10): per-task call-only family, only explicit `app:{name}`. Verify: fleet tool tests.
10. **Other doors** (parallel with 9): agent-run, inbound email, chat apps, agent MCP call explicitly listed
    apps; no authoring. Amend ADR 0070 in 0182 for `ask_agent`. Verify: one binding test per door.
11. **Config and docs.** `Apps:Enabled`, Bicep, both compose files, `.env.example`, feature doc, CLAUDE.md
    feature map, `/decide` ADR 0182 (trust boundary, advisory approval, egress per ADR 0013, per-replica cache
    and gate), `/gotcha` for the guards. Verify: kill-switch tests, `az bicep build`.

## Acceptance criteria → tests (`tests/Agent42.Tests/` unless noted)

| AC | Test (file) |
|---|---|
| Only exact-version `#:package` accepted | `AppSourceValidationTests` |
| A draft is stored only when the host's own test run passes; the builder never sees real secrets | `AppBuilderTests` |
| Stale-hash approve refused; old version runs while an edit is pending | `UserAppsGrainTests` |
| Timeout kills the tree; output capped; busy reported | `AppRunnerTests` |
| App sees only declared secrets, none of the host's variables | `AppRunnerTests` |
| API never returns secrets; masking precedes truncation | `AppApiTests`, `AppRunnerTests` |
| Host and app processes unreadable by a same-uid process | `e2e-selfhost.yml` probe, Linux case in `AppRunnerTests` |
| Null selection gets no app; explicit key does; evals and mail watch never | `AppSelectionTests` |
| Authoring/scheduling only in an interactive, non-incognito, non-chat-app, non-fleet turn | `AppToolTests` |
| Approval is seen by a warm chat; delete stops it | `AppToolTests` |
| Silent run starts no turn; report turn cannot execute a call; failure once | `AppScheduleTests` |
| Copilot chat calls an app and cannot schedule one | `AppCopilotTests` |
| Fleet and each stored-agent door call only listed apps | `AppDoorTests` |
| Kill switch removes tools, endpoints and runs | `AppKillSwitchTests` |
| Draft, approve on the page, run | `tests/e2e` devhost spec |

## Quality gates (`.agentic/quality-gates.yaml`)

coverage_new_code_pct_min 80 · cognitive_complexity_max 15 · method_lines_max 80 · method_params_max 11 ·
e2e_failing_tests_max 0 · vulnerable_packages 0

## Known limits (accepted, document them)

- An app can reach other users' data, and so can approve drafts and change secrets.
- A detached process can survive the tree kill until the container restarts.
- At 1 GiB a build under load could still run the container out of memory; in-flight turns then restart. The
  spike measured neither the app nor the Copilot runtime alongside it.
- After a restart the first run rebuilds (about 20 s) and needs nuget.org for package apps.

## Out of scope

Sandbox or separate container; the local bridge; web UI or long-running apps; files as input; sharing apps
between users; scheduling without a chat or from Copilot chats.

## Review

`critic` (on the first draft): "not ready". All 13 findings were accepted and folded in above: report turn
mechanism and Copilot scheduling (1), memory/regenerate (2), secrets readable through `/proc` of the app process
(3), model self-approval (4, documented as advisory: no fix found), mail watch (5), allow-list for authoring (6),
explicit-only app keys (7), warm activation (8), tool plumbing and name validation (9), tick semantics and
running outside the grain (10), AOT flag (11), missing tests/verify lines (12), compose.azure, masking order and
transitive packages (13). The revised draft was not re-reviewed, and neither was the Copilot builder added
afterwards at the user's request.

## Divergence from the plan (implementation, 2026-12-27)

- The tool pickers (chat, stored agent, fleet) treat a `null` selection as "everything except apps"; without this each app would have been ticked by default.
- `list_apps` refuses outside a browser turn, like authoring, and never returns a draft's description.
- Scheduling needs the app both approved and ticked; unticking it later stops the runs but keeps the schedule. Cancelling uses the existing cancel tools, so it needs the Scheduling key.
- A report for a chat that is busy is retried for about ten minutes and then dropped; a report for a deleted chat is discarded.
- A fleet task has a cap of 20 app runs.
- A mail-watch turn's refusal is covered by a unit test of the run function, not by a full mail-watch turn.
- `appsEnabled` is a Bicep parameter only; no repo variable feeds it.
- Accepted, not fixed: deleting an app leaves `app:{name}` in selections.

### Not verified

- A builder run with a real model, and the Copilot tool call timeout against a slow build or run.
- The arm64 image, and memory use of a build on the deployed 0.5 CPU / 1 GiB.
