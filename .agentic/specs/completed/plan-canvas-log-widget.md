# Plan — Canvas widget: log / timeline with an append operation

planned-against: main @ 60b6632
Series: `.agentic/specs/canvas-widgets-roadmap.md`. Recipe: `.agentic/specs/canvas-widget-kind-recipe.md` (applies for the kind
part). Dependencies: none. **This plan also changes the update path** (a new MCP tool, service, owner API, chat port, one grain
rule), so it conflicts textually with any other plan touching `CanvasMcpTools`, `McpSurfaceScope`, `ICanvasWriter` or
`CanvasGrain.TryReplaceContent` (see roadmap hot-spots). Two shippable milestones: **MR-1** the kind, the no-history rule and the
orphan fix; **MR-2** append across MCP, chat and owner API.

## Overview

An agent narrating a long run ("started build", "tests: 120/400", "done") wants to **append a line** to a log on the canvas. Today
every update replaces the whole content, so the agent must keep the text itself and resend it each time, which wastes tokens and loses
lines when two writers race. This plan adds a `log` widget kind and an **append** operation: the server adds lines to the end
and keeps a rolling window of the newest lines.

## Decisions

- **L1 Kind `log`, content is plain text, one entry per line.** Caps: `MaxLogLines = 500`, `MaxLogLineChars = 500`,
  `MaxLogBytes = 32 KB` (well under the global 64 KB). A create or replace over a cap is **refused, not truncated** (ADR 0166).
  **Line endings are normalised in the service**, not the validator (which returns only valid/refusal and never rewrites): `\r\n`
  and lone `\r` become `\n` before validation **and before byte counting**, on add, update and append of a `log` widget (one
  helper, `CanvasLogText.Normalize`, called from `ValidateNew`/`ValidateUpdateContent`/the append core), so a `\r` never counts
  toward `MaxLogLineChars`.
- **L2 Append is the one sanctioned rolling window.** `append` adds text (one or more lines; at most `MaxLogAppendBytes = 8 KB` and
  200 lines per call, refused above that: the *new* text is never truncated) and then drops the **oldest lines** until both
  `MaxLogLines` and `MaxLogBytes` hold, cutting only on line boundaries (never mid-character). A single line over
  `MaxLogLineChars` is refused. This is the deliberate exception to "never truncate": a log is a tail by definition; the ADR
  amendment states it and the tool description tells the agent the old lines roll off.
- **L3 Append is server-side read-modify-write under the per-canvas lock**, not client-side, because a chat has no read tool and two
  writers appending must not lose lines. New partial `CanvasService.Append.cs`: gate, lock, find widget (D9), refuse a non-`log`
  widget, read the blob, compose, trim, validate, then `CommitContentAsync` (blob put, grain commit, publish, orphan delete, quota
  delta). It calls the **inner** core from inside its own lock (the `SemaphoreSlim` in `CanvasService.cs:319-331` is not
  reentrant: calling the public `UpdateWidgetAsync` from inside would deadlock). **Cross-replica backstop:** the lock is
  in-process only, so during a rollover overlap two replicas could read the same log; the append core therefore passes
  `ExpectedRev = widget.Rev` to the grain and **retries once on `Conflict`** (re-read, re-compose). The concurrency test proves the
  in-process case only; say so in the MR.
- **L4 The `log` kind keeps no revisions, and the orphan must be handled.** Today the superseded content survives only because
  `TryReplaceContent` turns it into a retained revision; the grain's `orphaned` list holds only **pruned** revisions, and
  `CanvasService.CommitAsync` deletes only `OrphanedBlobKeys`. If the grain simply skipped `CanvasRevisions.Snapshot` for `log`, the
  old `ContentBlobKey` would be in neither the history nor `orphaned`: **every append would leak a blob of up to 32 KB** that no quota
  counts. So when `!CanvasWidgetKinds.KeepsHistory(kind)` the grain **adds the superseded `widget.ContentBlobKey` to `orphaned`**
  (when it differs from the new key). One named predicate, `CanvasWidgetKinds.KeepsHistory(kindName)`, so a later kind (the
  question plan) opts out the same way and inherits the fix. History/restore routes return an empty list for such a kind.
