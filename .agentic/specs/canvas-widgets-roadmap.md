# Canvas widgets roadmap — independent plans

Written 2026-12-13 against `main @ 60b6632` (the canvas series, ADR 0166, is fully merged; see `canvas-roadmap.md`).

**Status: this series is COMPLETE** (all seven plans, 0 to 6, are merged; the plans are under `completed/`). Only live checks that need a real external service stay manual: AC8/AC10 of the map plan with a real Google key, and the post-deploy checks of the canvas series.

Unlike the first canvas series, **these plans are independent**: any one can be executed without the others, in any order, each on
its own branch off an up-to-date `main`, each in a fresh session. The shared knowledge about adding a widget kind is in
`canvas-widget-kind-recipe.md` (every kind plan references it instead of repeating it).

| # | Plan | Size | Depends on | Notes |
|---|------|------|------------|-------|
| 0 | [`plan-canvas-share-allowlist.md`](completed/plan-canvas-share-allowlist.md) (done) | tiny | nothing | Flips the share-view kind filter to default-deny and adds a guard test. **Recommended first:** today a new kind is visible on a public link unless someone remembers an arm. |
| 1 | [`plan-canvas-metric-widget.md`](completed/plan-canvas-metric-widget.md) (done) | small | nothing | Kind `metric`: number, unit, delta, sparkline. |
| 2 | [`plan-canvas-checklist-widget.md`](completed/plan-canvas-checklist-widget.md) (done) | small | nothing | Kind `checklist`: todo/doing/done/failed, progress bar. |
| 3 | [`completed/plan-canvas-log-widget.md`](completed/plan-canvas-log-widget.md) (done) | medium | nothing | Kind `log` **and** an append operation (new MCP tool `canvas_append_widget`, chat `append`, owner API); log keeps no history (and must orphan the superseded blob). Two MRs. Touches the update path. |
| 4 | [`plan-canvas-code-widget.md`](completed/plan-canvas-code-widget.md) (done) | small | nothing | Kind `code`: highlighted code or unified diff; must keep `mermaid`/`chart` languages out of the rich renderer. |
| 5 | [`completed/plan-canvas-map-widget.md`](completed/plan-canvas-map-widget.md) (done; AC8/AC10 live Google check still manual) | large | nothing (0 recommended) | Kind `map` through a server-side Google Static Maps render with the user's own key; new key store, new egress, own ADR, not chat-pushable. Two MRs (key store, then kind + render). |
| 6 | [`completed/plan-canvas-question-widget.md`](completed/plan-canvas-question-widget.md) (done; ADR 0168) | large | nothing (0 recommended) | Kind `question` + `canvas_get_answer`: the owner answers on `/canvas/`, the agent reads it. New persisted fields, new event, `frame-ancestors` on `/canvas/`, own ADR. Two MRs (answering, then the agent read with waiters). |

## Suggested order

`0` first (it removes the only way a kind can leak by omission), then the small data kinds in any order (`1`, `2`, `4`), then `3`
(it changes the update path), then `5` and `6` (each needs a short design check-in because of egress and the two-way channel). If
only one is wanted next: `3` (log) or `6` (question) deliver the most; `1`/`2` are the cheapest wins.

## Conflict hot-spots (textual merge conflicts, not design conflicts)

Plans are independent in design but every kind plan edits the same lines. **Run them one at a time and rebase on `main` before
starting**; if two run in parallel, expect trivial conflicts in:

| File / place | Touched by |
|--------------|-----------|
| `CanvasWidgetKind.cs` enum and `DefaultSize` | 1, 2, 3, 4, 5, 6 |
| `CanvasWidgetValidator.cs` `Validators` dictionary | 1, 2, 3, 4, 5, 6 |
| `CanvasLimits.cs` (new constants, append at the end of the file region) | 1, 2, 3, 4, 5, 6 |
| `CanvasToolDescriptions.cs` `KindExamples`, the two literal kind lists, `LimitsText` | 1, 2, 3, 4, 5 (6 adds a tool const) |
| `CanvasToolLimits.AllowedKinds` (append after `Diagram`, a test depends on the order) | 1, 2, 3, 4 (not 5, 6) |
| the `kind` `[Description]` literals in `CanvasMcpTools.cs` (~`:81`) and `CanvasTools.cs` (~`:59`) | 1, 2, 3, 4 (the MCP literal also 5, 6) |
| hand-listed test rows: `CanvasWidgetValidatorTests` (`ValidContent`/`InvalidContent`), `CanvasToolTests`, `CanvasShareApiTests` | 1-6 |
| `AgentApi.CanvasSharing.cs` `IsShownToViewer` | 0 (rewrites it), then every kind plan adds one explicit arm; 5 and 6 are non-default |
| `canvas.js` `RENDERERS`, `canvas-viewer.js` `RENDERERS`, both CSS files | 1-6 |
| `ToolSchemas.golden.txt` (chat tool descriptions) | 1, 2, 3, 4 (regenerate, never hand-merge) |
| `AgentApiRouteTable.golden.txt` | 3, 5, 6 (regenerate, keep CRLF) |
| `CanvasService.cs` write-budget wiring (`:286-306`), `CanvasLimits` budget constants | 3 (a separate append budget), 5 (map render budgets live in their own service) |
| `/canvas/` static response headers (`frame-ancestors`) and `canvas/index.html` | 4 (highlight.js tags), 5 (Maps drawer), 6 (header) |
| `CanvasMcpTools.cs`, `McpSurfaceScope.cs` (`CanvasTools` name set), the exact tool-name array in `CanvasMcpServerTests`, `CanvasToolDescriptions` tool-name constants | 3 (new tool `canvas_append_widget`; `canvas_update_widget` is at the 11-parameter S107 limit and must not grow), 6 (new tool `canvas_get_answer`) |
| `ICanvasWriter.cs`, `CanvasWriterAdapter.cs`, `CanvasTools.cs` (update path) | 3 only |
| `canvas/index.html` script tags (highlight.js) | 4 only |
| `CanvasGrain.cs` / `CanvasRevisions.cs` / `CanvasWidgetKinds.KeepsHistory` and its **orphan-the-superseded-blob rule** | 3 introduces both; 6 reuses them (if 6 runs first it adds the predicate **and** the orphan fix: skipping the revision snapshot without orphaning the old blob leaks one blob per write) |
| `CanvasGrainModels.cs` `CanvasWidgetRecord` | 6 only (trailing `[Id(16..19)]`) |
| `docs/features/canvas.md`, ADR 0166 amendments | every plan appends: expect conflicts at the end of the same file |
| `tests/e2e/canvas.spec.mjs` (CRLF) | every plan appends |

## Cross-cutting rules these plans share

- Content from agents is untrusted: validate on write, refuse over-cap (the log append window is the one documented exception),
  render with `textContent`, never add an `innerHTML` site (the asset tests pin exactly one per page).
- A kind that loads third-party content or runs code is never shown on a share link by default and is not chat-pushable.
- Repo is CRLF; the protect-main hook text-matches the word "push" in any command.
- Quality gates come from `.agentic/quality-gates.yaml` at execution; report only measured numbers; the full-suite failures to expect
  today are the three `LiveCopilotTests` (Copilot SDK `MissingMethodException`, unrelated).
- Manual post-deploy checks stay manual (M1, M2 of the canvas series, plus AC8 of the map plan with a real Google key).
