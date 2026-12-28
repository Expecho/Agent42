# Plan: office presence from AI clients, channel avatars, conversation links, timeline

planned-against: main @ ce617fc

## Overview

The virtual office only sees an outside agent when the model writes a canvas widget. Add a presence-only route that
Claude Code reports to automatically through a plugin, then close four office gaps: who/where per session, runs with no
avatar, links to the exact conversation, and a stored timeline.

Ship as **three MRs**, each green on its own: MR1 = steps 1-6 (presence + plugin + session avatars),
MR2 = steps 7-9 (channel avatars + deep links), MR3 = steps 10-12 (timeline).

## User decisions (interview, 2026-12-28)

- Timeline is **stored per user, 7 days**.
- The repo folder name is sent **by default** (a plugin setting turns it off).
- **One avatar per client session**; its subagents are a count on that avatar, not avatars of their own. Cap **16 sessions** per key.
- Plain-chat work from chat apps, reminders etc. gets a **channel avatar**; a stored agent's work shows on its own avatar.
- Out of scope by the user's selection: push on a long wait, the Android performance check.

## Context & constraints

Governing: ADR 0173 (+ amendment), 0183, 0166 (actors), 0013 (egress/content), 0039/0040 (flat namespace), 0041 (modules),
0105/0106, 0111, 0162/0165/0175, 0178. Gotchas: the "virtual office" entries, the canvas actor entry, the
`excludedPaths` entry, CLAUDE.md cross-cutting rules 2, 3, 4, 5, 9, 12.

Findings:

- `/api/canvas-mcp` is gated by path **prefix** (`Canvas/CanvasMcpServerRegistration.cs`, `UseWhen(StartsWithSegments)`), and
  `/api/canvas-mcp/*` is already in `Auth/PublicPaths.cs` and the Bicep `excludedPaths`. A plain `MapPost` at
  `/api/canvas-mcp/presence` is key-gated and public with **no infra change**. `MapMcp` covers only the bare and slash forms;
  `McpSurfaceScope` affects MCP transport only. Verify both by test, they were read, not run.
- The gate puts `CanvasMcpCaller` in `HttpContext.Items`; the user id comes from it, never `GetUserId()` (rule 4).
- `OfficePresenceHub` purges lazily and **sends no signal** on purge, so every kind that leaves or settles by idleness needs the
  same rule in `office.js` (gotcha "A canvas sub-actor is a label"). The page already idles `working`/`thinking` `STAFF`
  avatars after **3 min** (`STALE_WORK_MS`) and drops sub-actors after 11 (`ACTOR_IDLE_MS`). The hub has no idle rule for kind
  `canvas`, so a reload shows it "working" again.
- The page reaches the renderer through `scene-proxy.js`; `scene.place` passes only `{id, kind, name, room}`. `scene/renderer.js`
  gives every non-fleet kind a desk, `scene/characters.js` picks the look by kind, and List view and card print the raw kind.
- The key gate logs every request at Information (`Mcp/McpClientLog.cs`).
- Signals are broadcast to other replicas as serialised `OfficeSignal` (`Report` sends, `ReportLocal` receives).
- The Agents project cannot see `IOfficeActivity`. The grain resolves optional ports with `ServiceProvider.GetService`
  (exemplar: `ICanvasWriter` in `Conversations/AgentGrain.cs`). Do not add a grain ctor parameter.
- Runs with no presence today: gateway `ChatGateway/ChatTurnPipeline.Turn.cs` `DrainAsync`; `AgentGrain.ReceiveReminder` ->
  `RunReminderAsync` (no event stream); `AgentGrain.RunBackgroundTurnAsync` (agent-run, inbound email, mail watch, and also
  fleet/background result turns).
- No chat URL parameter exists. `wwwroot/js/conversations.js` `selectConversation(id)` is the open path; push uses a window
  message. `sw.js` navigations are network-first, so a query string needs no SW change beyond the `CACHE` bump.
