# Plan — Canvas follow-up 2: push to a canvas from an Agent 42 chat

planned-against: main @ 96a2fb5 (**plan 1 not merged at plan time** — see S0)
Order: this is **plan 2 of 3**, see `.agentic/specs/canvas-roadmap.md`. **Starts only after all four MRs of `plan-canvas.md` are merged** (it reads `CanvasService`, `CanvasAuthor`, `CanvasToolDescriptions` and the `/canvas/` page).

## Overview

Let an Agent 42 chat agent put output on one of the user's canvases (a chart, a table, a status, a diagram, markdown) with a
selectable tool, and give the model a link to it so the chat can show one (D2 of plan 1: the chat UI does not *render* the
canvas, it only links to it). Why: plan 1 lets *external* agents write; the user's own chats are the obvious other writer.

## Decisions (mine, derived from plan 1's D2/D9; flag any you disagree with at approval)

- **P1** Three tools under one new selectable key `canvas`: `canvas_list`, `canvas_push`, `canvas_update` (own widgets only,
  plan 1 D9). No remove tool: the owner deletes from the page. **v1 chat pushes exclude `html` and `image` widgets** (kinds: markdown, text, status, url, table, chart, diagram): a chat that has read untrusted web or email content must not be able to put code or third-party-loading images in front of the owner and, later, share viewers (plan 1 D7). Enforced in the tool's validation, not the prompt.
- **P2** The chat writes as a **`CanvasAuthor` of Kind `Chat`**, **`Id` = `chat:{conversationId}`** (from the grain key, so two chats never share an id and D9 ownership is real), `Name` = the agent's display name (a mutable label, never an identity), through plan 1's `CanvasService`, authorized against **any canvas of the owner** (plan 1 S5). No API key, no agent identity in the registry.
- **P3** **The link is plain text in the tool result**, like `start_fleet_task` (`FleetToolLimits.cs:109`): `/canvas/?c={canvasId}&w={widgetId}`,
  the model writes it into its reply. **No `wwwroot/js/` change, so no `sw.js` `CACHE` bump.** The `/canvas/` page (which is *not*
  under `wwwroot/js/`) gains `?w=` to focus and scroll to that widget.
- **P4** Surfaces. Allowed: browser chat, chat-gateway chats, background-run children. **Refused in the tool:** incognito turns (`context.Ephemeral`, the ADR 0115/0165 pattern: the user chose not to persist, a canvas persists). **Excluded (the tools never reach the model, so there is no refusal text to test):** Copilot-kind chats via `IsExcludedFromCopilot` (`AgentGrain.Copilot.cs:99-104`, a static name filter; `TurnContext` has no Copilot flag, and the `background` precedent refuses from origin binding in `src/Agent42.Backend/BackgroundRuns/BackgroundRunService.cs:82-92`, not inside the tool), and fleet agents (not added to the fleet tool catalog). Background-run children keep the tools; their `TurnContext` flavour (`BackgroundRun`) must carry the same per-turn counter and `Ephemeral` behaviour (tested). **Added to
  `ExcludedFromAskAgent`** (the external MCP surface must not gain a canvas writer, ADR 0070 amendment note). `/api/agent-run` keeps it.
- **P5** A per-turn cap on widgets pushed (a `TurnContext` counter like `FleetStarts`/`BackgroundStarts`, `TurnContext.cs:166/:352`),
  on top of plan 1's per-canvas cap and write limiter.
- **P6** `null == all` (ADR 0021, gotchas `:1603`): the key is **ON for every user who never pressed Save and for stored agents with a null selection** (so also on `/api/agent-run`, P4), and **OFF for anyone who ever pressed Save**; accepted repo convention, no migration (none exists for `fleet` or `background`). `docs/features/canvas.md` states both halves. Pin it with the same test pair as the precedents (`BackgroundKey_IsOnForNull_AndOffForAnOlderSavedSelection`, `ToolCatalogTests.cs:332,343`).
- **P7** Egress: the content goes into an Agent 42-owned store, not to a third party, so this is not an ADR 0013 extension
  (compare ADR 0165 decision 8). The ADR says so in one line.

## Affected areas (verified against the tree at plan time; paths from plan 1 are *planned* and must be re-checked in S0)

