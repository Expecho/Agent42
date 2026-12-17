# Plan: canvas widget tags, created/updated times, tag filter and group-by-tag (ADR 0166 amendment)

planned-against: main @ f4a9c76 (investigated from the `feature/agent-evals` checkout; canvas code is untouched by that branch. Execute from a
fresh branch off `main`, e.g. `feature/canvas-widget-tags`. The user chose "plan against main, stay put".)

## Overview

A canvas fills up with widgets from several agents and chats and the owner can only find things by panning. Give every widget
**optional tags** and **created / updated times**, let the owner **filter** the board by tag, and offer a **Group by tag** view. Agents set
tags themselves (MCP + chat), the owner can correct them, and the owner's edit wins.

## Affected areas (verified against the tree at the base commit)

- `src/Agent42.Agents/Canvas/CanvasGrainModels.cs` — `CanvasWidgetRecord` (last field `[Id(22)]`, so new ones are `[Id(23)]`..`[Id(25)]`)
- `src/Agent42.Agents/Canvas/ICanvasGrain.cs`, `CanvasGrain.cs` — `AddWidgetAsync` stamps times; new `SetWidgetTagsAsync`
- `src/Agent42.Agents/Canvas/CanvasLimits.cs` (+ new `CanvasTags.cs` beside `CanvasValidation.cs`) — normalisation and caps; update the 2 MB item arithmetic comment
- `src/Agent42.Backend/Canvas/CanvasService.Widgets.cs` — `AddWidgetAsync` (+`tags`), new `SetWidgetTagsAsync` (shape of `SetWidgetExpiryAsync`)
- `src/Agent42.Backend/Canvas/AgentApi.Canvas.cs` — `CanvasWidgetResponse`, `ToWidgetResponse`, `PatchCanvasWidget`, `CanvasWidgetPatchRequest`
- `src/Agent42.Backend/Canvas/AgentApi.CanvasSharing.cs` (`SharedCanvasWidgetResponse`, `ToSharedCanvasResponse`) and `AgentApi.CanvasShareLive.cs` (`ShapeWidget`, builds the same record) — share link
- `src/Agent42.Backend/Canvas/CanvasMcpTools.cs` (`WidgetView`, `GetAsync`, new tool), `src/Agent42.Agents/Canvas/CanvasToolDescriptions.cs`, `src/Agent42.Backend/Mcp/McpSurfaceScope.cs` (the per-path tool-name set, next to `SetWidgetExpiryName`), `src/Agent42.Backend/Canvas/canvas-agent-guide.md`
- Chat path: `src/Agent42.Agents/Canvas/CanvasTools.cs`, `ICanvasWriter.cs` (`CanvasPushOutcome`), `src/Agent42.Backend/Canvas/CanvasWriterAdapter.cs`, `tests/Agent42.Tests/FakeCanvasWriter.cs`, golden `tests/Agent42.Tests/ToolSchemas.golden.txt` (rows `canvas_push`, `canvas_update`, pinned by `ToolCatalogSnapshotTests`)
- Owner UI: `src/Agent42.Backend/wwwroot/canvas/canvas.js`, `canvas.css`, `index.html`; share viewer: `wwwroot/shared/canvas-viewer.js`, `canvas-viewer.css`
- Docs: `docs/features/canvas.md`, ADR 0166 (new amendment), `.agentic/gotchas.md`, CLAUDE.md feature-map row for the canvas

## Context & constraints (what the executor cannot re-derive cheaply)

- **Decisions made with the user (interview-free, from chat):** tags AND timestamps AND filter AND grouping; agents tag; the owner can add and
  remove tags and **the owner's edit wins over later agent updates**; tags are shown on share links; fleet agents stay excluded from canvas tools.
- **The board is a free-form pan/zoom grid** (`canvas.js`: `COLUMNS = 12`, widgets are absolutely positioned from stored `x/y/w/h`, dragged
  and resized). So "group by tag" cannot reorder anything: it is a **separate, read-only view** with computed positions that never writes
  a placement (design below). This is the main design risk of the plan.
