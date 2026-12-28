# Plan: 3D virtual office (three.js) with a roster

planned-against: main @ 2a316ab

## Overview
Replace the SVG renderer of `/office/` with a three.js one, add a roster in the empty sidebar, and give the characters more life.
The SVG view fills about half the screen, its furniture is anonymous boxes, night mode hides it, and avatars walk over furniture.
A spike showed 3D fixes this; the user approved the look. The spike code is discarded: build from this plan.

## Decisions the user made (do not reopen)
- The SVG renderer is **deleted**. A device without WebGL gets the existing **List** view.
- Android: **ship, then check** on a phone. No blocking measurement. If it is slow, a follow-up shows the List view there.
- In scope: the roster sidebar and more character life. Out: OpenTelemetry as an activity source (separate plan).

## Context & constraints
Governing: `.agentic/decisions/0173-virtual-office-live-view.md`, ADR 0083 (vendoring, no CDN), ADR 0041 (standalone pages), and
**all four** "virtual office" gotchas in `.agentic/gotchas.md`, including the canvas sub-actor one: the hub's purge sends no signal,
so avatars that leave by idleness are removed client-side (affects renderer, roster and `Since`). `docs/features/virtual-office.md`
describes the page and promises several behaviours.

Verified findings:
- `tests/e2e/office.spec.mjs` is **not run in PR CI** (`pr-checks.yml`, e2e-devhost runs `devhost canvas apps`), and it is **broken
  once the demo has looped**: `hasText: "Plotter"` also matches the sub-actors "Plotter / reviewer" and "Plotter / tests"
  (`tools/Agent42.DevHost/OfficeDemoSource.cs`), in both the label and the List assertions. Match names exactly.
- The demo changes state every 700 ms, so ordering assertions need a stable target (for example the long-waiting canvas question).
- `tests/Agent42.Tests/OfficePageAssetsTests.cs` reads `office-scene.js` and `office.css` and forbids hex, `rgb(` and the words
  white/black/red/green/blue/yellow/orange/purple/gray/grey (also as `x.white` or in comments). `hsl()` passes.
- `office.js` calls `scene.*` on load, on every signal and on timers. `fadeOut` uses `document.querySelector('.av[...]')`, the scene
  click handler uses `closest(".av")`, and a document click handler closes the card for any click outside `.av` and the card.
- `/office/` has no CSP. Static files set no `Cache-Control`, so browsers cache heuristically. No response compression. `sw.js`
  returns early for `/office*` (no `CACHE` bump). `.sonarcloud.properties` has no exclusion for vendored code.
- The Android app never renders `/office/`: its WebView is sign-in only and `ChatScreen.kt` opens the base URL in the external browser.

Findings from the discarded spike (three 0.188.0; resolve the current version, do not copy this one):
- three ships **no prebuilt minified module** and splits core into a second file; `examples/jsm/controls/OrbitControls.js` imports the
  bare specifier `three`. Unminified: 2.2 MB, 430 KB gzipped. Hence a bundling step.
- A `<script type="module">` followed by `<script defer>` runs in document order.
- Worked well: orthographic camera at offset (24, 24, 30) from the floor centre; OrbitControls with polar 0.35..1.25 and azimuth kept
  within the two open sides; zoom fitted by projecting the eight room corners; `PCFShadowMap`, `ACESFilmicToneMapping`; hemisphere +
  one shadow-casting sun + warm point lamps for dusk/night; all models from primitives; HTML labels projected over the canvas.
- Layout that worked (floor 23 x 16, walls on x=0 and z=0, camera from +x/+z): library, files, whiteboard, studio, phone booth along
  the back wall; team rooms mid-left; desks in rows from z=10, five per row; lounge right; meeting table, "you" desk, door front right.
- Weak: labels overlapped; team rooms were faint and crowded library/files; aisle walking clipped furniture; hex literals in JS;
  rendered every frame forever; no GPU cleanup.

