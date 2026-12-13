# Plan — Canvas widget: metric tile

planned-against: main @ 60b6632
Series: `.agentic/specs/canvas-widgets-roadmap.md`. Recipe: `.agentic/specs/canvas-widget-kind-recipe.md` (**applies in full**; this plan
lists only what is specific). Dependencies: none (the recipe's visibility arm is added here if `plan-canvas-share-allowlist.md`
has not been merged yet). Shared hot-spots with the other kind plans: see the roadmap.

## Overview

A **metric** widget shows one headline number with a label, an optional unit, an optional change indicator and an optional
sparkline: build duration, failing tests, spend today. Today agents put numbers into markdown or a table, which loses the
at-a-glance read. Pure data, no code, no third-party loads.

## Decisions

- **M1 Content** is JSON: `{"label": "Tests failing", "value": 3, "unit": "tests", "delta": -2, "good": "down", "trend": [9,7,5,3]}`.
  `label` and `value` are required. Limits (constants in `CanvasLimits`): `label` 100 chars; `value` a number or a string up to 40
  chars (so `"1.2 GB"` and `"n/a"` work); `unit` 16; `delta` a number or a string up to 40 chars; `good` is `"up"` or `"down"` (which
  direction is good, to colour a **numeric** `delta`; default `"up"`); `trend` up to 60 numbers. Numbers must be finite doubles: use
  `TryGetDouble` and refuse `1e999` (it parses in `JsonDocument` but is not finite), and cap the raw text of a number at 32 chars so a
  60 KB digit run is not "valid". Unknown properties are **ignored**, like `status` and `table` (`ValidateStatus`/`ValidateTable`).
  Anything else is refused, never truncated.
- **M2 Rendering is data-driven only**: big value + unit, a delta line, and a sparkline drawn as an SVG `<polyline>` built with
  `createElementNS` and numeric attributes. **No `innerHTML`.** A **numeric** `delta` gets an arrow glyph and a direction class
  (good, bad, flat, from its sign and `good`); a **string** `delta` is shown verbatim with a neutral class (we do not parse "+5%").
  Sparkline guards in the renderer (defence in depth: the validator already guarantees finite numbers, but a history restore or an
  old row is a second path): a constant series (range 0) draws a flat mid-line instead of dividing by zero, a non-finite range
  (`[-1e308, 1e308]` overflows) skips the sparkline, fewer than 2 points draws none.
- **M3 Chat-pushable: yes** (inert). **Share view: shown** (inert). Default size 3x2.
- **M4** Number formatting is the page's `Intl.NumberFormat` for numeric `value`/`delta`; strings render verbatim via `textContent`.

## Affected areas

Recipe rows 1-13. Specifics: `CanvasLimits` gains `MaxMetricLabelChars`, `MaxMetricValueChars`, `MaxMetricUnitChars`,
`MaxMetricTrendPoints`; renderer in `canvas.js` and `canvas-viewer.js` (each is self-contained, write it twice, keep them
identical in behaviour); CSS tokens only.

## Context & constraints

- A sparkline is the only element that is not text. Build its points from validated numbers only and clamp to a fixed viewBox in
  the renderer; a non-finite number cannot reach the renderer because the validator refuses it (also guard in the renderer).
- Numbers arrive as JSON numbers; reject `NaN`/`Infinity` (JSON cannot carry them, but a string `"NaN"` in `value` is just a string).

## Steps

1. **Kind + validator + limits** (recipe 1-3). *Verify:* `dotnet test --filter CanvasWidgetValidatorTests` with new rows: valid
   minimal, valid full, missing label, label of 101 chars, value/delta string of 41 chars, `1e999`, a 33-char numeric literal, trend of
   61 points, non-numeric trend entry, bad `good`, extra unknown property (ignored).
2. **Tool descriptions + chat allowlist** (recipe 4-5, 12): append `Metric` to `AllowedKinds` **after `Diagram`**. *Verify:* example
   test; **a new positive `CanvasToolTests` row that pushes a metric from chat and asserts the result**; regenerate and read
   `ToolSchemas.golden.txt` (`AGENT42_UPDATE_TOOL_GOLDEN=1`).
3. **Share decision** (recipe 6): `true`. *Verify:* `CanvasShareApiTests` row.
4. **Renderers** (recipe 7-9). Parallelizable: owner page and viewer. *Verify:* `CanvasPageAssetsTests`,
   `CanvasShareViewerAssetsTests` (single-`innerHTML` pins stay green).
5. **E2E**: seed a metric through the MCP endpoint, assert value text, the delta class, a string delta rendering neutral, that the
   sparkline has a polyline with the expected point count, and that a constant trend renders a flat line, in the owner page and in
   a fresh-context share viewer.
6. **Docs + ADR amendment** (recipe 13).

## Acceptance criteria → tests

| AC | Test | File |
|----|------|------|
| AC1 Valid content passes, every invalid shape is refused with a clear message, nothing truncated | `CanvasWidgetValidatorTests` rows | `tests/Agent42.Tests/CanvasWidgetValidatorTests.cs` |
| AC2 The description carries an example and a chat **actually pushes** the kind | `Tool_Descriptions_Carry_An_Example_For_Every_Kind`, the new positive `CanvasToolTests` row | `tests/Agent42.Tests/` |
| AC3 A share link shows it with the switch off | `CanvasShareApiTests` | same |
| AC4 Owner page and viewer render value, delta direction and sparkline without `innerHTML` | e2e + asset tests | `tests/e2e/canvas.spec.mjs`, `CanvasPageAssetsTests` |
| AC5 A stored `metric` widget round-trips through the grain, and an unparseable stored kind still falls back to `Text` | one `CanvasGrainTests` row | `tests/Agent42.Tests/CanvasGrainTests.cs` |

## Quality gates (from `.agentic/quality-gates.yaml`, re-copy at execution)

coverage_new_code_pct_min 80, cognitive_complexity_max 15, method_lines_max 80, method_params_max 11, e2e_failing_tests_max 0,
vulnerable_packages 0; `dotnet build`, `dotnet test`, `dotnet format --verify-no-changes`. Measured values only.

## Out of scope

Bar/area charts (the `chart` kind exists), thresholds and alerting, auto-refresh from a URL, multi-metric tiles.

## Review

Critic pass 1 (6 medium findings on this plan), **all adopted**: explicit caps for `label` and string `delta`, finite-number handling (`1e999`, raw-text length), string-delta rendering rule, sparkline guards (constant series, overflowing range), a real chat-push test and `AllowedKinds` ordering, and a stored-kind round-trip test instead of "existing tests stay green".
