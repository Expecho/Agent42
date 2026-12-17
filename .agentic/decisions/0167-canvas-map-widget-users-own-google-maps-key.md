---
id: 0167
date: 2026-12-13
status: accepted
tags: [canvas, maps, google, egress, api-keys, per-user, secrets, grains, no-operator-model]
supersedes: []
extends: [0013, 0157, 0166, 0012]
amends: []
---

# Canvas map widget: Google Static Maps with the user's own key

## Context
A canvas (ADR 0166) has no map kind. An outside agent that wants to show where a delivery is or which sites were checked needs one. The only
Google Maps use in the repo is the server-side reverse Geocoding call with the operator key (ADR 0012). There is no operator model (ADR 0019/0030),
so a map must be drawn with the user's own Google Maps key. Two milestones: part 1, the per-user key store (this record's first half, shipped
alone and useful on its own: nothing renders yet), part 2, the `map` kind and the render route (appended below as an amendment).

## Decision
1. **Static Maps through a server-side render route, never the Maps JS API in the browser (part 2).** The server builds the URL from validated
   numbers, calls Google with the user's decrypted key and streams the image. The key never reaches a browser, the owner's or a share viewer's
   (a Maps JS key is browser-exposed by design and relies on a referrer restriction, and `/canvas/` sends `referrer same-origin`). Costs: a
   read-only image (no pan or zoom), 640x640 at scale 2, a URL length cap. An interactive JS-API map is rejected for v1.
2. **The key store copies ADR 0157.** `UserMapsConfigGrain` (state name `maps` on `AgentGrain.StorageProviderName`, so a key never lands in the
   2 MB session, ADR 0004), `UserMapsConfig(KeyCiphertext, Version)` with trailing `[Id(n)]` defaults, ciphertext only, encrypted by
   `IProviderSecretProtector` before the grain. Endpoints `GET /api/maps-key` (answers `{hasKey}` only), `PUT /api/maps-key` (trimmed, 1 to 512
   characters) and `DELETE /api/maps-key`. The key is write-only: never echoed, never logged, never in a URL we log.
3. **No fallback to the operator key** (`Geocoding:GoogleApiKey`). That would bill the operator for users' maps and contradict ADR 0019/0030. No
   user key means no map ("Add a Google Maps key to show this map").
4. **The control is a drawer on `/canvas/`** (a Maps button beside Agents, a password input cleared the moment it is sent), so no `wwwroot/js`
   file changes and no `sw.js` `CACHE` bump.
5. **Egress (ADR 0013 extension, rule 13).** Marker and path coordinates and one-character labels go to Google (`maps.googleapis.com`) through
   our server with the user's own key, only because the user supplied a key (opt-in), and never conversation content. Coordinates can encode
   arbitrary data, so the kind is not chat-pushable (a chat that read untrusted content could smuggle data out), like image URLs. Agents with a
   canvas key are the user's own and are allowed. The user is told that each draw is a billed request on their account and is advised to restrict
   the key to the Maps Static API and set a quota.

## Alternatives considered
- **Maps JavaScript API in the browser.** Rejected: the key reaches every browser (and every share visitor), the referrer policy defeats a
  referrer restriction, and a third-party script would run in our origin.
- **An operator key as a fallback.** Rejected: bills the operator, contradicts "no operator model".
- **Store the key on the profile or the web-search grain.** Rejected: a separate grain keeps the version and the blast radius of a key write
  independent, and matches how ADR 0157 isolates its keys.

## Consequences
- A user who never adds a key sees a notice instead of a map; nothing is billed to anyone else.
- A new persisted type `UserMapsConfigState` is proven on the Cosmos JSON path (`GrainStorageSerializerTests`); no migration.
- Part 2 (the kind, the render route, the budgets, the logging hygiene) is recorded in the amendment below.

## Amendment: part 2, the `map` kind and the render route

- **The kind.** A thirteenth kind, `map` (wire name `map`, default size 6x6). Content is JSON `{"center":{"lat","lng"},"zoom","type","markers":[{"lat","lng","label"}],"path":[{"lat","lng"}]}`.
  `lat` is in [-90, 90] and `lng` in [-180, 180], both finite numbers; `zoom` is a whole number 0 to 21; `type` is roadmap (the default), satellite, terrain or hybrid; at
  most 50 markers (`MaxMapMarkers`), a label is one character A-Z or 0-9; at most 200 path points (`MaxMapPathPoints`); `center` and `zoom` are optional only when there is at least one
  marker. Over a bound is refused, never truncated. One parser, `CanvasMapSpec.TryParse`, serves the validator and the renderer, so what is accepted is exactly what can be drawn.