## Affected areas
- `src/Agent42.Backend/wwwroot/office/`: `index.html`, `office.js`, `office.css`, `office-scene.js` (becomes a module entry), new
  `scene-proxy.js`, `roster.js`, `scene/{layout,furniture,characters,labels,renderer}.js`, `vendor/`
- new `tools/office-vendor/`
- `src/Agent42.Backend/Office/OfficeSignal.cs`, `Office/OfficePresenceHub.cs`
- `tests/Agent42.Tests/OfficePageAssetsTests.cs`, office hub tests, `tests/e2e/office.spec.mjs`, `tests/e2e/playwright.config.mjs`
- `.github/workflows/pr-checks.yml`, `.sonarcloud.properties`
- `.agentic/decisions/`, `.agentic/gotchas.md`, `docs/features/virtual-office.md`, `CLAUDE.md` (map row and the e2e command row)
- `tools/Agent42.DevHost/OfficeDemoSource.cs` only if a behaviour needs a demo signal

## Seam (between `office.js` and the renderer)
The renderer factory (`window.OfficeScene(mountElement)`) returns a renderer or `null` (no WebGL). Methods: the current ones
(`place, moveTo, setState, rename, say, saying, station, react, setHeat, setTimeOfDay, coffeeBroken, setRoom, removeRoom, remove, ids`)
plus `fade(id)`, `onPick(cb(id, x, y))`, `focus(id)`, `face(idA, idB)` (two avatars turn to each other), `screenPoint(id)`
(client coordinates of the character, for tests), `setVisible(bool)`, `onLost(cb)`.

`office.js` never talks to the renderer directly: it talks to `scene-proxy.js`, which **always exists**, keeps the last value of
everything set (rooms, avatars, names, states, stations, heat, time of day, coffee), answers `saying`/`station`/`ids` itself, and
**replays** it into a renderer attached later (lazy creation) or drops it (fallback). `office.js` never queries renderer DOM.
Each avatar has one DOM label `.av[data-id][data-state]` with `.av-name`, focusable, Enter opens the card. The mount `div#scene` has
**no `role="img"`** (it would hide the labels from assistive tech); give it `role="group"` and an `aria-label`.

## Parity with the current renderer (all must survive)
Six seats per room with a "+N" badge; at most three rooms; finished rooms dim; a held prop per station and the sipping mug; a
per-agent hue and distinct looks for background, canvas and canvas-actor kinds; hidden after leaving by the door; `?season=` and
`?tod=` overrides; December and October decor; state bubbles and speech balloons (drawn by `labels.js`); confetti, sparkle, shake;
desk heat; the coffee-machine gag; the cat (sleeping, meowing, clickable). Intended drops: none.

## Steps
Until step 6 the SVG page keeps working: new code lands in new files.
1. **ADR** (`/decide`, next free number, 0183 at plan time). Three.js replaces the SVG renderer. It supersedes, in ADR 0173: the
   "not Three.js" renderer bullet, "classic scripts" (the scene becomes an ES module), and the Consequences line saying an Android
   fallback is "teleport-with-fade, not Three.js". The rest of 0173 stands. Record vendoring, the List fallback, the render policy and
   egress (none). Mark 0173 per `.agentic/decisions/README.md`. Verify: `node .agentic/scripts/check-doc-paths.mjs`.
2. **Vendor bundle** (parallelizable with 3 and 4). `tools/office-vendor/`: `npm install three@latest esbuild@latest --save-exact`;
   `entry.js` re-exports `WebGLRenderer, Scene, Group, Mesh, OrthographicCamera, Raycaster, Timer, Color, Vector2, Vector3`, the
   geometries (box, cylinder, sphere, capsule, cone, icosahedron), standard and basic materials, hemisphere/directional/point lights,
   the shadow, tone-mapping and colour-space constants, and OrbitControls; extend it in step 5 if needed and rebuild. `npm run build`
   writes `wwwroot/office/vendor/three-<version>.bundle.min.js` (version in the **file name**, so a cached old bundle cannot meet new
   code), plus `LICENSE`. Commit the output; exclude `vendor/` in `.sonarcloud.properties`. Test: the file name and banner version
   equal the pin in `package.json`, licence present. Verify: `npm ci && npm run build` leaves no diff; `dotnet test`.
