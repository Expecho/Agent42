planned-against: main @ e7fbd7b

# Plan: Virtual office (live, read-only view of the user's agents at work)

## Overview

A new owner page `/office/` shows the user's agents (stored chat agents, fleet agents, canvas/external agents) as
avatars in an isometric office. Real activity drives them: a tool call walks the avatar to a station, a fleet sub-team
spawn fills a team room, a canvas question puts an avatar at the user's desk with a bubble. v1 is a read-only live
view: no interaction beyond deep links, no share link, no persistence. Why now: activity exists on four separate
surfaces (chat turns, fleet, canvas, background runs) with no single place to see what is running. This page is that
place.

## Affected areas (verified against the tree at e7fbd7b)

Backend (new, flat namespace `Agent42.Backend`, feature folder `src/Agent42.Backend/Office/`):
- `src/Agent42.Backend/Office/OfficeSignal.cs`: the presence contract (record + state/kind constants).
- `src/Agent42.Backend/Office/IOfficeActivity.cs`: the port producers call (`Report(userId, signal)`).
- `src/Agent42.Backend/Office/OfficePresenceHub.cs`: the in-process per-user aggregator (last state per avatar + bounded subscriber channels).
- `src/Agent42.Backend/Office/OfficeRoster.cs`: builds the snapshot roster from durable sources (stored agents, canvas agents, background-run index).
- `src/Agent42.Backend/Office/AgentApi.Office.cs`: `MapOfficeEndpoints` (GET `/api/office/stream`, GET `/api/office/snapshot`).
- `src/Agent42.Backend/Office/OfficeRegistration.cs`: DI registration (ADR 0105 shape, like `CanvasRegistration.cs`).

Backend (touched, hook points):
- `src/Agent42.Backend/Api/AgentApi.cs`: call `MapOfficeEndpoints(app)` (beside `MapFleetEndpoints` line 64 / `MapCanvasEndpoints` line 72).
- Host registration, both hosts, right after `AddCanvasService()`: `src/Agent42.Backend/Program.cs` (line 167) and
  `tools/Agent42.DevHost/Program.cs` (line 199) call `builder.Services.AddOffice()`. The API test host
  `tests/Agent42.Tests/SharedApiFixture.cs` (registrations around line 132) calls it too.
- `src/Agent42.Backend/Fleet/FleetEventLog.cs` (`Publish`, line 74) and `src/Agent42.Backend/Fleet/FleetTaskService.cs` (`Register`, line 211 constructs the log).
- `src/Agent42.Backend/Conversations/ChatTurnPump.cs` (line 51: the single `feed.Append` site, inside `DrainAsync` line 40) and `src/Agent42.Backend/Conversations/ChatTurnRunner.cs` (`StartAsync`, lines 47-60, constructs the pump at line 60).
- `ChatTurnPump` test call sites that must keep compiling (the new observer parameter is optional, trailing, default null):
  `tests/Agent42.Tests/ChatTurnMultiReplicaTests.cs` (lines 58, 98), `tests/Agent42.Tests/ChatTurnTailTests.cs` (37, 161),
  `tests/Agent42.Tests/ChatTurnTestSupport.cs` (86).
- `src/Agent42.Backend/BackgroundRuns/BackgroundRunService.cs` (run start/finish; the `runner.StartAsync` call at line 166; the run registry field at line 31).
- `src/Agent42.Backend/Canvas/CanvasService.cs` (line 374, the common write publish) and `src/Agent42.Backend/Canvas/CanvasService.Questions.cs` (line ~80, the answer path).
- `tools/Agent42.DevHost/` : a DevHost-only demo signal source (`OfficeDemoSource.cs`) behind `Office:DemoFeed`.

Frontend:
- New `src/Agent42.Backend/wwwroot/office/index.html`, `office.js`, `office-scene.js`, `office.css` (classic scripts, like `wwwroot/canvas/` and `wwwroot/fleet/`; NOT under `wwwroot/js/`).
- `src/Agent42.Backend/wwwroot/sw.js`: add the `/office` early return beside `/fleet` and `/canvas` (lines 103-112); bump `CACHE`.
- `src/Agent42.Backend/wwwroot/index.html`: sidebar footer link `#officeLink` beside `#fleetLink` (line 100) and `#canvasLink` (line 113).
- No file under `wwwroot/js/` changes in v1 (see the deep-link section: chat avatars link to `/`, not to a conversation).

Tests:
- New `tests/Agent42.Tests/OfficeSignalMapperTests.cs`, `OfficePresenceHubTests.cs`, `OfficeApiTests.cs`, `OfficePageAssetsTests.cs`.
- Touched: `tests/Agent42.Tests/PwaAssetsTests.cs` (`ServiceWorker_CacheNameIsCurrent`, `AccountMenu_HoldsSettingsAndSignOut_AndTheFooterLinksToCanvas` at ~line 239 which already asserts `#canvasLink` in the footer, a new `ServiceWorker_OfficeNavigationNotServedFromShell`), `tests/Agent42.Tests/FleetTaskServiceTests.cs`, `tests/Agent42.Tests/CanvasServiceTests.cs`, `tests/Agent42.Tests/BackgroundRunServiceTests.cs`, `tests/Agent42.Tests/ChatTurnTailTests.cs` (pump observer tests), `tests/Agent42.Tests/SharedApiFixture.cs` (registers `AddOffice()`).
- Docs: `docs/features/virtual-office.md` (new; precedent `docs/features/canvas.md`, `agent-fleet.md`, `background-runs.md`).
- New `tests/e2e/office.spec.mjs`; `tests/e2e/playwright.config.mjs` devhost `testMatch` (currently `/(devhost|canvas)\.spec\.mjs/`) must include `office`.