- `wwwroot/office/` may name no colour, even in comments, and injects no HTML (`OfficePageAssetsTests`).
- Claude Code (docs read 2026-12-28; the Notification/SubagentStop input fields came from a summary - **verify by logging
  one real hook payload before writing the mapping**): plugin = `.claude-plugin/plugin.json` + `hooks/hooks.json` (with a top
  `hooks` wrapper); `userConfig` with `sensitive: true` for the key, read as `CLAUDE_PLUGIN_OPTION_<KEY>`; command hooks take
  `async`; on Windows exec form needs a real `.exe`; SessionEnd hooks share a 1.5 s budget; async hooks are killed at teardown
  of `claude -p`. https://code.claude.com/docs/en/hooks , /plugins-reference , /plugin-marketplaces

## Design

### Presence contract (client-neutral; per-client mapping lives in the client)

`POST /api/canvas-mcp/presence`, header `X-Api-Key` (a canvas key). Body, max 2 KB, closed set:

| field | rule |
|---|---|
| `event` | `session_start`, `session_end`, `prompt`, `tool_start`, `tool_end`, `waiting`, `subagent_start`, `subagent_stop`, `turn_end`, `turn_failed`, `compact` |
| `session` | required, `[A-Za-z0-9-]{8,64}` |
| `client` | `claude-code`, `codex`, `cursor`, `copilot`, `gemini`, else `other` |
| `tool` | optional, `[A-Za-z0-9_.:-]{1,64}`, otherwise dropped |
| `subagent` | optional, same charset as session |
| `repo` | optional, passed through `CanvasActors.Normalize`; refused label = omitted, never a 400 |
| `wait` | optional: `permission`, `input` |
| `at` | client unix ms |

Answers: 204; 400 for unknown `event`/bad `session`; 401 from the gate; 429 from an own per-key limiter (never the canvas
write budgets): **600/min** for tool and subagent events, a separate **120/min** for all others, so a busy key can't drop
`waiting` or `turn_end`. Unknown fields are ignored and never logged. The gate **skips `McpClientLog` for the presence path**
(rejections are still logged), or each tool call adds two log lines.

Mapping: `session_start` idle at desk; `prompt` thinking; `tool_start` working at a station (Read/Grep/Glob/NotebookRead ->
files; WebSearch/WebFetch -> library; `mcp__*canvas*` -> whiteboard; other `mcp__*` -> phone; Task/Agent -> meeting; else desk),
label = tool name; `tool_end` thinking; `waiting` waiting at the user desk ("Needs permission" / "Needs input"); `turn_end`
idle "Finished"; `turn_failed` alert "Failed"; `compact` **thinking** at desk "Tidying up" (idle would read as finished); `session_end` done (fades).

Avatar: new kind `session`, id `session:{agentId}:{session}`, `Parent = canvas:{agentId}`, name = repo, else `session ` +
first 4 chars; `Client` shown beside it. `OfficeRoster` keeps one only under a rostered canvas agent (as for `canvas-actor`).

Rules in the hub:
- **Ordering.** Async hooks can arrive out of order: a state change with `ClientAt` older than the avatar's last applied one is
  dropped. Subagent add/remove is applied regardless; a stop seen before its start is remembered so the start adds nothing.
- **Tombstones.** A removed or ended session keeps `(id, last ClientAt)` for 10 min: an older event is dropped, a newer one
  (resume) brings it back.
- **Waiting belongs to its origin** (the `subagent` id of the `waiting` event, or main). It is cleared by the next
  `tool_start`/`tool_end`/`turn_end`/`turn_failed` from that origin, or any `prompt`. Events from other origins only update the
  count. Known limit: a parallel tool of the same origin finishing clears it early.
- **Count reset.** `prompt`, `turn_end` and `turn_failed` empty the subagent set, so a lost async `subagent_stop` can't leave
  `+N` forever.
- **Expiry**, in the hub purge **and** `office.js` (per kind; test both):
  `session`: thinking -> idle 10 min, working -> idle 30 min (long builds have no events), removed 30 min after going idle,
  waiting removed after 2 h. `canvas`: working -> idle 3 min in the hub too, matching the page. `channel`: removed 10 min after
  settling. `stored`, `canvas`, `canvas-actor` page timeouts stay as they are.