- **A widget appears under its FIRST tag only, not under each tag.** (This reverses the earlier chat recommendation, on evidence: `S.widgets`
  is a `Map` of ONE live DOM element per widget, with chart instances (`destroyCharts`), sandboxed html iframes and answer forms. Rendering
  a widget under every tag would need duplicate live elements.) Tag ORDER is therefore meaningful: the first tag is the primary one. The
  filter chips still match ANY tag of a widget.
- **Owner writes are already outside the agent write budget.** `CanvasService.AcquireWrite` returns true for `CanvasAuthorKind.Owner` before any
  limiter. Nothing to build; pin it with a test. Agent and Chat tag writes go through `GateAsync` like every write.
- **S107 (11 parameters, build error) shapes the MCP surface.** `canvas_add_widget` is at 11 (`http`, `canvasId`, `kind`, `title`, `content`,
  `imageBase64`, `x`, `y`, `w`, `h`, `expireAfterHours`) and `canvas_update_widget` is at 11. So **neither can take `tags`**: add a new tool
  `canvas_set_widget_tags` (own widgets only, replaces the whole list, `[]` clears), the same answer ADR 0166 widget expiry gave for
  `canvas_set_widget_expiry`. Agents tag in a second call; the guide says so. The chat tools (`canvas_push`, `canvas_update`) have room and
  DO take `tags`. Do not fold placement into an object to make room: that changes a published tool contract.
- **`canvas_list` lists canvases, not widgets** (MCP and chat). The only widget listing an agent has is MCP `canvas_get`, so the `tags` filter
  goes on `canvas_get` (match any; it also skips the blob read for non-matching widgets, which `GetAsync` currently does for every widget).
  The chat has no widget listing; it gets no filter and no new read tool (out of scope).
- **Owner-wins mechanism:** `TagsOwnerSet` flag on the widget. An Owner tag write sets it to `tags.Count > 0`, so the owner clearing every tag
  hands control back to the agents. While set, an agent or chat tag write is refused `Forbidden` ("The owner set this widget's tags"); in a
  COMBINED chat `canvas_update` (content + tags) the content still lands and the result text says the tags were not changed. A restore or any
  content write never touches tags. Add-time tags from an agent are always accepted (there is no owner edit yet).
- **"Updated" means the last CONTENT write** (`ContentWhenUtc`, already stamped by add, update, append and restore). A title edit, a move and a
  tag edit do not move it; the UI labels it "updated" and the API names it `updatedUtc`. `CreatedUtc` is new; a widget stored before it has
  `default`, which the response sends as absent and the UI shows as no "created" line (never "0001").
- **Tags are untrusted agent text.** Normalise on the server (below), set as `textContent` everywhere, match filters by exact string, never
  build selectors or HTML from them. A `<canvas-answer>`-style framing is NOT needed (a tag is a label, not model-bound data), but keep tags out of
  anything an LLM later treats as instruction; they are only returned in `canvas_get`.
- Normalisation rules (one function, `CanvasTags.Normalize`): trim, lower-case invariant, runs of whitespace become `-`, drop empties, drop
  duplicates keeping the first occurrence (order kept). Allowed characters after that: letters, digits, `-`, `_`, `.`, `:`, `/`. **Refuse,
  never truncate** (the `CanvasLimits` discipline): more than 8 tags, a tag over 32 characters, or any other character. Caps in `CanvasLimits`.
- New persisted fields are trailing `[Id(n)]` with defaults, a `List<string>` (never a collection expression into `IReadOnlyList<T>`), no
  migration. Prove on the Cosmos JSON path in `GrainStorageSerializerTests` (CLAUDE.md rule 2). 8 x 32 chars adds about 0.3 KB to a widget
  record, still far under the 2 MB item with 100 widgets; update the arithmetic comment in `CanvasLimits.cs`.
