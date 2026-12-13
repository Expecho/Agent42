---
id: 0166
date: 2026-12-12
status: accepted
tags: [canvas, mcp, api-keys, public-endpoint, blob, grains, sse, single-replica, egress]
supersedes: []
extends: [0022, 0070, 0102]
amends: []
---

# A user-owned Canvas that external agents write to over a keyed MCP endpoint

## Context
Chat artifacts (ADR 0084) and the fleet canvas (ADR 0102) belong to one conversation or one task. An agent that does **not**
run inside Agent 42 (Claude Code, Copilot, a script) has nowhere to put a chart, table or status where the user looks. Decided
with the user on 2026-12-12 (plan `plan-canvas.md`, D1-D9). This ADR covers the backend and MCP surface (MR-A); the owner
page, html/image widgets and the share link are recorded as amendments to it when they land.

## Decision
**A user owns named canvases and named canvas agents. Each canvas agent has one API key and an access list of canvases; it
adds widgets over MCP at `/api/canvas-mcp`. Every widget records its author, taken from the key and never from an argument.**

1. **Credentials.** `sk_canvas_…` keys (`ApiKey.Generate(prefix)`), SHA-256 hash only persisted, raw key shown once. Own
   directory grain type `CanvasKeyDirectoryGrain` (hash → `{UserId, AgentId}`) so a stored-agent key never resolves here and
   vice versa (gotchas: one directory grain per credential namespace). Mint/regenerate/delete keep the ADR 0022 order
   (regenerate deregisters the OLD hash first; delete writes the registry first). Header `X-Api-Key`.
2. **One MCP server, two surfaces.** Measured on `ModelContextProtocol.AspNetCore` 2.4.1: a second `AddMcpServer()` silently
   leaks every tool onto every `MapMcp` prefix. `AddAgentMcpServer()` stays the only `AddMcpServer()` call; the tool
   collection is narrowed per request by an explicit three-way name-set decision (`McpSurfaceScope`: canvas path → the six
   canvas tools, agent path → `ask_agent`, anything else → none, never fail-open). `CanvasMcpTools` resolves `CanvasService`
   lazily from the request because a service-typed parameter missing from a host's container would be read as a tool argument.
   Two `MapMcp(` call sites exist, pinned by name in `ProjectLayoutTests`.
3. **Public endpoint, self-enforced.** `/api/canvas-mcp` and `/api/canvas-mcp/*` are in Bicep `excludedPaths` and
   `PublicPaths` (equality pinned). `CanvasMcpKeyGate` runs above static files, answers one uniform 401, resolves the owner
   from the directory (never `GetUserId()`), and an agent without access to a canvas gets the same "Canvas not found." as for an
   unknown id.
4. **Storage.** Metadata (widget records, positions, rev) in `CanvasGrain` on the shared `agent-state` provider (no new Cosmos
   container); widget content in Blob container `canvas` (`ICanvasBlobs`; Azure, local file and in-memory adapters). Content is
   under a unique key per write (`{user}/{canvas}/{widget}/{rev}`): blob put → grain commit → publish → delete the superseded
   blob. A failed put or grain write leaves the previous content served; a stray blob is a tolerated orphan, removed with the
   canvas (delete by prefix). Grains never touch Blob; they return `OrphanedBlobKeys`.
5. **One writer.** `CanvasService` is the only writer; every write takes a `CanvasAuthor(Id, Name, Kind = Agent|Owner|Chat)`.
   D9: an agent changes only its own widgets; the owner and a chat author change any. Writes are serialised per canvas by an
   in-process lock, which keeps publish order equal to rev order and prevents `{widget}/{rev}` blob-key collisions.
6. **Live view.** `CanvasEventHub` fans out in-process (subscribe first, then snapshot; deltas carry `Rev`, the client drops
   `<= snapshot.Rev`; a full bounded queue detaches the subscriber and yields a `resnapshot`). Owner SSE events: `snapshot`,
   `widget-added|updated|moved|removed`, `canvas-renamed`, `canvas-deleted`, `resnapshot`; 15 s keep-alive. Viewer cap refusal is
   429, a data-cap refusal 409.
