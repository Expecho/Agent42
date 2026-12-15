# Plan: canvas widget-level expiry (opt-in, default retain forever)

planned-against: main @ c860f1f

## Overview

Today a canvas widget is removed only by an explicit action (owner, its own agent, or a chat author). Only a whole canvas can age
out, through the opt-in idle-retention sweep (ADR 0166 amendment "retention"). Agents that post short-lived status, logs or "build
running" tiles leave clutter behind. Add an **opt-in, per-widget** "remove after N hours" that the existing `__canvassweep`
machinery enforces. **Default for every widget, old and new, is no expiry: nothing is ever removed unless somebody asked.**

## Affected areas (verified against the tree at the base commit)

- `src/Agent42.Agents/Canvas/CanvasGrainModels.cs` — `CanvasWidgetRecord` (last field is `[Id(20)]`), `CanvasWriteResult`
- `src/Agent42.Agents/Canvas/ICanvasWriter.cs`, `src/Agent42.Backend/Canvas/CanvasWriterAdapter.cs` (+ test fakes of `ICanvasWriter`) — chat path
- `src/Agent42.Agents/Canvas/CanvasGrain.cs`, `ICanvasGrain.cs` — widget writes; sets the deadline, returns the next one
- `src/Agent42.Agents/Canvas/CanvasIndexGrain.cs` (+ `CanvasIndexEntry`, last field `[Id(3)]`) — the per-user `__canvassweep` reminder
- `src/Agent42.Agents/Canvas/CanvasRetentionLimits.cs` — reminder name, sweep period; new `CanvasWidgetExpiryLimits` beside it
- `src/Agent42.Backend/Canvas/CanvasService.Retention.cs`, `CanvasService.Widgets.cs`, `CanvasSweeper.cs`, `CanvasMetrics.cs`
- `src/Agent42.Backend/Canvas/AgentApi.Canvas.cs` (`CanvasWidgetResponse`, `PatchCanvasWidget`, `ToWidgetResponse`), `CanvasMcpTools.cs`,
  `src/Agent42.Agents/Canvas/CanvasTools.cs` (chat), `CanvasToolDescriptions.cs`, `src/Agent42.Backend/Canvas/CanvasAgentGuide.cs`
- `src/Agent42.Backend/wwwroot/canvas/canvas.js` (+ css, index.html) — owner UI
- Docs: `docs/features/canvas.md`, ADR 0166 (new amendment), `.agentic/gotchas.md`, CLAUDE.md feature-map row (add "widget expiry")

## Context & constraints

- **`WidgetRecord.ExpiresUtc` already exists and means something else**: a *question's* answer deadline, "derived state, widget stays"
  (ADR 0168, `CanvasQuestionContent.cs:30`, `ToWidgetResponse` branches on `ExpiresUtc == default` to mean "not a question").
  Reusing it would make every expiring widget look like a question in the API/MCP output. **New fields, new names.**
- Retention is the template: opt-in, `0 = off`, no migration, "unknown is left alone", the sweep decision re-made under the canvas
  lock, delete via the same code path as the manual action, tick must not await work that calls back into the index grain
  (gotchas: "A reminder tick must not await work that calls back into the same grain"; "AddAgent42Silo … optional parameter").
- Trailing `[Id(n)]` with defaults, no migration; prove on the Cosmos JSON path in `GrainStorageSerializerTests` (CLAUDE.md rule 2).
  `List<T>`, never a collection expression into `IReadOnlyList<T>`.
- A widget's stored size is `StoredBytes()` (content + retained revisions): the removal must free all of it (gotcha "StoredBytes").
- `CanvasService` lets Chat/Owner authors change any widget; the chat writer adapter adds its own ownership check
  (gotcha), so a chat may set or clear an expiry only on its own widgets.
