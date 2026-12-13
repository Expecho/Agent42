# Plan — Canvas widget: code and diff

planned-against: main @ 60b6632
Series: `.agentic/specs/canvas-widgets-roadmap.md`. Recipe: `.agentic/specs/canvas-widget-kind-recipe.md` (**applies in full**).
Dependencies: none. Shared hot-spots with the other kind plans: see the roadmap.

## Overview

A **code** widget shows a source snippet with syntax highlighting, or a unified diff with added/removed lines coloured, so an agent
can say "here is what I changed". Markdown code fences exist but render no diffs, share one cap with prose, and let the language
tag steer other renderers (see the trap below).

## Decisions

- **K1 Content** is JSON: `{"language": "csharp", "code": "...", "filename": "Program.cs"}`; `language: "diff"` means a unified
  diff, `language: "text"` means no highlighting. `code` and `language` are both required. `code` is up to the global 64 KB and
  **2000 lines** (counted after normalising `\r\n` to `\n`; a trailing newline does not add a line); `filename` optional, up to
  200 chars, shown as a caption only. `language` must pass `ArtifactLimits.IsValidLanguage` (`ArtifactLimits.cs:41-45`, regex
  `^[a-z0-9+#-]{1,20}$`: a **shape** check, not an allowlist; reuse it, do not write a second regex) **and must not be `mermaid`
  or `chart`** (see trap).
- **K2 Trap (important):** `Agent42Rich.enhance(root)` turns `pre > code.language-mermaid` into a diagram and `language-chart` into a
  Chart.js chart. If the code widget fed the language straight into that pipeline, a "code" widget could render a diagram or chart
  from agent text, bypassing the diagram/chart limits and kinds. So the validator refuses those two languages, **and** the renderer
  never passes them through (defence in depth). Highlighting goes through `Agent42Rich.enhance`, which uses `hljs.highlight` for a language highlight.js knows and **falls back
  to `hljs.highlightAuto` for an unknown name, bounded at `MAX_AUTODETECT_SOURCE` = 5000 chars** (`richtext.js:26`, `:215-219`). That
  is bounded and not unsafe, but it is not an allowlist: to avoid autodetection on agent text the renderer **passes only names for
  which `hljs.getLanguage(name)` is truthy and renders anything else as plain text** (`language-plaintext`).
- **K3 Diff rendering** is our own, not highlight.js: split lines, classify by first character (`+`, `-`, ` `, `@@`), one
  `<span class=...>` per line built with `h()` and `textContent`. File headers (`diff `, `---`, `+++`, `index `) are recognised **only
  before the first `@@`**: after it, a removed line whose text starts with `--` (a SQL or Lua comment) is `---...` and must stay a
  removed line. Line numbers optional (CSS counter).
- **K4 Chat-pushable: yes** (text only), **share view: shown**. Default size 6x6.
- **K5** Highlighted output of highlight.js is HTML: set it via the highlighter's returned `value` into a `<code>` using the same
  mechanism the rich renderer already uses; **confirm in step 1 how `Agent42Rich.enhance` inserts it** and reuse exactly that call,
  so this plan adds **no** new `innerHTML` site (`CanvasPageAssetsTests` pins exactly one). Preferred: build a `pre > code.language-X`
  with `textContent` and let `Agent42Rich.enhance` highlight it (as the markdown renderer does), which keeps the pin green.

## Affected areas

Recipe rows 1-13. Specifics: `CanvasLimits.MaxCodeLines`, `MaxCodeFilenameChars`; the validator refuses the two reserved languages;
renderers in `canvas.js` / `canvas-viewer.js`; `canvas.css` and viewer CSS for diff line classes (theme tokens for add/remove
colours) **and for `.rich-code` plus its copy button** (`enhance` wraps every `pre` in `.rich-code` and appends a copy button, but
that CSS exists only in `shared/viewer.css` and `styles.css`, so the button would be unstyled on both canvas pages; keep the
button, it is free and useful, and style it); `shared/lib/richtext.js` is **not** edited. **`wwwroot/canvas/index.html` must add
`lib/highlight/highlight.min.js` and the two `data-hljs-theme` links** (copy `shared/canvas.html:15-16,45`): the owner page loads
only purify, marked and richtext today, so `hljs` is undefined there and `enhance` silently skips highlighting
(`richtext.js:213`). Keep the purify-before-`canvas.js` order `CanvasPageAssetsTests` checks and update that test for the new tags.