3. **Hub timestamp** (parallelizable). Trailing `DateTimeOffset? Since = null` on `OfficeSignal`, stamped by `OfficePresenceHub`: kept
   while the displayed state is unchanged, reset when it changes, including turn-refcount and alert-expiry paths. In-process only.
   Verify: hub tests with a fake `TimeProvider`, `dotnet test`.
4. **Layout and walking** (`scene/layout.js`, pure, no three import; parallelizable). Footprints, one station table, team rooms well
   clear of the wall stations, grid pathfinding around footprints, standing offsets for shared stations, desk slots that grow with
   the agent count, lounge spots. Verify: new e2e test importing the module in the page: every station/desk path exists and crosses
   no footprint for 1, 10 and 40 agents. `E2E_PROJECT=devhost npx playwright test office -g layout`.
5. **Renderer modules** (`scene/renderer.js`, `furniture.js`, `characters.js`, `labels.js`; needs 2 and 4). Implements the whole
   seam and parity list.
   - Colours: theme variables from `/shared/themes.css`; material colours as `--office-*` `hsl()` variables in `office.css`; no
     literals in JS. Read at creation only (nothing on this page switches theme).
   - Render policy: full rate while something walks, reacts or is dragged; at most about 15 fps for ambient motion; no frames while
     the tab is hidden or List is shown; under `prefers-reduced-motion` no ambient motion, avatars teleport, render on change only.
     Expose `data-render="active|ambient|off"` on the mount.
   - Dispose geometry and materials on remove; pixel ratio capped at 2; `webglcontextlost` calls `onLost`.
   - Labels de-overlap by stacking, priority waiting > alert > speaking > busy > idle; idle captions hide when crowded; place names
     fade behind avatar labels. The placement function is pure.
   - Verify: e2e placement test importing `labels.js` (crowded station has no overlaps), and a smoke test that imports the renderer
     in the page, creates it on a detached-size test element, places two agents and a room, and asserts labels exist with no errors.
     `E2E_PROJECT=devhost npx playwright test office -g "layout|labels|renderer"`.
6. **Swap** (`office-scene.js`, `scene-proxy.js`, `index.html`, `office.js`, `office.css`; needs 5). `office-scene.js` becomes the
   module entry; module + defer scripts; the proxy; mount `div#scene`; delete the SVG drawing and its CSS. Fallback (null, import
   failure, context lost): switch to List, disable the Office button, say why; stream and card keep working. Under 640 px keep List
   as default, attach the renderer on first show, then frame the active agents. Replace the two DOM queries with `fade` and `onPick`;
   call `face` for small-talk pairs. Keep the strings `OfficePageAssetsTests` pins, or change a test only with the same guarantee.
   Update `office.spec.mjs` here (exact names; card from the label and from a click at `screenPoint`; Enter on a label; fallback with
   `getContext("webgl*")` forced to null; lazy creation at 400 px replays existing agents; a `webglcontextlost` event falls back;
   `data-render` is `off` in List and not `ambient` when idle under reduced motion; no console errors except known GPU driver
   messages). Verify: `dotnet test`, `E2E_PROJECT=devhost npx playwright test office`.
7. **CI** (needs 6). Add `office` to the e2e-devhost command in `pr-checks.yml`. Run the four specs together locally first
   (`npx playwright test devhost canvas apps office`), since office runs against a DevHost that has been looping. Headless WebGL on
   the runner is unverified: if it fails, add SwiftShader launch args in the office spec and confirm in CI. Do not skip the test.
8. **Roster** (`roster.js`, `office.js`, `index.html`, `office.css`; needs 3 and 6). `office.js` calls
   `roster.update([{ signal, heard }])` and passes `onOpen(id)` (focus + card). Rows in `#sidebar .sb-scroll` (also in the phone
   drawer), ordered waiting, alert, working/thinking/reviewing, away, done, idle; name, caption, time since `Since` for non-idle
   states; same-origin link from `ref` under the existing check; `textContent` only; sub-actors under their parent. A roster click
   must not be treated as an outside click that closes the card. Verify: e2e order (on a stable waiting row), focus, card stays open;
   add the file to the source guards.