- **Cap** 16 sessions per parent, refused when full (the request still answers 204).

`OfficeSignal` gains trailing defaulted fields: `Client`, `Child`, `ChildEnd`, `ClientAt`, `Children` (count, hub-stamped).
No persisted-state impact; both replicas run one version apart during a rollover, unknown JSON fields are ignored.

### Content rule

Only the fields above leave the user's machine. Never prompts, tool input or output, paths, transcript path, or messages.
`http`-type hooks are **rejected** because they post the whole event. The repo folder name is new metadata stored up to
7 days: record it in ADR 0184 as an ADR 0013 note.

## Affected areas

- `src/Agent42.Backend/Office/` (`OfficeSignal`, `OfficePresenceHub`, `OfficeRoster`, `OfficeChatMapper`, `OfficeStations`,
  `OfficeRegistration`, `AgentApi.Office.cs`, new `OfficePresenceEndpoint.cs`, `ExternalPresenceMapper.cs`, `RunPresence.cs`,
  `OfficeTimelineRecorder.cs`), `Mcp/McpClientLog.cs` call site in the gate
- `src/Agent42.Backend/Canvas/CanvasMcpServerRegistration.cs` (map the route)
- `src/Agent42.Backend/ChatGateway/ChatTurnPipeline.Turn.cs`, `Conversations/ChatTurnRunner(.Office).cs`
- `src/Agent42.Agents/` (new `IRunPresence`, `Conversations/AgentGrain.cs` call sites in a small partial, new timeline grain)
- `src/Agent42.Backend/wwwroot/office/` (`office.js`, `roster.js`, `scene-proxy.js`, `scene/{renderer,characters,labels}.js`,
  `index.html`, `office.css`),
  `wwwroot/js/` (`conversations.js`, `main.js`), `wwwroot/sw.js`
- `tools/claude-code-plugin/` (new), `.claude-plugin/marketplace.json` (new, repo root), `tools/Agent42.DevHost/OfficeDemoSource.cs`
- `.github/workflows/pr-checks.yml`, `docs/features/virtual-office.md`, ADR 0184, CLAUDE.md map rows + rule 12

## Steps

### MR1 - presence and plugin

0. **Capture real hook payloads first** (throwaway local hook writing stdin to a file, outside the repo, deleted after): every
   event in step 5, including tool hooks **inside a subagent** (the count and waiting rules need `agent_id` there) and a
   permission prompt from a subagent. Record the field names (not values) in this spec; adjust the design if `agent_id` is missing.

   **Result (2026-12-28, Claude Code 2.1.358, `claude -p`; field names only):**
   - All events: `session_id`, `transcript_path`, `cwd`, `hook_event_name`; all but SessionStart add `prompt_id`.
   - SessionStart `source`; SessionEnd `reason`; UserPromptSubmit `prompt`.
   - PreToolUse `tool_name`, `tool_input`, `tool_use_id`; PostToolUse adds `tool_response`, `duration_ms`.
   - **Inside a subagent** every tool hook carries `agent_id` and `agent_type`; SubagentStart/Stop carry both.
   - **PermissionRequest** fires for a subagent's prompt **with `agent_id`** (`tool_name`, `tool_input`,
     `permission_suggestions`). So `waiting`/`permission` comes from `PermissionRequest`, not from the
     `permission_prompt` notification (not observed, and it could not be attributed to an origin).
     `Notification` is kept for `elicitation_dialog` and `agent_needs_input` (field `notification_type`, from the docs).
   - `PostToolUseFailure` is also mapped to `tool_end`.

