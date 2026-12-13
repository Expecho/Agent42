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