Docs:
- New ADR `.agentic/decisions/0173-virtual-office-live-view.md` (0172 is the highest at plan time; re-check).
- `CLAUDE.md`: Feature-map row; rule 12 list gains the office presence hub.
- `.agentic/gotchas.md`: entries named in Step 9.

## Context & constraints

### Decision: 2.5D isometric in SVG/DOM, not Three.js 3D (recommendation, to be recorded in ADR 0173)

| Criterion | Three.js 3D (vendored ES module) | 2.5D isometric SVG + CSS (recommended) |
|---|---|---|
| No build step (ADR 0041) | Works as a vendored ES module, but a multi-hundred-KB lib (size to be measured with `npm view`, not assumed) plus loaders for glTF art | Zero dependencies; plain SVG + CSS transforms |
| Vendoring / egress (ADR 0013, 0083) | Vendor under `/shared/lib/` or `/office/lib/`, LICENSE + version recorded in the ADR (the 0083 convention: `wwwroot/shared/lib/*/LICENSE*`, versions in ADR 0083 line 29) | Nothing to vendor |
| CSP | No global CSP on app pages (only `CanvasPageHeaders.cs`, artifact/MCP sandbox CSPs), so WebGL is not blocked: a non-issue for both | Same |
| sw.js | Page is outside SHELL like `/fleet` and `/canvas` (sw.js lines 103-112), so neither option touches the all-or-nothing `addAll` | Same |
| Android WebView (ADR 0114) | WebGL context per page, continuous render loop, battery and thermal cost on a phone; context loss handling needed | DOM/SVG with CSS transitions; idle page does no work; browser throttles hidden tabs |
| Accessibility | Canvas is opaque to screen readers; needs a full parallel DOM | Each avatar is a real DOM element with `aria-label`, the list view is the same data; `prefers-reduced-motion` disables walking via CSS alone |
| Theme/palette (ADR 0129/0169) | Colours must be read from computed CSS and pushed into materials, re-read on palette change | SVG `fill: var(--accent)` etc. straight from `shared/themes.css`; palette switch is free |
| Art/animation cost | Models, rigs, animation clips or procedural meshes; lighting; camera controls | Flat isometric tiles and a small set of SVG avatar parts (body, head, colour per agent kind), two-frame walk via CSS |
| Testability | Pixels; e2e can only check that a canvas exists | Playwright and source-text guards can assert avatar elements, their `data-state`, positions and links |

**Recommendation: 2.5D isometric in inline SVG, positions on an isometric grid, movement by CSS transitions.** It fits
every repo constraint without a dependency, is accessible and themeable by construction, and is cheap on Android.
`office-scene.js` is the only file that knows how to draw; `office.js` owns the stream and the state. This leaves a
renderer seam: a later Three.js renderer can replace `office-scene.js` behind the same three calls
(`place(avatar)`, `moveTo(avatarId, stationId)`, `setState(avatarId, state, label)`) and is a separate ADR if wanted.
Rejected: (a) Three.js 3D now (cost above, no capability the read-only view needs); (b) `<canvas>` 2D sprites (loses
the DOM accessibility and test hooks for no gain at this avatar count); (c) a plain list (the user asked for an office;
the list exists anyway as the accessible fallback).

### Findings that shape the backend (evidence)

- **No shared event bus exists.** Fleet, chat turns, background runs and canvas each have their own in-process
  structure. So the aggregator needs a hook in each producer; it cannot subscribe to one thing.
