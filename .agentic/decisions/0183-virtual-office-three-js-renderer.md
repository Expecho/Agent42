---
id: 0183
date: 2026-12-28
status: accepted
tags: [ui, office, three-js, webgl, vendoring, accessibility, no-migration]
supersedes: [0173] # partial: the renderer bullet, "classic scripts", and the Android fallback line
extends: [0041, 0083, 0173]
amends: []
---

# Virtual office: a three.js renderer replaces the SVG one, with the List view as the no-WebGL fallback

## Context
The SVG view of ADR 0173 filled about half the screen, its furniture was anonymous boxes, night mode hid it and avatars walked over
furniture. A spike showed a 3D scene fixes this and the user approved the look.

## Decision
- **three.js draws `/office/`; the SVG renderer is deleted.** This supersedes, in ADR 0173: the "2.5D isometric inline SVG, not Three.js"
  renderer bullet; "classic scripts" (the scene is an ES module; `office.js` stays a classic script with `defer`); and the Consequences line
  that an Android fallback is "teleport-with-fade, not Three.js". Everything else in 0173 stands.
- **Vendored, never a CDN (ADR 0083).** `tools/office-vendor/` pins `three` and bundles only what the scene imports with `esbuild` into
  `wwwroot/office/vendor/three-<version>.bundle.min.js`. The version is in the file name, so a heuristically cached old bundle cannot meet
  new code. The output is committed with three's `LICENSE` and is excluded from Sonar.
- **The List view is the fallback** for no WebGL, a failed import or a lost context; the Office button is disabled and the page says why.
- **Render policy.** Full rate only while something walks, reacts or is dragged; ambient motion is capped (about 15 fps); no frames while the
  tab is hidden or List is shown; under `prefers-reduced-motion` no ambient motion, avatars teleport, and a frame is drawn only on change.
- **Seam.** `office.js` talks only to `scene-proxy.js`, which keeps what was set and replays it into a renderer created later. Avatar
  labels are DOM elements over the canvas, so keyboard, screen readers and tests keep a handle per avatar.
- **Egress: none.** Everything is served by the app.

## Alternatives considered
- Keep improving the SVG: the drawing problems (depth sorting, walking around furniture, fill of the screen) are what 3D gives for free.
- A prebuilt three module from the package: there is no minified one, and it splits core into a second file and needs an import map.
- Model/asset files: everything is built from primitives, so there is nothing to license or download.

## Consequences
- A WebGL context and a render loop now run on the page, including in an Android phone's browser. **Ship, then check** (user decision): if
  it is slow or warm there, a follow-up shows the List view on that device.
- A three upgrade is a rebuild: change the pin, `npm run build`, update the script reference, commit the new file.
- The C# quality gates do not measure the JavaScript.