- **L5 Surfaces.** The MCP `canvas_update_widget` already has **exactly 11 parameters** (`http`, `canvasId`, `widgetId`, `content`,
  `title`, `expectedRev`, `x`, `y`, `w`, `h`, `imageBase64`); a 12th is an **S107 build error** and the existing branch
  (`content is not null || title is not null || imageBase64 is not null || placement is null`) would refuse an append-only call as
  "Nothing to update". So append is its **own MCP tool, `canvas_append_widget(canvasId, widgetId, text)`**: a name constant and
  description in `CanvasToolDescriptions`, an entry in the `McpSurfaceScope.CanvasTools` set (`McpSurfaceScope.cs:20-28`, or the
  tool is listed nowhere), and the exact array in `CanvasMcpServerTests.cs:18-20`. The chat `canvas_update` tool gains an optional
  `append` parameter through a new `ICanvasWriter.AppendAsync` (same ownership check as update, counts toward the per-turn cap;
  the chat tool has few parameters, so no S107 issue). Owner API: `POST /api/canvases/{id}/widgets/{wid}/append` `{text}`. Chat may
  push the kind (inert). Share view: shown.
- **L6 Budgets: appends get their own per-user budget.** Each append is a write for the per-key limit (60/min). But the
  per-user hourly budget (`MaxWritesPerHourPerUser = 600`) is shared by all of a user's keys and chat authors: a log appended once a
  second would burn it in 10 minutes and block every other widget write. So appends to a `log` are **exempt from the 600/h budget**
  and counted against a separate `MaxAppendsPerHourPerUser` (default 3600; a second `CanvasUserWriteBudget` instance, in-process,
  rule 12). The tool description tells agents to batch lines in one call. Owner appends are exempt from both, like all owner writes.