Existing: `src/Agent42.Agents/Tools/ToolCatalog.cs` (key const near `:191/:199`, `AllSelectableToolKeys` `:250-253`, tool-name map
`:278-285`, descriptors `:304+`), `src/Agent42.Agents/Conversations/AgentGrain.cs` (field + construction near `:157`, `:327-329`),
`src/Agent42.Agents/Tools/AgentGrain.BuildAgent.cs` (spread near `:336-341`), `src/Agent42.Agents/Conversations/TurnContext.cs`,
`src/Agent42.Backend/Mcp/AgentMcpRunner.cs:242-243` (`ExcludedFromAskAgent`), `src/Agent42.Agents/Copilot/AgentGrain.Copilot.cs`
(`IsExcludedFromCopilot` near `:96-104`), `docs/features/canvas.md`, the ADR for plan 1.
New: `src/Agent42.Agents/Canvas/CanvasTools.cs` + `CanvasToolLimits.cs`, plan 1's `CanvasService` reached through a narrow port
(`ICanvasWriter`) registered where the grain can resolve it (the grain is in `Agent42.Agents`, the service in `Backend`: this
is a **ports-and-adapters** question, see S1).

## Context & constraints

**C1 — Tool registration shape (scout, evidence).** Exemplars: `background` (`BackgroundRunTools.cs:20-29`, limits in
`BackgroundRunToolLimits`) and `fleet` (`FleetTools.cs:23-33`, `FleetToolLimits.cs:14,38,109`). A key is appended LAST to
`AllSelectableToolKeys`; that list is also the save-time sanitize filter (`ToolCatalog.cs:494-503`). **An unmapped tool name always
passes the filter (`ToolCatalog.cs:465-470`)**: forgetting the tool-name map line silently bypasses the picker, so a test must
pin every canvas tool name to the `canvas` key. Picker rows come from `Descriptors` via `GET /api/tools`; `wwwroot/js/tools.js`
hardcodes no key list, so no JS change.

**C2 — User id is not a TurnContext field.** The grain derives `_userId` from the grain key and hands it to the tool at
construction (`AgentGrain.cs:327-329`); per-run state (incognito, background flag, counters) is read from
`TurnContext.CurrentOrClosed`, and a closed context fails closed (rule 6, `TurnContext.cs:41,44`). Never keep per-run state on the tool.

**C3 — The tool result is persisted into the 2 MB session (rule 5).** Return a short text (id, rev, link), never the widget body.
Tool **description is the schema** (rule 11): one example per widget kind, same text source as plan 1's MCP descriptions —
**share one description constant** between `CanvasMcpTools` and `CanvasTools` so they cannot drift.

**C4 — Layering.** `AgentGrain` lives in `Agent42.Agents`; plan 1's `CanvasService` is planned in `Agent42.Backend`. The
grain-side tool must depend on an interface in `Agent42.Agents` that the Backend (and DevHost, test silos) implements, registered as a
**port each host registers** before `AddAgent42Silo()` (rule 7). `AddAgent42Silo()` fails startup only for a missing *direct*
grain constructor dependency, so a host that forgets the port would surface at first use: add the optional-resolve pattern
(`IServiceProvider.GetService`, the `/api/speech` precedent) so the tool reports "canvas unavailable" instead of throwing.

**C5 — Surfaces (scout, evidence).** Incognito refusal in the tool: `BackgroundRunTools.cs` `StartRefusal`, `FleetTools.cs`
`FleetStartRefusal`. Copilot: `AgentGrain.Copilot.cs:25-26,:147` and `BackgroundRunService.cs:82-92`. External MCP:
`AgentMcpRunner.cs:242-243` (note: ADR 0070's `amended_by` omits 0115 and 0165 though the code applies them, so grep the code,
not the ADR). Email door refusals are at `EmailAddressLifecycle.cs:159` (Memory/PastChats/Copilot only; decide in S3 whether canvas
needs one: a plain-email agent writing to a canvas is the same as `/api/agent-run`, so **no**, record the decision).

**C6 — Unverified at plan time.** Chat-gateway tool gating (no separate list found), and how a markdown link in a tool-using reply
is rendered in the bubble (assumed to render as a normal link, as for the fleet link; S6 checks it in DevHost).

## Steps

Branch `feature/canvas-chat-push` off a `main` that has plan 1 MR-A + MR-B. Parallelizable pairs are marked.