7. **Limits** (`CanvasLimits`, each with its rationale in the doc comment): 50 canvases/user, 20 agents/user, 100 widgets/canvas,
   64 KB content (8 KB text, 20 KB diagram), 1 MB image, 4 MB blobs/canvas, 60 agent writes/min/key. All sized so the index,
   registry and canvas grain stay far under the 2 MB item limit. Over-cap content is refused, never truncated. Owner writes are
   exempt from the rate limit so dragging is never throttled.
8. **Wire shapes.** status `{"state","label","detail?"}`; table `{"columns","rows"}`; chart a plain-JSON Chart.js config;
   image `{"url"}` xor `{"blobId"}` (blob upload arrives with MR-C); url/markdown/text/html/diagram are plain strings.

## Alternatives considered
- Second `AddMcpServer()` for the canvas prefix: leaks tools, rejected by measurement (spike S0).
- Reuse the stored-agent key and directory: crosses credential namespaces; a canvas key must not run agents.
- Whole canvas in one Cosmos item: 100 widgets × 64 KB exceeds the 2 MB limit.
- Author as a tool argument: forgeable; the key is the only trustworthy identity.

## Consequences
- Rule 12 grows: the per-author write limiter, the SSE hub with its subscriber caps and the per-canvas write locks are
  in-process and rely on the single replica. During a rollover overlap the grain's `ExpectedRev` and unique blob keys are the
  cross-replica backstop.
- Rule 13 (egress): MR-A is inbound only. `<img src=https>` and the html widget's `frame-src https:` are viewer-side third-party
  loads, recorded when those widgets land.
- A stray blob after a failed grain write is not swept until the canvas is deleted.
- Metrics (`canvas.writes.rate_limited`, `canvas.cap.refused`, `canvas.share.polls`) give the data plan 3 needs.

## Amendment (MR-B, 2026-12-12): the owner page `/canvas/`
- **Shape.** `wwwroot/canvas/{index.html,canvas.js,canvas.css}`, classic scripts like `/fleet/` (no ES modules, no `wwwroot/js`
  change), Easy Auth default-deny, `sw.js` bypasses `/canvas` and `CACHE` moved to v108. `<meta name="referrer" content="same-origin">`,
  not `no-referrer`: the page PATCHes and DELETEs, and `Origin: null` makes Easy Auth answer a bare 403.
- **Grid to pixels.** Widget x/y/w/h are grid units; the page draws one column as 72 px and one row as 36 px inside a 12-column
  world (864 px wide) that is panned and scaled with one CSS transform. Drag and resize snap to the grid live and write one `PATCH`
  on release (optimistic; a refused write puts the widget back). While a gesture or a placement write is in flight, a stream delta
  never moves that widget; the `PATCH` response is applied last.
- **Live view.** `EventSource` on `/api/canvases/{id}/events`; the snapshot is the initial load (no separate GET), any delta at or
  below the snapshot revision is dropped, `resnapshot` reconnects at once, an error reconnects with 1, 2, 4 ... 30 s backoff and a GET
  probe that tells a deleted canvas (404) from a network drop.
- **Rendering of agent content.** Markdown only through `DOMPurify.sanitize(marked.parse(...))` with images, styles and form
  controls forbidden and every link `target=_blank rel="noopener noreferrer"`; text, status, table and url through `textContent`
  (url: http and https only); chart and diagram as a code block handed to `Agent42Rich.enhance`; image only for an `https` URL, with
  `referrerpolicy="no-referrer"` (the viewer-side third-party load rule 13 names); html and uploaded-image (`blobId`) widgets show a
  placeholder until MR-C. Markdown images are dropped so a widget cannot plant a tracking pixel the page did not choose.
