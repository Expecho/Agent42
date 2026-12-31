# Plan: agent logbook

planned-against: main @ 27065b1

## Overview

The user wants one place to look back at what their agents did and what came out of it, for agents inside and outside Agent42. Today the
canvas is used for that by hand (reports pasted as widgets, some expiring after 48-72 h, no inside agents), and the office timeline keeps only
"started / waiting / finished / failed" for 7 days.

Add a **logbook**: one stored entry per piece of delegated work. The office shows it (the filing cabinet opens it) and it replaces the
timeline. The canvas stays a board; an entry can be pinned to it.

Ship as **three MRs**, each green on its own: MR1 = steps 1-6 (store, inside sources, API, list view), MR2 = steps 7-10 (`log_work`, chat tool,
session fallback), MR3 = steps 11-13 (cabinet, pin, docs).

## User decisions (2026-12-28)

- The logbook is its own record. The canvas and the office are **not** merged.
- **Ordinary chats get no entry**, only delegated work and chats that are explicitly logged.
- It lives in the office behind the cabinet, is a normal searchable list, also works without 3D, and replaces the timeline.
- Retention about a year, with delete.
- The live office feed stays content-free; the logbook has its own endpoint and ADR.

Approved 2026-12-28, all three MRs in one session, **`ask_agent` (ADR 0070) gets no entry**. The planner's choices were confirmed:

- "Delegated work" also covers **`/api/agent-run`, inbound email and Gmail watches**. Chat-app conversations (Telegram, Slack, ...) are ordinary chats: no entry.
- A repeating source gives **one entry per conversation per day** with a run count, so an hourly reminder can't flood the list. For `api` it is **per agent per day**:
  agent-run and inbound email mint a new conversation on every call, so a per-conversation key would never merge.
- Deleting a chat or fleet task by hand **deletes the entries made from it**. The automatic retention sweep of an agent chat keeps them.
- The automatic summary is the first 1000 characters of the result. No model call.

## Context & constraints

Governing: ADR 0173, 0184 (timeline, content rule), 0166 (canvas key, MCP surface), 0013 (egress), 0039/0040 (flat namespace, folders),
0105/0106, 0115, 0165, 0175 (in-flight janitor), 0021 (tool keys), 0168 (`frame-ancestors`). Gotchas: all entries naming the office, the
canvas MCP parameter ceiling, "Cosmos grain storage is JSON with `$type`", "A hosted service registered before `UseOrleans` stops AFTER the
silo". CLAUDE.md cross-cutting rules 1, 2, 3, 5, 6, 7, 9, 11, 12, 13.

Findings:

- **The timeline never reached production.** The last successful deploy was 2026-12-24 and the Deploy workflow is disabled; the timeline merged
  2026-12-28. It can be deleted without a migration. A self-hoster on a published image may keep one unread `office-timeline` document per user.
- **Fleet** (`src/Agent42.Backend/Fleet/`): the final save is `FinishAsync` in `FleetTaskService.Run.cs`. Two other paths settle a task as
  interrupted: `NormalizeAsync` (on read) and the janitor's `FinalizeAsync`, both in `FleetTaskService.cs`. `FinishAsync` saves, then removes the
  in-flight marker, then notifies; `NotifyOriginAsync` skips interrupted tasks, so the logbook must not hang off the notifier.
- **Background runs**: `BackgroundRunService.FinalizeAsync` is the single, once-only gate for every ending. It already reads the last reply. The
  title is on the registry row, not on the run record.
- **Reminders** do not drain `ChatCoreAsync`: the site is `RunReminderAsync` in `Conversations/AgentGrain.cs`. `RunPresentReminderAsync` sees
  success and failure, but the persist comes after it.
- **agent-run, email, mail watch** share `RunBackgroundTurnAsync`; `presenceSource` (`api`, `mail`) tells them from fleet and background **result**
  turns, which pass none and must not be logged (their task or run already is). Email can't be told from agent-run without a grain
  interface change, so both are `api`.
- The Agents project can call grains itself, so the writer needs no Backend port and no new `AgentGrain` constructor parameter (it is at its S107 exemption).
- The plugin already sends the tool **name** on `tool_start`/`tool_end`. A session that called `mcp__<server>__log_work` is therefore
  recognisable with **no new data leaving the machine** and no plugin change.
