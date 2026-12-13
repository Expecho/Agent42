# Plan — Canvas widget: map (Google Maps, the user's own key)

planned-against: main @ 60b6632
Series: `.agentic/specs/canvas-widgets-roadmap.md`. Recipe: `.agentic/specs/canvas-widget-kind-recipe.md` (kind rows apply; this plan
adds a key store, a server-side render route and a new egress destination). Dependencies: none required;
`plan-canvas-share-allowlist.md` first is recommended (this kind must not appear on a public link by default). Two shippable
milestones: **MR-1** key store and Maps panel (useful alone: nothing renders yet); **MR-2** the kind, the render route and renderers.
**Gets its own ADR** (next free number from `origin/main` at merge time): it adds a per-user key store, a new egress destination
(rule 13, "recorded in its ADR") and a rejected alternative (the Maps JS API), which is more than an amendment of 0166.

## Overview

A **map** widget shows a Google map with markers (and an optional path) for an outside agent: where a delivery is, which sites
were checked. The map uses **the user's own Google Maps API key**, never the operator's. There is no map code in the repo today (the
only Google Maps use is the server-side reverse **Geocoding** call, ADR 0012, with the operator key, `GoogleGeocoder.cs`).

## Decisions

- **G1 Static Maps through a server-side render route, not the Maps JS API in the browser.** The server builds the Google Static Maps
  URL itself from validated widget JSON, calls Google with the user's decrypted key, and streams the image to the owner's browser
  (`GET /api/canvases/{id}/widgets/{wid}/map`). Deliberate consequences:
  - **The key never reaches a browser**, not the owner's and never a share viewer's. (Maps JS keys are browser-exposed by design and
    rely on HTTP-referrer restrictions; `/canvas/` sets `referrer same-origin`, so a browser-loaded key with a referrer restriction
    would not even work, and the share viewer would leak the key to every visitor.)
  - No Google script runs in our origin; no CSP work (no static page sets a CSP today).
  - Costs: a read-only image (no pan/zoom), 640x640 base size (scale 2), URL length limits (16 K chars).
  An **interactive** JS-API map is rejected for v1 (out of scope).
- **G2 Key storage copies ADR 0157:** a new per-user grain `UserMapsConfigGrain` (state on `AgentGrain.StorageProviderName`,
  trailing `[Id]` fields, ciphertext only, a `Version`), encrypted with `IProviderSecretProtector` (`Models/ProviderSecretProtector.cs`,
  registered `Agent42ApiRegistration.cs:21`; web search reuses it on purpose), write-only endpoints modelled on
  `AgentApi.WebSearch.cs:64-96`: `GET /api/maps-key` (`{hasKey}` only), `PUT /api/maps-key` (trim, max 512 chars),
  `DELETE /api/maps-key`. Never echoed, logged, or placed in a URL we log. **No fallback to the operator key**
  (`Geocoding:GoogleApiKey`): that would bill the operator for users' maps and contradict "no operator model" (ADR 0019/0030).
- **G3 The key control is a new drawer on `/canvas/`** (beside the agents, share and history drawers in `canvas/index.html`), so no
  `wwwroot/js` file changes and no `sw.js` `CACHE` bump. It needs a pin in `CanvasPageAssetsTests`. The input is `type=password`.
- **G4 Widget content** is JSON: `{"center": {"lat":52.37,"lng":4.89}, "zoom": 12, "type": "roadmap", "markers": [{"lat":..,"lng":..,"label":"A"}], "path": [{"lat":..,"lng":..}]}`.
  `lat` in [-90, 90], `lng` in [-180, 180], finite (`TryGetDouble`); `zoom` 0-21; `type` one of roadmap, satellite, terrain, hybrid;
  at most 50 markers; a marker label is one character `[A-Z0-9]`; at most 200 path points. `center` and `zoom` are optional **only
  if there is at least one marker**. The server builds the URL from these numbers only: host fixed to `maps.googleapis.com`, every
  value formatted and escaped by us, so no SSRF and no agent-supplied URL part.
- **G5 Egress (rule 13, an ADR 0013 extension, recorded in the new ADR):** the marker/path coordinates and one-character labels go to
  Google through our server with the user's own key, only because the user supplied a key (opt-in), never conversation content.
  Coordinates can encode arbitrary data, so **the kind is not chat-pushable** (a chat that read untrusted content could smuggle data
  out), exactly like image URLs. Agents with a canvas key are the user's own and are allowed.
- **G6 Share view:** shown only with the owner's "include html and images" switch (an image loaded from a third party on the owner's
  bill). **The existing poll limiter does not cover it**: `CanvasShareLimiter.TryAcquire` is called only by the snapshot route
  (`GetSharedCanvas`); the content, frame and image share routes (`AgentApi.CanvasSharing.cs` ~`:108-150`) do not call it. The new
  share map route (`/api/share/canvas/{token}/widgets/{wid}/map`) **calls `TryAcquire` explicitly** (it shares the 60/min per-token
  window with polls: say so) **and has its own per-user share-render budget** (G8).
