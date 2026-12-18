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
- **Grid to pixels.** Widget x/y/w/h are grid units; the page draws one column as 72 px and one row as 36 px on an unbounded
  board (see "Amendment: infinite board" below; the 12-column strip is only where auto-placement flows) that is panned and scaled with one CSS transform. Drag and resize snap to the grid live and write one `PATCH`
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
  image routes behind the "include html and images" switch and serve the same headers (done, see the MR-D amendment).

## Amendment (MR-D, 2026-12-13): the read-only share link

- **Shape.** The owner can share one canvas as a read-only link, the twin of ADR 0035 (chats) and ADR 0120 (fleet tasks).
  `CanvasShareDirectoryGrain` (token hash to `{UserId, CanvasId, IncludeHtmlAndImages}`) is a directory of its own: a chat or
  fleet token never resolves in it and the reverse (`CanvasShareApiTests` pins both directions). `UserCanvasSharesGrain`, one per
  user, holds the links (canvas id, RAW token, created, the switch) and keeps the directory in step in ADR 0035's orders:
  enabling writes state first and registers second, and enabling again re-registers the same token (heals a crash); **revoke,
  rotate and narrowing the switch go to the directory first** (gotchas: share link), so a crash leaves a dead or narrower link,
  never a live revoked one. Deleting a canvas removes its link first (`CanvasService.DeleteCoreAsync`), so no token outlives it and
  the directory keeps no residue. Both grains ride the shared `agent-state` provider (state names `canvas-shares`,
  `canvas-share-directory`), no new container. The switch is a plain `bool` defaulting to **false**: Cosmos omits false, so a
  document that lost the field reads as the safe value (proved in `GrainStorageSerializerTests`).
- **Owner routes** (Easy Auth default-deny, `GetUserId()`): `GET /api/canvases/{id}/share`, `PUT` (`{enabled, includeHtmlAndImages}`;
  the switch defaults to false when omitted), `POST .../share/rotate`, `DELETE .../share`. The URL is
  `{scheme}://{host}/shared/canvas.html#{token}`: the token rides the fragment, as in ADR 0035/0120.
