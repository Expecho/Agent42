# Plan: canvas owner page looks and feels like chat and fleet

planned-against: main @ 880eadd

## Overview

`/canvas/` (the owner page, ADR 0166) is the odd one out: one wrapping top bar with ~14 controls and a `<select>` for
canvases, mono type everywhere, square-ish buttons. Chat (`/`) and `/fleet/` share a different shell: a 264px left sidebar
(brand mark, `+ New`, searchable list, icon-button footer), a serif page title, rounded cards, a `...` overflow menu and a
hamburger + flyout sidebar on phones. Goal: give the canvas that same frame. Only the chrome changes; the pan/zoom world,
the widget renderers, the panels (agents, share, maps, history), the dialog and every API call stay as they are.

## Affected areas (verified against the tree)

- `src/Agent42.Backend/wwwroot/canvas/index.html` — replace the `#bar` header with sidebar + page header + mobile bar.
- `src/Agent42.Backend/wwwroot/canvas/canvas.css` — drop the top-bar rules, add page header, widget restyle.
- `src/Agent42.Backend/wwwroot/canvas/canvas.js` — `renderPicker` (~l.180) becomes a sidebar list renderer; wiring block
  at the end (~l.1477+) gains search, rename-by-title, menu and nav toggle. One classic script, no modules.
- `src/Agent42.Backend/wwwroot/fleet/fleet.css` and `fleet/index.html` — the sidebar/brand/button/mobile-drawer rules move
  out into the shared file; fleet keeps only what is fleet-specific (task rows, threads, composer, tabs).
- NEW `src/Agent42.Backend/wwwroot/shared/shell.css` — the extracted shell rules (see Step 1).
- `tests/Agent42.Tests/CanvasPageAssetsTests.cs`, `FleetPageAssetsTests.cs`, `PwaAssetsTests.cs` — pins on the markup/CSS;
  `ProjectLayoutTests.cs` (~l.419, `ServiceWorkerShell_ListsExactlyTheModuleDirectory`) is the pin that keeps `shell.css` out of `SHELL`.
- `tests/e2e/canvas.spec.mjs` — **runs in CI** (`.github/workflows/pr-checks.yml:133`, `playwright test devhost canvas`). It drives
  `#retentionSelect` (l.149-161), `#deleteBtn` (l.165) and `getByRole("button", {name:"+ New"}).first()` (l.145). See Step 5.
- `docs/features/canvas.md` — describes the page; fix any top-bar wording (Step 6).
- `.agentic/decisions/0166-canvas-boards-written-by-external-agents-over-mcp.md` — an amendment (Step 6).

NOT touched: `wwwroot/shared/canvas.html`, `shared/canvas-viewer.*` (the public share viewer is out of scope),
`wwwroot/js/*` and `sw.js` (see constraints).

## Context & constraints

- **Keep the ids canvas.js binds to.** `newBtn`, `renameBtn`, `deleteBtn`, `shareBtn`, `mapsBtn`, `agentsBtn`, `retentionSelect`,
  `retentionNote`, `usage`, `conn`, `zoomIn/zoomOut/zoomLevel`, `viewport`, `bg`, `world`, `empty`, `emptyText`, `emptyNew`,
  the four panels, `dlg*`, `toast`, `signInBanner`. They may move in the DOM but must still exist exactly once; the one
  that goes away is `canvasSelect` (replaced by the sidebar list). Evidence: `canvas.js` `$("#...")` calls, l.58-1495.
- **Keep `#renameBtn` and `#deleteBtn` as ids** (they become items in the `...` menu; `canvas.js` l.185/1480 bind them); the
  `#canvasTitle` button just calls the same `renameCanvas`.
- **Escape order** (the keydown handler, ~l.1491): bail if `#dlg` is open; then close, in this order: overflow menu, mobile nav,
  history, maps, drawer, share. A `<details>` does not close on outside click or Escape by itself: wire both (click outside
  closes it; Escape sets `open = false`).
- **Tokens belong to `shell.css`.** `fleet.css:8-25` and `canvas.css:7-19` each define the aliases (`--panel`, `--panel-2`, `--line-2`,
  `--text`, `--muted`, `--faint`, `--accent`, `--ok`, `--bad`) and `--radius`; only fleet defines `--serif`, and canvas's `--mono`
  is its own copy. Move all of them into `shell.css` `:root` and delete both page copies, otherwise the serif title and list
  silently fall back to mono. The Newsreader font link is already in `canvas/index.html`.