1. **ADR 0184** via `/decide`: external presence route on the canvas key prefix; `session` kind and cap; content rule; channel
   avatars; conversation refs; stored 7-day timeline. Partially supersedes ADR 0173 ("no persistence", "plain chats get no
   avatar", chat ref `/`); extends 0166. Verify: doc-path integrity tests.
2. **Signal fields and hub rules** (`OfficeSignal`, `OfficePresenceHub`, `OfficeRoster`). Tests in `OfficePresenceHubTests`
   with a fake `TimeProvider`: ordering, tombstone, subagent counting and reset, waiting by origin, each expiry, cap, roster
   parent rule.
3. **Endpoint + mapper + limiter.** New `ExternalPresenceMapper` (pure), endpoint mapped next to the canvas MCP map so both hosts
   get it; `IOfficeActivity` optional (204 without it). Tests: mapper table with a canary in every ignored field; API tests on
   the `CanvasMcpFixture` shape for 401 (no key, stored-agent key), 204, 400, 429, body cap, and another user's snapshot unaffected;
   `PublicPathsTests`/`EasyAuthExclusionTests` stay green with a case for the new path.
4. **Office page** (parallel with 5 after 2): `session` in `STAFF` (wander/small talk), child ordering in `roster.js`,
   **per-kind** stale constants replacing the single `STALE_WORK_MS` use; pass `client` and `children` through `office.js` ->
   `scene-proxy.js` -> renderer -> `labels.js` for the `+N` badge; roster and card show them; readable kind names in List view and
   card; a `session` look in `characters.js`; sessions get desks (check the floor at 16 sessions + 8 actors).
   `OfficePageAssetsTests` pins the constants. Demo feed gains two sessions; extend `tests/e2e/office.spec.mjs`
   (session row under its key, badge, waiting state).
5. **Plugin** `tools/claude-code-plugin/`: `plugin.json` (`userConfig`: `url` required with no default (ADR 0128), `api_key`
   sensitive, `send_repo` default true), `hooks/hooks.json`, `scripts/presence.mjs` (exec form `node`, Node 18+, no
   dependencies). Hooks: SessionStart, UserPromptSubmit, PreToolUse, PostToolUse, Notification (`permission_prompt`,
   `elicitation_dialog`, `agent_needs_input`; **not** `idle_prompt`, which would mark every finished session as waiting),
   SubagentStart/Stop, Stop, StopFailure, PreCompact, SessionEnd. All async except SessionEnd (1 s request timeout).
   Script rules: **never writes stdout** (SessionStart/UserPromptSubmit stdout enters the model's context), always exits 0,
   2 s timeout, `https` only except localhost, `redirect: "error"` so the key never follows a redirect, repo =
   basename of `CLAUDE_PROJECT_DIR` cut to 24 allowed characters. `README.md`: create a canvas agent for the key, install, what
   is sent. Root `.claude-plugin/marketplace.json` pointing at it (name must not start with `claude-`/`anthropic-`).
   Tests `scripts/presence.test.mjs` (`node --test`): sent fields are exactly the allowed set given a payload full of canaries;
   silent and exit 0 on server down. Add the run to `pr-checks.yml`.
6. **Live check** (manual): install the plugin against DevHost, watch a real session with a subagent and a permission prompt. Docs: `virtual-office.md`, `/sync-docs`.

### MR2 - channel avatars and links

7. **Channel avatars.** New kind `channel` (`channel:telegram|slack|discord|signal|reminders|mail|api`), hub-only, with its own `Purge`
   branch **and** an `office.js` removal (10 min after settling), a look in `characters.js` and a kind name. Port `IRunPresence` in Agents (`Begin(userId, source, agentId, agentName, conversationId)` returning
   a turn with `OnEvent`/`End(failed)`), implemented in Backend over `IOfficeActivity`, registered by `AddOffice()`, never
   throwing, a fresh `TurnId` per run (refcount). Hooks: gateway `DrainAsync` (Backend, direct); `RunReminderAsync` (start/end,
   failure from a thrown or caught error - read `RunReminderPromptAsync` first); `RunBackgroundTurnAsync` only for
   `EnqueuePromptAsync` (source `api`, includes inbound email - telling them apart would change the grain interface) and mail
   watch (`mail`). Fleet and background **result** turns report nothing (a deliberate
   limit: the task or run itself was already shown). Tests: `RunPresenceTests` (stored vs
   channel avatar, failure, canary), one grain test per hook, one gateway test.
8. **Conversation refs.** `OfficeIds.Chat(conversationId)` = `/?c={escaped id}`; thread the id through `OfficeObserverAsync` into
   `OfficeChatMapper`, the background run mapper/service (its linked chat) and `IRunPresence`. Incognito keeps producing nothing.
   Roster idle avatars keep `/`. Update `OfficeSignalMapperTests`.
9. **Open from URL** (parallel with 7): at boot, after the conversation list loads, `?c=` opens it only if it is in the user's
   list (never create a chat from an arbitrary id), then `replaceState` drops it. No last chat is restored today: `main.js` boots
   a new empty chat with a `bootChatId` guard, a `profileReady`/`toolsReady` seed and `initShare`; opening `?c=` must not race
   them (the late seed must not reset or overwrite the opened chat). Bump `CACHE`
   in `sw.js` and the six tests that pin it (`PwaAssetsTests`, `AgentRetention-`, `BackgroundRun-`, `ClientTools-`, `Research-`,
   `SearchAssetsTests`). E2E in the devhost project: `?c=` opens that chat; unknown id opens nothing new.

### MR3 - timeline

10. **Grain.** `IOfficeTimelineGrain` keyed by user id: entries `{At, AvatarId, AvatarKind, Name, Client, Event, Label, Ref}`,
    `Event` = `started|waiting|finished|failed`; `Append(batch)`, `List()`, `Clear(at)`. `Clear` stores a **`ClearedAt`
    watermark**, and `Append` drops entries at or before it (other replicas' buffers flush later). Keep 7 days and the 1000 newest
    **by `At`** (batches arrive out of order), pruned on append and read (an idle user's old entries are never shown but stay
    stored until then). `[Alias]`, `[Id(n)]`, flat namespace, no collection expression into `IReadOnlyList<T>`. Tests:
    retention, cap, order, watermark, `GrainStorageSerializerTests` (Cosmos JSON). Confirm no new Cosmos container is needed.
11. **Recorder.** The hub computes the category from the entry's **shown state before and after** (which includes broadcast
    signals) and hands it to `OfficeTimelineRecorder` only for signals reported locally (never `ReportLocal` from a broadcast).
    "Busy" = working, thinking, reviewing, away. Not busy -> busy = `started`; -> waiting = `waiting`; busy or waiting ->
    idle/done = `finished`; -> alert = `failed`; anything else nothing. `canvas`/`canvas-actor` record `waiting` only (writes have
    no end); rooms excluded. **Expiry records nothing**, so a silent session has no `finished`. Broadcast is best effort, so with
    more than one replica an entry can be missed or doubled; accepted. Batches per user, flush every 15 s
    (`Office:TimelineFlushMs` for tests), bounded queue that drops rather than blocks, flush on shutdown. Tests with fake time.
12. **API and UI.** `GET` and `DELETE /api/office/timeline` (`GetUserId()`, behind sign-in). Sidebar gets a Timeline section under
    the roster: newest first, grouped by day with Today open, "Open" link when the ref is same-origin, a Clear button with an
    inline confirm (no `confirm()`), text nodes only. Tests: API scoping, assets test, e2e row appears from the demo feed with a
    short flush interval. Docs: `virtual-office.md` (replace the "live state only" limit), CLAUDE.md rule 12 (recorder buffer,
    presence limiter, session state per replica) and feature map.

## Acceptance criteria -> tests

| # | Criterion | Test | File |
|---|---|---|---|
| 1 | A canvas key can report presence; other callers get 401 | API cases | `OfficePresenceApiTests` |
| 2 | Nothing outside the closed field set reaches a signal or leaves the plugin | canary cases | `ExternalPresenceMapperTests`, `presence.test.mjs` |
| 3 | Waiting survives other origins' activity and clears on its own origin's next event | hub test | `OfficePresenceHubTests` |
| 4 | Late events don't resurrect a finished turn; silent sessions expire | ordering + expiry | `OfficePresenceHubTests` |
| 5 | One avatar per session with a subagent count, 16 per key | cap + count; e2e badge | `OfficePresenceHubTests`, `office.spec.mjs` |
| 6 | Client and repo shown; repo off sends none | plugin test; e2e | `presence.test.mjs`, `office.spec.mjs` |
| 7 | Gateway, reminder, mail watch and agent-run work shows on agent or channel avatar | per-hook tests | `RunPresenceTests` + grain/gateway tests |
| 8 | A chat avatar opens its conversation | mapper + e2e | `OfficeSignalMapperTests`, devhost e2e |
| 9 | Timeline holds 7 days, is per user, and is stored (survives a restart) | grain + API | `OfficeTimelineTests`, `GrainStorageSerializerTests` |
| 9a | Each transition gives the right entry, once; shutdown flushes the buffer | recorder cases | `OfficeTimelineRecorderTests` |
| 9b | Cleared history does not come back from a late flush | watermark | `OfficeTimelineTests` |
| 4a | The page applies the per-kind timeouts and removes channel and session avatars | source guards | `OfficePageAssetsTests` |
| 10 | A broken office never fails a run or a hook | throwing-port tests | `RunPresenceTests`, `presence.test.mjs` |

## Quality gates (from `.agentic/quality-gates.yaml`)

`coverage_new_code_pct_min: 80` · `cognitive_complexity_max: 15` · `method_lines_max: 80` · `method_params_max: 11` ·
`e2e_failing_tests_max: 0` · `vulnerable_packages: 0`. Plus `dotnet format Agent42.slnx --verify-no-changes`.

## Out of scope

Push on long waits; Android performance check; plugins/mappings for Codex, Cursor, Copilot CLI, Gemini CLI (the contract is
ready for them); answering or approving permission prompts from the office; avatars for `ask_agent`/agent-MCP calls and user-app
scheduled jobs; reading canvas reads as presence; a timeline export.

## Review

Fresh-context critic, 2026-12-28: "not ready" with 11 findings (3-minute page timeout; channel avatars never removed;
waiting/ordering holes; recorder categories; clear race; missing renderer files; payload capture order; log volume and shared
limit; wrong boot description; AC gaps; wrong reason for skipping result turns). **All accepted** and folded in above; none
rejected. The revised text has not been reviewed again.

## Divergence from the plan (MR1)

- `OfficeSignal` carries `Event` (the closed presence event) instead of `ChildEnd`: the session rules switch on it.
- Waiting is a set of origins, not one: two subagents asking keeps the session waiting until both are cleared.
- A `subagent_stop` also clears that subagent's wait. Found in the live check: a refused prompt sends no other event, so the session stayed
  waiting through the main turn's end.
- `waiting`/`permission` comes from the `PermissionRequest` hook (see step 0); `PostToolUseFailure` maps to `tool_end`.
- A subagent id is accepted as `[A-Za-z0-9_-]{1,64}`, looser than the session id.
- The per-session rules live in `OfficeSessionState`; the limiter is `OfficePresenceLimiter`, registered by `AddCanvasService()`.
- Live check (2026-12-28): a real `claude -p` session with `--plugin-dir` against DevHost showed start, prompt, tools, subagent count,
  waiting from the subagent, and session end. Not checked: an interactive prompt answered by a person, and the `/plugin install` path.

## Divergence from the plan (MR2)

- `IRunPresence` sits in `Agents/Conversations/` (a new folder would break the ADR 0040 layout guard).
- The gateway takes it through a new `ChatPipelineOptions` (the pipeline constructor was at the S107 limit of 11).
- A run's source is normalised to lower case (chat connections name their platform `Telegram`).
- The conversation ref of an idle roster avatar stays `/`.

## Divergence from the plan (MR3)

- Waiting -> busy records nothing: an answered question is not a new `started`.
- The entry's time is the server's (when the change was seen), not the client's.
- `OfficeTimelineGrain` sits in a new `Agents/Office/` folder (ADR 0039 list updated).
- The recorder flushes in `IHostedLifecycleService.StoppingAsync`, before the silo stops, because both hosts register the office before Orleans.
- A full buffer (2000 entries across users) drops new ones.
- The timeline is a separate `office/timeline.js`, refreshed every 15 s.
- Review fixes: a fleet's closing room records the task outcome (the plan excluded rooms); a fleet question closing records nothing.
- Known limit: endings reported after the recorder's shutdown flush (during the silo's own stop) can be lost.
