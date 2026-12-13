# Recipe — adding a new canvas widget kind

Shared by `completed/plan-canvas-metric-widget.md`, `completed/plan-canvas-checklist-widget.md`, `completed/plan-canvas-log-widget.md`,
`completed/plan-canvas-code-widget.md` (and the kind-shaped part of `completed/plan-canvas-map-widget.md` and `completed/plan-canvas-question-widget.md`). Written against `main @ 60b6632`;
every path below was verified in the tree on 2026-12-13. A plan that uses this recipe lists only what is **specific** to its kind
and says "recipe applies"; do not copy this table into a plan (it becomes a drift source, hard rule 2).

Kinds are stored **by wire name** (`CanvasWidgetRecord.Kind` is a string, `CanvasGrainModels.cs:16-18`), so adding a kind needs
**no migration**; old rows read fine. Never rename or remove an existing member. A stored kind that no longer parses falls back to
`Text` (`CanvasService.Widgets.cs` ~`:324`, `CanvasService.History.cs` ~`:128`).

## Files a new kind touches

| # | File | What | Enforced by |
|---|------|------|-------------|
| 1 | `src/Agent42.Agents/Canvas/CanvasWidgetKind.cs` | new enum member (wire name = lowercase member name); a `DefaultSize` arm (the `_ => (4,4)` fallback compiles without one, add it anyway). `All`, `NameList` and `TryParse` are derived. | compile / `CanvasLayoutTests` |
| 2 | `src/Agent42.Agents/Canvas/CanvasWidgetValidator.cs` (the `Validators` dictionary near the top) | one entry `[CanvasWidgetKind.X] = ValidateX`, a small `private static CanvasValidation ValidateX(string content)` using the shared helpers (`ValidateText`, `TryParseJson` depth-capped, `StringProp`, `IsScalar`, `IsAllowedUrl`). S3776 15 / S138 80 are **build errors**: keep it a table of small functions. A missing entry is a **runtime** refusal, not a compile error. | `Every_Kind_Has_A_Validator` |
| 3 | `src/Agent42.Agents/Canvas/CanvasLimits.cs` | new caps (each with a rationale comment, the ADR cites it). The global 64 KB `MaxContentBytes` guard in `Validate()` applies to every kind. | validator tests |
| 4 | `src/Agent42.Agents/Canvas/CanvasToolDescriptions.cs` | an entry in `KindExamples` (for a kind the chat may push; a kind the chat may NOT push, such as map or question, puts its example in `CanvasAddWidget` instead; `name: example (rule text)`, the description is the schema the model reads, rule 11); **hand-edit the two literal kind lists** (`CanvasAddWidget` and `ChatPush`); and the `[Description]` literals on `CanvasMcpTools.cs` (`kind` parameter of `canvas_add_widget`, ~`:81`) and `CanvasTools.cs` (`kind` parameter of `canvas_push`, ~`:59`) when chat-pushable. | `Tool_Descriptions_Carry_An_Example_For_Every_Kind` (enum-driven), `CanvasToolTests` |
| 5 | `src/Agent42.Agents/Canvas/CanvasToolLimits.cs` `AllowedKinds` | add the kind **only if a chat may push it** (P1 of plan 2: a chat that read untrusted content must not push code or third-party loads). **Append new members after `Diagram`**: `CanvasToolTests.Push_RefusesHtmlAndImage` (~`:133`) asserts the substring `"markdown, text, status, url, table, chart, diagram"` in the refusal text. Every chat-pushable kind needs a **positive** push test (there is none today over `AllowedKinds`: add a `CanvasToolTests` row that pushes the new kind and asserts the result); a non-chat kind goes into the `InlineData` refusal rows instead. | `CanvasToolTests` |
| 6 | `src/Agent42.Backend/Canvas/AgentApi.CanvasSharing.cs` `IsShownToViewer` | **Decide visibility to share viewers explicitly.** The filter is `AgentApi.IsShown` and is default-**deny** (merged via `completed/plan-canvas-share-allowlist.md`): a new kind is hidden on a public share link until you add an arm (`true` for inert data kinds, behind `includeHtmlAndImages` for anything that runs code or loads third-party content) and a row in `Every_Kind_Has_An_Explicit_Share_Decision`. `AgentApi.CanvasShareLive.cs` `ShapeWidget` reuses the same function (no edit). | share API/SSE tests |
| 7 | `src/Agent42.Backend/wwwroot/canvas/canvas.js` `RENDERERS` (~`:638`) | a renderer `kind(body, text, rec)`. **Never `innerHTML`** with agent content: `CanvasPageAssetsTests` pins exactly one `innerHTML =` (the DOMPurify markdown). Build with the `h()` helper and `textContent`. A missing entry falls back to `renderUnknown`. | `CanvasPageAssetsTests`, e2e |
| 8 | `src/Agent42.Backend/wwwroot/shared/canvas-viewer.js` `RENDERERS` (~`:356`) | the same renderer for the public viewer (a self-contained classic script, it shares no code with `canvas.js`). Same single-`innerHTML` pin (`CanvasShareViewerAssetsTests`). | viewer asset tests, e2e |
| 9 | `wwwroot/canvas/canvas.css`, `wwwroot/shared/canvas-viewer.css` | classes only if needed; colours from theme tokens (`themes.css`), never literals. No kind-keyed selector exists (the kind is `data-kind` on the widget element). | `ThemePaletteTests` |
| 10 | `src/Agent42.Backend/wwwroot/shared/lib/richtext.js` | reuse, do not edit unless the plan says so: `Agent42Rich.enhance(root)` turns `pre > code.language-X` into mermaid / chart / highlight.js output (it also wraps each `pre` in `.rich-code` with a copy button, whose CSS lives only in `shared/viewer.css` and `styles.css`, not in the two canvas CSS files). **Only mermaid, Chart.js and KaTeX lazy-load; highlight.js is a page-loaded script**: `shared/canvas.html` loads `lib/highlight/highlight.min.js` and the two `data-hljs-theme` links, but `canvas/index.html` loads only purify, marked and richtext, so on the owner page `hljs` is undefined and `enhance` silently skips highlighting (`richtext.js:213`). A kind that needs highlighting must add those tags to `canvas/index.html` (keep the purify-before-`canvas.js` order that `CanvasPageAssetsTests` checks). | `CanvasPageAssetsTests` |
| 11 | tests | hand-listed rows in `CanvasWidgetValidatorTests` (`ValidContent`, `InvalidContent`, over-cap), the positive/negative chat rows in `CanvasToolTests` (row 5), `CanvasShareApiTests` / `CanvasShareSseTests` for the share decision, a Playwright case in `tests/e2e/canvas.spec.mjs` (CRLF file; the existing spec seeds through the MCP endpoint). | CI |
| 12 | `tests/Agent42.Tests/ToolSchemas.golden.txt` | **changes** when `KindExamples`, `ChatPush` or `LimitsText` change (it contains the chat tool descriptions, lines 3-5; the MCP descriptions are not golden-pinned). Regenerate with `AGENT42_UPDATE_TOOL_GOLDEN=1`, read the diff, keep CRLF. | `ToolCatalogSnapshotTests` |
| 13 | docs | `docs/features/canvas.md` (the kind list, ~`:43`, the chat list ~`:31`, the limits line ~`:47`); an `Amendment` section appended to `.agentic/decisions/0166-*.md` (never edit decided text; its `:187-189` chat-allowlist sentence is history); `CLAUDE.md` Canvas feature-map row only if the plan adds a surface. | doc-path check |