- **No service-worker cache bump needed.** `/canvas` is deliberately skipped by the SW (`sw.js` l.112, an offline `/canvas/`
  must fail visibly), and `SHELL` lists only `/js/*` + `/shared/themes.css`. Do NOT add `shell.css` to `SHELL`:
  `ServiceWorkerShell_ListsExactlyTheModuleDirectory` / `ServiceWorker_LeavesFleetOutOfTheShell` pin this. Cross-cutting rule 3
  (bump `CACHE`) only applies to `wwwroot/js/`.
- **`/shared/*` is the Easy-Auth-excluded public path** (gotchas, "excludedPaths"; ADR 0035). `shared/shell.css` is pure CSS
  with no data, so serving it there is harmless and needs no Bicep change; `themes.css` already lives there and both pages
  load it. Do not put anything with data in it.
- **Owner page security headers stay.** `/canvas/` and `/canvas/canvas.js` carry `frame-ancestors 'self'` (ADR 0168,
  `OnlyTheOwnerCanvasPage_CarriesFrameAncestorsSelf`). Do not move `canvas.js` or `index.html`. The `referrer` meta stays
  `same-origin`, sanitizer still loads before `canvas.js`, exactly one `.innerHTML =` in `canvas.js`, no `alert/confirm/prompt`.
  Everything new that shows a canvas title (sidebar list, page title) is set with `textContent` only.
- **Source-text tests are the only guard** for these standalone pages (gotchas ~l.2405: `wwwroot/canvas|fleet|shared` are
  invisible to `GetAppScriptAsync()`/orphan checks). Test through the fixture `Client`; never `GetAppScriptAsync()`.
- **Fleet must not regress.** Moving rules out of `fleet.css` is the riskiest part: move them verbatim, keep selector names
  (including the misnamed `.fleet__mark`; renaming buys nothing), keep link order `themes.css` -> `shell.css` -> page css.
- **Decisions made with the user:** scope is the owner page only; the public share viewer is out; sidebar shell + slim header +
  mobile drawer + widget restyle + shared CSS extraction are all in. Alternative rejected: keep the top bar and only re-skin
  it (does not give the chat/fleet feel the user asked for).
- Palette/theme: nothing hard-codes a colour; use the tokens from `shared/themes.css` (ADR 0129). Both light/dark and the ten
  palettes must keep working.

## Steps

1. **Extract `shared/shell.css`** (fleet only, no canvas change yet). Move from `fleet/fleet.css`: the token alias
   `:root` blocks plus `--serif`/`--mono`/`--radius`, the base resets (`* {box-sizing}`, `[hidden]`, `html, body`, the `body` column
   flex, `button/select` font), the `main` grid (264px | 1fr; `main.with-panel` stays in fleet), `#center`, the `.conn` dots and
   `.banner`, the `.btn` family, `#sidebar`/`.sb-*` (incl. `.sb-new/.sb-scroll/.sb-label/.sb-empty/.sb-search/.sb-tasks`) and
   `.fleet__mark`, `.sb-foot`/`.sb-btn`, the `.page-actions` position rule, `.more-menu`/`.more-pop`/`.menu-item`,
   `#mobileBar`/`.mobile-title`, and the `@media (max-width: 760px)` flyout rules (`main` collapse, `#sidebar`, `#navBackdrop`,
   `body.nav-open`). Link it from `fleet/index.html` after `themes.css`. Fleet-specific rows (`.task-item`, `.thread*`),
   composer, tabs and `main.with-panel` stay in `fleet.css`; canvas row and title rules go in `canvas.css`.
   Verify: `dotnet test Agent42.slnx --filter FullyQualifiedName~FleetPageAssetsTests` and a DevHost look at `/fleet/` desktop
   + narrow (identical to before).
