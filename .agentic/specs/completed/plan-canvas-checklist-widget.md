# Plan — Canvas widget: checklist / progress

planned-against: main @ 60b6632
Series: `.agentic/specs/canvas-widgets-roadmap.md`. Recipe: `.agentic/specs/canvas-widget-kind-recipe.md` (**applies in full**).
Dependencies: none. Shared hot-spots with the other kind plans: see the roadmap.

## Overview

A **checklist** widget lets a long-running agent show "what is done, what is running, what is left", and updates in place as it
works. Agents do this with markdown task lists today and rewrite them badly; a structured kind gives clear states, a progress bar and
a consistent look.

## Decisions

- **C1 Content** is JSON: `{"title": "Release 1.4", "items": [{"text": "Run tests", "state": "done", "note": "5361 passed"}, ...], "progress": 0.4}`.
  `items` is required, 1 to 50 entries; `state` is one of `todo`, `doing`, `done`, `failed`; `text` is **required and non-blank**, up to 200
  chars; `note` optional, up to 200; `title` optional, up to 100. `progress` is optional, a number from 0 to 1; **when absent the renderer shows done/total** (computed on the
  client, so the stored content stays exactly what the agent sent).
- **C2** The agent updates by sending the whole list again (replace semantics, like every other kind). A single-item update is
  **not** in this plan (an `update_item` operation would be a second write path; it can follow the log plan's append work if wanted).
- **C3 Rendering:** a list with a state glyph (text characters, with an accessible label), the note in a muted style, `failed`
  highlighted, a `<progress>`-style bar made from two elements whose width is set via `element.style.width` from the number.
  `textContent` only. The state maps to a CSS class **through a fixed allowlist** (as the status renderer does with
  `["ok","warn",...].includes`), an unknown state renders as `todo`; the renderer **re-checks that `progress` is finite and in 0..1**
  before using it as a width (the validator guarantees it at write time, but a history restore or an old row is a second path).
- **C4 Chat-pushable: yes**, **share view: shown** (inert). Default size 4x5.

## Affected areas

Recipe rows 1-13. Specifics: `CanvasLimits` gains `MaxChecklistItems`, `MaxChecklistTextChars`, `MaxChecklistNoteChars`; two
renderers; CSS tokens only (state colours from `themes.css` tokens: success, danger, accent, muted; read the file for the names).

## Context & constraints

- The 64 KB global content cap bounds worst case (50 items x ~420 chars is ~21 KB); no per-kind byte cap needed.
- A progress value outside 0..1, `NaN` or a non-number is refused (not clamped, a clamp hides an agent bug).

## Steps

1. **Kind + validator + limits** (recipe 1-3). *Verify:* `CanvasWidgetValidatorTests` rows: minimal valid, with note and progress,
   zero items, 51 items, unknown state, blank `text`, progress 1.2, progress as string, `progress` of `1e999`, overlong text.
2. **Tool descriptions + chat allowlist** (recipe 4, 5, 12): append `Checklist` to `AllowedKinds` **after `Diagram`** (and after any
   sibling kind already merged). *Verify:* example test; **a new positive `CanvasToolTests` row that pushes a checklist from chat**;
   regenerated golden read.
3. **Share decision** (recipe 6): `true`. *Verify:* `CanvasShareApiTests` row.
4. **Renderers** (recipe 7-9), parallelizable. *Verify:* asset tests.
5. **E2E:** seed, assert counts per state class, the computed `2/5` text when `progress` is absent, and the explicit value when set; update via MCP and
   assert the live change.
6. **Docs + ADR amendment** (recipe 13).

## Acceptance criteria → tests

| AC | Test | File |
|----|------|------|
| AC1 Validation accepts the four states and refuses every malformed shape without truncating | `CanvasWidgetValidatorTests` | `tests/Agent42.Tests/CanvasWidgetValidatorTests.cs` |
| AC2 A chat actually pushes it; the description has an example | the new positive `CanvasToolTests` row, example test | `tests/Agent42.Tests/` |
| AC3 Share view shows it | `CanvasShareApiTests` | same |
| AC4 Renderers show states and progress (explicit and computed) with no `innerHTML` | e2e + asset tests | `tests/e2e/canvas.spec.mjs`, asset tests |
| AC5 A history restore of a checklist works like any content kind | one `CanvasHistoryTests` row | `tests/Agent42.Tests/CanvasHistoryTests.cs` |

## Quality gates (from `.agentic/quality-gates.yaml`, re-copy at execution)

coverage_new_code_pct_min 80, cognitive_complexity_max 15, method_lines_max 80, method_params_max 11, e2e_failing_tests_max 0,
vulnerable_packages 0; `dotnet build`, `dotnet test`, `dotnet format --verify-no-changes`. Measured values only.

## Out of scope

Checking items from the page (that is the input-back plan), nested items, due dates, per-item update operation.

## Review

Critic pass 1, **all adopted**: `text` required and non-blank, a fixed state-to-class allowlist in the renderer, a renderer-side re-check of `progress`, a positive chat-push test, `AllowedKinds` ordering.