- **Fleet**: the single publish point for every fleet event is `FleetEventLog.Publish`
  (`src/Agent42.Backend/Fleet/FleetEventLog.cs:74`); the log is constructed per task in
  `src/Agent42.Backend/Fleet/FleetTaskService.cs:211`, where the record's user id is in scope. Event type names: read
  `src/Agent42.Backend/Fleet/FleetEventMapper.cs`, `FleetTeamRunner.cs` (`team.started`), `FleetTaskService.Run.cs`,
  `FleetQuestions.cs`. Hook: an optional observer on `FleetEventLog`, invoked after the seq is assigned, outside its
  lock, exceptions caught and logged, never thrown into the run.
  **At most one fleet task runs per user** (`FleetTaskService.cs:199`, the per-user check in `Register`), so the office
  shows at most one active team-room tree per user. **Names for the snapshot come from the hub's own last-signal state**,
  not from the fleet: the running-task registry (`FleetTaskService.cs:48`, private, keyed by task id) holds the record and
  budget but no team or agent names, and replaying the `FleetEventLog` would mean reading the task's Blob log on every
  page load. The hub, which lives exactly as long as the runner in the same process, keeps every fleet avatar's last
  signal until `task.finished`. Recovery: a page reload re-reads the hub (complete); an app restart empties the hub and
  kills the task too (`interrupted` on read, gotcha "A fleet task's `interrupted` status is computed on read, and nothing
  scans at startup" in `.agentic/gotchas.md`), so nothing is missing. No new `FleetTaskService` accessor is needed.
- **Chat**: the single append site for every chat-turn event is `src/Agent42.Backend/Conversations/ChatTurnPump.cs:51`
  (inside `DrainAsync`); the event type is `src/Agent42.Agents/Conversations/AgentStreamEvent.cs` (tool events carry a
  tool name AND the input/result, so the mapper reads the name only). `ChatTurnRunner.StartAsync`
  (`src/Agent42.Backend/Conversations/ChatTurnRunner.cs:47`) has user, conversation and `ephemeral` but no stored-agent
  id; the conversation -> agent link is `ConversationInfo.AgentId`/`AgentName` in
  `src/Agent42.Agents/Conversations/IConversationIndexGrain.cs`. Resolve it once per turn at start, not per event.
- **Background runs go through the chat runner**: `BackgroundRunService.cs:166` calls `runner.StartAsync(handle.UserId,
  handle.RunId, ...)` (the run's conversation id IS the run id). Without care, Step 5 (chat) and Step 6 (background)
  would both emit for one run. Rule: a background run is **its own avatar** (`bg:{runId}`), never the stored agent's.
  `StartAsync` gains an optional trailing `OfficeTurnTag? office = null`; `BackgroundRunService` passes a background tag,
  so the chat mapper attributes that turn's tool signals to `bg:{runId}` and keeps its state `away` (only the label
  changes); `BackgroundRunService` alone sets `away` at start and `idle`/`alert` at finish. Durable index:
  `src/Agent42.Agents/BackgroundRuns/BackgroundRunRegistryGrain.cs` (`ListAsync`). Its entry `Title` is task text
  (`BackgroundRunService.cs:146`): content, never forwarded.
- **One avatar, several turns (refcount rule)**: a stored agent can be working in two conversations at once (two
  chats, or a chat plus a chat-app gateway turn). The hub keeps, per avatar, the set of active turn ids. An avatar's
  displayed state is the state of its most recently updated active turn; `done` on one turn removes that id only, and
  the avatar goes `idle` only when the set is empty. An `alert` is sticky until the next turn starts or 10 minutes pass.
  **User decision: plain (non-agent) chats get NO avatar** (no shared "Assistant" avatar): a turn with no stored
  `AgentId` reports nothing to the office.
- **Canvas**: `CanvasEventHub` is keyed per canvas (`CanvasService.StreamKey(userId, canvasId)`,
  `CanvasService.cs:37`) with per-user caps, so the office must NOT subscribe to it per canvas (it would eat the
  owner's own `/canvas/` subscriber budget). Hook instead at the write path: `CanvasService.cs:374` publishes every
  successful widget write and knows the author (`CanvasAuthor(Id, Name, Kind)`,
  `src/Agent42.Agents/Canvas/CanvasAuthor.cs:23`; kinds Agent/Owner/Chat; chat id `chat:{conversationId}`).
  Question state is on the widget (`QuestionState`, `src/Agent42.Agents/Canvas/CanvasGrainModels.cs:91`, effective
  state from `CanvasQuestionStates.Of`, `CanvasQuestionContent.cs:15-23`: open/answered/declined/expired). Owner writes
  (Kind Owner) produce no office signal. **v1 limitation, decided:** the hub is the only memory of an open question, so
  after an app restart an open question reappears in the office only on its canvas's next write; no snapshot scan of
  canvases (it would read every canvas grain of the user per page load). Recorded in the ADR; a bounded scan is a
  follow-up (Open questions).
- **Stored agents / canvas agents rosters**: `IAgentRegistryGrain.GetAllAsync`
  (`src/Agent42.Agents/StoredAgents/IAgentRegistryGrain.cs`) returns the full `AgentDefinition`
  (`src/Agent42.Agents/StoredAgents/AgentDefinition.cs`: includes the system prompt, key hash, email token). The roster
  calls `GetAllAsync` directly and read-only: it must NOT go through `GET /api/agents`, whose handler seeds the research
  agent first (`src/Agent42.Backend/StoredAgents/AgentApi.StoredAgents.cs:26`, `EnsureResearchAgentAsync`), a write
  side effect a view must not have. Project to `{Id, Name, Kind}` only. Canvas agents: `ICanvasAgentRegistryGrain` via `ICanvasGrains.Agents(userId)`
  (`src/Agent42.Backend/Canvas/CanvasGrains.cs`).
- **SSE exemplar**: `src/Agent42.Backend/Fleet/AgentApi.Fleet.cs` (`StreamFleetEvents` 231-250,
  `WriteEventStreamAsync` 252-285, user from `http.GetUserId()`, foreign id 404, `RequestAborted`) and the
  subscribe-before-snapshot rule (`.agentic/gotchas.md`, "Fleet replay-then-live: subscribe BEFORE reading the store,
  and skip at or below the last seq sent"). The canvas
  owner stream (`Canvas/AgentApi.Canvas.cs:327`) is the snapshot-then-deltas shape the office copies: first frame
  `snapshot`, then deltas with a monotonically increasing `seq`, client drops `<= snapshot.seq`; a full bounded queue
  detaches the subscriber and the client reconnects for a fresh snapshot (canvas `resnapshot`). Heartbeat: use a
  named `ping` event, not an SSE comment, because `EventSource` never exposes comments and the client needs a stall
  watchdog (`.agentic/gotchas.md`, "A public SSE route must re-check the share token before every write, and cancel
  its pending hub read when it ends itself (ADR 0166, live share)"; the heartbeat half applies). No route in
  the repo implements `Last-Event-ID`; the office does not either (a reconnect gets a fresh snapshot, which is
  correct because state is derived).
- **Page shell**: `/canvas/` and `/fleet/` are directory-index static pages (`Program.cs:343-345` `UseDefaultFiles`,
  `UseStaticFiles`; no fallback route), classic scripts, loading `/shared/themes.css`, `/shared/shell.css`,
  `/shared/account.js` and an inline no-FOUC theme/palette script (`wwwroot/fleet/index.html` head). Both are behind
  Easy Auth (not in `infra/modules/container-app.bicep` excludedPaths nor `Auth/PublicPaths.cs`). `/office/` follows
  the same shape and stays authenticated: **no Bicep or `PublicPaths` change**. Fleet uses
  `<meta name="referrer" content="same-origin">` (`.agentic/gotchas.md`, "A page that writes must not set
  `<meta name="referrer" content="no-referrer">`..."; the office does not write in v1, but copy the fleet head as is).
- **Chat deep links do not exist today.** Nothing under `src/Agent42.Backend/wwwroot/js/` opens a conversation from a
  URL parameter (the only `URLSearchParams` readers are `mcp.js:430`, `profile.js:249`, `providers.js:297`,
  `sharetarget.js:74`, none for a conversation; `c` is read only by `wwwroot/canvas/canvas.js`). v1 therefore links
  chat and background avatars to `/` (the chat app) and does NOT add a conversation deep link: that would be a
  `wwwroot/js/` change with its own `CACHE` bump and guards, and is listed in Out of scope / Open questions.
- **Registration (ADR 0105, CLAUDE.md rule 7)**: `AddOffice()` registers `OfficePresenceHub` as a singleton and as
  `IOfficeActivity`. Producers (`FleetTaskService`, `ChatTurnRunner`, `BackgroundRunService`, `CanvasService`) take it as
  an **optional** constructor dependency (`IOfficeActivity? office = null`, treated as a no-op when null), so test hosts and
  silos that never call `AddOffice()` keep working and `AddAgent42Silo()`'s direct-dependency check is not tripped. The
  two hosts call `AddOffice()` right after `AddCanvasService()` (`src/Agent42.Backend/Program.cs:167`,
  `tools/Agent42.DevHost/Program.cs:199`); it varies per host only in being absent from test hosts, so it is a host call,
  not part of `AddAgent42Api()`. The hub is in-process state: CLAUDE.md rule 12 and the new ADR must record it.
- **Service worker**: fleet and canvas are outside SHELL with an early `return` in the fetch handler so an offline
  navigation fails visibly instead of painting the chat app (`sw.js:103-112`, guarded by
  `PwaAssetsTests.ServiceWorker_FleetNavigationNotServedFromShell`). `/office` needs the same. The office adds no file
  under `wwwroot/js/`, so `ServiceWorkerShell_ListsExactlyTheModuleDirectory` and the orphan check are unaffected,
  and those guards cannot see `wwwroot/office/` (`.agentic/gotchas.md`, "A frontend module unreachable from `main.js`
  is invisible to every source-text guard"): `OfficePageAssetsTests` must fetch the office files from the fixture `Client` directly and
  never call `GetAppScriptAsync()`. `CACHE` is bumped anyway because `sw.js` changes (the test pins the value).
- **DevHost**: no demo or fake activity seeding exists (`tools/Agent42.DevHost/Program.cs`); fleet and canvas run
  in memory on the canned client (`Program.cs:195-207`), user `local-dev`.

### Privacy and egress (ADR 0013, 0121, CLAUDE.md rule 13/14)

The feed is owner-scoped (`http.GetUserId()`, the post-alias id) and never leaves the app, so it is not an egress
extension. Even so, **no conversation content enters a signal**: labels are built only from agent names (user- or
planner-chosen, already shown on `/fleet/` and the sidebar), tool names (`ToolName`, not `ToolInput`/`ToolResult`),
fleet event types, canvas widget kind and canvas title (already owner-visible metadata), and fixed strings
("Background run", "Waiting for you"). Never forward: fleet `agent.text`, `agent.thinking`, tool arguments/results,
task text, `prompt` question text, background-run `Title`, `SystemPrompt`, key hashes, email tokens, canvas widget
content. `ephemeral` turns (incognito and eval runs, ADR 0172) produce no signal at all. Unit tests pin this.

### Single replica (CLAUDE.md rule 12)

The hub is process-local and **derived, never authoritative**: after a restart it is empty; the snapshot rebuilds the
roster from grains (stored agents, canvas agents) plus the hub's own state. Background runs in the snapshot: an
index entry (`IBackgroundRunRegistryGrain.ListAsync`) with status `running` is shown as `away` only if
`BackgroundRunService`'s in-process registry also holds that run id (a new internal per-user lookup); otherwise it died
with the process and is omitted. In-flight state of any run that died with the process is therefore correctly absent. During a revision overlap a subscriber on the old replica sees only that replica's
activity; acceptable for a view, documented in the ADR and in rule 12.

### State-to-behaviour mapping (computed on the SERVER, so it is unit-tested in C#)

`OfficeSignal { Seq, AvatarId, AvatarKind (stored|fleet|canvas|chat|background), Name, State, Station, Label, Ref }`.

| Source event | State | Station / behaviour | Label (metadata only) |
|---|---|---|---|
| Chat `ToolCallStart` (tool name X) | `working` | Walks to the station for X's family: web search/read -> library; documents/RAG -> filing cabinets; image -> studio; canvas tools -> whiteboard; MCP tool -> "outside line" phone booth; other -> own desk | tool display name |
| Chat `ToolCallEnd` / text streaming | `thinking` | Back at own desk, typing loop | "Writing" |
| Chat turn done | `idle` | Stays at desk, then idle behaviour | none |
| Chat turn failed / interrupted | `alert` | Desk with alert icon, clears on next turn or after 10 min | "Failed" |
| Fleet `task.started` | `working` | Team room for the task appears | "Fleet task" |
| Fleet `team.started` (depth d) | `working` | A sub-team room next to the parent room (rooms nest by `parentTeamId`, capped visually at the budget's depth) | team name if the planner named it, else "Team" |
| Fleet `agent.started` | `working` | Fleet avatar spawns at its team room door and sits | agent name |
| Fleet `tool.call` | `working` | Same station mapping as chat | tool name |
| Fleet `judge.started` / `verdict` | `reviewing` | Avatar walks to the room's review table | "Reviewing" |
| Fleet `prompt` (question open) | `waiting` | Avatar walks to the user's desk, bubble "?" | "Waiting for you" |
| Fleet `agent.done` | `done` | Leaves the room, fades out after a few seconds | none |
| Fleet `agent.failed` / `workflow.error` / `planner.failed` | `alert` | Alert icon over the avatar | "Failed" (never the error text) |
| Fleet `task.finished` | `done` | Room lights dim, then the room is removed | outcome word (completed/failed/stopped) |
| Canvas write by an Agent-kind author | `working` | Canvas agent walks to the whiteboard | canvas title + widget kind |
| Canvas question widget opened (state open) | `waiting` | Avatar at the user's desk with a "?" bubble until answered/declined/expired | "Waiting for you" |
| Canvas question answered/declined/expired | `idle` | Walks back | none |
| Background run started | `away` | Avatar walks out of the office door | "Background run" |
| Background run finished | `idle` / `alert` | Walks back in (alert if failed) | outcome word |
| No signal for N minutes | `idle` | Idle loop: coffee machine, window, desk (client-side only, random, never on reduced motion) | none |


Background-run turns follow the background rows only: their chat tool signals update the label of `bg:{runId}` and
never change its `away` state (see "Background runs go through the chat runner").

### Deep link per avatar (`Ref`)

| Avatar | Link |
|---|---|
| Stored agent / plain chat | `/` (the chat app). No conversation deep link exists today (see findings); adding one is out of scope for v1 |
| Fleet task / fleet agent | `/fleet/?task={taskId}` (the shape the fleet push already opens, `wwwroot/sw.js` line 161) |
| Canvas agent (writing or asking) | `/canvas/?c={canvasId}&w={widgetId}` (read by `wwwroot/canvas/canvas.js`; the chat canvas tool's link shape, ADR 0166) |
| Background run | `/` (same reason as chat) |

Links are same-origin, built from ids only.

## Steps

Phase A: contract and spike.

1. **Presence contract + hub + endpoint (no producers yet).** Create `Office/OfficeSignal.cs`, `IOfficeActivity.cs`,
   `OfficePresenceHub.cs` (implements `IOfficeActivity`; per user: per-avatar last signal plus the set of active turn
   ids (the refcount rule), monotonically increasing seq, bounded subscriber channels with a per-user subscriber cap and
   a global cap as constants in `OfficeLimits`; a full queue detaches the subscriber; fleet avatars are evicted after
   `task.finished`, done avatars after their fade, and a per-user avatar cap bounds memory), `OfficeRoster.cs` (calls
   `IAgentRegistryGrain.GetAllAsync` and the canvas agent registry directly, never the `/api/agents` handler, and
   projects to `{Id, Name, Kind}`), `AgentApi.Office.cs` (`MapOfficeEndpoints`: GET `/api/office/snapshot` JSON, GET
   `/api/office/stream` SSE: subscribe first, then build the snapshot, first frame `snapshot`, then `signal` frames, a
   named `ping` every 15 s, ends on `RequestAborted`; user from `http.GetUserId()`), `OfficeRegistration.cs`
   (`AddOffice()`). Wire `MapOfficeEndpoints` into `AgentApi.MapAgentApi`; call `AddOffice()` in
   `src/Agent42.Backend/Program.cs` and `tools/Agent42.DevHost/Program.cs` right after `AddCanvasService()`, and in
   `tests/Agent42.Tests/SharedApiFixture.cs`.
   Verify: `dotnet build Agent42.slnx`; `dotnet test Agent42.slnx --filter "FullyQualifiedName~OfficePresenceHubTests|FullyQualifiedName~OfficeApiTests|FullyQualifiedName~AgentApiReachabilityTests"`.
2. **DevHost demo feed + page skeleton (the spike).** `tools/Agent42.DevHost/OfficeDemoSource.cs`: a hosted service
   registered only when `Office:DemoFeed=true`, that reports a scripted loop of signals for `local-dev` covering every
   row of the mapping table. Page `wwwroot/office/index.html` (copy the fleet head: theme/palette script, `themes.css`,
   `shell.css`, `account.js`, referrer `same-origin`, robots noindex), `office.js` (EventSource, snapshot/seq handling,
   ping watchdog that reconnects, `#conn` indicator like canvas), `office-scene.js` (isometric SVG floor, desks,
   stations, rooms; `place`/`moveTo`/`setState`; avatar colours by CSS class mapped to `themes.css` variables, cycled per
   avatar kind, never literal colours), `office.css`. Measure on DevHost with ~20 avatars: desktop Chrome and an Android
   device or emulator in the companion app WebView (CPU in the DevTools performance panel, smooth movement). Record the
   measurement in the ADR draft. If Android is unacceptable, reduce movement (teleport with a fade) before going on;
   do not switch to Three.js without a new decision.
   Verify: `dotnet run --project tools/Agent42.DevHost` with `Office__DemoFeed=true`, open `/office/`;
   `dotnet test Agent42.slnx --filter FullyQualifiedName~OfficePageAssetsTests`.
3. **sw.js, sidebar link, e2e.** Add `if (url.pathname.startsWith("/office")) return;` beside `/canvas`, bump `CACHE`
   (update `PwaAssetsTests.ServiceWorker_CacheNameIsCurrent`), add `ServiceWorker_OfficeNavigationNotServedFromShell`
   (copy `ServiceWorker_FleetNavigationNotServedFromShell`). Add `#officeLink` to the sidebar footer in
   `wwwroot/index.html` (plain link, no JS module, like `#canvasLink`, ADR 0169 point 3) and extend
   `PwaAssetsTests.AccountMenu_HoldsSettingsAndSignOut_AndTheFooterLinksToCanvas` (which already slices the footer and
   asserts `#canvasLink`) or add a sibling test in `PwaAssetsTests`; a back link `#chatLink` on the office page. Add
   `tests/e2e/office.spec.mjs`, extend the devhost `testMatch` in `tests/e2e/playwright.config.mjs` to
   `/(devhost|canvas|office)\.spec\.mjs/`, and set `Office__DemoFeed: "true"` in its webServer env.
   Verify: `dotnet test Agent42.slnx --filter FullyQualifiedName~PwaAssetsTests`;
   `E2E_PROJECT=devhost npx playwright test office` in `tests/e2e`.

Phase B: real sources. Steps 4-7 are **parallelizable** after Step 1 (different files; if dispatched concurrently,
worktree isolation per CLAUDE.md). Steps 5 and 6 both touch `ChatTurnRunner.StartAsync`'s signature: run 6 after 5, or
land the `OfficeTurnTag` parameter in Step 5.

4. **Fleet source.** Add an optional observer to `FleetEventLog` (constructor parameter, default null; called after seq
   assignment, outside the lock, exceptions caught and logged), constructed in `FleetTaskService.Register` with the
   record's user id and task id. A pure `OfficeFleetMapper` (in `Office/`) maps fleet type + `Data` to an `OfficeSignal`
   or null, reading only names, ids and types. No new `FleetTaskService` accessor: snapshot names come from the hub
   (findings, "Fleet").
   Verify: `OfficeSignalMapperTests` (fleet cases incl. a content-carrying event yields no content), `FleetTaskServiceTests`
   (observer receives signals; a throwing observer does not fail the task), `OfficeApiTests` (snapshot after fleet
   signals lists the room and agents).
5. **Chat source.** `ChatTurnPump` gains an optional trailing observer parameter (default null), so the five test call
   sites (`ChatTurnMultiReplicaTests.cs` 58, 98; `ChatTurnTailTests.cs` 37, 161; `ChatTurnTestSupport.cs` 86) compile
   unchanged; the observer is called inside `DrainAsync` next to `feed.Append` (line 51) in a try/catch that logs and
   never fails the turn. `ChatTurnRunner.StartAsync` gains an optional trailing `OfficeTurnTag? office = null`; for
   non-ephemeral turns without a tag it resolves `AgentId`/`AgentName` from the conversation index grain once (a
   failure or no `AgentId` means no office observer at all (plain chats have no avatar), never a failed turn) and builds the observer. `OfficeChatMapper` maps
   `ToolCallStart`, `ToolCallEnd`, the first text event, `Done` and failure (tool-name-to-station table lives here); the
   hub applies the refcount rule keyed by turn id. Text signals only on state transitions, never one per delta.
   Verify: `OfficeSignalMapperTests` (chat cases, `ToolInput` canary never in a label);
   `ChatTurnTailTests.Office_EphemeralTurn_ReportsNothing` and `ChatTurnTailTests.Office_ThrowingObserver_DoesNotFailTheTurn`
   (runner/pump level); `OfficePresenceHubTests.TwoTurnsOneAvatar_StaysWorkingUntilBothEnd`; existing chat-turn tests green.
6. **Background-run source.** `BackgroundRunService` reports `away` for `bg:{runId}` at start and `idle`/`alert` at
   finish, and passes `OfficeTurnTag.Background(runId)` to `runner.StartAsync` (line 166). Add an internal per-user
   lookup of running run ids so the roster shows an index entry with status `running` only when the run is live in
   this process. Never read `Title`.
   Verify: `BackgroundRunServiceTests.Office_StartAndFinish_ReportAwayThenIdle`,
   `BackgroundRunServiceTests.Office_RunTurn_DoesNotMoveTheStoredAgentAvatar`,
   `OfficeApiTests.Snapshot_ShowsOnlyLiveBackgroundRuns`.
7. **Canvas source.** After `hub.Publish` at `CanvasService.cs:374`, report Agent- and Chat-kind writes (Owner kind:
   nothing). A question widget write with state open reports `waiting`; the answer path in `CanvasService.Questions.cs`
   and the expiry/sweep path report `idle`. No snapshot scan (v1 limitation in findings).
   Verify: `CanvasServiceTests.Office_*` / `CanvasQuestionTests.Office_*` additions; `OfficeSignalMapperTests` canvas cases.

Phase C: polish.

8. **Accessibility, reduced motion, theme, idle behaviours.** A visible "List" toggle renders the same state as a
   table (avatar, state, label, link) for screen readers and small screens; an `aria-live="polite"` region announces
   only `waiting` and `alert` transitions; under `prefers-reduced-motion: reduce` avatars move without transitions and
   idle wandering is off; all colours from `themes.css` variables (no `#hex`, `rgb(` or named colour literals in
   `office.css` or `office-scene.js`, which builds the SVG avatar parts and sets only classes); the page pauses idle
   animation when `document.hidden`. Deep links per the table.
   Verify: `OfficePageAssetsTests` (reduced-motion rule present, no colour literals in `office.css` and
   `office-scene.js`, list view and live region exist, links built from ids); `office.spec.mjs` (list view toggle, an
   alert avatar announced).

Phase D: docs.

9. **ADR, CLAUDE.md, feature doc, gotchas.** Run `/decide` for ADR 0173 (re-check the highest number first): the page,
   the 2.5D-over-3D decision with the table above and the Android measurement from Step 2, the presence contract, the
   no-content rule, the refcount and background-avatar rules, the derived-only in-process state and the single-replica
   note, the v1 limitations (no chat deep link, open canvas questions after a restart). Add the CLAUDE.md Feature-map
   row ("Virtual office: `/office/` read-only live view of stored, fleet and canvas agents, server-mapped presence
   signals, no content in labels, derived in-process state | 0173") and add the office presence hub to cross-cutting
   rule 12's list. Write `docs/features/virtual-office.md` (required; same shape as `docs/features/canvas.md`). Gotchas
   (`/gotcha`): producers report through an optional `IOfficeActivity` and never block or throw into a run; a new
   signal field must not carry content (pointer to the mapper tests); a background run is its own avatar;
   `wwwroot/office/` is invisible to `GetAppScriptAsync`.
   Verify: `dotnet test Agent42.slnx --filter FullyQualifiedName~QualityGateTests` and the doc-path integrity check CI runs.

## Acceptance criteria -> test mapping

API tests use the shared host `tests/Agent42.Tests/SharedApiFixture.cs` (the API-test exemplar in `.agentic/gotchas.md`,
with `tests/Agent42.Tests/McpServersApiTests.cs` as the shape); page asset tests use `StaticAssetsServerFixture`.

| # | Acceptance criterion | Test | File |
|---|---|---|---|
| 1 | Hub keeps last state per avatar, assigns increasing seq, fans out, detaches a full subscriber, enforces caps, evicts finished fleet avatars | `OfficePresenceHubTests` | `tests/Agent42.Tests/OfficePresenceHubTests.cs` |
| 2 | One avatar with two active turns stays working until both end | `OfficePresenceHubTests.TwoTurnsOneAvatar_StaysWorkingUntilBothEnd` | `OfficePresenceHubTests.cs` |
| 3 | `/api/office/stream` is owner-scoped: user A never sees user B's signals | `OfficeApiTests.Stream_IsScopedToTheCaller` | `tests/Agent42.Tests/OfficeApiTests.cs` |
| 4 | Stream sends `snapshot` first, then signals, no gap or duplicate when a signal races the snapshot | `OfficeApiTests.Stream_SnapshotThenLive_ExactlyOnce` | `OfficeApiTests.cs` |
| 5 | Stream emits a named `ping` and ends on client abort | `OfficeApiTests.Stream_SendsPing_AndEndsOnAbort` | `OfficeApiTests.cs` |
| 6 | `MapOfficeEndpoints` is reachable from `MapAgentApi` | `AgentApiReachabilityTests` (existing, picks up the new part) | `tests/Agent42.Tests/AgentApiReachabilityTests.cs` |
| 7 | Snapshot roster carries only id, name, kind, and reading it does not seed the research agent | `OfficeApiTests.Snapshot_ProjectsRosterWithoutSecretsOrPrompts`, `OfficeApiTests.Snapshot_DoesNotSeedTheResearchAgent` | `OfficeApiTests.cs` |
| 8 | Snapshot includes in-flight fleet work (room + agent names) from the hub | `OfficeApiTests.Snapshot_IncludesInFlightFleetWork` | `OfficeApiTests.cs` |
| 9 | Snapshot shows a `running` background run only when it is live in-process | `OfficeApiTests.Snapshot_ShowsOnlyLiveBackgroundRuns` | `OfficeApiTests.cs` |
| 10 | Every mapping-table row maps to the expected state/station; content-carrying events never put content in `Label` | `OfficeSignalMapperTests` (theory per row + content canary strings) | `tests/Agent42.Tests/OfficeSignalMapperTests.cs` |
| 11 | Ephemeral (incognito/eval) chat turns produce no signal; a throwing observer never fails a turn | `ChatTurnTailTests.Office_EphemeralTurn_ReportsNothing`, `ChatTurnTailTests.Office_ThrowingObserver_DoesNotFailTheTurn` | `tests/Agent42.Tests/ChatTurnTailTests.cs` |
| 12 | Fleet events reach the office; a throwing observer does not fail the task | `FleetTaskServiceTests.OfficeObserver_*` | `tests/Agent42.Tests/FleetTaskServiceTests.cs` |
| 13 | Canvas agent writes and open questions report working/waiting live; answer/decline/expiry report idle; owner writes report nothing (no restart recovery in v1) | `CanvasServiceTests.Office_*`, `CanvasQuestionTests.Office_*` | `tests/Agent42.Tests/CanvasServiceTests.cs`, `CanvasQuestionTests.cs` |
| 14 | Background run start/finish report away/idle on `bg:{runId}` with a fixed label, and its turn never moves the stored agent's avatar | `BackgroundRunServiceTests.Office_*` | `tests/Agent42.Tests/BackgroundRunServiceTests.cs` |
| 15 | `/office/` page and assets are served, use the shared shell and theme, referrer `same-origin`, no colour literals in `office.css`/`office-scene.js`, reduced-motion rule, list view, live region | `OfficePageAssetsTests` (fetches from the fixture `Client`, never `GetAppScriptAsync`) | `tests/Agent42.Tests/OfficePageAssetsTests.cs` |
| 16 | Offline `/office/` navigation is not served from SHELL; `CACHE` bumped | `PwaAssetsTests.ServiceWorker_OfficeNavigationNotServedFromShell`, `ServiceWorker_CacheNameIsCurrent` | `tests/Agent42.Tests/PwaAssetsTests.cs` |
| 17 | Sidebar footer has a plain `/office/` link | `PwaAssetsTests.AccountMenu_HoldsSettingsAndSignOut_AndTheFooterLinksToCanvas` (extended) or a sibling in `PwaAssetsTests` | `tests/Agent42.Tests/PwaAssetsTests.cs` |
| 18 | DevHost demo feed (`OfficeDemoSource`) drives the page: avatars render, a waiting avatar shows a bubble, list view lists them with links, no console errors | `office.spec.mjs` | `tests/e2e/office.spec.mjs` |
| 19 | `/office` stays behind auth (no new public path) | `PublicPathsTests` / `EasyAuthExclusionTests` unchanged and green | existing |

## Quality gate checklist (copied from `.agentic/quality-gates.yaml` at plan time)

- [ ] `coverage_new_code_pct_min: 80` (`node .agentic/scripts/check-new-code-coverage.mjs`)
- [ ] `cognitive_complexity_max: 15` (S3776, build error)
- [ ] `method_lines_max: 80` (S138, build error)
- [ ] `method_params_max: 11` (S107, build error)
- [ ] `e2e_failing_tests_max: 0` (Playwright devhost layer incl. `office.spec.mjs`)
- [ ] `dependencies.vulnerable_packages: 0`; `add_policy: latest-stable` (this plan adds no package)
- [ ] `dotnet build Agent42.slnx`, `dotnet test Agent42.slnx`, `dotnet format Agent42.slnx --verify-no-changes`
- [ ] `node .agentic/scripts/code-shape.mjs` (report, not a gate)
- [ ] Work on a `feature/virtual-office` branch, never `main` (`branches.protected: [main]`)

## Out of scope

- Any interaction: dragging tasks onto agents, starting/stopping runs, answering questions from the office (deep links
  go to the pages that already do this).
- A chat conversation deep link (`/?c=` or similar): would be a `wwwroot/js/` change; chat avatars link to `/` in v1.
- Recovering open canvas questions after an app restart (no snapshot scan in v1).
- Share links, public routes, any Easy Auth `excludedPaths` / `PublicPaths` change.
- Persistence of office state or layout (no grain, no Blob, no new `[Id(n)]` field).
- Non-owner or multi-user visibility (a team office).
- True 3D / Three.js (a possible later renderer behind the `office-scene.js` seam, its own ADR).
- Android app native specifics beyond the WebView measurement in Step 2.
- Offline support for `/office/` (outside SHELL by design).
- Separate avatars per entry channel: chat-app gateway turns, scheduled reminder turns and `/api/agent-run` calls get no
  avatar of their own. Those that run through `ChatTurnRunner` appear as their conversation's stored agent (none if
  the chat has no stored agent); those that do not appear not at all in v1. The executor records in the ADR which channels go through
  `ChatTurnRunner`.

## Decisions (user, 2026-12-17)

1. **Plain chats:** no avatar at all. Only chats bound to a stored agent appear.
2. **Open canvas questions after a restart:** losing them until the next canvas write is accepted; no snapshot scan.
3. **Fleet agent avatars:** show every agent (capped per room with a "+N" badge), not just teams as rooms.
4. **Chat deep links:** v1 links chat avatars to `/`; a conversation deep link in the chat app (a `wwwroot/js/`
   change, with `CACHE` bump) is wanted as a **follow-up plan**, not part of this one.

## Review

Critic review on the first draft (verdict: not ready). All findings were checked against the tree; the spec above
incorporates them.

| # | Finding | Handling |
|---|---|---|
| 1 | `/?c=` chat deep link does not exist | Confirmed (only `canvas.js` reads `c`; no conversation `URLSearchParams` reader in `wwwroot/js/`). Chat/background avatars link to `/`; deep link moved to Out of scope and Open question 4; "no `wwwroot/js/` change" now holds |
| 2 | Fleet snapshot names: the running registry holds none | Confirmed. Names come from the hub's last-signal state; restart recovery stated; the planned `FleetTaskService` accessor removed; one-task-per-user limit (`FleetTaskService.cs:199`) cited; Open question 3 rewritten |
| 3 | Background runs double-emit through `ChatTurnRunner` | Confirmed (`BackgroundRunService.cs:166`). Separate `bg:{runId}` avatar via `OfficeTurnTag`; refcount rule added to findings, hub, and ACs 2 and 14 |
| 4 | `ChatTurnPump` test call sites | Confirmed and named; observer optional and exception-safe inside `DrainAsync` |
| 5 | Registration hedge, wrong file | Fixed: optional `IOfficeActivity?` dependency, `AddOffice()` in both `Program.cs` files after `AddCanvasService()` and in `SharedApiFixture`; ADR 0105 / rule 12 cited |
| 6 | `/api/agents` seeds the research agent | Confirmed (`AgentApi.StoredAgents.cs:26`); roster reads the grain directly; AC 7 |
| 7 | Canvas question snapshot | Stated as a decided v1 limitation; AC 13 scoped |
| 8 | Test mapping gaps | AC 17 names `PwaAssetsTests.AccountMenu_HoldsSettingsAndSignOut_AndTheFooterLinksToCanvas`; runner-level tests named (AC 11); ACs 8, 9, 18 added; colour-literal check scoped to `office.css` and `office-scene.js`; fixture named |
| 9 | Out of scope vs open question 4 | Made consistent; the old Open question 4 replaced by the deep-link question |
| 10 | Feature doc optional | Now required: `docs/features/virtual-office.md` |
| 11 | Paraphrase, gotcha titles, `_runs` naming | Findings now point at paths; every cited gotcha title checked in `.agentic/gotchas.md`; registry field cited by line, not name |

No findings rejected.

## Divergences from the plan (as implemented)

- **Background runs in the snapshot:** no extra index/live-lookup in `OfficeRoster`. The hub already holds exactly the live runs (it is filled by `BackgroundRunService`), so a `running` index entry whose process died is absent by construction (`OfficeApiTests.Snapshot_ShowsOnlyLiveBackgroundRuns`). Finished `bg:` avatars are evicted after the alert retention (10 min).
- **Canvas:** the label is the widget KIND only (no canvas title: not available at the commit point). Chat-kind canvas writes are not reported (the chat's stored agent is already on screen through its turn). Question expiry returns the asker to idle through a per-process timer in `CanvasService` (untested; restart drops it). Canvas tests live in `CanvasQuestionTests` (`Office_*`), not `CanvasServiceTests`.
- **Client-side idle fallback:** a working avatar not heard from for 3 minutes (alert: 10) is shown idle again in `office.js`.
- **Step 2 measurement NOT done:** no Android WebView / CPU measurement. Desktop Chromium smoke only (Playwright against the DevHost demo feed). Recorded as open in ADR 0173.
- **Step 8** was largely built into Step 2 (list view, live region, reduced motion); tests are in `OfficePageAssetsTests` and `office.spec.mjs`.
- `ChatTurnTailTests` office tests use `Text(...)` helper; `OfficeTestSupport.RecordingOffice` is shared.