2. **Canvas markup** (`canvas/index.html`): `<main>` = `#sidebar` (brand "AGENT 42 / canvas" + `#conn`, `#newBtn` as
   `+ New canvas`, search input, `#canvasList`, footer icon row: Back to chat link, `#agentsBtn`, `#mapsBtn`) | `#center`
   (page header + `#viewport`). Page header: serif `#canvasTitle` (button, click to rename, replaces `#renameBtn`'s trigger),
   zoom group, `#shareBtn`, a `<details class="more-menu">` holding Rename, Delete, the `#retentionSelect` row, `#retentionNote`
   and `#usage`. Add `#mobileBar` + `#navBackdrop` + `#menuBtn`. Keep the four panels, `#dlg`, `#toast` unchanged. Add the
   `shell.css` link before `canvas.css`. Verify: page serves, ids from the constraints list each appear once.
3. **Canvas script** (`canvas/canvas.js`): replace the `<select>` logic in `renderPicker` with `renderCanvasList()` (rows set
   via `h()`/`textContent`, selected row highlighted, filter by the search box, empty state keeps `#empty`); update
   `document.title`, `#canvasTitle`, and the disabled states that `renderPicker` set on rename/share/delete. Wire: row click ->
   `openCanvas`, title click -> `renameCanvas`, menu items, `#menuBtn`/`#navBackdrop` nav toggle (close the nav on row pick),
   Escape ranking, close the menu on outside click. Keep each function under the repo's JS complexity habits (no S3776 for JS,
   but keep functions small). Verify: DevHost manual pass (create, switch, rename, delete, retention, share, maps, agents,
   zoom) plus the source-text tests in Step 5.
4. **Canvas CSS** (`canvas/canvas.css`): delete `#bar`/`.bar-title`/`#canvasSelect`/`.retention` rules AND the now-duplicated shell
   rules (`:root` aliases, `* {box-sizing}`, `[hidden]`, `html, body`, `body`, `.banner`, `.btn` family, `.conn*`, field resets).
   Canvas's `.btn` has extras (`min-height: 32px`, `text-decoration: none`, `.btn.icon`): fold them into `shell.css` if fleet looks
   unchanged with them, otherwise keep them as canvas-only rules. Then add page-header, list row
   (serif 15px like `.task-item`), widget restyle: 12px radius, `--line-soft` borders, pill `.w-badge`/`.w-kind`, softer header,
   same density. Keep the 640px rules working inside the new 760px flyout breakpoint. Verify: DevHost, light + dark, two
   non-amber palettes, phone width (hamburger opens the sidebar, panels still full width).
   Steps 3 and 4 touch different files but depend on Step 2's markup: do them sequentially after Step 2.
5. **Tests**: update `CanvasPageAssetsTests` (new structure), `PwaAssetsTests` (the `/canvas/index.html` themes loop still
   holds; add `shell.css` link order), `FleetPageAssetsTests` (assert `shell.css` is linked and `fleet.css` still has
   `.thread-kids {`). Fix `tests/e2e/canvas.spec.mjs`: open the `...` menu (`details.more-menu summary`) before the
   `#retentionSelect` and `#deleteBtn` steps, and keep `getByRole("button", {name: "+ New"}).first()` resolving to the sidebar
   `+ New canvas` (first in DOM order; do not put another button starting with "+ New" before it). Run
   `E2E_PROJECT=devhost npx playwright test devhost canvas` in `tests/e2e`. Run the full `dotnet test Agent42.slnx` and
   `dotnet format Agent42.slnx --verify-no-changes`.
6. **Docs**: `/decide` an amendment on ADR 0166 (the owner page adopts the chat/fleet shell, `shared/shell.css` is the one source
   of shell rules for owner pages, share viewer unchanged). If the feature map in `CLAUDE.md` or `docs/features/*canvas*`
   describes the top bar, fix it (`/sync-docs`). Move this spec to `specs/completed/` in the MR.

## Acceptance criteria -> test mapping