- **No `sw.js` `CACHE` bump** (the user's request asked for one): `wwwroot/canvas/` and `wwwroot/shared/` are outside the `wwwroot/js/` ES-module
  shell and `sw.js:112` skips `/canvas*`. CLAUDE.md rule 3 does not apply; `PwaAssetsTests` must stay green. If the executor touches anything
  under `wwwroot/js/` after all, rule 3 applies again.
- A tag write by the owner still moves `LastWriteUtc` (it resets idle-canvas retention), the same as `SetWidgetExpiryAsync`; say so in the ADR amendment.
- After step 1 run the whole `Canvas*` test cluster (other tests build `CanvasWidgetRecord` directly).
- Gotchas to read before starting: "Canvas widget blobs need per-canvas write serialisation…", "`CanvasService` lets Chat and Owner authors change
  any widget…" (the chat adapter's own-widget check must cover the new tag write), "A canvas widget's `ExpiresUtc` is a question's deadline…"
  (do not reuse a name or field), "share link … default-deny" (`Every_Kind_Has_An_Explicit_Share_Decision` is untouched, but the shared widget
  record is an allowlist: the new fields are added on purpose), "A tool's `ToolNameToKey`…" (no new selectable key is added: the chat tools keep the
  `canvas` key, and the new MCP tool is not a chat tool). Exemplar to copy for the whole feature: `.agentic/specs/completed/plan-canvas-widget-expiry.md`
  and the code it produced (`SetWidgetExpiryAsync` across grain, service, API, MCP, chat, UI).

## Steps

1. **Model, normaliser, limits** (grain side). Files: `CanvasGrainModels.cs` (`CreatedUtc [Id(23)]`, `Tags List<string> [Id(24)]`,
   `TagsOwnerSet bool [Id(25)]`), new `CanvasTags.cs` (`Normalize(IEnumerable<string>?, out refusal)`), `CanvasLimits.cs` (`MaxTagsPerWidget = 8`,
   `MaxTagChars = 32`; comment arithmetic). Verify: `CanvasTagsTests` (new) and `GrainStorageSerializerTests` (record round-trips on the
   Cosmos JSON path; a document without the fields reads as no tags, not owner-set, created unknown).
2. **Grain.** `ICanvasGrain.SetWidgetTagsAsync(widgetId, tags, byOwner)`; `AddWidgetAsync` stamps `CreatedUtc = ContentWhenUtc = now` (use the
   injected `_time`, as the neighbours do) and keeps `Tags` from the record (already normalised by the service); `SetWidgetTagsAsync` refuses
   `NotFound`, and a non-owner write while `TagsOwnerSet` is a new `CanvasWriteStatus.TagsLocked` (add the status AND an explicit case in `CanvasService.Refusal`, whose `default` is NotFound/"widget not found"; outcome `Forbidden`, message "The owner set this widget's tags; only they can change them."). It commits like `SetWidgetExpiryAsync` (canvas rev moves, `LastWriteUtc` moves, event `widget-updated`).
   Verify: `CanvasGrainTests` additions (set, clear, owner-wins, owner-clear hands back, not-found, created/updated stamping).
   Not parallelisable with 3 (3 depends on the signature).
3. **Service.** `CanvasService.AddWidgetAsync(+tags)` (validate with `CanvasTags.Normalize` next to `ValidateExpiry`, 10 parameters, under S107);
   `CanvasService.SetWidgetTagsAsync(userId, author, canvasId, widgetId, tags)` copying the shape of `SetWidgetExpiryAsync` (`GateAsync`, canvas lock,
   `FindWidgetAsync` for D9, `byOwner = author.Kind == Owner`). The chat adapter's own-widget check runs first for a Chat author.
   Verify: `CanvasServiceTests`/new `CanvasWidgetTagsTests`: agent can tag only its own widget; chat likewise; owner any; an owner tag write is not
   rate limited while an agent's is (`CanvasQuotaTests`/limiter shape); event published.
4. **Owner API + response.** `CanvasWidgetResponse` gains `CreatedUtc`, `UpdatedUtc`, `Tags` (trailing optional, omitted when empty/unknown so old
   clients and tests see nothing new); `ToWidgetResponse` fills both branches (the question branch too); `PATCH /api/canvases/{id}/widgets/{widgetId}`
   accepts `tags` as the fourth independent step (and "Nothing to change" text lists it). Verify: `CanvasApiTests`.
5. **Share link.** `SharedCanvasWidgetResponse` gains `Tags`, `CreatedUtc`, `UpdatedUtc`; `ToSharedCanvasResponse` AND `ShapeWidget` in
   `AgentApi.CanvasShareLive.cs` both build it, so both change (a test for each). Verify: `CanvasShareApiTests`, `CanvasShareSseTests`.
   Parallelisable with 4, 6 after 3.
6. **MCP.** New `canvas_set_widget_tags` tool (`CanvasToolDescriptions.SetWidgetTagsName` + description constant, `CanvasMcpTools`, add the name to the
   per-path set in `McpSurfaceScope.cs` (else the tool is not exposed on `/api/canvas-mcp`), and to the name lists in `CanvasAgentGuideTests.cs` and `CanvasMcpServerTests.cs`); `canvas_get` gets an optional `tags`
   array (match any; an INVALID tag in the filter is refused, not silently matched against nothing; normalised the same way, content read only for matches) and `WidgetView` returns `tags`, `createdUtc`, `updatedUtc`; update the
   `canvas_add_widget` / `canvas_update_widget` descriptions to point at `canvas_set_widget_tags`; update `canvas-agent-guide.md` (tool table + a
   short "tag your widgets" paragraph: reuse existing tags, lower case, at most 8). Verify: `CanvasMcpServerTests`, `CanvasAgentGuideTests`.
7. **Chat tools.** `ICanvasWriter.PushAsync/UpdateAsync` gain `IReadOnlyList<string>? tags`; `CanvasTools.PushAsync/UpdateAsync` gain a `tags`
   parameter with the shared description; `CanvasPushOutcome` gains an optional `Note` appended to the result text (for "tags not changed:
   the owner set them"); `CanvasWriterAdapter.UpdateAsync` runs content, then tags, then expiry, each only when asked, and "Nothing to update" lists
   tags. Update `FakeCanvasWriter` and its callers. Combined `canvas_update` order is content, then tags, then expiry; a tags refusal from owner-wins does NOT stop the expiry step (they are independent), it only adds the note. Regenerate `ToolSchemas.golden.txt` and review the diff (only the `tags` property on the two chat tools may change). Verify: `CanvasToolTests`, `CanvasWriterAdapterTests` (a chat cannot tag another author's widget), `ToolCatalogSnapshotTests`.
8. **Owner UI: times, tags, filter.** `canvas.js`/`css`/`index.html`: widget header shows tag chips (clicking one toggles the filter) and a
   times line (relative "updated 5 min ago", absolute created and updated in the `title`, refreshed by the existing tick if one exists, else on
   each render); a `#` button opens the existing `ask()` dialog (comma separated, server-normalised, the response is the truth) and PATCHes
   `tags`; a filter bar under the page head: one chip per distinct tag with counts, multi-select, match any, "Clear", "Showing n of m", hidden when
   no widget has a tag; filtering sets `hidden` on non-matching widget elements and never changes geometry. **Add `.widget[hidden] { display: none; }` to `canvas.css`**: `.widget { display: flex }` (canvas.css:50) beats the UA `[hidden]` rule, as the existing `.w-exp[hidden]` workaround shows. Relative times have NO existing tick: refresh them from one `setInterval` (60 s) that only rewrites the text of the times line, cleared in `clearWidgets`; absolute times stay in the `title`. Verify: `CanvasPageAssetsTests`
   (script contains the hooks, no `innerHTML`, tags via `textContent`) and the e2e in step 10.
9. **Owner UI: Group by tag.** A view toggle next to the zoom group (`Board | By tag`, persisted per canvas in `localStorage`
   `agent42.canvas.view.{canvasId}` with the collapsed group names). In `By tag`, a pure function `groupLayout(widgets, collapsed)` computes
   a virtual `{x,y,w,h}` per widget (groups ordered by tag name with `untagged` last; inside a group widgets in stored reading order `y` then `x`, flowed
   left to right across 12 columns at their stored `w`/`h`, each group preceded by a header band with name, count and a collapse toggle). `place(rec)`
   takes its geometry from that function while grouped and from the stored fields otherwise. **While grouped: drag, resize and the placement
   `PATCH` are disabled (early return in `startGesture`), nothing writes `x/y`, and switching back restores the board exactly.** A widget
   with several tags is placed under its first tag only (its other chips still show). The filter still applies (an empty group is hidden). A
   collapsed group hides its widgets' elements. The live stream keeps working: `upsert`/`removeWidget` re-run the layout when grouped. **Every reader of `rec.w` geometry must go through one `effective(rec)` helper**: `place`, `growWorld` (`canvas.js:170`, which sizes `#world` from `rec.w.y + rec.w.h` and must also ignore filtered-out widgets in BOTH views), `focusLinked` (`?w=` focus, pan target) and the fit/zoom code; grep for `rec.w.` stragglers. Switching view resets the pan to the top and keeps zoom; a `?w=` link focuses the widget in whichever view is active and expands its group if collapsed.
   Verify: the pure function in a small node-testable form is NOT required; cover with the e2e (create three widgets with tags over MCP, toggle, assert
   group headers/counts, collapse, assert the world height covers every group header, assert a filtered-out widget is `toBeHidden`, assert no `PATCH` placement request was sent in grouped mode, switch back and assert the stored positions).
10. **Share viewer + e2e + docs.** `canvas-viewer.js`: show tags and relative times in `.w-head` (text only; no filter or grouping there, out of scope).
    `tests/e2e/canvas.spec.mjs`: a tag/filter/group scenario against DevHost (needs the MCP tool and API from steps 3-6). Docs: ADR 0166 amendment
    "widget tags, times and group by tag" (decisions above, why first-tag-only, why a second MCP call, owner-wins and the hand-back rule), the
    `docs/features/canvas.md` section, a `.agentic/gotchas.md` entry for "group by tag is a read-only view over one DOM element per widget; never
    write placements while grouped" and for the S107 limit on the two MCP tools, the CLAUDE.md feature-map row (add "tags, times, group by tag"),
    and run `/sync-docs`.

Steps 1 to 3 are sequential. After 3, steps 4, 5, 6 and 7 are independent (parallelisable with worktree isolation); 8 needs 4; 9 needs 8; 10 last.

## Acceptance criteria → test mapping

| AC | Test | File |
|----|------|------|
| AC1 Tags normalise (trim, lower, dedupe, order kept), refuse over 8 / over 32 / bad characters | `Normalize_*` | `tests/Agent42.Tests/CanvasTagsTests.cs` (new) |
| AC2 New fields round-trip on the Cosmos JSON path; an old document reads as untagged, not owner-set, created unknown | `CanvasWidgetRecord_Tags_RoundTrip` | `GrainStorageSerializerTests.cs` |
| AC3 Add stamps created and updated; a content write moves updated, a title edit / move / tag edit does not | `Times_*` | `CanvasGrainTests.cs` |
| AC4 An agent tags only its own widget; a chat only its own; the owner any | `SetTags_Authorization` | `CanvasWidgetTagsTests.cs` (new), `CanvasWriterAdapterTests.cs` |
| AC5 Owner tag edit wins: a later agent/chat tag write is refused (combined chat update lands content, notes tags); owner clearing all tags hands control back | `OwnerSet_*` | `CanvasWidgetTagsTests.cs`, `CanvasToolTests.cs` |
| AC6 An owner tag edit is never rate limited or budget-counted; an agent's is | `Owner_Tag_Write_Not_Rate_Limited` | `CanvasWidgetTagsTests.cs` |
| AC7 Owner API: `PATCH tags`, response carries `tags`, `createdUtc`, `updatedUtc` (absent when empty/unknown) | `Patch_Tags`, `Response_Shape` | `CanvasApiTests.cs` |
| AC8 Share snapshot AND the live share stream carry tags and times; html/image/question hiding unchanged | `Share_*` | `CanvasShareApiTests.cs`, `CanvasShareSseTests.cs` |
| AC9 MCP: `canvas_set_widget_tags` (own widgets, `[]` clears), `canvas_get` `tags` filter (match any, content read only for matches), views carry tags and times; both widget-write tools still at 11 params (build is the proof) | `Tags_*` | `CanvasMcpServerTests.cs` |
| AC10 The new tool is on the canvas MCP path only, and described in the guide | `ToolSurface_*`, `Guide_*` | `CanvasMcpServerTests.cs`, `CanvasAgentGuideTests.cs` |
| AC11 Chat `canvas_push`/`canvas_update` take `tags`; per-turn write cap counts them once; the schema golden shows only the new property | `Chat_Tags_*`, snapshot | `CanvasToolTests.cs`, `ToolCatalogSnapshotTests.cs` |
| AC12 Fleet and `ask_agent` still get no canvas tool | existing pins stay green (the evals-branch narrowing file is NOT on main; do not depend on it) | `ToolCatalogTests.cs`, `FleetToolCatalogTests.cs` |
| AC13 Owner page: chips, filter, tag edit dialog, times; all text via `textContent` | asset guards | `CanvasPageAssetsTests.cs` |
| AC14 Group by tag: headers with counts, first-tag placement, `untagged` last, collapse, filter composes, NO placement write while grouped, board restored on switch back | e2e | `tests/e2e/canvas.spec.mjs` |
| AC15 Share viewer shows tags and times as text | asset guard | `CanvasShareViewerAssetsTests.cs` |
| AC16 Static pages need no `sw.js` bump; PWA tests green | existing | `PwaAssetsTests.cs` |

## Quality gate checklist (copied from `.agentic/quality-gates.yaml` at plan time)

- [ ] `coverage_new_code_pct_min`: 80 (`node .agentic/scripts/check-new-code-coverage.mjs`)
- [ ] `cognitive_complexity_max`: 15 (S3776, build error) — the group layout function is the likely offender; keep it small and pure
- [ ] `method_lines_max`: 80 (S138, build error)
- [ ] `method_params_max`: 11 (S107, build error) — the MCP add/update tools are already at 11; this plan stays inside it
- [ ] `e2e_failing_tests_max`: 0 (Playwright `E2E_PROJECT=devhost`)
- [ ] `vulnerable_packages`: 0 (no new package is added)
- [ ] `dotnet format Agent42.slnx --verify-no-changes`, `dotnet test Agent42.slnx`, doc-path integrity (`check-doc-paths`)

## Out of scope

- Fleet agents using canvas tools (they stay excluded; a separate ADR 0166 amendment if wanted).
- A widget listing for the chat (no `canvas_get` equivalent), a tag filter on `canvas_list`, a tag rename/merge tool, a per-canvas tag
  vocabulary or suggestions, tag colours, nested tags.
- Filtering or grouping on the public share viewer (it shows tags and times only).
- Showing a widget under every one of its tags; drag-and-drop between groups; per-group manual ordering.
- Folding placement into one MCP argument to make room for `tags` on the add/update tools.
- Any new persistence beyond the three trailing fields; any migration.

## Review

Critic verdict: sound, three fixes before execution. Every point was verified against the tree and accepted:

1. `hidden` loses to `.widget { display:flex }`: CSS rule and e2e assertion added (step 8, AC14).
2. `ToolSchemas.golden.txt` / `ToolCatalogSnapshotTests` missed: added to affected areas, step 7, AC11.
3. Grouped geometry not wired through `growWorld`/focus: `effective(rec)` helper, filter-aware world height, view-switch pan rule (step 9).
4. AC12 cited an evals-branch test: replaced with `ToolCatalogTests`/`FleetToolCatalogTests`.
5. Wrong file for the MCP tool-name set: `McpSurfaceScope.cs` plus the two test name lists.
6. No tick for relative times: one 60 s interval rewriting text only.
7. Refusal semantics: `TagsLocked` status with an explicit `Refusal` case, expiry still runs after a tags refusal, an invalid filter tag is refused.
8. Owner tag write moves `LastWriteUtc`: noted for the ADR amendment.
9. Run the whole `Canvas*` cluster after step 1: added.
10. Evidence paths that exist only on the evals branch: removed via item 4.

Rejected: none.

## Implementation notes: where the build diverged from the plan

Executed 2026-12-17 on `feature/canvas-widget-tags` (base `main` @ 98271ea; the plan's `f4a9c76` was two commits behind, neither touching canvas code).

- **`TagsLocked` message is a public constant.** `CanvasService.TagsLockedMessage` is `public const` (the plan only quoted the text) so the chat adapter and the tests compare against one string.
- **Share records omit absent fields on the wire.** `SharedCanvasWidgetResponse` marks `CreatedUtc`, `UpdatedUtc` and `Tags` `WhenWritingNull`, so the allowlist shape test (`Snapshot_ExposesOnlyThatCanvas_AndOnlyAllowlistedFields`) gains exactly `createdUtc` and `updatedUtc` and a widget with no tags carries no `tags` key. The owner API response keeps the existing nullable-field convention (null, not omitted); the page defaults `tags || []` after a PATCH because an emptied list arrives as null.
- **One `From` factory builds both share paths.** Rather than touch two constructors, `SharedCanvasWidgetResponse.From(CanvasWidgetRecord)` is used by `ToSharedCanvasResponse` and by `ShapeWidget`; each path still has its own test (`CanvasShareApiTests.Share_Snapshot_CarriesTags_OnlyWhenSet`, `CanvasShareSseTests.Stream_TagWrite_IsAWidgetUpdated_CarryingTheTags`).
- **Chat adapter split.** The combined `canvas_update` tag step is its own method (`ApplyTagsAsync`, `TagStep`) because the first draft hit S3776 (16, then 19). Behaviour as planned: content, tags, expiry; a tags refusal in a combined update becomes `CanvasPushOutcome.Note`; a tags-only refusal fails the call.
- **Port parameter order.** `ICanvasWriter.PushAsync/UpdateAsync` take `tags` before the `CancellationToken` (after `expireAfterHours`); existing callers use named arguments, so none broke.
- **`canvas_get` `tags` is a `string[]?`.** An invalid filter tag is refused with the normaliser's message; the filter is applied before the content read, so non-matching widgets cost no blob read.
- **Schema golden.** Only the `tags` property on `canvas_push` and `canvas_update` changed (verified with a word diff). The two chat tool DESCRIPTIONS were left alone on purpose, so the golden diff stays that narrow; the argument description carries the guidance.
- **Owner page.** `refreshView()` is the single re-derivation (layout, headers, geometry, chips, world size); `applySnapshot` batches with `S.batching` so a 100-widget snapshot refreshes once. A `?w=` link that lands on a filtered-out widget clears the filter, and one inside a collapsed group expands it (the plan only named the group).
- **Verification beyond the plan's table.** A new e2e scenario drives the real page: filter, group by first tag, collapse, filter composes, a drag while grouped moves nothing and sends no write, switching back restores the exact bounding boxes, the owner's `#` edit locks the agent and clearing hands it back. It found one real bug (the `collapsed` class was never set on a group header), fixed before commit.
- **Pre-existing failures fixed in-branch (gate hygiene).** `check-doc-paths` failed at HEAD on four root-relative paths in ADR 0166 and 0167 (`shell.css`, `canvas.html`, `maps.js`, `account.js`); corrected to repo-root-relative paths.
- **Pre-existing failures NOT caused by this change.** `LiveCopilotTests` (3) throw `MissingMethodException` on `GitHub.Copilot.SessionConfigBase.get_RemoteSession()`: the Copilot SDK and the Agent Framework Copilot package disagree. Two OTel collector tests (`TelemetryRedactionTests`, `OtelConfigurationTests`) fail only in the full parallel run and pass alone (the known flake).