- `OfficePresenceHub` state is per replica and purged lazily, so session coverage can't live there.
- `canvas_add_widget` is at the S107 limit of 11 parameters; `log_work` is a separate tool and must be added to `McpSurfaceScope`'s name set.
- The scene already has a `cabinets` station ("Files", used for document tools) in `scene/layout.js` and `scene/furniture.js`. `renderer.js`
  `hit()` raycasts avatars only.
- `/office/` sends no `frame-ancestors`; only `/canvas` does (`Canvas/CanvasPageHeaders.cs`).
- Office scripts are classic, may name no colour (even in a comment) and inject no HTML (`OfficePageAssetsTests`).

## Design

### Entry

| field | rule |
|---|---|
| `Id` | `{yyyyMM}-{32 hex}`: the month finds the shard, the hex is a hash of the source key (random for a manual entry) |
| `Kind` | `fleet`, `background`, `reminder`, `mail`, `api`, `chat`, `agent`, `session` |
| `AuthorId`, `Author`, `Actor` | from the run or the canvas key, never an argument (`Actor` is display only) |
| `Title` | max 120 characters, single line |
| `Summary` | max 1000 characters automatic, 2000 from `log_work`; markdown source, shown as text |
| `Outcome` | `done`, `partial`, `failed`, `stopped`, `interrupted`, `unreported` |
| `Project` | optional, max 60 characters |
| `Links` | max 8 `{Label, Url}`; `https:` or a same-origin path starting with a single `/` (not `//` or `/\`); label max 80, url max 500 characters |
| `SourceConversationId`, `SourceTaskId` | for delete by source |
| `StartedAt`, `FinishedAt`, `Runs` | `Runs` counts merged runs of a day |

Source keys: `fleet:{taskId}`, `background:{runId}`, `reminder:{conversationId}:{name}:{day}`, `mail:{conversationId}:{day}`,
`api:{agentId}:{day}`, `session:{agentId}:{session}`. `day` is the user's local day (`UserProfile.TimeZone`, else UTC). The month is that of
`StartedAt` for fleet and background, of `day` for daily sources, else of the write. Writing the same key again **updates** the entry:
latest title, summary, outcome and finish time, `Runs` + 1 for daily sources only. A fleet, background or session write is therefore
safe to repeat. A daily write is not (`Runs` goes up), so the writer never retries one.

A merged `api` entry keeps the latest run's text, link and `SourceConversationId`, so deleting that chat removes it and no text of another chat is left behind.
A daily entry whose latest run failed shows `failed`. A run with no text gets the summary "No reply.".

### Storage

- `ILogbookMonthGrain`, key `{userId}/{yyyy-MM}`, state name `logbook-month`, on the shared `agent-state` provider (no new container, no Bicep).
  Budget **1.5 MB** serialised per month: count the **JSON-escaped** length of the text fields (quotes, newlines and control characters grow) plus a fixed overhead per
  entry, and prove with adversarial text that it is an upper bound on the Cosmos JSON path. Over budget, the oldest entries' summaries are cut to 200 characters first; if that is not enough the write is refused. Entries are
  never dropped silently.
- `ILogbookGrain`, key user id, state name `logbook`: the months that exist, `LastSeenAt`, up to 100 recent projects, and `ClearedAt`.
- Retention: a month is deleted once its last day is more than 365 days ago, on the next read or write. An idle account keeps it until then
  (the ADR 0184 rule); say so in the ADR.
- Clear: set `ClearedAt` in the index first, then clear the shards. The writer calls the index grain first (it registers the month and returns `ClearedAt`), then the
  shard, so no entry sits in an unlisted month. A write with `FinishedAt` at or before `ClearedAt` is dropped.
- `LogbookWriter` (Agents, `IGrainFactory` + `TimeProvider` + logger): builds keys, trims, writes. **Never throws, 5 s cap**, logs ids only, never text.
  Returns written, dropped (cleared, expired or over budget) or failed. Nothing is queued for later: a failed write loses that entry (recorded limit).

### Reading

`GET /api/logbook?before=&q=&kind=&outcome=&project=&limit=` walks months newest first until `limit` (default 50, max 100) matches. `q` is a
case-insensitive substring over title, summary, project and author. At most 13 shard reads; no search index, no embeddings, no egress.
Returns `{entries, next, lastSeenAt, projects}`. `before` is an opaque `{shard month}|{finishedAt}|{id}` cursor and
entries are ordered by those three, so a task that starts in one month and finishes in the next is neither skipped nor repeated. A daily entry that merges between two
page loads can appear twice; the page drops duplicates by id.

`GET /api/logbook/{id}` · `POST /api/logbook/seen {at}` (only moves forward) · `DELETE /api/logbook/{id}` · `DELETE /api/logbook` ·
`POST /api/logbook/{id}/pin {canvasId}` (MR3). All use `GetUserId()` behind sign-in. None is on a share link or in `PublicPaths`.

### Outside agents

`log_work(title, outcome, summary, project?, links?, startedMinutesAgo?, entryId?, actor?)` on `/api/canvas-mcp`, for any canvas key. `outcome` takes
`done|partial|failed`. With `entryId` it replaces an entry **this key** wrote; any other id gets one uniform "Entry not found.". Returns
`{entryId, url}`. Over-limit text is refused, not cut. Own limiter, 20 a minute per key, apart from the canvas write budgets. **Write only**:
there is no tool to read the logbook, so one agent's text can't steer another.

**Session fallback.** `ILogbookSessionGrain` (key `{agentId}/{session}`, no storage, `DelayDeactivation` 12 h on each event because the default
idle collection would forget a session during one long build) is fed by `OfficePresenceEndpoint` for `session_start`,
`tool_end` and `session_end` only. `ExternalPresenceMapper` drops the tool name and session id today, so it also returns a closed
`(session, event, isLogWork, repo)` record; the tool name itself goes no further. The grain keeps: start seen, first event time, tool count, repo, covered. `tool_end` with a tool name ending in
`__log_work` sets covered. At `session_end` it writes a bare entry ("Session in {repo}", outcome `unreported`, no summary) only when: a
`session_start` was seen, not covered, and at least 10 tool calls, **or** 5 minutes with at least one tool call. If the `log_work` event arrives after that, the bare entry is removed.
Accepted limits: a session that never sends `session_end`, or that spans a server restart, leaves no bare entry; a refused `log_work` counts as covered.

### Content and egress (ADR 0013)

Entries hold content, but only in the user's own storage, shown to the owner only. No office signal, label, push or log line may carry entry
text. `log_work` is inbound. Summaries can contain untrusted text (email, web): shown through `textContent`, never fed to a model.

### Page

`/office/?view=logbook[&log={id}]`. The view toggle becomes Office / List / **Logbook**. The view is a filter row (search, kind, outcome, project)
and entries grouped by day: outcome, title, author, project, time, and summary behind an expander, links, Delete. A "New since your last visit"
divider uses the `lastSeenAt` from the first load; opening the view then posts `seen`. The sidebar timeline section becomes a short "Logbook"
section: the count of new entries, the latest five and "Open logbook".

## Affected areas

- `src/Agent42.Agents/Logbook/` (new: entry and state models, `LogbookMonthGrain`, `LogbookGrain`, `LogbookSessionGrain`, `LogbookWriter`,
  `LogbookLimits`, `LogbookTools`), `Conversations/AgentGrain.cs` (call sites), a small `Logbook/AgentGrain.Logbook.cs`, `Tools/ToolCatalog.cs`,
  `Tools/AgentToolNarrowing.cs`
- `src/Agent42.Backend/Logbook/` (new: `AgentApi.Logbook.cs`, registration, `LogbookMcpTools.cs`, limiter), `Fleet/FleetTaskService*.cs`,
  `BackgroundRuns/BackgroundRunService.cs`, `Conversations/AgentApi.Conversations.cs` and `Fleet/AgentApi.Fleet.cs` (delete),
  `Office/OfficePresenceEndpoint.cs`, `Office/ExternalPresenceMapper.cs`, `Office/OfficeRegistration.cs`, `Office/OfficePresenceHub.cs`, `Mcp/McpSurfaceScope.cs`,
  `Canvas/CanvasPageHeaders.cs`, `Canvas/CanvasAgentGuide.cs`, `Canvas/canvas-agent-guide.md`
- **Deleted**: `Agents/Office/{IOfficeTimelineGrain,OfficeTimelineGrain}.cs`, `Backend/Office/OfficeTimelineRecorder.cs`, the timeline endpoints,
  `wwwroot/office/timeline.js`, `OfficeTimelineTests`
- `src/Agent42.Backend/wwwroot/office/` (`index.html`, `office.js`, `office.css`, new `logbook.js`, `scene-proxy.js`, `scene/{renderer,furniture,labels}.js`)
- `tools/Agent42.DevHost/` (demo entries), `tests/Agent42.Tests/`, `tests/e2e/office.spec.mjs`,
  `tests/e2e/playwright.config.mjs` (`Office__TimelineFlushMs`), `tools/claude-code-plugin/README.md` (says the folder name is kept 7 days: disclosure, fix in MR1 and MR2)
- ADR 0185 (next free number at merge time), `docs/features/{virtual-office,canvas}.md`, new `docs/features/logbook.md`, `CLAUDE.md`, gotchas

## Steps

### MR1 - store, inside sources, list view

1. **ADR** via `/decide`: the logbook and its content rule, sharding and budget, daily merge, delete by source, write-only MCP tool, the session
   fallback. Partially supersedes 0184 (the stored timeline); amends 0168
   (`frame-ancestors` no longer `/canvas` only). Rejected: merging canvas and office; canvas widgets as the
   store (100 per board, expiry, replaced content); extending the timeline (its content-free rule is the point of it); one Blob per entry (a
   year's search would be thousands of reads). Verify: `AdrLinkTests`, `AdrNumberingTests`.
2. **Grains and writer** in a new `Logbook` folder (update `ProjectLayoutTests.ExpectedFolders` and the ADR 0039/0040 lists; step 6 empties the Agents
   `Office` folder, so it leaves both lists). `LogbookWriter` is a `TryAdd` in `AddAgent42Silo()` (rule 7). `[Alias]`, `[Id(n)]`,
   classes with initialisers, no collection expression into `IReadOnlyList<T>`. Tests `LogbookGrainTests`: upsert, daily merge, budget trim then refusal, month boundary, retention,
   clear watermark, delete by source; `GrainStorageSerializerTests` (Cosmos JSON, plus the persisted type names); `LogbookWriterTests`: a throwing or hanging grain never throws or
   blocks past the cap.
3. **Fleet and background sources.** Fleet: one helper that maps a **terminal** `FleetTaskRecord` to an entry, called from `FinishAsync`
   **after the save and before `UnmarkInFlightAsync`**, from `NormalizeAsync` and from the janitor's `FinalizeAsync`, including its "already terminal" branch.
   The janitor visits every marker, so a crash between save and write is repaired there. **Never keep a marker because a logbook write failed**: markers count against
   the global `MaxConcurrentTasks`, so two kept ones would block the fleet for everyone. `SourceTaskId` is the task; `SourceConversationId` stays null for
   fleet, so deleting the origin chat keeps the entry of a task that still exists. Links: `/fleet/?task={id}`, the origin chat, the task
   it recovered. Background: in `BackgroundRunService.FinalizeAsync` after the last reply is read; link `/?c={runId}`, `SourceConversationId` = the run id. A crash
   after its once-only gate loses the entry (recorded limit). Tests in
   the existing fleet and background service tests: one entry per ending (done, failed, stopped, interrupted), a second settle does not
   duplicate, a failing logbook changes nothing about the run.
4. **Grain-side sources** (parallel with 3 after 2). `RunReminderAsync`: after `WriteSessionAndIndexAsync` on success, and on a throw before rethrowing. `RunBackgroundTurnAsync`:
   only when `presenceSource` is set. Skipped reminders write nothing, and neither does a turn that ran no model (it drains normally with a notice: gate on `_modelId`
   like the push; check the unavailable-Copilot path too). Title: first line of the prompt for a reminder, the conversation's index title for `api`
   (an email prompt always starts with "You received an email."), "Gmail watch" for mail. A run that streamed an `Error` event is `failed`. Watch S138 and S3776: put the body in `AgentGrain.Logbook.cs`. Tests: one per site, a fleet or background result turn writes nothing,
   an ordinary chat turn and a chat-app turn write nothing, incognito writes nothing.
5. **API and delete by source.** `AgentApi.Logbook.cs`, called from `MapAgentApi` (`AgentApiReachabilityTests`, route golden file, an `AgentApiParts` row in `ProjectLayoutTests`). The conversation and fleet
   `DELETE` **endpoints** remove the matching entries (13 shards at most), **after** `PurgeAsync` returns, because a run in flight could otherwise write its entry
   after the removal; `AgentGrain.PurgeAsync` does not, because the retention sweep shares it. Tests
   `LogbookApiTests`: other user's entries unreachable, paging without gaps or repeats across months, each filter, `seen` only moves
   forward, delete one / all / by source, a sweep keeps entries.
6. **List view; remove the timeline.** New `logbook.js`, third view, sidebar section, `frame-ancestors 'self'` for `/office` too (the page now deletes).
   Delete everything listed above and update `OfficeApiTests`, `OfficePageAssetsTests`, `CanvasPageHeadersTests` (`/office` rows), the timeline cases in `GrainStorageSerializerTests`, the golden route file and the e2e timeline test. DevHost seeds a few entries. In-page confirm for deletes. E2E:
   list, search, filter, expand, delete, deep link, works with WebGL off. Docs: `logbook.md`, `virtual-office.md`, CLAUDE.md feature map and rule 12 (drop the timeline batch).

### MR2 - outside agents and explicit chat entries

7. **`log_work` MCP tool.** `LogbookMcpTools` (lazy service resolution, as `CanvasMcpTools`), registered in `AddAgentMcpServer`, name added to `McpSurfaceScope`.
   `CanvasAgentGuideTests` and `CanvasMcpServerTests` pin the tool list and require the guide to name each tool, so the guide's `log_work` entry lands in this step.
   Tests on `CanvasMcpFixture`: listed on the canvas path only, author from the key, update own only, uniform refusal, limits, `javascript:` and `//host` links
   refused, limiter independent of canvas writes.
8. **Session fallback** (parallel with 7 after MR1). `LogbookSessionGrain` and the call in `OfficePresenceEndpoint`; a failure never changes the endpoint's answer. Tests:
   thresholds, covered, late `log_work`, no `session_start` seen, `session_end` twice, repo off gives "Session {first 4 characters}".
9. **Chat tool.** New selectable key `logbook` with one tool `log_work`, author `chat:{conversationId}`, at most 3 calls a turn (count on `TurnContext`). Refused in incognito;
   stripped from `ask_agent` (`AgentToolNarrowing`), Copilot chats and fleet, like `canvas`. The description says: only when the user asks to log this. Lands OFF for
   anyone who ever saved a selection (rule 11). Returns the id and link only (rule 5). If any `wwwroot/js/` file changes, bump `CACHE`.
10. **Guidance.** `canvas-agent-guide.md`, `McpInstructions` and the plugin README: log one entry when a piece of work ends; use widgets for what is in progress; let widgets
    expire. Prepare the matching text for the user's own `~/.agents/AGENTS.md` and `agent42-canvas` skill and **hand it over**: both are outside this repo, so do
    not edit them. Live check: a real Claude Code session with the plugin against DevHost, once with and once without `log_work`.

### MR3 - cabinet and pinning

11. **Cabinet.** `hit()` also tests the cabinets group when no avatar is hit, and picks the id `furniture:logbook`; the page opens the Logbook view. Label it
    "Logbook" with the count of new entries. The `cabinets` station keeps its id and meaning. Pointer cursor on hover; the toggle button is the
    keyboard path. E2E through the page's pick callback; `OfficePageAssetsTests` source guard.
12. **Pin to a canvas.** Creates a `markdown` widget through `CanvasService` as the **owner**, with title, outcome, summary and a link back. It is a copy: later changes
    don't follow. The dialog lists the user's canvases and warns when the chosen one has a share link, because the text becomes visible there. Tests: another user's canvas is
    refused, canvas caps are passed on, summary markup can't break out of the widget.
13. **Docs and close.** `/sync-docs`, gotchas (automatic writes are keyed upserts; the purge/sweep split; content never goes in an office signal), move this spec to `completed/`.

## Acceptance criteria -> tests

| # | Criterion | Test | File |
|---|---|---|---|
| 1 | Every ending of a fleet task or background run leaves exactly one entry | per ending, settle twice | fleet and `BackgroundRunServiceTests` |
| 2 | Reminder, agent-run and mail work gives one entry per conversation per day with a count | merge cases | `LogbookGrainTests`, `LogbookSourceTests` |
| 3 | Ordinary, chat-app and incognito chats leave none | negative cases | `LogbookSourceTests` |
| 4 | Entries stay a year and leave after it; a full month never drops one silently | fake time, budget | `LogbookGrainTests` |
| 5 | The new states round-trip on the Cosmos JSON path | serializer cases | `GrainStorageSerializerTests` |
| 6 | Only the owner can read, search or delete | API cases | `LogbookApiTests` |
| 7 | Deleting a chat or task removes its entries; the sweep keeps them | delete cases | `LogbookApiTests` |
| 8 | An outside agent can log and change only its own entries, and read none | MCP cases | `LogbookMcpTests` |
| 9 | An unlogged, substantial session leaves a bare entry; a logged or trivial one does not | session cases | `LogbookSessionTests` |
| 10 | No entry text reaches an office signal | canary | `OfficeSignalMapperTests` |
| 11 | A broken logbook never fails a run, tool or hook | throwing writer | `LogbookWriterTests`, source tests |
| 12 | List, search, deep link and cabinet work; the list works without WebGL | e2e | `office.spec.mjs` |
| 13 | An entry can be pinned to the user's own canvas only | pin cases | `LogbookApiTests` |

## Diverged from plan

- **Resumed sessions** (step 8): the plan kept one entry per session id. The review of MR2 showed that logging the resumed part would remove the only record of the part before,
  so each stretch has its own state and its own entry.
- **`log_work` name clash** (step 9): a user's own MCP tool called `log_work` replaces the built-in chat tool; two tools of one name fail the model call.
- **Corrections** (step 7): an entry corrected in a later month keeps its finish time, because it stays in the month document its id names.
- **Months** (step 7): entries an agent writes itself go under the month they were written in, not the month the work started in.
- **The cabinet** (step 11): the sign above the cabinets is clickable too. The count is on that sign and in the sidebar.
- **Pin** (step 12): the form is inline under the entry, not a dialog. The outcome and the link come before the summary, so an unclosed code fence in it can't swallow them. The Pin
  button stays off until the canvas's share state is known.
- **Pin tests** are in `LogbookPinTests`, not `LogbookApiTests`: they need a host with canvases.

## Quality gates (from `.agentic/quality-gates.yaml`)

`coverage_new_code_pct_min: 80` · `cognitive_complexity_max: 15` · `method_lines_max: 80` · `method_params_max: 11` · `e2e_failing_tests_max: 0` ·
`vulnerable_packages: 0`. Plus `dotnet format Agent42.slnx --verify-no-changes`.

## Out of scope

Daily or weekly summaries (needs a model call and its own decision); model-written summaries; importing existing canvas widgets; scheduled user apps (ADR 0182, no agent runs
them); telling inbound email from agent-run; sharing or exporting the logbook; an MCP or chat tool that reads it; plugins for clients other than Claude Code;
re-enabling the Deploy workflow; an entry for `ask_agent` calls over `/api/agent-mcp` (user decision).

## Review

Critic, 2026-12-28 (after a fresh `/execute-plan` found this section pending). Verdict: not clean, 11 findings. The main ones were checked against the code. All were folded
in above, two of them differently from what the critic proposed:

- Fleet marker kept on a failed write (critical): the critic proposed a second marker kind with a bounded retry. Rejected as too much machinery for a convenience record; the marker is
  always removed and a failed write is a recorded limit.
- Background run gap: recorded as a limit instead of adding a retry, for the same reason.
- `ask_agent` (ADR 0070) was neither covered nor excluded: put to the user, who left it out.

A second pass the same day added: the `api` merge key, the email title, link rules, the Agents `Office` folder and the writer's registration. All accepted.