## Steps

1. **Confirm the highlighting path** (already verified at plan time: `enhanceCode`, `richtext.js:340-352`, sets `code.innerHTML` from
   highlight.js output at `richtext.js:220`, an `innerHTML` that lives in `richtext.js`, outside the single-`innerHTML` pins of
   `canvas.js` and `canvas-viewer.js`, so this plan adds no pinned site). Re-check it still holds at execution. *Verify:*
   `CanvasPageAssetsTests` and `CanvasShareViewerAssetsTests` stay green after the renderers land.
2. **Kind + validator + limits.** *Verify:* rows: valid code, valid diff, unknown-looking language accepted if the shape check allows,
   `mermaid` refused, `chart` refused, 2001 lines refused, over 64 KB refused, missing code, non-string code.
3. **Tool descriptions + chat allowlist.** Example for code and one for diff; add the 2000-line cap to `LimitsText` so the model
   learns it before a refusal; append `Code` to `AllowedKinds` **after `Diagram`** (and after any sibling kind already merged).
   *Verify:* example test; **a positive `CanvasToolTests` row that pushes a code widget from chat**; golden regenerated and read.
4. **Share decision**: `true`. *Verify:* share test row.
5. **Renderers**: code via a `pre > code.language-X` + `enhance` (language only if `hljs.getLanguage` knows it); diff via the line
   classifier; add the highlight.js tags to `canvas/index.html`. *Verify:* asset tests; e2e **on both pages**: a C# snippet gets
   highlight.js token markup (an `.hljs` class or a token `span`), a diff with an added, a removed, a context line and a removed
   `-- comment` line gets the right classes, a code widget with `<script>alert(1)</script>` shows it as text and no script element
   exists in the widget, an unknown language renders plain, and a `language: "mermaid"` write is refused over MCP.
6. **Docs + ADR amendment.**

## Acceptance criteria → tests

| AC | Test | File |
|----|------|------|
| AC1 Valid code and diff pass; mermaid/chart languages, over-line-cap and over-byte-cap content are refused, not truncated | `CanvasWidgetValidatorTests` | `tests/Agent42.Tests/CanvasWidgetValidatorTests.cs` |
| AC2 HTML in the code is rendered as text, in both pages | e2e | `tests/e2e/canvas.spec.mjs` |
| AC3 The diff renderer classifies add/remove/hunk/context lines | e2e | same |
| AC4 No new `innerHTML` site | asset tests | `CanvasPageAssetsTests`, `CanvasShareViewerAssetsTests` |
| AC5 A chat actually pushes it; description examples exist; share shows it | the new positive `CanvasToolTests` row, example test, `CanvasShareApiTests` | `tests/Agent42.Tests/` |
| AC6 Highlighting really happens on the owner page and the viewer | e2e (token markup assertion) | `tests/e2e/canvas.spec.mjs` |
| AC7 The code kind's chat-pushability is recorded against ADR 0166 P1, which says a chat must not put "code" in front of the owner: the amendment states that P1 meant executable content (html), not a text snippet | ADR amendment reviewed in the MR | `.agentic/decisions/0166-*.md` |

## Quality gates (from `.agentic/quality-gates.yaml`, re-copy at execution)

coverage_new_code_pct_min 80, cognitive_complexity_max 15, method_lines_max 80, method_params_max 11, e2e_failing_tests_max 0,
vulnerable_packages 0; `dotnet build`, `dotnet test`, `dotnet format --verify-no-changes`. Measured values only.

## Out of scope

Side-by-side diffs, collapsing unchanged hunks, editing code on the page, language auto-detection.

## Review

Critic pass 1 (2 high, 1 medium group), **all adopted**: the owner page does not load highlight.js (tags added to `canvas/index.html`, a highlighting e2e on both pages, recipe corrected); K2 contradicted K5 about `highlightAuto` (reworded, renderer passes only `hljs.getLanguage`-known names); `.rich-code` copy-button CSS missing on the canvas pages (styled, "copy button" removed from out-of-scope); diff file headers only before the first `@@`; `language` required, `IsValidLanguage` named, line counting defined; ADR 0166 P1 wording ("code") reconciled (AC7); `LimitsText` updated; a real chat-push test.