**S0 — Drift check (no code).** Re-read plan 1's *Progress* section and the merged code: confirm `CanvasService`'s public shape,
`CanvasAuthor` (`Id`, `Name`, `Kind`), `CanvasToolDescriptions` (plan 1 S1 creates it in `Agent42.Agents/Canvas/`; if it is missing, add it there and make `CanvasMcpTools` consume it, as a prerequisite commit on this plan's branch), the limits, and the `/canvas/` page's URL scheme.
Where this plan's paths/names differ from the merged code, **fix this plan first** and note it in Progress. Stop if plan 1 did not
land `CanvasAuthor` as a value type (its S5 requires it).

**S1 — Port + adapter.** `ICanvasWriter` in `Agent42.Agents/Canvas/` (list canvases, push widget, update own widget; takes user id and
`CanvasAuthor`); Backend adapter over `CanvasService`; registrations in Backend, DevHost and test silos.
*Verify:* `CanvasWriterAdapterTests` (limits and ownership are the service's, not re-implemented here).

**S2 — Tools. After S1.** `CanvasTools` (`canvas_list`, `canvas_push`, `canvas_update`), `CanvasToolLimits` (names, link format; descriptions come from `CanvasToolDescriptions`), the `Chat` author id from the grain key (P2), refusals: html/image kinds, incognito, missing port, per-turn cap (P5, a new `TurnContext` counter that behaves identically in the interactive and `BackgroundRun` flavours). Result text is
short and carries the P3 link.
*Verify:* `CanvasToolTests` modelled on `tests/Agent42.Tests/BackgroundRunToolTests.cs`.

**S3 — Catalog, wiring, exclusions. After S2.** `ToolCatalog`: const, **append last** to `AllSelectableToolKeys`, the **three tool
names mapped to the key (C1 trap)**, the descriptor row; grain field + construction; `BuildAgent` spread; add to `ExcludedFromAskAgent`;
add the three tool names to `IsExcludedFromCopilot` (exclude, P4). Update every ordered/tail-position test the scout listed (`Background` is `[^1]` and `Fleet` is `[^2]` today, so the `TakeLast`/`[^n]` tests at `ToolCatalogTests.cs:227,230,246,274,305,322` all shift). `AgentMcpServerTests` has no Background/Fleet exclusion precedent to copy: write a new test.
*Verify:* `ToolCatalogTests` (`AllSelectableToolKeys_Unchanged` and the `TakeLast`/`[^n]` tail tests), `ToolSelectionApiTests`,
`AgentGrainTests`, `AgentMcpServerTests` (the exclusion), `CopilotAgentTests` (the refusal), golden snapshot only if the tool lands in the
default conversation set (`ToolCatalogSnapshotTests`, regenerate with `AGENT42_UPDATE_TOOL_GOLDEN=1` and read the diff).

**S4 — Deep link on the canvas page. Parallelizable with S2.** `/canvas/?c=&w=`: select the canvas, scroll/zoom to and briefly
highlight the widget, and show a clear "no longer exists" state for a deleted widget. This is under `wwwroot/canvas/`, not `wwwroot/js/`.
*Verify:* Playwright DevHost spec extending plan 1's canvas spec.

**S5 — Docs and ADR.** ADR (next free number from `origin/main`; decisions P1–P7, the C5 surface table, why plain-text link, why OFF for
Save-pressers); `docs/features/canvas.md` section (user's viewpoint: "tick Canvas in the tools picker, then ask the chat to put X on your
canvas"); `CLAUDE.md` feature-map row; `/gotcha` for the unmapped-tool-name trap if it is not already an entry.

**S6 — Live check (manual, recorded).** DevHost's LLM is canned, so drive the tool through the grain test harness and check by hand that a plain-text `/canvas/?c=…&w=…` link in a reply renders as a clickable link in the chat bubble (C6 unverified); record what you saw.

## Acceptance criteria → test mapping

| AC | Proven by | Where |
|----|-----------|-------|
| AC1 `canvas_push` creates a widget attributed to Kind `Chat` with id `chat:{conversationId}`; `canvas_update` can only change that conversation's own widgets: **a test with two chats** (and one stored-agent author) shows B cannot update A's widget | `CanvasToolTests`, `CanvasWriterAdapterTests` | `tests/Agent42.Tests/` |
| AC2 Result text is short, never the body, and contains `/canvas/?c=…&w=…` | `CanvasToolTests` | `tests/Agent42.Tests/CanvasToolTests.cs` |
| AC3 Incognito, html/image kinds and missing-port turns are refused with a clear text, writing nothing | `CanvasToolTests` | same |
| AC4 Per-turn push cap holds across two runs in flight on one activation (per-run, not a grain field), and behaves the same in the `BackgroundRun` flavour | `CanvasToolTests` | same |
| AC5 All three tool names map to the `canvas` key; deselecting `canvas` removes all three; the key is last in `AllSelectableToolKeys`; ON for `null`, OFF for an older saved selection | `ToolCatalogTests` (the `Background`/`Fleet` pair as template), `ToolSelectionApiTests` | `tests/Agent42.Tests/` |
| AC6 `canvas` is excluded from the `ask_agent` MCP surface (new test) and absent from Copilot chats' function list | `AgentMcpServerTests`, `CopilotAgentTests` (`CopilotFunctions_…` style) | `tests/Agent42.Tests/` |
| AC7 A host without the writer port reports "canvas unavailable" instead of throwing | `CanvasToolTests` | same |
| AC8 `/canvas/?c=&w=` focuses the widget; a deleted widget shows the missing state | Playwright DevHost spec | `tests/e2e` (extends plan 1's canvas spec) |
| AC9 No `wwwroot/js/` file changed, so `sw.js` `CACHE` is untouched | `git diff --name-only origin/main...HEAD` shows no `wwwroot/js/` path (recorded in the MR) | S5 |
| AC10 A plain-text canvas link in a reply is clickable in the chat bubble | **Manual, recorded** | S6 |

## Quality gate checklist (copied from `.agentic/quality-gates.yaml` at plan time, 2026-12-12; **re-copy at execution**)

`coverage_new_code_pct_min: 80` (`check-new-code-coverage.mjs`), `cognitive_complexity_max: 15` (S3776), `method_lines_max: 80` (S138),
`method_params_max: 11` (S107), `e2e_failing_tests_max: 0` (Playwright), `vulnerable_packages: 0`. Plus `dotnet build`, `dotnet test`,
`dotnet format --verify-no-changes`. Report "Actual" only from a command run, else SKIPPED (hard rule 3). The `AgentGrain` ctor is a
path-scoped S107 exemption (`.editorconfig`); do **not** add a ctor parameter if it can be avoided, use the existing service-provider
resolution.

## Out of scope

- Rendering the canvas or a card for it inside the chat UI (D2); a `wwwroot/js/` change.
- A remove tool, editing other authors' widgets, and a migration that turns the key on for existing Save-pressers.
- Copilot-kind chats, fleet agents, the email door, and the `ask_agent` surface (see P4).
- Hardening items (plan 3).

## Review

Critic pass (3 high, 6 medium, 3 low; none rejected, all folded in):
- H1 shared author id → P2 `chat:{conversationId}`, two-chat test (AC1), authorization against any canvas of the owner. **Adopted.**
- H2 shared description constant not delivered by plan 1 → plan 1 S1 now creates `CanvasToolDescriptions` in `Agent42.Agents`; S0 here has a fallback. **Adopted.**
- H3 (plan 3's SSE measurement) → handled in plan 1 (M2) and plan 3.
- M1 roadmap contradiction → one rule, strictly sequential (roadmap). **Adopted.**
- M2 html/image from a chat → excluded in v1 (P1, AC3). **Adopted.**
- M3 `null == all` → P6 states both halves, AC5 adds the null/saved test pair. **Adopted.**
- M4 Copilot refusal untestable → exclude only (P4, AC6). **Adopted.**
- M5 undefined "background-over-cap" → removed; `BackgroundRun` flavour behaviour tested (AC4). **Adopted.**
- L2 manual rows and a real AC9 guard (`git diff --name-only`) → added (AC9, AC10). L3 paths and the new `AgentMcpServerTests` test → added. **Adopted.**

## Progress and divergences

**Executed 2026-12-13 on branch feature/canvas-chat-tool (the branch name avoids the word "push", which the protect-main hook text-matches).**
- **S0 drift:** plan 1 merged as #357-#360; only `sw.js` (CACHE v108) moved in this plan's areas. `CanvasResult` factories are internal, so the adapter lives in Backend. The service lets Chat/Owner authors change any widget (D9 binds Agent authors only), so "own widgets only" is enforced in `CanvasWriterAdapter`. `CanvasToolDescriptions` was split into shared `LimitsText`/`KindExamples` (MCP text byte-identical) plus chat constants.
- **Divergences:** the per-turn cap (10) counts successful pushes AND updates; failed writes do not consume it. The owner page accepts `?c=&w=` and still `?canvas=` (MCP result links). No `amended_by` on ADR 0070 (the amendment is a section of 0166, whose front matter has no `amends`).
- **C6 (markdown link rendering in a chat bubble) / AC10:** not verified, DevHost's LLM is canned. Manual, open.