- Single replica is load-bearing: the sweeper's per-user "running" set is already on the rule-12 list; no new in-process state.
- The tool **description** is the rule the model reads (rule 11); the agent guide is an embedded doc (`CanvasAgentGuide.cs`).
- `wwwroot/canvas/` is not under `wwwroot/js/` and `sw.js` skips `/canvas*`, so the `CACHE` bump rule (rule 3) should not apply;
  the executor must confirm by checking that no file touched is in `sw.js` `SHELL`.

### Design decisions (made here; the user approved only "plan it, default retain forever" — flag at approval)

1. **Sliding TTL, stored as two fields.** `CanvasWidgetRecord.ExpireAfterHours` `[Id(21)]` (0 = never, the default) and
   `RemoveAfterUtc` `[Id(22)]` (`default` = no deadline, never `MinValue`; sweep code treats `default` as "none"). A content write
   (add, update, append, history restore) stamps `RemoveAfterUtc = now + ExpireAfterHours` when hours > 0; a title edit or move does
   not. **Setting** a non-zero TTL on an existing widget (a TTL-only call) stamps `now + hours` **immediately**; setting 0 clears both
   fields. Rationale: the use case is "stale if nobody refreshed it", so a status tile an agent updates hourly with a 24 h TTL must stay.
   A TTL-only change is its own operation (see decision 9), because `UpdateWidgetAsync` and the PATCH handler both refuse a call with no
   title or content.
2. **Unit is hours, 1 to 8760 (365 d).** Sweep granularity is 15 min, so minutes would be a false promise. Removal is **late by up to
   one sweep period** (15 min) and an expired-but-unswept widget is still shown; the UI shows the deadline. No read-time hiding.
3. **Who sets it.** Owner: any widget (PATCH + UI). Agent over MCP: `expireAfterHours` on `canvas_add_widget` (new widget) and a NEW
   tool `canvas_set_widget_expiry` (existing widget), own widgets only (D9). Chat: `expireAfterHours` on `canvas_push` and
   `canvas_update`, own widgets only (a chat update with only the TTL calls the TTL operation). `0` = clear. An agent may clear a TTL
   the owner set on a widget the agent still owns; the owner can re-set it. **Surface this at approval** (accepted simplification).
4. **Not on `question` widgets** (they have their own expiry and an agent may be waiting on the answer): `Invalid`. Every other kind is
   allowed. A restore makes the owner the author and re-stamps the deadline.
5. **Reuse `__canvassweep`, no new reminder.** `CanvasIndexEntry.NextWidgetExpiryUtc` `[Id(4)]` (default = none) is the earliest
   `RemoveAfterUtc` of the canvas. The reminder is registered while ANY canvas has `RetentionDays > 0` **or** a `NextWidgetExpiryUtc`.
   **Period:** with any widget trigger, `CanvasRetentionLimits.MinSweepPeriod` (15 min); retention-only keeps the existing
   `SweepPeriod(shortestWindow)`; both present = the smaller. `CanvasWriteResult` gains a trailing `[Id(5)] NextWidgetExpiryUtc`
   (the canvas's earliest deadline after the write; default = none).
   **Index maintenance (cost + ordering):** the service updates the index row **inside the canvas lock**, so two writes cannot reach
   the index out of order. A too-early value is safe (the visit recomputes), a too-late one is not, so it writes only when the new
   value is **earlier than the stored one or the stored one is none**; a slide to a later deadline or a clear does NOT write (the next
   visit recomputes and unregisters). `ReconcileSweepReminderAsync` calls `GetReminder` first and `RegisterOrUpdateReminder` only
   when the reminder is absent, or the period differs, or the trigger set went empty (unregister): never per content write.
6. **Removal.** A NEW grain method `ExpireWidgetsAsync(now)` removes **every** widget with `RemoveAfterUtc != default && <= now` in one
   write, returns the removed ids, orphaned blob keys, `BytesDelta` and the new `NextWidgetExpiryUtc`, and **does not touch
   `LastWriteUtc`** (a system removal is nobody's write: otherwise an agent that posts expiring tiles would keep a canvas with a
   retention preset from ever going idle). The canvas `Rev` is bumped. The service then deletes the blobs, `ApplyBytesAsync`, and
   publishes one `widget-removed` per id, all under the same non-waiting canvas lock the idle sweep uses, with the grain re-checking the
   deadline itself (a TTL slid or cleared after the sweep listed wins). A canvas whose retention window also passed is deleted whole
   first (existing order), so the two never double-delete.
7. **Share link and SSE.** The `widget-removed` event is unchanged (viewers already handle it). The share snapshot is an allowlist,
   so neither field is added there; the public viewer simply sees the widget disappear on its next poll or live event.
8. **Metric** `canvas.widget.expired` (counter). The existing `canvas.retention.deleted` stays whole-canvas only.
9. **TTL-only operation.** Service `SetWidgetExpiryAsync(userId, author, canvasId, widgetId, hours)` and grain
   `SetWidgetExpiryAsync(widgetId, hours)`: author rules as for any widget write (agent/chat own only, owner any), `Invalid` for a
   question or an out-of-range value, **bumps the canvas rev and publishes `widget-updated`** so the owner's badge refreshes (and it
   counts as a write, like any owner edit). The owner PATCH handler calls it as a third independent step after move and title (the
   handler is already non-atomic); its "Nothing to change" guard accepts a TTL-only body.