- **A URL of numbers only.** `CanvasMapSpec.BuildRequestUri` produces a relative `maps/api/staticmap?...` from the parsed numbers: a fixed parameter whitelist (`size`, `scale`,
  `maptype`, `center`, `zoom`, `markers`, `path`), invariant-culture decimals rounded to six places, separators percent-encoded by us, a guard at 12000 characters (Google allows
  16384). The host comes from the named client, never from content, so there is no SSRF sink and no agent text reaches the request. The key is appended by the renderer only.
- **The render route.** `GET /api/canvases/{id}/widgets/{widgetId}/map` (owner, behind Easy Auth) and `GET /api/share/canvas/{token}/widgets/{widgetId}/map` (public, inside the
  excluded `/api/share/*`, so it self-enforces: owner and canvas from the directory, every miss a 404). Both go to `CanvasMapRenderer`: parse, read the user's ciphertext, decrypt,
  count against the budget, call Google through the named client `google-static-maps` (10 s timeout, no resilience handlers: a retry would bill twice), read the body with a bounded
  copy (2 MB, `ResponseHeadersRead`, never trusting `Content-Length`), sniff png, jpeg or gif from the first bytes, and answer with `nosniff`, a sandbox CSP and `Cache-Control: private, no-store`.
  The pages call it with `fetch` and show a blob URL, so they can tell the statuses apart: 409 no key ("Add a Google Maps key to show this map", with an Open Maps button on the owner page,
  a neutral "Map unavailable" for a viewer), 422 widget no longer valid, 429 budget, 502 Google refused, oversize or not an image ("Map unavailable").
- **Share visibility.** Not default: `IsShown` shows a map only with the html and image switch on (`includeHtmlAndImages`), like an image, because it is third-party content on the
  owner's bill. The share route also takes one slot of the per-token window with `CanvasShareLimiter.TryAcquire` (the poll limiter is called only by the snapshot route, so without
  this the route was unlimited); the window is the 60 per minute shared with polls.
- **Billing protection.** Two in-process hourly budgets per user (rule 12, injectable clock, `CanvasMapBudget`): owner draws 120 and share draws 30, SEPARATE, so a link holder sending
  cache-busting requests exhausts only the share budget and the owner's own maps keep working. Only a request that is about to reach Google counts; a refusal before the call (no key,
  invalid widget) does not. Metrics `canvas.map.renders{source}` and `canvas.map.failures{reason}`. A **Test** button in the Maps drawer (`POST /api/maps-key/test`) draws one
  fixed one-marker map with the stored key through the same renderer (it counts as an owner draw).
- **Key hygiene (the geocoder's rules).** The key rides in the query string, so a failure logs the exception TYPE and the status code only, never `ex.Message` or the URI. The
  OpenTelemetry HTTP client instrumentation redacts the query on its spans by default; `CanvasMapKeyLeakTests` runs the production client against a real loopback server with that
  instrumentation, a log capture and the response, and asserts the key is in the outgoing request only (a fake handler bypasses logging and instrumentation, so it cannot show this).
  With the default `ParentBased` sampler a client span under an unsampled server span is dropped and such a probe would see nothing: the test uses `AlwaysOnSampler`.
- **Not chat-pushable.** `map` is not in `CanvasToolLimits.AllowedKinds` (rule 13 egress: a chat that read untrusted content could encode data in coordinates), so `canvas_push`
  refuses it; a chat can neither add nor, since it only updates widgets it wrote, change one. Its example sits in `CanvasAddWidget`, not `KindExamples`.
- **Caching and Google's terms: unverified.** The Google Maps Platform terms could not be read when this was built (the page text was truncated and the Static API policies page only
  points at the License Restrictions section), so nothing is asserted about what they allow. The route therefore sends `private, no-store` and keeps no copy anywhere (no Blob, no
  Cosmos, no in-process cache); a normal reload draws again. A future reader who has read the terms may relax this to a private `max-age` with a `?rev=` buster.
- **Acceptance check AC8/AC10 is manual and was not run.** No live Google key was available. A real key rendering a real map, and a mis-restricted key showing "Map unavailable" (and
  the Test button's message), must be checked after deploy. The offline host (DevHost) answers the named client with a stub PNG, so the e2e spec proves the wiring, not Google.
- **Operator note.** No Bicep or secret is needed: the key is per user. `Maps:BaseAddress` exists for tests only. Tell users to restrict the key to the Maps Static API and set a quota.

- **Amendment (2026-12-15): the key moved to Settings.** The Maps drawer on `/canvas/` is gone; the key (same write-only `/api/maps-key` endpoints, Save/Test/Remove) is the **Google Maps** tab of the chat's Settings dialog (`src/Agent42.Backend/wwwroot/js/maps.js`, appended as tab index 8 so MCP stays 3). A map widget's notice links to `/?settings=maps`, which opens the dialog on that tab. `/canvas/` and `/fleet/` also show the account avatar (`src/Agent42.Backend/wwwroot/shared/account.js`: Settings via `/?settings=1`, Sign out).