- **Author badge.** Per widget: the author kind and name, plus the last four characters of the author id when two different ids on
  the canvas share a name and kind; the full id is the tooltip. The colour comes from a hash of the id, so two same-named agents
  also look different.
- **Agents drawer.** Create, edit grants (all canvases or a list, may create), regenerate key and delete, all through the owner
  API and the page's own dialog (no `window.confirm`). A raw key lives in one JS variable until the owner dismisses it or closes the
  drawer; it is never put in storage or the URL.

## Amendment (MR-C, 2026-12-13): html widgets and uploaded images

- **The frame route.** `GET /api/canvases/{id}/widgets/{widgetId}/frame` serves an html widget as a page for a sandboxed
  iframe. It calls the artifact helpers (`AddArtifactHeaders`, which writes `ArtifactCsp` verbatim, `nosniff`, `no-referrer` and
  `Cache-Control: private, no-store`; `ArtifactTheme.Apply`) rather than a copy: both routes are `AgentApi` partials, so the
  policy has one definition and ADR 0084's analysis (the response header is the safety, `sandbox` without `allow-same-origin` gives
  an opaque origin even as a top-level page, `connect-src 'none'` and `form-action 'none'`) holds unchanged. The headers go on every
  response including the 404s. Owner only (Easy Auth default-deny, `GetUserId()`); a widget that is not html, another canvas or
  another user is a 404. The page puts the iframe in with `sandbox="allow-scripts"` and `referrerpolicy="no-referrer"`, never
  `srcdoc`, never `allow-same-origin`, and passes the page's theme and palette as query parameters, as the artifact pane does.
- **Egress (rule 13).** The artifact policy's `frame-src https:` is kept, so an html widget can embed any https page, and an
  `<img src="https://...">` image widget makes the VIEWER's browser load a third-party URL. Both are viewer-side third-party loads
  the owner's agent chose; the image carries `referrerpolicy="no-referrer"`, the html frame has `connect-src 'none'` so it cannot
  send data out by script (self-navigation stays the accepted residual from ADR 0084). Nothing server-side fetches either URL.
- **Uploaded images.** `canvas_add_widget` / `canvas_update_widget` take `imageBase64` (a `data:image/...;base64,` prefix is
  tolerated, any mime hint is ignored). The bytes are classified by magic number: PNG, JPEG, GIF and WebP only. **SVG is refused**,
  including SVG behind an image label: an SVG is an active document (script, external references), an `<img>` of one is a second
  place to get containment wrong, and a dashboard tile does not need vectors (use a diagram or an html widget for those, which run
  under the sandbox). Caps: 1 MB decoded per image (`CanvasLimits.MaxImageBytes`, refused, never resized) and the existing 4 MB
  per canvas, enforced by the grain on `ContentBytes`.
- **Storage.** The widget's content blob IS the image bytes, under the usual unique key with an `.img` suffix
  (`CanvasKeys.ImageBlobKey`); the suffix is what marks a widget as an uploaded image, so there is no new persisted field. The
  grain's existing orphan handling therefore deletes the old bytes on replace, on remove and on canvas delete (prefix delete). The
  widget's readable content (`canvas_get`, the content route) is synthesised as `{"blobId":"<widgetId>"}`, the form the validator
  already defines; sending a `blobId` as content is refused, since it could only be a claim on bytes that are not yours.
- **The image route.** `GET /api/canvases/{id}/widgets/{widgetId}/image` (owner) returns the bytes with the `Content-Type` sniffed
  from them at serve time (never stored or client-supplied), `nosniff`, `Cache-Control: private, no-store` and a
  `sandbox; default-src 'none'` CSP in case it is opened top-level. A url image, another kind, another canvas or another user is a 404.
- **Not changed.** The artifact routes, their tests and the share routes. The public canvas share (MR-D) must put the html frame and
  image routes behind the "include html and images" switch and serve the same headers.