10. **Sweep filter.** A tick visits only canvases with `RetentionDays > 0` or `NextWidgetExpiryUtc != default && <= now`; after a
    visit it writes the recomputed `NextWidgetExpiryUtc` back to the row (self-healing a stale one). Without this a 15-minute tick
    would read every canvas of a user for the whole of a 365-day TTL.

## Steps

1. **Model.** `CanvasWidgetRecord`: `ExpireAfterHours` `[Id(21)]`, `RemoveAfterUtc` `[Id(22)]`. `CanvasIndexEntry`: `NextWidgetExpiryUtc` `[Id(4)]`.
   `CanvasWriteResult`: `NextWidgetExpiryUtc` `[Id(5)]`, plus `RemovedWidgetIds` `[Id(6)]` (`List<string>`) for the expiry write.
   `CanvasWidgetExpiryLimits` (`MaxHours = 8760`, `IsValid`). Verify: `GrainStorageSerializerTests` (old document without the fields reads
   as "never", `default` not `MinValue`; round-trip on the Cosmos JSON path; the type-name list still matches).
2. **Grain.** `CanvasGrain`: stamp on content writes (add, update, append, restore), `SetWidgetExpiryAsync`, `ExpireWidgetsAsync(now)`
   (no `LastWriteUtc` touch, rev bump), earliest-deadline on every `CanvasWriteResult`. `ICanvasGrain` gets the two methods with `[Alias]`.
   Verify: `CanvasGrainTests`.
3. **Index + reminder** *(after 1)*. `ICanvasIndexGrain.SetNextWidgetExpiryAsync`; reconcile/tick consider both triggers with the period
   rule of decision 5; `RemoveAsync` reconciles when the row had either trigger; update the class XML docs. Verify: `CanvasRetentionSweepTests`.
4. **Service + sweep** *(after 2, 3)*. `AddWidgetAsync(... expireAfterHours)` (8 to 9 parameters, under the gate), `SetWidgetExpiryAsync`,
   index-row update inside the lock per decision 5, `SweepIdleAsync` filter + `ExpireWidgetsAsync` pass in its own method (decisions 6
   and 10), metric. Verify: new `CanvasWidgetExpiryTests`.