## Not needed (verified absent)

No JS default-size table (the server sends x/y/w/h), no kind-keyed CSS, no `sw.js` change and no `CACHE` bump (`/canvas` and
`/shared` are outside SHELL and bypassed), no Cosmos/serializer change for a pure content kind, no `AgentApiRouteTable` change
unless the plan adds a route.

## House rules every kind plan inherits

- Repo is CRLF: use Edit/Write or a node script, never `sed -i`; convert new files to CRLF.
- Quality gates are read from `.agentic/quality-gates.yaml` at execution (coverage_new_code_pct_min via
  `check-new-code-coverage.mjs`, S3776 15, S138 80, S107 11, e2e 0 failures, vulnerable packages 0); report only measured values.
- Content is **untrusted agent input**: validate on write, render with `textContent`, never truncate (refuse over-cap).
- Run `dotnet build`, `dotnet format --verify-no-changes`, `node .agentic/scripts/check-doc-paths.mjs`, the filtered
  `Canvas|ToolCatalog|Assets|QualityGate` tests and `cd tests/e2e && E2E_PROJECT=devhost npx playwright test canvas`.
- Branch `feature/canvas-<kind>`; the hook text-matches the word "push" in a command, so avoid it in a branch name.
- ADR number: amend 0166 with a dated section (no new ADR) unless the plan says otherwise.