9. **Character life** (parallelizable with 8: only `scene/characters.js` and `scene/renderer.js`). Blinking and a mouth per state,
   walk and sit transitions, stretching, sipping, looking around, turning on `face`. No content in balloons (ADR 0013/0173).
   Verify: `E2E_PROJECT=devhost npx playwright test office` stays green; before/after screenshots in the MR.
10. **Docs** (needs all). `/sync-docs`: the feature doc, both `CLAUDE.md` rows, the gotchas (including "classic scripts" in the
    office page entry), plus gotchas for the vendor rebuild and the colour-word rule.

## Acceptance criteria → test mapping
| AC | Test | File |
|----|------|------|
| Demo agents, waiting glyph, card from label, character and Enter | e2e scene test | `tests/e2e/office.spec.mjs` |
| No WebGL or lost context gives a working List view | e2e fallback tests | same |
| Phone: agents present when the scene is created late | e2e 400 px test | same |
| No frames in List/hidden; no constant motion under reduced motion | e2e `data-render` asserts | same |
| Paths never cross furniture | e2e layout import | same |
| Labels do not overlap at a crowded station | e2e placement import | same |
| Roster order, focus, safe links | e2e + source guard | same, `OfficePageAssetsTests.cs` |
| Character life | screenshots in the MR (visual, no automated test) | n/a |
| `Since` set, kept, reset | hub unit tests | office hub tests under `tests/Agent42.Tests/` |
| Vendored version matches pin, licence shipped | vendor test | `OfficePageAssetsTests.cs` |
| No colour literals, no `innerHTML`, same-origin links | source guards over all new files except `vendor/` | same |
| Office e2e runs on every PR | CI log shows the office tests | `.github/workflows/pr-checks.yml` |

Manual, after deploy (not a merge blocker): open `/office/` in the Android phone's browser, check smoothness and warmth for a few
minutes with agents active; open a follow-up if poor. Put this in the MR description.

## Quality gate checklist (from `.agentic/quality-gates.yaml`)
- [ ] coverage_new_code_pct_min: 80 (`node .agentic/scripts/check-new-code-coverage.mjs`)
- [ ] cognitive_complexity_max: 15 · method_lines_max: 80 · method_params_max: 11 (`dotnet build`)
- [ ] e2e_failing_tests_max: 0
- [ ] vulnerable_packages: 0 (NuGet job; also run `npm audit` in `tools/office-vendor`, not a gate)
- [ ] `dotnet format Agent42.slnx --verify-no-changes`

The C# gates do not measure JavaScript. Keep modules small and check SonarCloud on the MR.

## Out of scope
OpenTelemetry activity source; response compression; asset or model files; sound; live theme switching; signal changes beyond
`Since`; editing anything from the office; WebGPU; changes to the Android app.

## Divergences from the plan (implementation, 2026-12-28)
- `OfficePageAssetsTests` exempts `office.js` from the colour-word check (a balloon says "Needs more blue"); it still gets the no-HTML rule.
- The camera's frustum stays symmetric and the orbit target is moved over the middle of the view: an off-centre frustum made zoom drift.
- A resize keeps the viewer's angle, pan and zoom; only a change of floor size recentres.
- The dark palettes mix the floor and walls towards the ink (`office.css`), because the plain inset colour was nearly black at night.
- `focus` accepts one id or a list (the phone frames the busy agents). Team room titles fade behind avatar labels, like place names.
- No demo signal was needed in `OfficeDemoSource`.

## Review
A critic subagent reviewed the first draft (verdict: not ready; five high findings: broken e2e, incomplete ADR supersession, no
behaviour without a renderer, unlisted parity features, unverifiable and misordered steps; plus roster/character contracts, test
gaps, a missed gotcha, bundle caching, `role="img"`, theme re-read). All findings accepted and folded in above; none rejected.
The revised text was not re-reviewed.