5. **Surfaces** *(parallelizable with 6, after 4)*.
   - API: `CanvasWidgetResponse` gains `removeAfterUtc`/`expireAfterHours`; `ToWidgetResponse` has TWO construction branches (question or not),
     both updated, and a question never carries them. PATCH accepts `expireAfterHours`.
   - MCP: `canvas_add_widget` gains `expireAfterHours`. **`canvas_update_widget` already has 11 parameters (S107 limit 11), so it
     gets none**; the new tool `canvas_set_widget_expiry(canvasId, widgetId, expireAfterHours)` carries the TTL-only call
     (add its name to the set `McpSurfaceScope` narrows `/api/canvas-mcp` to, and to the `ToolCatalog` mapping to key `canvas`; the
     test `CanvasKey_IsAppendedLast_Described_AndMapsEveryTool` pins this). `canvas_add_widget` goes 10 to 11: at the limit, and
     the step must confirm the build passes.
   - Chat: `ICanvasWriter.PushAsync`/`UpdateAsync` and `CanvasWriterAdapter` (+ every test fake of `ICanvasWriter`) carry the TTL;
     `CanvasTools` gets the argument on `canvas_push`/`canvas_update`; ownership check as in the existing gotcha.
   - Text the model reads: `CanvasToolDescriptions` and `CanvasAgentGuide` (default never, sliding, hours, late by up to 15 min, not
     for question, 0 clears).
   Verify: `CanvasApiTests`, `CanvasMcpServerTests`, `CanvasWriterAdapterTests`, `ToolCatalogTests`, the agent-guide test.
6. **Owner UI** *(parallelizable with 5)*. `canvas.js` (+ css, index.html): widget menu "Remove after: never / 1 day / 7 days / 30 days" and a
   "removes in 3 d" badge; the existing `widget-removed` handling clears the tile. Verify: `tests/e2e/canvas.spec.mjs` (run as its
   header says; DevHost project) asserts the menu round trip and the badge. The clock cannot be advanced in the browser, so no
   removal is asserted there.
7. **Docs.** ADR 0166 amendment "widget expiry" (decisions 1 to 10 with rationale, the accepted agent-clears-owner-TTL call);
   `docs/features/canvas.md`; CLAUDE.md feature-map row. Gotchas: new ones for "`ExpiresUtc` is a question's deadline, widget expiry is
   `RemoveAfterUtc`" and "the index row's `NextWidgetExpiryUtc` selects which canvases the sweep visits (too-early safe, too-late
   not)"; **amend** the existing gotcha "A reminder tick must not await work that calls back into the same grain", the retention
   amendment text in ADR 0166, and the `CanvasIndexGrain` XML docs, which all say the reminder exists only while a canvas has a
   retention preset. Run `/sync-docs`.

## Acceptance criteria → test mapping

