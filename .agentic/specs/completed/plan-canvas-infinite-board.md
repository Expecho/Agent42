planned-against: main @ 091f46c (PR #398 `feature/canvas-infinite-polish`, client-only polish, is open and touches canvas.js/css/index.html; rebase on it or on main once merged)

# Infinite canvas: unbounded widget positions on `/canvas/`

## Overview

The board pans and zooms but is a bounded 12-column strip: `x` is clamped to `0..12-w`, `y` to `0..10000`, width to the
strip, and the server refuses anything else. The user wants a Miro-like board: place a widget anywhere, including left of and
above the origin, and size it freely. PR #398 already made the background edgeless and widened zoom (10-400%) and added
Fit all; this plan changes the data model and the gesture clamps so the widgets themselves are no longer confined.

## Decisions (made with the user)

- Full infinite version, shipped AFTER the client-only polish (PR #398). Existing stored positions stay valid unchanged:
  the new range is a strict superset, so no migration (cross-cutting rule 2 is not triggered: no new persisted field).
- **Auto-placement keeps flowing in the 12-column strip** (`x` 0..11, rows downward). Agents that omit `x`/`y` see no change.
  Only explicit positions may leave the strip. `GridColumns` is therefore renamed in meaning to "flow columns" (keep the
  constant name to limit churn; fix the doc comments).

## Affected areas (verified in the tree)

| File | What changes |
|------|--------------|
| `src/Agent42.Agents/Canvas/CanvasLimits.cs` (`GridColumns`, `MaxWidgetHeight`, `MaxCoordinate`) | `MaxCoordinate` becomes a symmetric range (`x`,`y` in `-MaxCoordinate..MaxCoordinate`, decided 10_000: at 72x36 px per cell that is 720k x 360k px on the page, well under Chrome's ~33M px layout limit; 100_000 would be 7.2M px and risky); add `MaxWidgetWidth` (60) and raise `MaxWidgetHeight` (60). Update every stale doc comment: `CanvasLimits.cs:267`, `CanvasLayout.cs:3`, and the "12-column" comments in `canvas.css:42` and `canvas-viewer.css:40`. |
| `src/Agent42.Agents/Canvas/CanvasGrain.cs:378` `FitsGrid` | Drop `X >= 0` and `Right <= GridColumns`; check `X`,`Y` in range, `W in 1..MaxWidgetWidth`, `H in 1..MaxWidgetHeight` |
| `src/Agent42.Backend/Canvas/CanvasService.Widgets.cs:555` `FitsGrid` | Same rule, "the same rule the grain applies" comment says they must match. Prefer ONE shared helper (e.g. `CanvasRect.IsWithinLimits()` in `CanvasLayout.cs`) used by both, so they cannot drift |
| `src/Agent42.Backend/Canvas/CanvasService.cs:417` `GridRefusal` | New wording (range, width, height); the message is what an MCP agent reads |
| `src/Agent42.Agents/Canvas/CanvasLayout.cs` `AutoPlace` (lines 32-46) | Width clamp becomes `1..MaxWidgetWidth`. **Bug to avoid (critic F1):** the candidate filters only bound the upper side, so a widget at negative x/y yields a negative candidate. Add `x >= 0` to the `xs` filter and `y >= 0` to `ys`. A widget wider than the strip falls to the fallback (`x=0`, below the lowest widget). **(F2)** the fallback can exceed `MaxCoordinate` (a widget at y near the limit); `ResolveRect` (`CanvasService.Widgets.cs:550`) never range-checks an auto-placed rect. Make `AutoPlace` return null / the service refuse with the grid refusal when the result is out of range, and cover it with a test |
| `src/Agent42.Agents/Canvas/CanvasToolDescriptions.cs` (lines ~64, ~129) | **Missed in the first draft (F3).** These strings are what the model reads: "x/y/w/h on a 12-column grid" and "size (w, h, in 12-column grid units)". Reword to match the guide and refusal text; pin the wording in `CanvasToolTests.cs` |
| `src/Agent42.Backend/Canvas/CanvasMcpTools.cs:92,137` | Param descriptions: "column (0-11)" becomes "grid column; may be negative; omit x and y to auto-place (flows in columns 0-11)"; width/height ranges |
| `src/Agent42.Backend/Canvas/canvas-agent-guide.md` | The guide has NO position text today (only a tool table row "optional title/position/size"): add a short new "Position and size" section (unbounded coordinates, auto-place flows in columns 0-11, size limits). Served at `/shared/canvas-agent-guide.md` |
| `src/Agent42.Backend/wwwroot/canvas/canvas.js` | `moved`/`resized` clamps (lines ~894-896), `MAX_Y`/`COLUMNS`/`MAX_H` constants, `growWorld` (`canvas.js` ~178: world width/height assume the strip; confirm it copes with negative x/y or restrict it to the group view; it must not create scroll extents), `focusLinked` (assumes "fitWidth already fits all 12 columns", pans only vertically), initial view (`fitWidth` on open) |
| `src/Agent42.Backend/wwwroot/shared/canvas-viewer.js:301` `layout()` and `place()` (~293) | Read-only share viewer: fixed 12-column world, scale `min(1, stage/864)`, stage is a clipped non-pannable box. **Design decision (F6):** compute the bounding box of widgets, apply `-minX`/`-minY` offsets in EVERY `place()` call (not just the world size), and floor the scale at a readable minimum (0.25); beyond that the stage scrolls horizontally (`overflow: auto`) instead of shrinking to nothing. A widget at far-away coordinates therefore stays reachable |
| `.agentic/decisions/0166-canvas-boards-written-by-external-agents-over-mcp.md` (lines ~75, ~615) | Amend: "Grid to pixels" paragraph says a 12-column world; group-by-tag stays strip-based and read-only |
| `tests/Agent42.Tests/CanvasGrainTests.cs:195`, `CanvasLayoutTests.cs:66-94`, `CanvasPageAssetsTests.cs`, API/service tests that send out-of-grid values | Update + add (see AC table) |

## Context and constraints

- **Group-by-tag view (canvas.js ~585-660)** lays widgets out in the 12-column strip from stored size, read-only. A widget
  wider than 12 must be clamped to 12 columns in that view only (display, never written back). Evidence: `canvas.js` line ~660
  (`COLUMNS * COL - INSET * 2`).
- **Negative coordinates render fine in `#world`** (absolutely positioned children, no overflow clip), so the owner page needs no
  coordinate offset; only fit/focus maths must use the real bounding box. `fitAll()` exists only in PR #398 (not on main at 091f46c): **step 4 is blocked until #398 is merged**; rebase first. Line numbers in canvas.js shift after that merge, so locate by name.
- **Overflow**: `CanvasRect.Right = X + W` and `Bottom = Y + H` are `int`; with the ranges above the maximum is 10_060, safe.
  Add a test at both extremes.
- **Persisted shape**: widget `X`/`Y` are already `int` fields of the grain state. Binary (Orleans) serializes negative ints; prove
  the Cosmos JSON path too (`GrainStorageSerializerTests` pattern, cross-cutting rule 2): a widget at `x = -5` round-trips.
- **Share link viewer** must keep html/images hidden rules untouched; only geometry changes.
- **sw.js CACHE**: only `wwwroot/js/` triggers the bump rule (rule 3). `/canvas/` and `/shared/` are outside SHELL, and `sw.js` line 112
  skips `/canvas`. No bump.
- Single replica / write limiter / per-canvas lock paths are untouched (geometry only).
- Governing ADR: 0166 (amend, do not supersede; no `/decide` supersession needed). Gotcha entries read: canvas write
  serialisation, share-link allowlist (geometry change must not alter `IsShown`).

## Steps

1. **Limits + shared rule** (Agents). Update `CanvasLimits`; add the shared in-range check to `CanvasRect` and use it in both
   `FitsGrid` copies (delete the duplicates). Verify: `dotnet test --filter CanvasGrain|CanvasLayout|CanvasService`.
2. **AutoPlace** width clamp + doc comment; keep flow semantics. Verify: `CanvasLayoutTests`.
3. **Refusal text + MCP descriptions + agent guide** (Backend). Verify: `CanvasMcpServerTests`, `CanvasAgentGuide` test if present.
4. **Owner page gestures** (`canvas.js`): drop strip clamps for drag/resize (keep `w` 1..MaxWidgetWidth, `h` 1..MaxWidgetHeight,
   coords within range, mirrored as constants with a comment pointing at `CanvasLimits`); `focusLinked` pans on both axes via the
   widget's rect (reuse the `fitAll` bounding maths); group view clamps display width to 12. Verify: manual run in DevHost +
   e2e smoke (step 7).
5. **Share viewer** (`canvas-viewer.js`): bounding-box layout. Parallelizable with step 4 (different files).
6. **ADR 0166 amendment** (`/decide`-style edit in place) + `docs/` claims that say "12 columns" (grep `docs/`), via `/sync-docs`.
7. **Tests** per the table below, including the e2e: `tests/e2e/canvas.spec.mjs` exists (drag-persists test ~lines 43-105, asserts a `3*72` px delta; confirm the unclamped drag keeps that true). Add a drag past the right edge and to `y<0` (reload, still there) and a resize past the old strip.
8. **Gates**: `dotnet build` (analyzers), `dotnet test Agent42.slnx`, `dotnet format --verify-no-changes`,
   `node .agentic/scripts/check-new-code-coverage.mjs`.

## Acceptance criteria to test mapping

| AC | Test | File |
|----|------|------|
| A widget can be placed/moved at negative X and Y and beyond column 12 | new `Move_AllowsNegativeAndWideCoordinates` | `CanvasGrainTests.cs` |
| Out-of-range X/Y (> MaxCoordinate or < -MaxCoordinate) and W/H beyond limits are refused with the new message | extend the existing refusal theory (line ~195) | `CanvasGrainTests.cs`, `CanvasServiceTests.cs` |
| Grain and service accept/refuse the same set | one shared-rule test over a table of rects | `CanvasLayoutTests.cs` |
| Auto-place without x/y still lands in columns 0..11 and never overlaps widgets that sit outside the strip | `AutoPlace_IgnoresFarWidgets_StaysInStrip`, `AutoPlace_WiderThanStrip_FallsBackBelow` | `CanvasLayoutTests.cs` |
| Extreme rects do not overflow int | `Rect_AtExtremes_DoesNotOverflow` | `CanvasLayoutTests.cs` |
| Negative X round-trips through the Cosmos JSON serializer | new case | `GrainStorageSerializerTests.cs` |
| An MCP `canvas_add_widget` with explicit negative x succeeds; description no longer says 0-11 | new test | `CanvasMcpServerTests.cs` |
| Owner page no longer clamps to the strip; viewer uses a bounding box | source-text guards on both scripts (constants/clamp gone) | `CanvasPageAssetsTests.cs` |
| Share snapshot still hides an html widget at x=-5 / w=60 by default | NEW `Share_HidesHtml_AtUnusualGeometry` (the existing `Every_Kind_Has_An_Explicit_Share_Decision` iterates kinds, not geometry, so it proves nothing here) | `CanvasShareApiTests.cs` |
| Auto-place never returns a negative x/y when far widgets sit at negative coordinates | extend `AutoPlace_IgnoresFarWidgets_StaysInStrip` with a widget at negative x and one at negative y | `CanvasLayoutTests.cs` |
| An auto-placed rect past `MaxCoordinate` is refused, never stored | `AddWidget_AutoPlaceOutOfRange_IsRefused` | `CanvasServiceTests.cs` |
| Tool descriptions the model reads no longer say "12-column" | assertion on `CanvasToolDescriptions` wording | `CanvasToolTests.cs` |
| Share viewer keeps a negative-x widget inside the stage and scale never drops below the floor | e2e on a share link with a widget at x=-5 and x=200 | `tests/e2e/canvas.spec.mjs` (or the viewer's existing spec) |
| Drag past the old right edge and to y<0 persists across reload; resize past the strip | e2e | `tests/e2e/canvas.spec.mjs` |
| Existing tests asserting the strip are updated: `CanvasLayoutTests.cs:66` (`W == GridColumns`), `:81` and `:94` (`Right <= GridColumns`, valid only once F1 is fixed) | edit | `CanvasLayoutTests.cs` |

## Quality gate checklist (from `.agentic/quality-gates.yaml`)

- `coverage_new_code_pct_min`: 80 (`check-new-code-coverage.mjs`)
- `cognitive_complexity_max`: 15 (S3776, build error)
- `method_lines_max`: 80 (S138, build error)
- `method_params_max`: 11 (S107, build error)
- `e2e_failing_tests_max`: 0
- vulnerable packages 0; `dotnet format` clean. Report actual values after running; never estimate.

## Out of scope

- Free-form canvas tools (lines, sticky-note drawing, connectors, multi-select, undo), minimap, snapping toggles.
- Making group-by-tag spatial; it stays a read-only strip layout.
- Changing auto-placement into an "open space near the viewport" strategy.
- Tuning the exact limit numbers beyond what the steps propose (they are constants; change in one place).

## Review

Critic verdict: not ready on first draft; 11 findings, all accepted and folded into the plan above.

- F1 (AutoPlace candidates unbounded below), F2 (fallback and `ResolveRect` unchecked): fixed in the `AutoPlace` row and the AC table.
- F3 (`CanvasToolDescriptions.cs` missed), F4 (guide has no position text), F5 (wrong share test), F6 (share viewer under-specified), F7 (blocked on #398), F8 (e2e mandatory), F9 (existing tests to edit), F10 (pixel limits: `MaxCoordinate` lowered to 10_000), F11 (stale doc comments): all addressed in place.
- Rejected: none. The critic found no Android/office coupling and no ADR 0166 contradiction beyond the two lines already amended (lines 75 and ~617, plan said ~615; fixed by locating by text).

## Implementation notes (divergence from the plan)

Executed 2026-12-18 on `feature/canvas-infinite-board`, based on main @ 483d6a0 (PR #398 already merged, so step 4 was not blocked).

- **AutoPlace range-checks the first-fit candidate too**, not only the fallback: with a tall widget filling the strip, the first free row can itself lie past
  `MaxCoordinate`. Candidates ascend in y, so the first fit being out of range means all later ones are.
- **Share viewer needed a `#sizer` wrapper** (`shared/canvas.html`). The plan assumed a scaled world would give a scaled scroll extent; measured, `scrollWidth`
  stayed at the unscaled width, so a box of the scaled size defines the extent and clips the world.
- **Refusal text** also tells an agent that passed no x/y that auto-placement has no free room (critic finding).
- Extra tests beyond the AC table: `Move_AllowsNegativeAndWideCoordinates`, `AddWidget_ExplicitNegativePosition_IsStored`, an `IsWithinLimits` theory and
  the owner-page and viewer source guards.
- Full-suite run: 9 failures, none in canvas code. `LiveCopilot_*` fail with a `MissingMethodException` from the Copilot
  SDK package (pre-existing), `MailWatchGrainTests` pass alone (parallel-run flake).