- **L7 Quota pre-check for a no-history kind.** `CommitContentAsync` computes `delta = bytes.Length - BoundFreedBytes(widget)`
  (`CanvasService.Widgets.cs:~291`); for a kind with no revisions `BoundFreedBytes` is 0, so appending 100 bytes to a 32 KB log would
  pre-check as +32 KB and refuse a user near the cap. For a no-history kind the pre-check delta is
  `bytes.Length - widget.ContentBytes` (the grain's real delta is net).
- **L8 Page rendering.** A scrollable monospace block, one element per line via `textContent` (no `innerHTML`), **follows the tail**
  while scrolled to the bottom and stops once the user scrolls up. The owner page refetches content on `widget-updated`; coalesce
  refetches for log widgets to at most one per second.

## Affected areas (verified 2026-12-13)

Recipe rows 1-13 plus: `src/Agent42.Backend/Canvas/CanvasMcpTools.cs:96-130` (the tool stays unchanged; a new tool is added),
`CanvasService.Widgets.cs` (`UpdateWidgetAsync` `:34-62`, `UpdateCoreAsync` `:253-278`, `CommitContentAsync` `:285-320`,
`ReadWidgetContentAsync` `:120-150`), a new `CanvasService.Append.cs` and `CanvasLogText.cs`, `CanvasService.cs` (lock `:319-331`,
`GateAsync` `:309-317`, the write-budget wiring `:286-306`), `src/Agent42.Agents/Canvas/CanvasGrain.cs` (`TryReplaceContent`
`:144-167`), `CanvasRevisions.cs`, `CanvasWidgetKind.cs` (`KeepsHistory`), `ICanvasWriter.cs`, `CanvasWriterAdapter.cs`,
`CanvasTools.cs:76-97`, `McpSurfaceScope.cs:20-28`, `CanvasToolDescriptions.cs`, `AgentApi.Canvas.cs` (new route, route golden),
`tests/Agent42.Tests/CanvasMcpServerTests.cs:18-20`.

## Steps

**MR-1 — the kind and the no-history rule**
1. **Kind + validator + limits + normaliser** (recipe 1-5; chat-pushable: append `Log` to `AllowedKinds` after `Diagram`). *Verify:*
   validator rows (valid, 501 lines, 501-char line, 33 KB, empty, `\r\n` input counted correctly after normalisation), a positive
   `CanvasToolTests` push row, example test, golden read.
2. **Grain: `KeepsHistory` + orphan the superseded blob** (`TryReplaceContent`). *Verify:* `CanvasHistoryTests` rows: a log updated 12
   times has zero revisions, `StoredBytes == ContentBytes`, **and the blob store holds exactly one blob for the widget** (this
   assertion, not the byte count, catches the leak); other kinds unchanged. No persisted-shape change, so no serializer test.
3. **Quota pre-check for no-history kinds** (L7). *Verify:* `CanvasQuotaTests` row: a user 100 bytes under the cap can still replace a
   32 KB log with a 32 KB log.
4. **Renderers** (recipe 7-9) with follow-tail and 1 s refetch coalescing; share decision `true` (recipe 6). *Verify:* asset tests;
   e2e: a seeded log renders lines, a fresh-context viewer shows them.

**MR-2 — append**
5. **Service append core** (`CanvasService.Append.cs`, L2, L3, L6). *Verify:* `CanvasAppendTests`: append to empty, to full (oldest
   rolls), two concurrent appenders lose no lines (publish order equals rev order; in-process case only), a `Conflict` retries once,
   an oversize append is refused and changes nothing, a non-log widget is refused, an agent cannot append to another agent's log
   (D9), quota refusal, the per-key limit counts, appends do not consume the 600/h budget but do consume the append budget, no blob
   leak (one blob remains).
6. **Surfaces:** `canvas_append_widget` (constants, scope set, exact-name array), chat `append` parameter via `ICanvasWriter`, owner
   `POST` route, route golden and `ToolSchemas.golden.txt` regenerated (CRLF, read the diff). *Verify:* `CanvasMcpServerTests`
   (append over the wire, tool lists still disjoint), `CanvasToolTests` (chat append, ownership, per-turn cap),
   `CanvasApiTests` (owner append, 404 for others), `AgentApiReachabilityTests`.
7. **E2E:** append from MCP while the page is open: the new line appears and the view stays at the tail; scroll up and it stops
   following. *Verify:* `canvas.spec.mjs` case.
8. **Docs + ADR amendment** (recipe 13): the rolling-window exception, no history for logs, the separate append budget, batching
   advice, the in-process-lock limit (the `ExpectedRev` retry is the backstop).

## Acceptance criteria → tests

| AC | Test | File |
|----|------|------|
| AC1 Create/replace over any cap is refused, never truncated; CRLF counted correctly | `CanvasWidgetValidatorTests` | `tests/Agent42.Tests/CanvasWidgetValidatorTests.cs` |
| AC2 Append keeps the newest lines within both caps and loses none under in-process concurrency; a stale `ExpectedRev` retries once | `CanvasAppendTests` | `tests/Agent42.Tests/CanvasAppendTests.cs` |
| AC3 An oversize append is refused and changes nothing | same | same |
| AC4 Only the author agent may append (D9); owner and chat-own rules hold | `CanvasAppendTests`, `CanvasToolTests` | `tests/Agent42.Tests/` |
| AC5 A log keeps no revisions, **leaves exactly one blob**, and other kinds still retain revisions | `CanvasHistoryTests` | `tests/Agent42.Tests/CanvasHistoryTests.cs` |
| AC6 The no-history quota pre-check uses the net delta | `CanvasQuotaTests` | `tests/Agent42.Tests/CanvasQuotaTests.cs` |
| AC7 Appends bypass the 600/h user budget and use their own; the per-key limit still applies | `CanvasAppendTests` | same |
| AC8 `canvas_append_widget` is listed on the canvas surface only, exact tool list updated | `CanvasMcpServerTests` | `tests/Agent42.Tests/CanvasMcpServerTests.cs` |
| AC9 Chat can push a log and append to its own; owner API append works and is owner-scoped | `CanvasToolTests`, `CanvasApiTests` | `tests/Agent42.Tests/` |
| AC10 Page follows the tail; viewer renders lines without `innerHTML` | e2e + asset tests | `tests/e2e/canvas.spec.mjs` |

## Quality gates (from `.agentic/quality-gates.yaml`, re-copy at execution)

coverage_new_code_pct_min 80, cognitive_complexity_max 15, method_lines_max 80, method_params_max 11 (**`canvas_update_widget` is at
the limit: do not add parameters to it**), e2e_failing_tests_max 0, vulnerable_packages 0; `dotnet build`, `dotnet test`,
`dotnet format --verify-no-changes`. Measured values only.

## Out of scope

Structured log levels/filters, server-added timestamps, download/export, a separate log stream over SSE, append for non-log kinds,
a cross-replica append lock beyond the `ExpectedRev` retry.

## Review

Critic pass 1 (recipe and small kind plans) found issues in other plans; pass 2 on this plan (2 high, 4 medium, 3 low), **all
adopted**:
- H1 revision skip leaks a blob per write → L4 orphan rule and the one-blob assertion (AC5). **Adopted.**
- H2 `append` as a 12th parameter breaks S107 and the control flow → separate tool `canvas_append_widget` (L5, AC8). **Adopted.**
- M1 quota pre-check overcounts for a no-history kind → L7, AC6. **Adopted.**
- M2 in-process lock only → `ExpectedRev` retry (L3). **Adopted.**
- M3 CRLF normalisation cannot live in the validator → service helper (L1). **Adopted.**
- M4 hourly user budget starvation → separate append budget (L6, AC7). **Adopted.**
- Lows: ACs for net delta/orphan/owner+chat routes added; the plan is split into two MRs. **Adopted.**