| AC | Test | File |
|----|------|------|
| A widget written without a TTL never expires, even after years on the test clock | `NoTtl_IsNeverRemoved` | `tests/Agent42.Tests/CanvasWidgetExpiryTests.cs` (new) |
| A widget with a TTL is removed by the next tick after its deadline, with blobs, history and bytes freed | `Expired_Widget_IsRemoved_AndBytesFreed` | same |
| Not removed before the deadline; a content write slides it, a title edit or move does not | `ContentWrite_Slides_TitleAndMove_DoNot` | same |
| Setting a TTL on an EXISTING widget arms it at once (no content write needed); 0 clears both fields; negative or over 8760 is `Invalid`; the set bumps the rev and publishes `widget-updated` | `Set_Arms_Immediately_Clear_And_Validate` | same |
| A `question` widget cannot carry a TTL | `Question_Refuses_Ttl` | same |
| An agent sets/clears only its own widget's TTL; a chat only its own; the owner any | `Authorship_Rules` | same + `CanvasWriterAdapterTests.cs` |
| A held canvas lock skips the canvas this tick and the next removes it | `LockedCanvas_IsSkipped_ThenSwept` | same |
| The sweep re-checks under the lock (a TTL cleared or slid after the list wins) | `Recheck_UnderLock_Wins` | same |
| `widget-removed` is published for each removal and a share-link snapshot no longer lists it; neither field is in the share snapshot | `Removal_Publishes_Event_And_Share_Has_No_Fields` | `CanvasShareApiTests.cs` |
| The reminder is registered with only a widget TTL, kept while a canvas retention preset exists, unregistered when neither remains | `Reminder_Follows_Either_Trigger` | `CanvasRetentionSweepTests.cs` |
| Whole-canvas retention still behaves exactly as before (existing tests unchanged) | the existing suite | `CanvasRetentionSweepTests.cs` |
| Old stored documents (no new fields) read as "never expires"; new fields survive the Cosmos JSON path | `Widget_Expiry_Fields_RoundTrip_Json` | `GrainStorageSerializerTests.cs` |
| `removeAfterUtc` only appears when set; question widgets still report their own `expiresUtc` unchanged | `WidgetResponse_Shapes` | `CanvasApiTests.cs` |
| MCP and chat arguments work and are described | `McpAndChat_Accept_ExpireAfterHours` | `CanvasMcpServerTests.cs`, `CanvasWriterAdapterTests.cs` |
| `canvas.widget.expired` counts removals | `Metric_Counts_Expired` | `CanvasWidgetExpiryTests.cs` |
| An expiry removal does not move `LastWriteUtc`, so a canvas with a retention preset and expiring tiles still goes idle on time | `Expiry_Does_Not_Reset_Idle_Clock` | same |
| A tick visits only canvases that are due (retention preset, or `NextWidgetExpiryUtc <= now`); a canvas with a deadline a year out is not read | `Tick_Skips_Canvases_Not_Due` | same |
| A stale-LATE index row is healed by a visit (and a too-early row is a no-op visit that recomputes) | `Stale_Index_Row_Self_Heals` | same |
| The index row is written only when the earliest deadline moves earlier (or none stored); a slide later or a clear writes nothing; the reminder is re-registered only on a trigger or period change | `Index_And_Reminder_Writes_Are_Minimal` | `CanvasRetentionSweepTests.cs` |
| Reminder period is 15 min with only widget TTLs, and the smaller of the two when a retention preset also exists | `Reminder_Period_Rule` | same |
| The new MCP tool is on the canvas surface only, mapped to key `canvas`, and sets/clears a TTL on an own widget | `McpSetWidgetExpiry` | `CanvasMcpServerTests.cs`, `ToolCatalogTests.cs` |
| The owner PATCH accepts a TTL-only body | `Patch_TtlOnly_Succeeds` | `CanvasApiTests.cs` |
| Browser: the owner picks "Remove after 7 days" and sees the badge | `widget expiry menu` | `tests/e2e/canvas.spec.mjs` |

## Quality gate checklist (from `.agentic/quality-gates.yaml`)

- `coverage_new_code_pct_min`: 80 (`node .agentic/scripts/check-new-code-coverage.mjs`)
- `cognitive_complexity_max`: 15 (S3776, build error) — the sweep gets split: widget pass in its own method
- `method_lines_max`: 80 (S138, build error)
- `method_params_max`: 11 (S107, build error) — service `AddWidgetAsync` 8 to 9; MCP `canvas_add_widget` 10 to 11 (at the limit); MCP `canvas_update_widget` already 11, so it gets NO new parameter (the TTL has its own tool)
- `e2e_failing_tests_max`: 0
- `vulnerable_packages`: 0; `dotnet format Agent42.slnx --verify-no-changes`; `QualityGateTests`, `AgentApiReachabilityTests`, route-table golden (`AgentApiRouteTable.golden.txt`) only if a route is added (none planned: PATCH exists)

## Risks

- **The index row is the only thing that tells the sweep which canvases to look at.** A lost or stale `NextWidgetExpiryUtc` means a
  widget lingers past its deadline (never the reverse: a too-early value only costs a no-op visit that recomputes). Mitigation: the
  grain returns the value on every write and the sweep recomputes it for every canvas it visits. State the limit in the gotcha.