- **Public routes** at the fixed prefix `/api/share/canvas/{token}`: the snapshot, `.../widgets/{id}/content`, `.../frame`,
  `.../image`. They are inside the `/api/share/*` wildcard Easy Auth already excludes, so there is **no Bicep, `PublicPaths` or
  `excludedPaths` change** (`PublicPathsTests` passes unchanged, and `EasyAuthExclusionTests` gained the new routes as cases). They
  SELF-ENFORCE: the token is the only credential, the owner and canvas come from the directory (never `GetUserId()`: a signed-in
  stranger sees exactly what an anonymous caller sees), and every miss is a bare 404 (unknown or revoked token, a deleted canvas,
  another canvas's widget, the switch off). The literal `canvas` segment beats the `{token}` parameter of `/api/share/{token}`,
  and the directories are disjoint, so neither route family can shadow the other. The service is resolved through
  `IServiceProvider.GetService` (gotchas: route matcher); a host without it answers 404.
- **D7 threat model: html and images are off by default.** A public link puts agent-authored content in front of a third party on
  the app's own domain. An html widget is arbitrary script under the sandbox: it cannot read the app or call out by script, but it
  can render a convincing lookalike (a "sign in again" page) and embed https pages (`frame-src https:`). An image widget makes the
  recipient's browser fetch an address the agent chose, which is a tracking pixel. So the snapshot **omits html and image widgets
  entirely** (and any kind this build does not know) unless the owner ticked "include html and images", and their `frame`, `image`
  and `content` routes 404 even when guessed. The html *source* is never served as text (only the frame route, only with the
  switch on). With the switch on, the frame carries `ArtifactCsp` verbatim through the same helpers as the owner route
  (`CanvasFrameResult`, `AddCanvasImageHeaders`), so the policy has one definition. The owner page words the risk next to the box.
  Turning the switch off takes effect at once (directory first).
- **What the snapshot carries.** An allowlist, never `CanvasWidgetRecord`: widget id, kind, title, author NAME and kind, geometry
  and rev; the canvas title, rev and whether html/images are included. No author id (an internal agent handle), no agent list, no
  key or hash, no blob key, no canvas id, no other canvas.
- **Polling, not SSE (D8, M2).** The viewer (`src/Agent42.Backend/wwwroot/shared/canvas.html` with `canvas-viewer.js` and `canvas-viewer.css`, a classic
  script like the fleet viewer, outside `SHELL` so no `CACHE` bump) polls the snapshot every 5 s with a revision check, pauses while
  the tab is hidden, backs off on errors and 429, and stops with a message on 404. A public SSE stream through Easy Auth and the
  ingress is **unmeasured** (ADR 0070 measured POST only), so the share page does not depend on one. It sends no cookie
  (`credentials: "omit"`), and `no-referrer` is correct here because it never writes. Markdown goes through DOMPurify with images,
  styles and forms forbidden; everything else is `textContent`; html is an iframe with `sandbox="allow-scripts"` and no same-origin
  grant.
- **Rate limit (rule 12).** `CanvasShareLimiter` is an in-process sliding window of 60 snapshot polls a minute per token hash
  (`CanvasLimits.MaxSharePollsPerMinutePerToken`), keyed only by a token that RESOLVED (an unknown token never creates an entry) and
  swept of empty windows; over it the route answers 429 with `Retry-After`. Each resolved poll is counted by
  `canvas.share.polls`. The content, frame and image routes are not limited: a first load fetches one per widget, and they are
  token-gated reads like ADR 0035's. It joins rule 12's process-local list beside the write limiter and the SSE hub.
- **Egress (rule 13).** Nothing is sent from the server. With the switch on, the recipient's browser loads whatever https URLs the
  agent chose, as the owner's does (MR-C).
- **Manual, post-deploy (M1, M2; the user runs them and records the result in the plan's Progress).** M1: open a share link in a
  private window and see the canvas. M2, whether a GET with `Accept: text/event-stream` streams through the ingress on an excluded
  path (the precondition for any future public SSE): the share routes are not an event stream, so this only measures headers and
  buffering on an excluded GET, e.g. `curl -sN -H "Accept: text/event-stream" -D - "https://<host>/api/share/canvas/<token>"` should
  return the snapshot JSON promptly with no sign-in redirect. A true stream needs a purpose-built probe route and is out of scope here.

## Amendment: chat tools (plan 2)

A chat can put a widget on the owner's canvas (plan `plan-canvas-chat-push`). The decision above stands; this adds a second
writer next to the keyed MCP agents. The seven points below were fixed in that plan as P1-P7.

- **P1 - The `canvas` key and three tools.** A selectable tool key `canvas` (`ToolCatalog.Canvas`, appended last) owns `canvas_list`,
  `canvas_push` and `canvas_update`. The names are in `CanvasToolLimits.ToolNames` and all map to the key, so deselecting it removes all three.
  **v1 excludes `html` and `image` from chat pushes**, enforced in the tool (`CanvasToolLimits.AllowedKinds`), not only in the description:
  a chat that has read untrusted web or email content must not put code, or an image that loads from a third party, in front of the owner
  and later share viewers. Markdown, text, status, url, table, chart and diagram are allowed.
- **P2 - Author.** A chat writes as `chat:{conversationId}` with `CanvasAuthorKind.Chat`. The id comes from the grain key, never a model
  argument; the name is the agent's name (or "Chat"), a mutable label. The chat is authorized against **any canvas of the owner**: it
  has no per-canvas grant list like a canvas agent, because the owner ticked the tool for that chat.
- **P3 - Ownership of updates.** `CanvasService` lets `Chat` and `Owner` authors change any widget (only `Agent` authors are limited to
  their own). A chat must not edit what the owner or an outside agent wrote, so `CanvasWriterAdapter` (the `ICanvasWriter` the grain
  uses) enforces "own widgets only" itself before calling the service.
- **P4 - Link.** The tool result carries plain text the model writes into its reply: `/canvas/?c={canvasId}&w={widgetId}`
  (`CanvasToolLimits.WidgetLink`). The `/canvas/` page pans to the widget and highlights it, shows a notice when the widget is gone, and
  keeps accepting the older `?canvas={id}` that the MCP results use.
- **P5 - Surfaces.** Allowed: the browser chat, chat-gateway chats (ADR 0111) and background-run children (ADR 0165). Refused: incognito
  chats (nothing may be persisted outside the conversation). Excluded: Copilot chats (their built-in shell runs unasked), fleet agents,
  and `ask_agent` over the agent MCP server (`ExcludedFromAskAgent` in `AgentToolNarrowing`, ADR 0070's surface). `/api/agent-run`
  keeps the tools, as it does the other selectable tools.
- **P6 - Per-turn cap.** At most 10 canvas writes a turn (`CanvasToolLimits.MaxPushesPerTurn`), counting successful pushes **and**
  updates, on the `TurnContext` (ADR 0106), identically for an interactive turn and a background run. The 100-widget canvas cap and the
  per-author write limiter stay as backstops.
- **P7 - `null == all` (ADR 0021).** The key is ON for a user who never pressed Save in the tools picker and for stored agents whose
  selection is null; it is OFF for anyone who ever saved a selection, until they tick it. No migration.
- **Egress (ADR 0013).** Pushed content goes to an Agent 42-owned store (the canvas grains and blob), not to a third party, so this is
  not an ADR 0013 extension. A later share link (above) is the only path that shows it to anyone else, with its own default of leaving
  out html and images.

## Amendment: quotas (plan 3, item A)

Plan 3 ("canvas hardening") was built **without production measurements**, at the owner's instruction on 2026-12-13. Every threshold
below is a default, unmeasured; revisit with the `canvas.cap.refused` and `canvas.writes.user_budget_rejected` numbers on `/dashboard`.

- **Per-user byte quota.** `CanvasLimits.MaxTotalBytesPerUser` = 100 MB of widget content across all of a user's canvases. The
  theoretical maximum is 50 canvases x 4 MB = 200 MB, so the cap actually bites. Over-cap content is **refused, never truncated**, and
  the refusal says "Delete or shrink a widget or canvas first". Deleting a widget, replacing content with smaller content, or deleting
  a canvas frees quota. Owner writes are subject to it too (it is a storage cap, not a rate limit).
- **Where the counter lives.** `CanvasIndexState.TotalBytes` (trailing `[Id(1)]`, default 0, proven on the Cosmos JSON path in
  `GrainStorageSerializerTests`) in the per-user index grain, not in process: it survives a restart and a revision-rollover overlap.
  `CanvasService` checks before the blob put and applies the delta **after** the canvas grain commit, once, so a failed put or
  grain write never moves it.
- **Self-healing instead of a transaction.** The counter write is a second grain call after the commit, so a crash between them (or a
  failed counter write, which is logged and never fails the write) leaves drift. `ReconcileBytesAsync` recomputes the sum from the
  canvas snapshots (at most 50 reads) and runs when a write would be refused (a counter that says "over" is re-derived before it is
  believed, so drift can never lock a user out) and whenever the owner page reads `GET /api/canvas-usage`. Considered and rejected:
  reserving bytes in the grain before the write (a crash between reserve and commit leaks quota permanently, with no cheap heal).
  Known limit: the check and the apply are not atomic across two canvases of one user, so concurrent writes can overshoot the cap by
  the writes in flight; the next write is refused.
- **Per-user write budget.** `CanvasUserWriteBudget`: 600 writes an hour per user across **all** of the user's agent keys and chat
  authors combined (per-key limits of 60 a minute multiply with the number of keys; this bounds the sum). Owner exempt. A refusal is
  `RateLimited`. It reuses `CanvasWriteLimiter` with an hour window.
- **Metrics.** `canvas.cap.refused` gains `cap=user-bytes`; new counter `canvas.writes.user_budget_rejected`.
- **Owner page.** `GET /api/canvas-usage` returns `{totalBytes, maxBytes, canvases, maxCanvases}`; `/canvas/` shows it as a small
  meter (`textContent` only; now in the page header's `...` menu, see the shell amendment below).
- **Rule 12.** The per-user budget window is process-local and joins the list beside the per-author write limiter. The byte counter is
  **not** on that list: it is durable on purpose (a billing-style limit must not reset on a restart).
- **Plan 3 go/no-go (S1).** A go (built without data), B go, C go (owner decision), D go but off by default behind a flag until M2 is
  run; see the plan's Progress section.

## Amendment: retention (plan 3, item B)

Built **without production measurements**, like item A, at the owner's instruction on 2026-12-13. The windows below (30, 90, 365 days) and
the sweep cadence are defaults, unmeasured; revisit them with the `canvas.retention.deleted` numbers on `/dashboard`.

- **Opt-in per canvas, default OFF.** Deleting a user's data by default is the wrong direction for a board that is about keeping
  evidence. `CanvasIndexEntry.RetentionDays` (trailing `[Id(3)]`, default 0 = off) holds the owner's choice: 0 or one of
  `CanvasRetentionLimits.Presets` (30, 90, 365). It sits on the index row, not on the canvas state, so the index grain can tell whether
  any canvas of the user has a preset without reading every canvas. Set with `PUT /api/canvases/{id}/retention` `{days}` (owner only;
  a non-preset is a 400, an agent or chat author is refused); `GET /api/canvases` carries `retentionDays`. No migration: a stored row
  reads 0.
- **Idle means all of:** a preset is set, the canvas has a recorded last write, that write is older than the window, and the canvas has
  **no share link** (a canvas somebody can open is in use). The last write is `CanvasState.LastWriteUtc` (trailing `[Id(4)]`, also on
  `CanvasSnapshot`), stamped by every committed write (create, widget add/update/move/remove, rename). **A canvas stored before the
  field has no timestamp and is treated as NOT idle** (unknown is left alone, as ADR 0140's chat sweep does), until its next write.
  Consequence worth knowing: setting a preset on such a canvas does nothing until it is written once. Open SSE subscribers are ignored
  on purpose (a tab left open must not pin a canvas forever).
- **Reminder shape (H2, ADR 0140; widened by the widget-expiry amendment below, which adds a second trigger).** One reserved reminder `__canvassweep` **per user**, on the canvas index grain (not one per canvas:
  that would multiply registrations). It is **state-driven**: registered or re-periodised when a preset is set, unregistered when the last
  preset is cleared or the last preset canvas is removed, and a **stale tick** (no preset left, e.g. a failed unregister) unregisters
  itself. Period `Clamp(shortest window / 4, 15 min, 6 h)`, which is 6 h for every shipped preset. The tick never runs a model.
- **The port.** The index grain is in Agents and cannot reach `CanvasService` (Backend), whose delete path the sweep must reuse exactly.
  `ICanvasSweeper` (Agents) is an OPTIONAL constructor parameter of the grain (a host without it still activates and its tick deletes
  nothing and unregisters nothing), implemented by `CanvasSweeper` over `CanvasService`, registered in `AddCanvasService`. The tick
  only calls `StartSweep(userId)`, which returns at once: the sweep calls back into the same index grain (remove the row, move the byte
  counter), so a tick that awaited it would wait on its own mailbox. The sweep therefore runs on its own task, one at a time per user.
- **Delete path.** `CanvasService.SweepIdleAsync` calls `DeleteCoreAsync`, the Delete button's body: share link first, grain
  `DeleteAllAsync`, byte-quota delta, blobs, index row. The idle decision is **re-made under the canvas lock** from fresh reads. The lock is
  taken without waiting: a held lock is a write (or a delete) in flight, so that canvas is **skipped** and the next tick takes it. A
  preset row whose canvas grain no longer exists (a delete that stopped half way, gotchas: a delete leaves dangling ids) is removed too.
  Only rows WITH a preset are ever examined, so an opted-out canvas is never touched.
- **Metrics.** `canvas.retention.deleted` (tag `reason` = `idle` or `dangling`).
- **Rule 12.** The per-user "sweep running" set in `CanvasSweeper` is process-local and joins the single-replica list. Two replicas
  during a rollover could both start a sweep for one user; both only call the idempotent delete, and a canvas is deleted once.
- **Not built.** Warn-before-delete, a trash or undo, and per-user defaults: a deleted canvas is gone, which is why the page shows a
  warning whenever a preset is set.

## Amendment: history/undo (plan 3, item C)

Built at the owner's instruction (go/no-go row C is an owner decision, not a metric) and, like items A and B, **without production
measurements**. `MaxRevisionsPerWidget = 10` is a default, unmeasured; revisit it with the `canvas.history.restored` count and the
`canvas.cap.refused` (`cap=bytes`, `cap=user-bytes`) numbers on `/dashboard`.

- **Decision.** The grain keeps, per widget, the current content plus the last `CanvasLimits.MaxRevisionsPerWidget - 1` (= 9)
  superseded contents instead of deleting the superseded blob. Considered and rejected: the fleet precedent of 20 versions per page
  (`ArtifactLimits.MaxVersionsPerArtifact`; a canvas has up to 100 widgets, so 20 multiplies the blob bill by 20 for little gain on a
  dashboard tile), and storing diffs (a widget is replaced whole and content is small; a diff chain is a corruption surface for nothing).
- **Shape.** `CanvasWidgetRecord.Revisions` (trailing `[Id(15)]`, a `List<CanvasRevisionRecord>`, oldest first) and
  `ContentWhenUtc` (`[Id(14)]`); `CanvasRevisionRecord` = `{Rev, ContentBlobKey, ContentBytes, AuthorId, AuthorName, AuthorKind, WhenUtc}`.
  The author is a snapshot of who wrote THAT content. No default-true bool, a `List<T>`, no collection expression into state; proven on
  the Cosmos JSON path in `GrainStorageSerializerTests` including a widget document with neither member (reads as no history). No
  migration: a widget stored before has no history, which is correct.
- **Grain item arithmetic.** A revision record is at most about 480 B serialised with `$type` (author name at its 100-character
  limit, an `.img` key; measured in `CanvasHistoryTests`). 100 widgets x 9 x 480 B is about 430 KB on top of the 100 KB of widget
  records: about 530 KB against the 2 MB item limit, and the test asserts the worst case stays under 1 MB.
- **Prune order (the fleet canvas rule, `FleetCanvas.cs`).** `CanvasGrain.TryReplaceContent` appends the superseded content to the
  list, drops the oldest entries beyond the bound from the manifest, commits, and only then returns their keys as `OrphanedBlobKeys`
  for `CanvasService` to delete. A failed delete is a tolerated, logged orphan, as for any superseded blob before.
- **Byte accounting changed.** A widget now holds `StoredBytes()` = current content + retained revisions, and that is what counts:
  the per-canvas `MaxTotalBlobBytesPerCanvas` (4 MB), the per-user counter (100 MB), `ReconcileBytesAsync`, and the canvas-delete and
  widget-remove frees. The grain reports the net change as `CanvasWriteResult.BytesDelta` and the service applies exactly that after the
  commit (an update adds the new content, a prune subtracts the dropped revisions, a remove subtracts everything). **History yields to
  the per-canvas cap**: an update that would not fit first drops that widget's oldest revisions, and is refused only if it does not fit
  even with no history of the widget; so a canvas of large widgets keeps fewer revisions and a canvas of small notes keeps all ten.
  The per-user cap does not prune: a refusal there says to delete or shrink something, and removing a widget frees its revisions. The
  pre-check subtracts the bytes the revision bound alone frees (`CanvasRevisions.BoundFreedBytes`), so a widget at its bound is not
  refused for bytes the write frees. Retained revisions of images count too (an image revision is at most 1 MB).
- **Restore is a new write.** `POST .../history/{rev}/restore` reads the retained blob, re-validates it for the widget's kind (a text
  kind through the content validator, an upload by its magic bytes and size), re-checks the user quota, puts it under a new unique
  key and commits through the same `CommitContentAsync` as any update. The result is a NEW revision attributed to the Owner (the
  widget's author becomes the owner, so the badge reads "you"); the content it replaces is retained like any other, and the revision it
  came from stays in the list. Never an in-place rewind. Consequence: **an agent that wrote the widget can no longer change it** after
  the owner restores it (D9: an agent changes only its own widgets); the owner can hand nothing back, which is the intended "taken over".
- **Owner only.** `GET /api/canvases/{id}/widgets/{wid}/history` lists `{rev, bytes, whenUtc, authorName, authorKind}` newest first
  (no blob keys, no author id); `.../history/{rev}/content` is `text/plain` with `nosniff`; `.../history/{rev}/restore` (POST) returns
  the change. Easy Auth default-deny, `GetUserId()`, another user's ids are a 404. **Choice for image revisions: the content route
  answers 404** (the page lists them without a preview; restore works), instead of a second image-serving route. An agent or chat
  author reaching the service gets the identical "no such canvas" answer, the MCP and chat tool surfaces are unchanged (a test pins
  that no tool name mentions history or restore), and the public share routes never read `Revisions` (their snapshot is an allowlist).
- **Delete.** A canvas delete (and the retention sweep, which calls the same `DeleteCoreAsync`) clears the grain, frees
  `StoredBytes()` from the counter and then deletes the whole canvas blob prefix, which covers every retained revision (they live
  under the same prefix); the grain also returns every revision key as an orphan for the keyed delete.
- **Metrics.** `canvas.history.restored`.
- **Page.** A history button on each widget header opens a History panel (own UI, `textContent` only, no browser dialogs) listing the
  current and earlier versions with author kind and name, an optional text preview, and Restore behind the page's own confirmation.
  While there the badge code was fixed to compare the author kind case-insensitively: the API sends the enum name ("Owner") and the
  page compared with "owner", so an owner badge had shown "Owner · name" and missed its colour.
- **Not built.** Agent-visible history, per-revision diffs, restoring a deleted widget, and pruning history under the per-user cap.

## Amendment: live share viewer (plan 3, item D)

- **Built OFF, without the M2 measurement.** Whether the ingress passes an SSE GET on an excluded path is still unmeasured (the M2 note
  in the MR-D amendment measured a snapshot GET, not a stream). The user decided to build it anyway, so it ships behind
  `Canvas:ShareLive:Enabled` (env `Canvas__ShareLive__Enabled=true`; default false, read per request from `IConfiguration`).
  Off, `GET /api/share/canvas/{token}/events` answers the same bare 404 as an unknown token (same body, same headers) and the snapshot JSON
  has no `live` member at all. On, the snapshot carries `live: true` and the viewer tries the stream.
- **The viewer falls back to polling, so enabling is safe.** `canvas-viewer.js` opens one `EventSource` only when the snapshot says
  `live: true`. Any error, a 404 or 429, no first event within 10 s, or a `resnapshot` that arrives within 5 s of opening returns it to
  the 5 s poll loop (which stays intact), and after two failed attempts the page polls for the rest of its life. A hidden tab closes its
  stream. A `resnapshot` later in a stream's life (age cap, overflow, switch change) is not a failure: the page polls once and reconnects.
  Deltas apply only above the revision on screen.
- **The route.** Inside the already excluded `/api/share/*` wildcard: no `excludedPaths` or public-path change (`EasyAuthExclusionTests`
  and the viewer's literal URL guard pass). It self-enforces like its siblings: the token resolves through the share directory
  (`ResolveShareAsync`, never `GetUserId()`), the service is resolved with `GetService`, every miss is a bare 404, and a connect counts
  against the per-token poll limiter. It subscribes to the same `CanvasEventHub` as the owner stream (subscribe first, then snapshot,
  drop deltas at or below the snapshot revision), so exactly-once is the hub's, not new logic. Headers: `Cache-Control: no-cache`,
  `X-Accel-Buffering: no`, `text/event-stream`.
- **Same allowlist as the snapshot.** Frames use `SharedCanvasWidgetResponse` (author name and kind, no author id, no blob key, no byte
  count). html, image and unknown kinds are dropped from the snapshot and from every delta unless the link's switch is on; the stream
  tracks which widget ids it showed so a `widget-removed` for a hidden widget is not sent either. A canvas delete ends the stream
  without a frame (the viewer's reconnect finds the 404).
- **Caps and timeouts (public, unauthenticated, so a slow-loris surface).** `CanvasShareLiveGate`: 3 streams per token
  (`CanvasLimits.MaxShareLiveStreamsPerToken`: a second tab plus a reload whose old socket is not yet noticed as dead) and 100 overall
  (`MaxShareLiveStreamsTotal`), over either a 429 with `Retry-After` and `canvas.cap.refused{cap=share-live}`; the hub's per-canvas
  and per-user caps still apply (a refusal there is the same 429). A stream lives at most 10 minutes (`ShareLiveMaxAgeSeconds`), then
  ends with a `resnapshot` and the viewer reconnects; every frame write has a 10 s deadline (`ShareLiveWriteTimeoutSeconds`), so a client
  that stops reading cannot hold the socket; a comment line every 15 s keeps the ingress from dropping a quiet stream. There is no
  separate idle timeout: a quiet canvas is a legitimate idle viewer, and the age cap plus the write deadline already bound both abuse
  shapes. `canvas.share.live.connections` (an up-down counter) shows the open streams.
- **Revoke closes open streams.** Chosen over a registry of live streams signalled from `CanvasService.Share`: every 5 s
  (`ShareLiveRecheckSeconds`) the stream re-resolves its token. A token that no longer resolves (stopped, rotated, canvas deleted, directory
  gone) ends the stream silently, so the viewer's reconnect gets the 404 and shows "revoked"; a changed html/image switch (narrowed or
  widened) sends `resnapshot` and ends, so the viewer refetches with the new shaping. Revocation still removes the directory entry first,
  so new connections fail at once; open ones end within 5 s. No code in the owner paths changed.
- **Rule 12.** The per-token and global counters and the hub subscriptions are process-local state and join the list of single-replica
  state beside the poll limiter; a restart only costs viewers a reconnect (the store stays the truth).
- **Enabling it.** Run the M2 probe against the real host with the flag on, then set the variable. The probe for a stream:
  `curl -sN -H "Accept: text/event-stream" -D - "https://<host>/api/share/canvas/<token>/events"` should answer `200`, `content-type:
  text/event-stream`, a `snapshot` event at once and a `: keep-alive` line about every 15 s (with no sign-in redirect and no buffering
  until the connection closes). If it buffers or redirects, leave the flag off: the viewer polls. That check (AC7) is manual and
  post-deploy; record the result in the plan's Progress.
- **Not built.** An explicit registry-based close (the recheck is simpler and bounded), a per-IP limit (the host sits behind the ingress,
  and the caps are per token and global), and a stream for the owner-less polling of other share kinds.

### Live share viewer: review corrections (same amendment)

These supersede the revoke and keep-alive wording above where they differ; the earlier text stays as the history of the first cut.

- **Revoke guarantee, as implemented.** The 5 s recheck alone was not enough: a hub backlog could starve it (`Task.WhenAny` favours its first
  argument) and frames could still go out for up to 5 s after a revoke. Now every hub item is preceded by a re-resolve of the token, reused
  for at most `CanvasLimits.ShareLiveResolveCacheSeconds` (1 s), and the periodic recheck is decided from elapsed time on every loop
  iteration, not from which task finished first. Guarantee: **no data frame is written more than 1 s after a stop, rotate, canvas delete or
  switch change committed, except a write already in flight**; with the cache at zero (the tests) no frame follows at all. A stopped, rotated
  or deleted link ends the stream silently; a changed switch writes one `resnapshot` and ends it. An idle stream notices within the 5 s
  recheck. Cost: two grain calls per frame at most once a second, plus two per recheck per stream.
- **Heartbeat and watchdog.** `EventSource` never exposes comment lines, so the comment keep-alive could not tell the viewer its stream was dead
  (polling is off while a stream is up). The server now sends a named `ping` event (`data: {}`, nothing else) after 15 s without a write,
  and the viewer re-arms a 40 s stall watchdog on every event (ping and snapshot included). When it fires the stream is dropped, counted as a
  failure toward the 2-failure stickiness, and polling resumes. (The `: keep-alive` comment is no longer sent; a ping is a real chunk for
  the ingress too.)
- **Default-deny shaping.** Only `widget-added`, `widget-updated` and `widget-moved` are shaped into widget frames; any other event type is
  dropped. A widget the viewer shows that becomes hidden (a kind change) is sent as `widget-removed` and forgotten, so the page cannot keep a
  stale widget.
- **Public viewers count against the owner's hub caps.** They subscribe through the same `CanvasEventHub` under the owner's user id, so they use
  the canvas's 20 slots and the owner's 50 across canvases. The per-token cap (3) bounds that for one link; the owner's own live views on the
  same canvas can be refused (a 429) when public streams fill the 20, and a link shared on many canvases can use up the owner's 50.
- **Process-local state (rule 12 list, for the parent to carry into CLAUDE.md).** `CanvasShareLiveGate` (per-token and global stream counters,
  the `canvas.share.live.connections` gauge) and the hub subscriptions of public streams join the single-replica list beside the share poll
  limiter. A restart only costs viewers a reconnect.

## Amendment: share filter is default-deny (canvas share allowlist plan)

- **Trigger.** Six more widget kinds are planned (metric, checklist, log, code, map, question). `IsShownToViewer` ended in `_ => true`, so any
  new enum member would have appeared on a public share link the moment it existed. It is now default-deny: the seven inert kinds (markdown,
  text, status, url, table, chart, diagram) are named explicitly; html and image stay behind the owner's switch (html also needs `allowHtml`,
  so the public content route never serves html source as text); every other kind returns false until its plan adds an arm. No behaviour
  change for the nine existing kinds.
- **Guards.** The decision is a function over the enum, `AgentApi.IsShown(kind, includeHtmlAndImages, allowHtml)` (public only because the
  repo has no `InternalsVisibleTo`); `IsShownToViewer(string, ...)` parses then calls it, and the snapshot and the live stream both use it.
  `Every_Kind_Has_An_Explicit_Share_Decision` enumerates `CanvasWidgetKinds.All` against an expected-visibility table, so a new member fails
  until classified; `An_Unclassified_Kind_Is_Hidden` (`(CanvasWidgetKind)999`) fails on the old `_ => true` and passes now.

## Amendment: metric widget kind (canvas widgets plan 1)

- **What.** A tenth kind, `metric` (wire name `metric`, default size 3x2): one headline number with a label, an optional unit,
  an optional change indicator and an optional sparkline. Content is JSON `{"label","value","unit","delta","good","trend"}`. `label` and
  `value` are required; `value` and `delta` are a finite number or a string; `good` is `"up"` (default) or `"down"` and colours a **numeric**
  `delta`; `trend` is an array of finite numbers. Unknown properties are ignored (as for status and table); everything else is refused, never
  truncated. No migration: kinds are stored by wire name.
- **Caps (`CanvasLimits`).** Label 100 characters, string value or delta 40, unit 16, trend 60 points, and the raw text of any number 32
  characters, so `1e999` (parses, is not finite) and a long digit run are refused.
- **Rendering.** Data-driven only: text through `textContent`, the sparkline an SVG `polyline` built with `createElementNS` from validated
  numbers, no `innerHTML`. A numeric delta gets an arrow and a good, bad or flat class; a string delta is shown verbatim and neutral (a "+5%" is
  not parsed). The renderer re-checks the trend (a restored or old row is a second path): fewer than two points draws none, a non-finite range
  draws none, a constant series draws a flat mid-line. Written twice (`canvas.js`, `canvas-viewer.js`), identical in behaviour.
- **Chat and share.** Chat-pushable (appended to `AllowedKinds` after `diagram`; inert data). Shown on a public share link with the switch off:
  an explicit arm in `AgentApi.IsShown` and a row in `Every_Kind_Has_An_Explicit_Share_Decision`. Tool descriptions carry the example and the
  limits, so `ToolSchemas.golden.txt` changed.

## Amendment: checklist widget kind (canvas widgets plan 2)

- **What.** An eleventh kind, `checklist` (wire name `checklist`, default size 4x5): what is done, running and left, for an agent that works
  for a while. Content is JSON `{"title","items":[{"text","state","note"}],"progress"}`. `items` is required, 1 to 50 entries; `text` is required
  and non-blank (200 characters), `state` is `todo`, `doing`, `done` or `failed`, `note` is optional (200), `title` is optional (100) and `progress` is
  an optional number from 0 to 1. Unknown properties are ignored; everything else is refused, never truncated, and a `progress` outside 0..1, a
  string or `1e999` is refused rather than clamped (a clamp hides an agent bug). No migration: kinds are stored by wire name.
- **Replace semantics.** An agent updates by sending the whole list again, like every other kind. A single-item update operation is out of scope
  (it would be a second write path).
- **Rendering.** Data-driven only: text through `textContent`; the state reaches a CSS class through a fixed allowlist (an unknown state renders
  as `todo`); the bar width is set through `element.style.width` from a number the renderer re-checks (finite, 0..1), because a history restore or an
  old row is a second path. Without `progress` the renderer computes done/total on the client, so the stored content is exactly what the agent sent.
  Written twice (`canvas.js`, `canvas-viewer.js`), identical in behaviour.
- **Chat and share.** Chat-pushable (appended to `AllowedKinds` after `metric`; inert data) with a positive `CanvasToolTests` row. Shown on a public
  share link with the switch off: an explicit arm in `AgentApi.IsShown` and a row in `Every_Kind_Has_An_Explicit_Share_Decision`. Tool descriptions
  carry the example and the limits, so `ToolSchemas.golden.txt` changed.

## Amendment: log widget kind, part 1 (canvas widgets plan 4)

- **What.** A twelfth kind, `log` (wire name `log`, default size 6x5): plain text, one entry per line, for an agent narrating a long run. Caps
  (`CanvasLimits`): 500 lines, 500 characters a line, 32 KB, empty or whitespace-only refused. A create or replace over a cap is **refused,
  never truncated**. Line endings are normalised in the service (`CanvasLogText.Normalize`: CRLF and a lone CR become LF) before validation and
  before byte counting, on add and update; the validator never rewrites. A later part adds an append operation (the one sanctioned rolling window).
- **No history, and the orphan rule.** A log keeps no revisions: `CanvasWidgetKinds.KeepsHistory(kindName)` is false for it, and the grain, when
  a content write supersedes a blob of such a kind, adds the superseded `ContentBlobKey` to the **orphaned** list instead of snapshotting it. Without
  that, the old blob would sit in neither the history nor `orphaned` and every write would leak a blob that no quota counts; the test asserts the
  blob store holds exactly one blob after twelve updates. The history and restore routes need no change: a log has no revisions, so the list is empty
  and a restore answers NotFound. A later no-history kind opts out through the same predicate.
- **Quota pre-check.** `CommitContentAsync` charges a no-history kind the net delta (new bytes minus current bytes), not the whole new size, so a user
  just under the cap can still replace a 32 KB log with a 32 KB log.
- **Rendering.** One element per line through `textContent` (no `innerHTML`). The widget body is the scroller: it follows the newest line while at the
  bottom and keeps the reader's place once they scroll up, across the replace a refetch does. The owner page and the viewer refetch a log at most once a
  second (a trailing fetch picks up what arrived meanwhile). Written twice (`canvas.js`, `canvas-viewer.js`), identical in behaviour.
- **Chat and share.** Chat-pushable (appended to `AllowedKinds` after `checklist`; inert data) with a positive `CanvasToolTests` row. Shown on a
  public share link with the switch off: an explicit arm in `AgentApi.IsShown` and a row in `Every_Kind_Has_An_Explicit_Share_Decision`. Tool
  descriptions carry the example and the limits, so `ToolSchemas.golden.txt` changed.

## Amendment: log widget kind, part 2: the append operation (canvas widgets plan 4)

- **What.** Appending lines to a `log` without resending it, across three surfaces: the MCP tool `canvas_append_widget(canvasId, widgetId, text)`, the
  chat's `canvas_update` gaining an optional `append` argument (exclusive with `content` and `title`, own widgets only, counted toward the per-turn
  cap, through `ICanvasWriter.AppendAsync`), and the owner route `POST /api/canvases/{id}/widgets/{widgetId}/append` `{"text"}`. It is its own tool
  because `canvas_update_widget` already has 11 parameters (a twelfth is an S107 build error) and its "Nothing to update" branch would refuse an
  append-only call. The tool is in the `McpSurfaceScope.CanvasTools` set (a tool in no set is listed nowhere).
- **The one rolling window.** `CanvasService.AppendWidgetAsync` adds the new lines, then drops the **oldest whole lines** until 500 lines and 32 KB hold
  (never mid-character, never the new text). The new text is never truncated: over 8 KB, 200 lines or a 500-character line it is refused and nothing
  changes. This is the deliberate exception to "never truncate", stated in the tool description so the agent knows old lines roll off.
- **Read-modify-write under the per-canvas lock** (`CanvasService.Append.cs`), because a chat has no read tool and two appenders must not lose a line. It
  calls `CommitContentAsync` from inside the lock (the semaphore is not reentrant, so `UpdateWidgetAsync` would deadlock). The lock is in-process only
  (rule 12), so across the two replicas of a revision rollover the commit passes `ExpectedRev` and **retries once on a Conflict** (re-read, re-compose).
  The concurrency test proves the in-process case only. The append's blob key carries a random suffix: a refused write discards its own new blob, and a
  second replica can have written the same `{rev + 1}` key, so a shared key would delete the winner's content.
- **Budgets.** An append counts toward the per-key minute limit (60) and the user's separate **append budget** (`CanvasLimits.MaxAppendsPerHourPerUser` =
  3600, `CanvasAppendBudget`, in-process, a default and unmeasured), and **not** toward the 600/h write budget, which a log appended once a second would burn
  in ten minutes. Owner appends are exempt from both. Authorization is the update rule: an agent appends only to a log it authored (D9), a chat only to a
  log it pushed (the adapter's own-widgets check), the owner to any. A widget of another kind is refused.

## Amendment: code widget kind (canvas widgets plan 5)

- **What.** A twelfth kind, `code` (wire name `code`, default size 6x6): a source snippet with syntax highlighting, or a unified diff. Content is JSON
  `{"language","code","filename"}`. `language` and `code` are required; `language` passes `ArtifactLimits.IsValidLanguage` (a shape check, not an
  allowlist) and must not be `mermaid` or `chart`; `code` is at most 2000 lines (counted after normalising line endings, a trailing newline adds none)
  inside the global 64 KB; `filename` is an optional caption of at most 200 characters. Over a cap is refused, never truncated. `language: "diff"` is a
  unified diff and `"text"` is no highlighting.
- **The trap, closed twice.** `Agent42Rich.enhance` turns `pre > code.language-mermaid` into a diagram and `language-chart` into a Chart.js chart, so a
  "code" widget could draw one from agent text past those kinds' limits. The validator refuses the two languages, and both renderers never pass them (or any
  name `hljs.getLanguage` does not know, so no `highlightAuto` on agent text) to `enhance`: they render `language-plaintext` instead.
- **Highlighting adds no `innerHTML` site.** The renderers build a `pre > code.language-X` with `textContent` and let `richtext.js` highlight it; the
  `innerHTML` that holds highlight.js's escaped output lives in `richtext.js`, outside the single-`innerHTML` pins of `canvas.js` and
  `canvas-viewer.js`. The owner page (`src/Agent42.Backend/wwwroot/canvas/index.html`) now loads same-origin `highlight.min.js` and the two theme stylesheets (the share viewer already
  did); there is no new third-party origin and no new egress.
- **Diffs** are classified by our own renderer, one element per line via `textContent`. File headers (`diff `, `---`, `+++`, `index `) count only before the
  first `@@`, so a removed line whose text starts with `--` stays a removed line.
- **P1 reconciled.** The chat-allowlist rule (P1 above) kept "code" out of a chat's reach because a chat that read untrusted content must not put
  something executable in front of the owner. It meant executable content, which is the `html` kind. A `code` widget is inert text that is never run, so it
  is chat-pushable (appended to `AllowedKinds` after `log`) and shown on a public share link with the switch off (an explicit arm in `AgentApi.IsShown` and a
  row in `Every_Kind_Has_An_Explicit_Share_Decision`).
- **Also in this change.** The merged checklist renderer and its CSS were present twice in `canvas.js`, `canvas-viewer.js` and both canvas CSS files
  (identical copies, the later one winning); the duplicates are removed.

## Amendment: agent guide, MCP instructions and setup prompt

Outside agents had to be pointed at the repo to learn the canvas. Three additions, no change to the canvas model.

- **A public guide at `GET /shared/canvas-agent-guide.md`.** `/shared/*` is already an Easy Auth excluded entry and a `PublicPaths` entry (ADR 0035/0042),
  so the path needs **no Bicep or `PublicPaths` change** (the alternative, an exact entry under the owner-gated `/canvas/`, would have been a Bicep change that
  deploys on merge). It is the first *dynamic* route under `/shared`, which was static assets only: it serves ONE embedded document
  (`src/Agent42.Backend/Canvas/canvas-agent-guide.md`, one source of truth; `ONBOARDING.md` is a pointer), GET and HEAD only, no input, never `GetUserId()`, `text/markdown`,
  `Cache-Control: public, max-age=300`, `nosniff`. **Exposure note:** it is a public, unauthenticated page; it carries no secret and no tenant value
  (`<host>` stays generic, a test checks it) and reveals only how the canvas MCP surface works, which the MCP tool list shows to any key holder anyway.
  `CanvasAgentGuideContentTests` fail when a canvas tool name or widget kind is missing from the guide.
- **MCP `instructions` on the canvas prefix only**, set in the existing `ConfigureSessionOptions` hook (`McpSurfaceScope.NarrowAsync`) on every call and
  null elsewhere, so the agent MCP surface (one shared server) never carries them. Measured on ModelContextProtocol.AspNetCore 2.4.1: the stateless
  transport runs the hook per request and the `initialize` result carries `instructions` on `/api/canvas-mcp` and none on `/api/agent-mcp`, interleaved
  (`CanvasMcpInstructionsTests`). Only cross-tool conventions, no tool descriptions, and the guide as a host-relative path.
- **"Copy setup prompt"** in the Agents drawer, next to the one-time key: on click, the MCP URL, the `X-Api-Key` line and the guide URL go to the clipboard.
  The key never leaves the page (no log, storage or request), and no new `innerHTML` site.
- The service worker has no `/shared` guard, so a browser with the SW may show a stale guide for one request; outside agents do not use it. Not guarded.

## Amendment: widget expiry (opt-in, per widget)

An opt-in "remove after N hours" per widget, enforced by the same `__canvassweep` reminder. **The default for every widget, old and new,
is no expiry: nothing is removed unless somebody asked.** Built without production data; the 15-minute granularity and the 8760 h ceiling
are defaults. Decisions:

1. **Two new fields, not `ExpiresUtc`.** `CanvasWidgetRecord.ExpiresUtc` is a *question's* answer deadline and leaves the widget standing
   (ADR 0168); `ToWidgetResponse` branches on it to mean "is a question". The lifetime is `ExpireAfterHours` `[Id(21)]` (0 = never) and
   `RemoveAfterUtc` `[Id(22)]` (`default` = no deadline, never `MinValue`). No migration.
2. **Sliding.** A content write (add, update, append, restore) re-stamps `RemoveAfterUtc = now + hours`; a title edit or a move does not.
   Setting a TTL on an existing widget arms it from now at once; 0 clears both fields. Rationale: "stale if nobody refreshed it".
3. **Hours, 1 to 8760.** Removal is up to one sweep period (15 min) late and an expired-but-unswept widget is still shown (the UI shows
   the deadline). No read-time hiding.
4. **Who sets it.** Owner any widget (`PATCH` `expireAfterHours`, widget header menu); an agent over MCP via `expireAfterHours` on
   `canvas_add_widget` and the new `canvas_set_widget_expiry` (`canvas_update_widget` is at the 11-parameter S107 limit); a chat via
   `expireAfterHours` on `canvas_push` / `canvas_update` (own widgets only, the port's rule). **Accepted simplification:** an agent that
   still owns a widget can clear a TTL the owner set; the owner can set it again.
5. **Not on a `question`** (`Invalid`): it has its own deadline and an agent may be waiting on it.
6. **One reminder, two triggers.** `CanvasIndexEntry.NextWidgetExpiryUtc` `[Id(4)]` is the canvas's earliest deadline. The reminder
   exists while any canvas has a retention preset OR a deadline; the period is 15 min with a deadline, `SweepPeriod(window)` for a
   preset alone, the smaller of both. The registered period is kept in `CanvasIndexState.SweepPeriodSeconds` `[Id(2)]` (Orleans cannot read
   it back), so a reconcile touches the reminder table only when it is missing or the period changed.
7. **Index row maintenance.** The service writes the row inside the canvas lock, only when the new deadline is EARLIER than the stored one
   (or none stored); a slide later or a clear writes nothing. A too-early row costs a visit that recomputes it; a too-late row leaves a
   widget lingering, so only the sweep's visit raises or clears it, and every visit writes the recomputed value back (self-heal).
8. **Sweep.** A tick visits only canvases with a preset or a deadline that has passed. Under the same non-waiting canvas lock the idle
   sweep uses, `ICanvasGrain.ExpireWidgetsAsync(now)` removes every due widget in ONE write, re-checking the deadline itself (a TTL slid or
   cleared since the list wins), and does **not** touch `LastWriteUtc` (a system removal is nobody's write, else expiring tiles would keep a
   canvas with a retention preset from ever going idle). The rev moves by the number removed so each `widget-removed` event owns a rev. A
   canvas whose retention window also passed is deleted whole first.
9. **Share link and SSE.** `widget-removed` is unchanged; neither field is in the share snapshot allowlist.
10. **Metric** `canvas.widget.expired`; `canvas.retention.deleted` stays whole-canvas only.

Because the reminder now also exists for widget deadlines, the sentence in the retention amendment that it exists only while a canvas has a
retention preset is superseded by decision 6.

## Amendment: the owner page adopts the chat/fleet shell (plan canvas-chat-fleet-look)

The owner page `/canvas/` used one wrapping top bar with about 14 controls and a `<select>` of canvases. It now has the frame chat and
`/fleet/` share: a 264px sidebar (brand, `+ New canvas`, a searchable list of canvases, an icon footer with Back to chat, Canvas agents and
Maps key), a page header (serif title, click to rename; zoom; Share; a `...` menu holding Rename, Delete, the Auto-delete select with its
warning, and the usage meter) and, under 760px, a hamburger bar with the sidebar as a flyout.

1. **One source of shell rules.** `src/Agent42.Backend/wwwroot/shared/shell.css` holds the tokens (`--panel`, `--text`, `--serif`, `--radius`, …), resets, the
   `.btn` family, `.conn`, `.banner`, the sidebar, the `...` menu and the mobile flyout. `fleet.css` and `canvas.css` keep their own
   rules (the four list-row rules are duplicated in `canvas.css`). Link order is `themes.css`, `shell.css`, the page's css. Rules moved verbatim, including the misnamed `.fleet__mark`.
2. **Public-path and cache consequences: none.** `shell.css` is pure CSS with no data, so `/shared/` (the excluded public path) is a safe
   home, and it stays out of the service worker's `SHELL` (`/canvas` and `/fleet` are skipped by the worker). No `CACHE` bump.
3. **Only chrome changed.** Every id `canvas.js` binds survives except `canvasSelect`; the sidebar titles and the page title are set with
   `textContent`. The Escape ranking is: `...` menu, mobile nav, history, maps, agents drawer, share. A `<details>` closes on outside click
   and Escape through page code, not by itself.
4. **Out of scope and unchanged:** the public share viewer (`src/Agent42.Backend/wwwroot/shared/canvas.html`, `canvas-viewer.*`), the widget renderers, every API.
   Widgets only got a softer look (12px radius, soft border, pill kind badge).

## Amendment: widget tags, times and group by tag (plan canvas-widget-tags)

A canvas fills up with widgets from several agents and chats and the owner could only find things by panning. Every widget now has
optional **tags** and **created / updated times**, the owner page can **filter** by tag, and a **By tag** view groups the board.

1. **Tags are optional, normalised on the server and refused rather than cut.** `CanvasTags.Normalize`: trim, lower-case (invariant), runs of
   whitespace become `-`, empties and later duplicates dropped (order kept), then only letters, digits and `- _ . : /`. More than 8 tags,
   a tag over 32 characters or any other character is refused (`CanvasLimits.MaxTagsPerWidget`, `MaxTagChars`). Tags are untrusted agent
   text: set as `textContent` everywhere and matched by exact string, never put in a selector or markup. Three trailing fields on
   `CanvasWidgetRecord` (`CreatedUtc [Id(23)]`, `Tags [Id(24)]`, `TagsOwnerSet [Id(25)]`), no migration.
2. **Times.** "Updated" is the last CONTENT write (`ContentWhenUtc`, already stamped by add, update, append and restore): a title edit, a move
   and a tag edit do not move it. `CreatedUtc` is new; a widget stored before it has `default`, which every response sends as absent and the
   page shows as no "created" line.
3. **Agents tag in a second call.** `canvas_add_widget` and `canvas_update_widget` are at the 11-parameter S107 ceiling, so neither takes
   `tags`: the new MCP tool `canvas_set_widget_tags` (own widgets, replaces the whole list, `[]` clears) is the same answer widget expiry
   gave. The chat tools `canvas_push` and `canvas_update` have room and take `tags` (a combined update runs content, then tags, then the
   lifetime). `canvas_get` takes an optional `tags` filter (match any, an invalid tag is refused, content read only for matches) and
   reports `tags`, `createdUtc`, `updatedUtc`. Fleet agents and `ask_agent` still get no canvas tool.
4. **The owner's edit wins, and clearing hands control back.** An Owner tag write sets `TagsOwnerSet` to "the list is not empty". While it
   is set an Agent or Chat tag write is `CanvasWriteStatus.TagsLocked` (outcome `Forbidden`, "The owner set this widget's tags; only they can
   change them."); in a combined chat `canvas_update` the content and the lifetime still land and the result carries the note "Tags not
   changed: the owner set them." Add-time tags from an agent are always accepted. A restore or any content write never touches tags.
5. **Rate limit and idle clock.** An Owner write is never rate limited or budget-counted (`AcquireWrite`, unchanged); an Agent or Chat tag write
   goes through the gate like every write. A tag write by anyone moves `LastWriteUtc` (it resets idle-canvas retention), as setting an expiry does.
6. **Share link.** Tags and both times are added to the share allowlist on purpose (`SharedCanvasWidgetResponse.From` builds both the snapshot
   and the live `widget-*` events); absent when empty or unknown. The public viewer shows them as text and has no filter or grouping.
7. **The owner page.** Tag chips on each widget (a click toggles the filter), a "updated 5 min ago" line (absolute created and updated in the
   tooltip; one 60 s interval rewrites the text only), a `#` button (comma separated; the server's normalised answer is shown), and a filter
   bar (one chip per tag with counts, match any, Clear, "Showing n of m", hidden when nothing is tagged). Filtering sets `hidden` and never
   changes geometry.
8. **Group by tag is a separate, read-only view, and a widget appears under its FIRST tag only.** The board is a free-form pan/zoom grid
   (stored `x/y/w/h`), so grouping cannot reorder anything: `groupLayout` computes a virtual position per widget (groups by tag name,
   `untagged` last, widgets in stored reading order flowed across the 12 columns at their stored size, a header band with name, count and a
   collapse toggle per group). Rendering one widget under every tag was rejected: `S.widgets` holds ONE live DOM element per widget
   (chart instances, sandboxed html frames, answer forms), so a copy would be a second live element. Tag ORDER is therefore meaningful; the
   filter chips still match any tag. While grouped, drag, resize and the placement PATCH are disabled and nothing writes `x/y`; switching
   back restores the stored board exactly. The view and the collapsed groups persist per canvas in `localStorage`.
9. **No `sw.js` `CACHE` bump.** `wwwroot/canvas/` and `wwwroot/shared/` are outside the `wwwroot/js/` shell and the worker skips `/canvas*`.

Not built: a tag listing or filter on `canvas_list`, a tag rename or merge tool, a vocabulary or suggestions, colours, nested tags, filtering
or grouping on the share viewer, a widget under every tag, drag between groups.

## Amendment: infinite board (2026-12-18)

The board was a bounded strip: `x` was clamped to `0..12-w`, `y` to `0..10000`, and a widget could not be wider than the strip. The owner wanted a
Miro-like board, so positions and sizes are no longer confined. The new range is a strict superset of the old one, so stored widgets stay valid and
nothing migrates (no new persisted field, cross-cutting rule 2 is not triggered; a negative `x` round-trips on the Cosmos JSON path,
`GrainStorageSerializerTests`).

1. **One range rule.** `CanvasRect.IsWithinLimits()` is the only check: `x` and `y` within +/-`CanvasLimits.MaxCoordinate` (10 000, symmetric: at 72 x 36 px
   a cell that is 720 k x 360 k px on the page, well under Chrome's layout limit; 100 000 was rejected as risky), width 1 to `MaxWidgetWidth` (60), height 1
   to `MaxWidgetHeight` (60, was 40). The grain's move and the service's add both call it, so they cannot drift (they were two copies of the strip rule).
   The refusal text an MCP agent reads names the ranges.
2. **Auto-placement keeps flowing in the strip.** An agent that omits `x`/`y` sees no change: first fit in columns 0 to 11, rows downward, never negative
   (candidates are filtered at `>= 0`, so a widget at a negative position cannot drag the flow out of the strip). A widget wider than the strip falls back to
   column 0 below the lowest widget. `AutoPlace` now returns null when the result lies outside the range, and the service refuses it (an auto-placed
   rect used to skip the range check). `GridColumns` keeps its name but means "flow columns".
3. **Owner page.** Drag and resize clamp only to the limits above (constants mirrored in `canvas.js` with a pointer at `CanvasLimits`). A chat link pans the
   widget into view on both axes. Fit all and the dot grid are from the client-only polish (#398). The group-by-tag view stays a read-only 12-column strip:
   a wider widget is shown at the strip's width there, never written back.
4. **Share viewer.** The world is the widgets' bounding box (at least 12 columns wide), every widget is drawn relative to its top-left corner, and the scale
   never drops below 0.25; beyond that the stage scrolls sideways. A transform does not shrink a scroll container's extent (measured: `scrollWidth` stayed at
   the unscaled width), so a `#sizer` box of the scaled size defines the extent and clips the world. Which widgets are shown is still decided by kind only
   (`IsShown`), so geometry cannot reveal an html widget (`Share_HidesHtml_AtUnusualGeometry`).
5. **Agent-facing text.** The tool descriptions, the MCP parameter descriptions and the agent guide ("Position and size") no longer say "12-column grid".
6. **No `sw.js` `CACHE` bump.** Only `wwwroot/canvas/` and `wwwroot/shared/` changed.

Not built: connectors, multi-select, undo, a minimap, snapping toggles, making group-by-tag spatial.

## Amendment: sub-actors under one key (2026-12-18)

A session with sub-agents, or several terminals on one key, was one author and one avatar. An agent may now name a display-only **actor** under its key.

- **A label, never a principal.** `CanvasAuthor` gains a trailing `Actor`; the id stays the key's agent id, so `MayAccessAsync`, widget ownership, the per-key
  minute limit, the per-user hourly budget, `canvas_get_answer` (author-only) and the answer binding all still key off `author.Id`. All actors of a key share the
  key's limits, and any actor of a key may change any widget of that key. Rejected: an author id of `{key}/{actor}` (it would break every id comparison above).
- **Input.** An optional `actor` argument on `canvas_add_widget`, `canvas_update_widget` and `canvas_append_widget` (the only writes that stamp or report an actor),
  and an optional `X-Canvas-Actor` request header as the connection's default; the argument wins. Read tools, set-tags, set-expiry, remove and create take none. The header
  is a label like the argument, not a credential: the key stays the only credential (a bad header is an in-band refusal on the tool, never a 401).
- **One normaliser** (`CanvasActors.Normalize`): trimmed, inner whitespace collapsed, at most 24 characters, letters, digits, space and `- _ .`, control characters
  refused (not folded); a bad label is REFUSED in band, never truncated. Avatars compare it case-insensitively.
- **Stored once, like the author name.** `CanvasWidgetRecord.Actor` (`[Id(26)]`, default empty, no migration, proven on the Cosmos JSON path) is the CREATOR's actor; an update never
  restamps it, and the owner restore clears it (the owner becomes the author). The writer of a change travels on `CanvasEvent.WriterActor` (not persisted) for the office only.
  The owner API's widget response carries `actor` and the owner page shows `name / actor`. The public share snapshot allowlist is unchanged (it never carried it).
- **`canvas_retire_actor(actor)`** reports the actor done to the office and touches no widget, canvas or limiter. Accepted cost: it is not rate-limited, so a key holder can fan `done` signals for an actor it just made; the hub caps (8 per key, a refused retire for an actor not shown) and the bounded subscriber queues contain it.
- **Interface cost.** `CanvasMcpTools` became an instance type with a constructor-injected `IHttpContextAccessor` so `canvas_add_widget` and `canvas_update_widget` stay at the
  11-parameter ceiling (S107) with the new argument; they now have no headroom left while the gate ratchets down.
- **Not changed:** key and agent creation (owner only), Bicep, `excludedPaths`, `sw.js`.