- **G7 Caching and Google's terms (unverified at plan time).** Google Maps Platform terms may restrict storing or caching map
  content; this plan does not assert what they say. So: no Blob/Cosmos caching, no in-process image cache. The route sends
  `Cache-Control: private, max-age=300` with a `?rev=` cache-buster so a normal reload does not re-bill. **Before step 4 the executor
  must read the current terms and record in the ADR what they say; if they forbid even private browser caching, switch to `no-store`.**
- **G8 Render budgets (billing protection).** Each render is one billed Static Maps request. Two in-process limiters (injectable
  clock, rule 12): **owner renders** 120/hour per user, and **share renders** 30/hour per user, **separate**, so a share-link holder
  sending cache-busting `?rev=N` requests can exhaust only the share budget and never makes the owner's own maps return 429. Only
  requests that actually reach Google count (a refusal before the call, such as "no key" or an invalid widget, does not).
  Counters `canvas.map.renders{source=owner|share}` and `canvas.map.failures{reason}`.
- **G9 HTTP client (rule 8) and key hygiene, copied from the geocoder.** A **named** `HttpClient` (`"google-static-maps"`) with its
  own registration like `GeocodingRegistration.cs` (the `#pragma EXTEXP0001` plus `RemoveAllResilienceHandlers` pattern: retries
  would double-bill), 10 s timeout. The 2 MB response cap needs `HttpCompletionOption.ResponseHeadersRead` and a **bounded copy**
  (reading `Content-Length` alone is not enough). The key is in the query string, so: **log the exception type only, never
  `ex.Message`** (the geocoder's catch block, `GoogleGeocoder.cs:95-101`, and its class doc `:20-30` are the rule); the OpenTelemetry
  HTTP client instrumentation redacts the query to `?*` by default (recorded in that class doc, measured on 1.15.1;
  `ServiceDefaults/Extensions.cs:~91` is a bare `AddHttpClientInstrumentation()`), and a **test pins that redaction** so a library
  bump cannot reintroduce the leak. The response is sniffed as png/jpeg/gif before streaming, served with `nosniff`, `private`.
- **G10 Failure UX:** no key: the widget shows "Add a Google Maps key to show this map" with a link to the Maps drawer (owner) or a
  neutral placeholder (viewer). Google refused (403, quota, restriction): `502` from the route; the page shows "Map unavailable"; the
  Google status is logged at warning without the key.

## Affected areas (verified 2026-12-13)

Precedents: `src/Agent42.Backend/Web/AgentApi.WebSearch.cs:64-96`, `Models/ProviderSecretProtector.cs`, `Api/Agent42ApiRegistration.cs:21`,
`src/Agent42.Agents/Web/UserWebSearchConfigGrain.cs` and `UserWebSearchConfig.cs`, `src/Agent42.Backend/Location/GoogleGeocoder.cs`
(class doc `:20-30`, catch `:95-101`) and `GeocodingRegistration.cs`, `Canvas/AgentApi.Canvas.cs` (the image route and
`AddCanvasImageHeaders` as the byte-streaming template), `AgentApi.CanvasSharing.cs` (`IsShownToViewer`, `GetSharedCanvas`'s
`TryAcquire`, the share image route), `CanvasShareLimiter.cs`. New: `CanvasMapContent.cs` (pure parse and URL builder, in Agents so
it is unit-testable), `UserMapsConfigGrain` (Agents), `AgentApi.CanvasMaps.cs` (a new `AgentApi` part: its own
`MapCanvasMapsEndpoints`, a `ProjectLayoutTests.AgentApiParts` row, the route golden), `CanvasMapRenderer` (Backend, named client,
two limiters), a Maps drawer in `wwwroot/canvas/{index.html,canvas.js,canvas.css}`.

## Context & constraints

- `AgentApi` partials resolve services with `GetService` (rule 7); the owner routes are Easy Auth default-deny; the share route sits
  inside the already-excluded `/api/share/*` and resolves from the directory only.
- The owner page loads `<img src=".../map?rev=N">`: the browser sends the Easy Auth cookie, so the route authenticates normally.
- Owner SSE/`widget-updated` already triggers a re-render, which changes `rev`, so the image URL changes with the content.

## Steps

**MR-1 — key store and drawer**
1. **Key store** (`UserMapsConfigGrain`, protector, endpoints, drawer with a Test button that renders a one-marker map through the
   same renderer once MR-2 exists; until then it only reports `hasKey`). *Verify:* `UserMapsConfigGrainTests`,
   `CanvasMapsKeyApiTests` (never echoed, DELETE clears, other user isolated, max length, `hasKey` flips), a Cosmos JSON-path case in
   `GrainStorageSerializerTests`, `AgentApiReachabilityTests`, `ProjectLayoutTests`, route golden (CRLF), `CanvasPageAssetsTests` pin.

**MR-2 — kind, render route, renderers**
2. **Kind + content parser/URL builder** (recipe 1-5; not chat-pushable: add the kind to the `CanvasToolTests` refusal rows; its example
   goes into `CanvasAddWidget`, not `KindExamples`). *Verify:* `CanvasMapContentTests` (every bound, label rule, URL contains no key and
   only whitelisted params, hostile strings percent-encoded, URL length guard) and validator rows.
3. **Terms check (G7), then the render route + renderer + named client** (G8, G9): owner route and share route (share calls
   `TryAcquire`), sniff, headers, both limiters, metrics. *Verify:* `CanvasMapRenderTests` with a fake `HttpMessageHandler` for
   behaviour (no key refused before any call and not counted; Google 403 gives 502; non-image body refused; oversize refused; another
   user's widget 404; share route 404 unless the switch is on; owner and share limiters are independent: exhausting the share budget
   leaves the owner able to render; operator key configured but user key absent still gives "no key", AC6) **and a separate test
   using the real client pipeline** (the production registration, a capturing `ILoggerProvider` and an `ActivityListener`, the
   outgoing handler stubbed at the innermost handler) asserting the key appears in the outgoing request only and in no log record,
   exception text or span tag. A fake handler alone cannot show that, it bypasses logging and instrumentation.
4. **Share decision + renderers** (recipe 6-9): owner `<img>` through the route; viewer only when shown. *Verify:* share tests, asset tests.
5. **E2E:** DevHost registers a fake Static Maps handler (a tiny PNG) so no real Google call is made; assert the image loads, the
   no-key placeholder shows without a key, and a fresh-context share viewer hides it unless the switch is on.
6. **ADR (new), docs, CLAUDE.md:** egress decision (G5), Static-over-JS (G1), the terms finding (G7), cost warning to users,
   advice to restrict their key to the Static Maps API, `docs/features/canvas.md`, the Canvas feature-map row.

## Acceptance criteria → tests

| AC | Test | File |
|----|------|------|
| AC1 The key is stored encrypted, never returned, never logged (real client pipeline) | `CanvasMapsKeyApiTests`, `CanvasMapRenderTests` | `tests/Agent42.Tests/` |
| AC2 Content bounds and the URL builder (no agent text in host/path, labels, lengths) | `CanvasMapContentTests` | `tests/Agent42.Tests/CanvasMapContentTests.cs` |
| AC3 Render route: owner-only, user's key, sniffed image, error mapping | `CanvasMapRenderTests` | `tests/Agent42.Tests/CanvasMapRenderTests.cs` |
| AC4 A share viewer gets a map only with the switch on; the share route is limited per token and per user; the key never appears in any share payload or page | `CanvasShareApiTests` row, `CanvasMapRenderTests`, e2e | `tests/Agent42.Tests/`, `tests/e2e/canvas.spec.mjs` |
| AC5 The kind cannot be pushed from chat | `CanvasToolTests` | `tests/Agent42.Tests/CanvasToolTests.cs` |
| AC6 No operator-key fallback | `CanvasMapRenderTests` | same |
| AC7 Persisted key state round-trips on the Cosmos JSON path | `GrainStorageSerializerTests` | `tests/Agent42.Tests/GrainStorageSerializerTests.cs` |
| AC8 Share renders cannot exhaust the owner's render budget | `CanvasMapRenderTests` | same |
| AC9 OpenTelemetry's HTTP instrumentation still redacts the query (pin) | `CanvasMapRenderTests` | same |
| AC10 Manual, recorded: a real key renders a real map; a mis-restricted key shows "Map unavailable" | Manual | after deploy |

## Quality gates (from `.agentic/quality-gates.yaml`, re-copy at execution)

coverage_new_code_pct_min 80, cognitive_complexity_max 15, method_lines_max 80, method_params_max 11, e2e_failing_tests_max 0,
vulnerable_packages 0; `dotnet build`, `dotnet test`, `dotnet format --verify-no-changes`. Measured values only. No new package
should be needed; if one is, resolve it with `dotnet add package` (hard rule 4).

## Out of scope

The interactive Maps JavaScript API map (pan/zoom, route rendering, Street View) and any key reaching the browser; the Embed API;
geocoding place names (agents send coordinates); the operator key; Azure RBAC; offline tiles; map thumbnails in chat.

## Review

Critic pass 2 on this plan (4 medium, 3 low), **all adopted**:
- M10 the share route is not covered by the poll limiter, and a shared user budget lets a share holder starve the owner → G6 explicit
  `TryAcquire`, G8 separate owner/share budgets, AC4/AC8. **Adopted.**
- M11 wrong key-logging evidence, a fake handler cannot prove "no key in logs", missing client-registration and bounded-read detail →
  G9 and step 3 (real pipeline test, exception type only, redaction pin AC9, `ResponseHeadersRead`). **Adopted.**
- M12 ADR home → its own ADR. **Adopted.**
- Lows: G7 reworded as unverified; G3 drawer and page-asset pin; two-MR split. **Adopted.**