- Agents can clear an owner-set TTL on a widget they still own (decision 3). Low impact; recorded.
- Removal deletes data. The default is off, the UI shows the deadline, and a delete is irreversible (the same as the manual remove);
  no "undo window" is added.

## Out of scope

- A default expiry per canvas or per agent key, or an account-wide default (default stays "never").
- Hiding expired-but-unswept widgets on read; sub-hour TTLs; per-widget absolute dates (`expireAt`).
- Soft delete / trash for expired widgets.
- Changing whole-canvas retention, question expiry (ADR 0168), or the share link's visibility rules.
- Expiry for fleet canvas pages (a different store, `FleetCanvas`).
- Any new endpoint (the PATCH route exists, so the route-table golden is untouched).

## Review

Critic verdict (first pass): not ready; 12 findings, all accepted or answered. Changes made:

1. TTL set on an existing widget never armed: fixed (decision 1 stamps immediately; decision 9 adds the TTL-only operation).
2. S107 on `canvas_update_widget` (11 params): fixed (no new parameter; new tool `canvas_set_widget_expiry`).
3. "Nothing to update" / "Nothing to change" guards: fixed (decision 9; PATCH accepts a TTL-only body).
4. Sweep removals resetting the idle clock: fixed (decision 6, `ExpireWidgetsAsync` leaves `LastWriteUtc`), test added.
5. Index ordering, cost, reminder period: fixed (decision 5: inside the lock, write only when earlier, reminder only on change, period rule).
6. Missing sweep-filter and stale-row tests: added.
7. Affected areas: `ICanvasWriter`, `CanvasWriterAdapter`, test fakes, field ids stated in steps 1 and 5.
8. e2e target: `tests/e2e/canvas.spec.mjs`.
9. Stale doc claims about the reminder: step 7 amends them.
10. `ToWidgetResponse` two branches: step 5.
11. `default`, not `MinValue`: decision 1 and step 1.
12. Agent clearing an owner TTL: kept, flagged for the user at approval.

No findings rejected. A second critic pass was not run on the revision.

## Implementation notes: where it diverged from the plan

- **ToolCatalog mapping not needed.** `canvas_set_widget_expiry` is an MCP-only tool; `ToolCatalog.KeyFor` maps only the chat tools
  (`canvas_list/push/update`). The new name went into `McpSurfaceScope`'s canvas set and the agent-guide test list (8 to 9 tools) instead.
- **`CanvasIndexState.SweepPeriodSeconds` `[Id(2)]` added.** Orleans cannot read a reminder's period back, so "re-register only when the
  period differs" needs the last registered period stored. Not in the plan's field list.
- **Rev moves by the number removed** in `ExpireWidgetsAsync` (not by 1), so each `widget-removed` event owns a distinct rev.
- **Index-write minimality** (`Index_Row_Only_Moves_Earlier_From_A_Write`) is asserted through the stored row values; the reminder
  re-register count is not directly observable on the cluster, so `Reminder_Period_Rule` asserts the stored period and reminder presence.
- **`Expiry_Does_Not_Reset_Idle_Clock`** asserts `LastWriteUtc` is unchanged rather than driving an idle delete: the idle delete bumps a
  process-wide counter that `CanvasRetentionSweepTests` reads in parallel (a known flake of that existing test, seen twice).
- **UI** is a compact `<select>` in the widget header (Keep / 1 / 7 / 30 days, plus the agent's own value) and a "removes in N" badge,
  rather than a menu. `wwwroot/canvas/` is outside `sw.js` `SHELL`, so no `CACHE` bump.
- **Golden file** `ToolSchemas.golden.txt` regenerated (canvas_push / canvas_update descriptions and arguments).
- Share-viewer assertion for the missing fields lives in `CanvasShareApiTests.Removal_Publishes_Event_And_Share_Has_No_Fields`; the
  `widget-removed` event itself is asserted in `CanvasWidgetExpiryTests`.