| AC | Test | File |
|----|------|------|
| Canvas page links `themes.css`, `shell.css`, `canvas.css` in that order | `CanvasPage_LinksSharedShellBeforeItsOwnCss` (new) | `CanvasPageAssetsTests.cs` |
| Every id canvas.js binds exists exactly once in the page; `canvasSelect` is gone | `CanvasPage_HasEveryIdTheScriptBindsTo` (new) | `CanvasPageAssetsTests.cs` |
| Sidebar list and title are set as text, still exactly one `.innerHTML =` | extend `CanvasJs_RendersAgentContentSafely` | `CanvasPageAssetsTests.cs` |
| Security headers, referrer meta, sanitizer order unchanged | existing tests, must still pass | `CanvasPageAssetsTests.cs` |
| Canvas keeps the palette head script and `themes.css` | existing loop | `PwaAssetsTests.cs` |
| Fleet links `shell.css` and keeps its own rules | `FleetPage_UsesTheSharedShell` (new) + existing thread test | `FleetPageAssetsTests.cs` |
| `shell.css` is served and is NOT in the SW `SHELL` | `ShellCss_IsServed_AndNotInTheServiceWorkerShell` (new) | `PwaAssetsTests.cs` |
| Share viewer untouched | existing `SharedPages_*`, `PublicPages_*` must still pass | `PwaAssetsTests.cs` |
| Canvas create, retention and delete still work through the new menu | existing flow, updated to open the menu first | `tests/e2e/canvas.spec.mjs` |
| Title, list and menu behave on desktop and phone | manual DevHost pass (Steps 3-4), no JS runner | n/a |
| `shell.css` stays out of the SW `SHELL` | existing `ServiceWorkerShell_ListsExactlyTheModuleDirectory` must pass | `ProjectLayoutTests.cs` |

Behaviour that has no JS runner (list filter, nav toggle, Escape order) is guarded by source-text assertions, the e2e spec for the menu path and the manual pass; say so in
the MR instead of claiming runtime coverage.

## Quality gate checklist (from `.agentic/quality-gates.yaml`)

- `coverage_new_code_pct_min: 80` — C# new-code coverage; this change adds only test code, so expect nothing to measure.
- `cognitive_complexity_max: 15`, `method_lines_max: 80`, `method_params_max: 11` — Sonar rules on C# only; apply to the new
  test helpers, not to the JS.
- `e2e_failing_tests_max: 0` — the DevHost Playwright smoke must stay green.
- `vulnerable_packages: 0` — no packages added.
- Lint: `dotnet format Agent42.slnx --verify-no-changes`.

## Out of scope

- The public share viewer (`shared/canvas.html`, `shared/canvas-viewer.*`, `shared/viewer.css`).
- Any widget renderer, kind, API, grain, MCP or auth change; the agents/share/maps/history panels' contents.
- Restyling chat or fleet beyond the verbatim move into `shell.css`.
- A composer on the canvas page, serif widget bodies, or changing the pan/zoom behaviour.
- Renaming `.fleet__mark` or other fleet class names.

## Review

Critic verdict: fix before execution; all findings were accepted and folded in above.

- High: `tests/e2e/canvas.spec.mjs` would break (retention/delete move into a closed menu) -> named in Affected areas, Step 5, AC table.
- High: token aliases and `--serif` had no owner -> moved into `shell.css`, page copies deleted (Context, Step 1).
- Medium: Step 1 move list and canvas's duplicated `.btn`/`.conn`/`.banner` rules -> Step 1 list completed, Step 4 deletes the duplicates.
- Medium: Escape rank and `<details>` outside-click -> ranked explicitly in Context.
- Low: `ProjectLayoutTests` pin, `docs/features/canvas.md`, `#renameBtn` id kept -> all added. No findings rejected.

## Implementation notes (divergences from the plan)

- `.page-actions` (the absolute-positioned fleet action cluster) and the generic `input, textarea, select` rule stayed in `fleet.css`:
  the first is fleet-only (`data-view`), and the second would have restyled canvas checkboxes. Canvas keeps its own field rules.
- Canvas `.btn` extras (`min-height: 32px`, inline-flex, `.btn.icon`) stayed canvas-only; folding them into `shell.css` was not tried.
- `renderPicker` was kept as the aggregate (disabled states, titles, empty text); it now calls the new `renderCanvasList()`.
- The sidebar list rows are `<button class="task-item canvas-item">`; `.task-item` / `.task-title` are duplicated (3 rules) in `canvas.css`
  because `fleet.css` is not loaded on the canvas page.
- Verified: `dotnet test` (5 unrelated failures: 3 `LiveCopilot*` from a local Copilot SDK `MissingMethodException`, 2 flaky tests that pass in
  isolation), `dotnet format --verify-no-changes`, DevHost Playwright `devhost canvas` (36 passed), plus desktop/phone screenshots. No
  light/dark or non-amber palette manual pass beyond the default light theme.
