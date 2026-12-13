# Plan — Canvas: user-owned shared boards written by external agents over MCP

planned-against: main @ 96a2fb5

> Label scheme: **K#** = key finding (with evidence), **S#** = step, **AC#** = acceptance criterion, **D#** = decision taken
> with the user. ADR number for this feature is **0166** (next free on `main` at plan time; re-take it from `origin/main`
> just before merge, `.agentic/decisions/README.md`).

## Overview

Add a standalone **Canvas**: a user owns named canvases; the user creates named **canvas agents** (identities with an API
key each); *external* agents (Claude Code, Copilot, scripts, anything speaking MCP streamable HTTP, not running inside
Agent 42) add widgets to a canvas through a dedicated MCP endpoint. Several named agents write to the **same** canvas and
every widget records which agent authored it. The owner views and arranges the canvas on its own page `/canvas/`
(free-positioned infinite canvas, live over SSE) and may publish a read-only share link. The chat UI never shows the
canvas. Why now: Agent 42 has chat artifacts (ADR 0084) and the fleet canvas (ADR 0102), both tied to one conversation or
task; there is nowhere for an agent *outside* Agent 42 to put charts, tables, status and diagrams where the user looks.

## Decisions taken in the planning interview (2026-12-12)

- **D1** External agents authenticate with API keys (ADR 0022 shape); the endpoint self-enforces, fails closed, and takes
  the userId from the key's directory grain, never `GetUserId()` (cross-cutting rule 4).
- **D2** Chat UI does not show the canvas. Any Agent 42 chat → canvas push, and the chat link to it, is a **follow-up
  plan**, not this one (the service layer in S5 is written so a tool can call it later).
- **D3** Users create canvases and **canvas agents**. One key per agent, with an **access list of canvases** (or "all").
  Authorship is authenticated: the author name comes from the key, never from a tool argument. *(User confirmed the
  explanation of this scope with "yes"; it was my recommended option. Re-confirm at approval.)*
- **D4** Widget kinds: markdown, text, status, url (link card), table, chart (declarative Chart.js spec), diagram
  (mermaid), image, html (arbitrary code, sandboxed).
- **D5** Layout is a **free-positioned infinite canvas** (x/y/w/h per widget, pan, zoom, drag, resize). The agent need not
  supply a position: the server auto-places.
- **D6** Images: **base64 upload via MCP (size-capped, stored in Blob) or an https URL** the viewer's browser loads. The
  server never fetches a URL.
- **D7** Access: owner via normal sign-in, **plus an owner-toggled read-only share link** (ADR 0035 shape). Because a share
  link puts agent-authored content in front of third parties on the app's domain, **html and image widgets are hidden from
  the share view unless the owner ticks "include html and images" when enabling the link (default off)**; the ADR records
  the phishing-lookalike and tracking-pixel threat model behind that default.
- **D8** (mine, flag if you disagree) Live SSE for the owner page only; the share viewer **polls** a snapshot (public SSE
  through Easy Auth is unmeasured in prod). No retention sweep: hard caps plus explicit delete bound growth.
- **D9** (mine) An agent may update/remove only widgets it authored; the owner can change or delete anything.

## Affected areas

New folders/files (flat namespace, feature folders, ADR 0039/0040): `src/Agent42.Agents/Canvas/` (limits, widget kinds,
validator, layout, grains, blob seam, in-memory blobs), `src/Agent42.Backend/Canvas/` (service, event hub, owner API
partial `AgentApi.Canvas.cs`, MCP registration + key gate + tools, frame/image routes, share routes, Azure blobs),
`src/Agent42.Backend/Storage/FileCanvasBlobs.cs`, `src/Agent42.Backend/wwwroot/canvas/` (page), `wwwroot/shared/canvas.html`
(share viewer), tests under `tests/Agent42.Tests/` and `tests/e2e`.

Touched existing files (all verified present at plan time): `src/Agent42.Backend/Program.cs` (MCP wiring beside
`:181/:315/:336`), `tools/Agent42.DevHost/Program.cs` (mirror, beside `:258/:286/:299`),
`tests/Agent42.Tests/ProjectLayoutTests.cs` (amend, see S6), `src/Agent42.Backend/Auth/PublicPaths.cs`, `infra/modules/container-app.bicep` (`excludedPaths`, ~`:512`),
`infra/modules/storage.bicep` (new container), `src/Agent42.Backend/Storage/LocalStorageRegistration.cs`,
`src/Agent42.Backend/Api/AgentApi.cs` (`MapAgentApi` calls the new partial), `src/Agent42.Backend/Artifacts/AgentApi.Artifacts.cs`
(share `ArtifactCsp`/`AddArtifactHeaders`/`ArtifactTheme` helpers, no behaviour change), `src/Agent42.Agents/StoredAgents/ApiKey.cs`
(prefix overload), `src/Agent42.Backend/wwwroot/sw.js` (bypass `/canvas`, bump `CACHE`), `CLAUDE.md` feature map,
`docs/features/README.md`, `.agentic/gotchas.md`, DevHost registration (`tools/Agent42.DevHost`).

## Context & constraints

**K1 — Closest shape for keys: stored-agent key + directory grain.** `src/Agent42.Agents/StoredAgents/ApiKey.cs` (`sk_agent_`
+ base64url(32 bytes), SHA-256 hex, single hashing home), `AgentKeyDirectoryGrain` (key = hash → `{UserId, AgentId}`),
resolution in `src/Agent42.Backend/StoredAgents/AgentApi.StoredAgents.cs:212-240`. Registration order is load-bearing
(`AgentRegistryGrain.cs:71-200`): register on mint; on regenerate deregister the OLD hash first; on delete write the
registry first, then deregister. Gotchas `.agentic/gotchas.md:1957` (directory must sync per operation or revoked keys
stay live) and `:2057` (**each credential namespace gets its own directory grain type** → `CanvasKeyDirectoryGrain`, do
not reuse the agent one). Raw key is shown once; only the hash persists.

**K2 — Closest shape for the MCP surface: ADR 0070.** `src/Agent42.Backend/Mcp/AgentMcpServerRegistration.cs` (`AddAgentMcpServer`
/ `UseAgentMcpKeyGate` / `MapAgentMcpServer`, deliberately NOT inside `MapAgentApi`), `AgentMcpKeyGate.cs` (prefix middleware
installed **above static files**, uniform 401, caller in `HttpContext.Items`), `AgentMcpTools.cs`
(`[McpServerToolType]`, `[Description]` is the contract the model reads, refusals as `CallToolResult{IsError=true}`),
SDK `ModelContextProtocol.AspNetCore` 2.2.0, stateless streamable HTTP, **POST only measured through Easy Auth** (ADR 0070
comments). Placement guards live in `tests/Agent42.Tests/ProjectLayoutTests.cs:683-737`; copy them for the Canvas triple.
Fixture to copy: `tests/Agent42.Tests/AgentMcpFixture.cs`.

**K3 — Two public-path lists must change together.** Bicep `excludedPaths` (`infra/modules/container-app.bicep:512`) and
`PublicPaths.Entries` (`src/Agent42.Backend/Auth/PublicPaths.cs:14`); `PublicPathsTests` enforces set equality and
`EasyAuthExclusionTests` pins coverage. A bare entry matches **exactly**; `/x/*` is a prefix (ADR 0042) → add both
`/api/canvas-mcp` and `/api/canvas-mcp/*`. Share routes under `/api/share/*` and the viewer under `/shared/*` are already
excluded, so the share feature should need **no** new exclusion; if it does, that is a design smell, stop and re-plan.
Entra mode (`Auth:Mode=entra`) uses the C# list, so a static `/canvas/` page is gated automatically there
(`Program.cs:286-292`). Self-host (`Storage:Provider=local`, ADR 0127) has no sign-in, but the Canvas key gate is its own
middleware and enforces the key regardless of `Auth:Mode`. Key transport is the **`X-Api-Key` header**, same as `/api/agent-mcp`.

**K4 — Share links: raw token, revoke via the directory first.** `ShareLinkDirectoryGrain`
(`src/Agent42.Agents/Sharing/`), gotchas `:2142`; public routes resolve owner+canvas from the directory, **never**
`GetUserId()`, and fail closed to 404 (`AgentApi.Sharing.cs:96-110` is the pattern). Own directory grain type
(`CanvasShareDirectoryGrain`, per K1's namespace rule). **Route shape is fixed here, not left to the executor:** existing routes are `/api/share/{token}`, `.../attachments/{id}`,
`.../artifacts...` (`AgentApi.Sharing.cs:69-134`), all resolved through `IShareLinkDirectoryGrain`. Canvas uses the literal
prefix **`/api/share/canvas/{token}/...`** (snapshot, `widgets/{id}/content`, `widgets/{id}/frame`, `widgets/{id}/image`), and a
test pins that a conversation token on a canvas route and a canvas token on a conversation route both 404. Read gotchas
`:1731` (route-matcher trap) before wiring. Viewer: `wwwroot/shared/canvas.html`; check the shared-viewer/SW asset tests
(`PwaAssetsTests`) for lists that pin the `/shared` files.

**K5 — Fleet canvas is the storage exemplar, but not copied wholesale.** `src/Agent42.Agents/Fleet/FleetStore.cs` +
`IFleetBlobs.cs` + `AzureFleetBlobs.cs` + `Storage/FileFleetBlobs.cs` (+ `LocalFileStore.cs`) + `InMemoryFleetBlobs.cs`
(ADR 0102/0127). Commit order there is blob → manifest → memory → publish, and a failed put changes nothing
(`FleetCanvas.cs:215-245`). **Decision:** canvas *metadata* (widget list, positions, rev) lives in a **grain** (writes are
serialised by Orleans, safe across a rollover overlap); widget *content* lives in **Blob** (`ICanvasBlobs`, new container
`canvas`) because worst case 100 widgets × 64 KB blows the 2 MB Cosmos item (gotchas `:219`). Latest content only, no
history. **Commit order differs from the fleet's, on purpose:** the fleet writes a *new* key per version, so blob-first is safe
there. Canvas writes a **unique blob key per write** (`{userId}/{canvasId}/{widgetId}/{rev}`), commits the grain pointing at it,
publishes, and only then deletes the superseded blob (a failed delete leaves a tolerated, logged orphan). A failed grain write
after a blob put therefore leaves the previous content served. Delete is grain first, then blobs. The registry and index grains
are bounded by the per-user caps (also under the 2 MB item limit, so S1 sizes the caps against it). Fixed container literal + Bicep entry (`infra/modules/storage.bicep`, convention at `:111`); the data role is
account-scoped so **no RBAC change** (and any RBAC step is the user's, hard rule 5).

**K6 — Persisted grain state rules.** Trailing `[Id(n)]` with defaults, no migration; never a collection expression into
`IReadOnlyList<T>` (gotchas `:3133`); Cosmos omits CLR-default members, so a `bool` that defaults to true flips on reload
(`:4584`); prove on the Cosmos JSON path in `tests/Agent42.Tests/GrainStorageSerializerTests.cs`. Types stay in the flat root
namespace (`:2307`, ADR 0039). All user and directory grains ride the shared **`agent-state`** provider on a distinct state name (precedent:
`src/Agent42.Agents/Mcp/UserMcpConfigGrain.cs:17`, `AgentKeyDirectoryGrain`), so no new Cosmos container or domain is expected
(`:1316`); S2 uses that and the executor confirms it against the Bicep Cosmos declarations.

**K7 — Rendering reuse.** Sandboxed iframe: `ArtifactCsp` (`sandbox allow-scripts; default-src 'none'`, `connect-src 'none'`,
`frame-src https:` accepted by ADR 0084), `AddArtifactHeaders`, `ArtifactTheme.Apply`, client `wwwroot/shared/lib/artifactpane.js:129-135`
(iframe `sandbox="allow-scripts"`, **never** `allow-same-origin`). Gotcha `:4034`: the CSP *header* is the safety, not the
iframe attribute. `ServeArtifactVersionAsync` is conversation-scoped, so Canvas gets **its own frame route** that reuses the
header/theme helpers. Inline renderers: `wwwroot/shared/lib/richtext.js` (`window.Agent42Rich.enhance`; mermaid
`securityLevel:"strict"`; chart = plain-JSON Chart.js config, `parseChart` limits 100 000 chars / 5 000 points,
`richtext.js:280-290`); markdown through `renderMarkdown` = DOMPurify html profile (`wwwroot/js/format.js:24-32`); the shared
viewer has its own sanitizer (**not read at plan time**, S10 must read it). No table, status or url-card renderer exists:
those are new and must use `textContent`, never `innerHTML`. Agent-authored content is **untrusted input**.

**K8 — Page conventions.** `/fleet/` is the shape: static `wwwroot/fleet/{index.html,fleet.js,fleet.css}`, **classic scripts, not
ES modules**, Easy Auth only, outside the SW SHELL and bypassed in `sw.js:95-110`. Do the same for `/canvas/`; add the bypass
and bump `CACHE` (CLAUDE.md rule 3; tests pin `CACHE`, grep for `agent42-shell-v` in `tests/` before bumping). Palette comes
from `wwwroot/shared/themes.css` only (gotchas `:4050`, ADR 0129). A page that writes must not set `no-referrer`
(`:4428`, Origin null → Easy Auth 403); see the comment in `wwwroot/fleet/index.html:3-8`.

**K9 — SSE.** Fleet SSE (`AgentApi.Fleet.cs:231-250`) has no `id:`/`Last-Event-ID`; the client re-GETs the whole log on
reconnect. Canvas does **snapshot-then-live**: subscribe first, send a `snapshot` carrying `Rev`, then deltas with `Rev`,
client drops any delta `<= snapshot.Rev`. 15 s keep-alive comment like `FleetOptions.SseKeepAlive`. In-process fan-out is fine
(single replica, rule 12); durable truth is grain + blob.

**K10 — Hard repo rules that bite here.** Rule 4 (public endpoint self-enforces), rule 7 (a new `AgentApi.*` partial that
`MapAgentApi` never calls silently deletes endpoints; `AgentApiReachabilityTests` catches it; the MCP triple is *not*
an `AgentApi` partial), rule 8 (named `HttpClient`, n/a: no outbound HTTP here), rule 9 (S3776 15 / S138 80 / S107 11 are
build errors: keep the per-kind validator a table of small functions, not one switch), rule 11 (tool **description** is the
schema the model reads; write one JSON example per kind), rule 13 (egress: inbound-only; the `<img src=https>` and html
widget's `frame-src https:` are viewer-side third-party loads, record that in the ADR).

**K11 — Things I could not verify at plan time (executor must, and record the answer in the spec's Progress section).**
(a) Can the SDK serve **two** tool surfaces/prefixes in one host? `AddMcpServer()` twice may share one options singleton →
the Canvas tools would leak onto `/api/agent-mcp` and vice versa. **S0 spike decides** between a second registration and one
server with per-path tool filtering (`ConfigureSessionOptions`). (b) `compose.yaml`'s `Auth:Mode` (CLAUDE.md says no auth; the Canvas gate does not depend on it, see K3). (c) Whether Easy Auth /
ingress passes streamable-HTTP responses from an excluded path for tools that stream (ADR 0070 measured POST only).
(d) the Cosmos domain check for the new grains (K6).

**K12 — Process-local state (rule 12).** The per-key write rate limiter, the SSE hub and its subscriber caps (per canvas and
per user), and the share-poll limiter are all in-process and rely on the single replica; the ADR adds them to rule 12's list.
Share polling is rate-limited per token, since the route is public.

## Steps

Branch plan: four MRs from `main`, each `feature/canvas-*`, each shippable and dark until the last: **MR-A** S0–S7 (backend +
MCP, no UI), **MR-B** S8, **MR-C** S9, **MR-D** S10; S11 rides along in each MR for its part. Never commit to `main`.

**S0 — Spike (use `/spike-dotnet`, throwaway file outside the repo, pinned to the repo's package versions).** Prove: two MCP
surfaces with disjoint tool sets under `/api/agent-mcp` and `/api/canvas-mcp` in one ASP.NET host. Record the chosen
registration approach in the Progress section and in the ADR. If neither works cleanly, stop and re-plan (do not leak tools).
*Verify:* the spike prints each endpoint's `tools/list`; anonymous call refused.

**S1 — Domain core (Agents project). Parallelizable with S0.** `src/Agent42.Agents/Canvas/`: `CanvasToolDescriptions` (the per-kind tool-description text with one JSON example per kind, as **constants in `Agent42.Agents`** so the MCP tools here and the follow-up chat tool (`plan-canvas-chat-push.md`) share one source; `Agent42.Agents` cannot reference Backend), `CanvasLimits` (canvases/user,
agents/user, widgets/canvas, content bytes — reuse `ArtifactLimits.MaxContentBytes` 64 KB where it fits, image bytes ≈1 MB,
table rows×cols, title length, total blob bytes/canvas, writes/min/key — **numbers chosen here, justified in the ADR**),
`CanvasWidgetKind`, per-kind content validators as a table of small functions (url: http/https only; table caps; chart reuses
the 100 000-char/5 000-point limits; diagram: mermaid text cap; html/markdown/text caps; image: https URL xor blob id),
`CanvasLayout.AutoPlace` (deterministic, no overlap with existing widgets where space exists).
*Verify:* `dotnet test --filter CanvasWidgetValidatorTests|CanvasLayoutTests`.

**S2 — Grains + seams (Agents project). After S1.** `ICanvasGrain`/`CanvasGrain` (key `{userId}/{canvasId}`: meta, ordered widget
records `{Id, Kind, AuthorAgentId, AuthorName(snapshot), Title, X,Y,W,H,Z, Rev, ContentBlobKey, ContentBytes}`, canvas `Rev`),
`ICanvasIndexGrain` (per user: list of canvases, `List<T>` not `IReadOnlyList<T>`), `ICanvasAgentRegistryGrain` (per user:
agents `{Id, Name, KeyHash, AllCanvases, CanvasIds, CanCreate, Created}`; key mint/regenerate/delete in the K1 order),
`ICanvasKeyDirectoryGrain` (hash → `{UserId, AgentId}`), `ICanvasBlobs` + `InMemoryCanvasBlobs`. All grains use the
`agent-state` provider with a distinct state name (K6). `ApiKey` gets a prefix
overload (`sk_canvas_`). Register in `AddAgent42Silo()` (identical in every host, rule 7); the blob store is a **port** each
host registers (Backend/Azure, Backend/local, DevHost/in-memory, test silos).
*Verify:* `CanvasGrainTests`, `CanvasAgentRegistryGrainTests` (register/regenerate/delete ordering; revoked key stops
resolving), `CanvasKeyDirectoryGrainTests`, plus new cases in `GrainStorageSerializerTests` for every new persisted type.

**S3 — Blob adapters + infra. After S2. Parallelizable with S4.** `AzureCanvasBlobs` (container literal `canvas`),
`FileCanvasBlobs` over `LocalFileStore`, registrations in the Backend host and `LocalStorageRegistration`, Bicep container in
`infra/modules/storage.bicep` (copy the `agent-fleet` entry; no public access). Key layout `{userId}/{canvasId}/{widgetId}`.
*Verify:* `FileCanvasBlobsTests`; `az bicep build` on `infra/main.bicep` (the CI `bicep build` job); no RBAC change expected, if
one turns out to be needed, prepare the `az role assignment` command and hand it to the user (hard rule 5).

**S4 — Event hub (Backend). After S2. Parallelizable with S3.** `CanvasEventHub`: per-canvas subscribers (bounded channel,
drop-and-resnapshot on overflow rather than unbounded growth), monotonically increasing `Rev`, `SubscribeAsync` returns snapshot +
live as in K9.
*Verify:* `CanvasEventHubTests` (subscribe-before-snapshot exactly-once, slow subscriber, unsubscribe on cancel).

**S5 — Canvas service (Backend). After S2–S4.** `CanvasService` is the only writer: authorize (agent access list / owner),
validate, **blob (unique key) → grain → publish → delete superseded blob** (K5; a failed blob put or grain write changes
nothing served and publishes nothing), enforce limits (incl. the in-process write limiter and SSE subscriber caps, K12), D9 ownership,
per-key write rate limit, delete canvas ⇒ delete its blobs. A `Chat` author (plan 2) is authorized against **any canvas of the owner**; an `Agent` author against its access list. **Limiter rejections, cap refusals and share polls are counted as metrics (existing `Meter`/OTel pattern, ADR 0009/0010) so plan 3's go/no-go has data.** Pure of HTTP so S6/S7 and the follow-up chat tool (`plan-canvas-chat-push.md`) share it. **Every write takes a
`CanvasAuthor` value (`Id`, `Name`, `Kind` = Agent | Owner | Chat), never an agent-key type**, and D9 ownership compares
`CanvasAuthor.Id`; widget records store those three fields. That is what lets plan 2 write as a chat author without a key,
and it must not need a schema change later.
*Verify:* `CanvasServiceTests` (every refusal path, partial-failure ordering, ownership, limits).

**S6 — MCP surface + key gate (Backend). After S0, S5.** `CanvasMcpServerRegistration` (`AddCanvasMcpServer` /
`UseCanvasMcpKeyGate` / `MapCanvasMcpServer`, prefix `/api/canvas-mcp`), `CanvasMcpKeyGate` (above static files, uniform 401,
resolves key → `{UserId, AgentId}` via directory then registry; never `GetUserId()`), `CanvasMcpTools`:
`canvas_list`, `canvas_get`, `canvas_create` (only when the agent's `CanCreate`), `canvas_add_widget`, `canvas_update_widget`,
`canvas_remove_widget`. Every success result carries `widgetId`, `rev` and the canvas URL (built from forwarded headers,
`UseForwardedHeaders` stays first). Tool descriptions are `[Description(CanvasToolDescriptions.…)]` from the S1 constants, one JSON example per widget kind (rule 11). Key header is `X-Api-Key`. Add both
exclusions (K3) in Bicep **and** `PublicPaths.cs`; wire `Program.cs` **and DevHost** (`tools/Agent42.DevHost/Program.cs`).
**`ProjectLayoutTests` must be amended, not just copied:** `ProjectLayoutTests.cs:705-710` asserts `MapMcp(` appears in exactly
`["AgentMcpServerRegistration.cs"]`. If S0 picks a second registration, widen that assertion to include the Canvas file and add
Canvas variants of the `Hosts_GateTheAgentMcpSurfaceBeforeServingIt` theory (gate above static files in `Program.cs` and
DevHost). If S0 picks one server with per-path filtering, there is still one `MapMcp(` call site and that guard is unchanged.
*Verify:* `CanvasMcpServerTests` on a `CanvasMcpFixture` (anonymous refused, uniform 401, revoked key refused, agent without
access to canvas X refused identically to unknown canvas, author stamped from the key, D9, `canvas_create` refused unless
`CanCreate`), `PublicPathsTests`, `EasyAuthExclusionTests`, `ProjectLayoutTests`, and an entra-mode gate test: `/canvas/` is
gated, `/api/canvas-mcp` is not.

**S7 — Owner API (Backend). After S5. Parallelizable with S6.** `AgentApi.Canvas.cs` called from `MapAgentApi`:
canvases CRUD, agents CRUD + regenerate-key (raw key returned once), widget move/resize/z/delete, widget content GET,
`GET /api/canvases/{id}/events` (SSE per K9). Easy Auth default-deny (not excluded). Grep for route collisions with an existing
`/api/canvas*` before choosing the prefix.
*Verify:* `CanvasApiTests` on `SharedApiFixture`, `AgentApiReachabilityTests`.

**S8 — Owner page `/canvas/` (MR-B). After MR-A.** `wwwroot/canvas/{index.html,canvas.js,canvas.css}`, classic scripts like
`/fleet/`: pan/zoom world div, pointer-event drag + resize persisted via S7, live SSE with the snapshot+delta rule and backoff
reconnect, widget renderers for the safe kinds (markdown via `renderMarkdown`; text/status/table/url via `textContent` only,
url `rel="noopener noreferrer"`, http/https only; chart and diagram via `Agent42Rich`), an Agents drawer (create agent, show key
once, grant canvases, regenerate, delete), "who wrote this" label per widget. `sw.js`: bypass `/canvas`, bump `CACHE`; update the
tests that pin `agent42-shell-v107`: `AgentRetentionAssetsTests`, `BackgroundRunAssetsTests`, `ClientToolsAssetsTests`,
`PwaAssetsTests`, `ResearchAssetsTests`, `SearchAssetsTests` (+ `tests/e2e/devhost.spec.mjs`; add the Canvas spec beside it).
DevHost gets the in-memory canvas blobs and the MCP triple (S6) so the spec can run offline. Theme tokens from `themes.css` only.
*Verify:* Playwright DevHost spec (seed via the MCP endpoint with a key minted through the owner API, assert a widget appears
live, survives reload, drag persists); `ThemePaletteTests` still green; run the page in DevHost and look at it.

**S9 — html + image widgets (MR-C). After MR-B.** Canvas frame route
`/api/canvases/{id}/widgets/{wid}/frame` reusing `ArtifactCsp`/`AddArtifactHeaders`/`ArtifactTheme` (extract shared helpers, no
behaviour change to artifacts; `ArtifactsApiTests:52-53` must stay green). Page uses the `artifactpane.js` iframe rules
(`sandbox="allow-scripts"`, no `allow-same-origin`). Images: base64 upload in `canvas_add_widget` (size-capped, magic-byte check
for png/jpeg/gif/webp, **no SVG-as-image**, stored via `ICanvasBlobs`, served by an owner route with `nosniff` and
`Content-Type` from the sniffed type) or an https URL.
*Verify:* `CanvasFrameTests` (CSP header pinned verbatim, `nosniff`, `Cache-Control: private, no-store`), `CanvasImageTests`
(oversize, wrong magic bytes, SVG refused, cross-canvas access refused); Playwright: html widget cannot read the parent's cookie/DOM.

**S10 — Share link (MR-D). After MR-C.** `CanvasShareDirectoryGrain` (token → `{UserId, CanvasId}`, revoke via directory first,
K4), owner toggle/rotate endpoints with the **"include html and images" switch (default off, D7)**, public read routes at
the fixed `/api/share/canvas/{token}/...` shape (K4; already inside the excluded `/api/share/*` namespace) that omit html/image
widgets and refuse their frame/image routes unless the switch is on, a per-token poll rate limit (K12), viewer `wwwroot/shared/canvas.html` that **polls** (D8). Read the shared viewer's sanitizer
first (K7). Public routes resolve everything from the directory and 404 on any miss.
*Verify:* `CanvasShareApiTests` (unknown token 404, revoked token 404 and no residue, share exposes only that canvas, no
agent keys or agent list in any share payload, html frame carries the same CSP), `PublicPathsTests` unchanged and green.

**S11 — Docs and decisions (each MR does its part). `/decide`, `/gotcha`, `/sync-docs`.** ADR 0166 (decision: grain metadata +
blob content, per-agent key with access list, separate MCP surface and how S0 resolved it, share link, no retention, limits and
their rationale, egress notes per rule 13); `docs/features/canvas.md` + an index row in `docs/features/README.md` (user's
viewpoint; no operator setup needed); `CLAUDE.md` feature-map row (area → ADR 0166); gotchas for anything a step hit.

## Acceptance criteria → test mapping

| AC | Proven by | Where |
|----|-----------|-------|
| AC1 Each widget kind's content is validated; invalid/oversize/`javascript:` url/non-https image refused, never truncated | `CanvasWidgetValidatorTests` | `tests/Agent42.Tests/CanvasWidgetValidatorTests.cs` |
| AC2 Auto-placement is deterministic and non-overlapping | `CanvasLayoutTests` | `tests/Agent42.Tests/CanvasLayoutTests.cs` |
| AC3 New persisted types round-trip on the Cosmos JSON path, no default-true bool flips | new cases in `GrainStorageSerializerTests` | `tests/Agent42.Tests/GrainStorageSerializerTests.cs` |
| AC4 Key mint/regenerate/delete keeps the directory in sync; a revoked or regenerated-away key stops resolving | `CanvasAgentRegistryGrainTests`, `CanvasKeyDirectoryGrainTests` | `tests/Agent42.Tests/` |
| AC4b Credential namespaces never cross: a stored-agent key on `/api/canvas-mcp` gets 401; a canvas key on `/api/agent-run` and `/api/agent-mcp` gets 401 | `CanvasMcpServerTests` | `tests/Agent42.Tests/CanvasMcpServerTests.cs` |
| AC5 Anonymous and unknown-key MCP calls get the same uniform 401; a key without access to a canvas is refused identically to an unknown canvas | `CanvasMcpServerTests` | `tests/Agent42.Tests/CanvasMcpServerTests.cs` |
| AC6 Author name/id on a widget comes from the key, never from an argument; two agents can write to one canvas | `CanvasMcpServerTests`, `CanvasServiceTests` | same + `CanvasServiceTests.cs` |
| AC7 An agent cannot update/remove another agent's widget; the owner can | `CanvasServiceTests`, `CanvasApiTests` | `tests/Agent42.Tests/` |
| AC8 Canvas tools never appear on `/api/agent-mcp` and agent tools never on `/api/canvas-mcp` | `CanvasMcpServerTests`, S0 spike result | `tests/Agent42.Tests/CanvasMcpServerTests.cs` |
| AC9 The new prefix is public in Bicep and C# lists in sync, and the MCP triple is placed correctly | `PublicPathsTests`, `EasyAuthExclusionTests`, `ProjectLayoutTests` | `tests/Agent42.Tests/` |
| AC10 A failed blob write changes no grain state and publishes no event; **on update, a failed grain write after a blob put leaves the previous content served**, and the orphan blob is tolerated | `CanvasServiceTests` | `tests/Agent42.Tests/CanvasServiceTests.cs` |
| AC11 Per-canvas widget cap, per-user canvas/agent caps, per-key write rate limit are enforced | `CanvasServiceTests` | same |
| AC12 Deleting a canvas deletes its blobs; deleting an agent revokes its key | `CanvasServiceTests`, `CanvasAgentRegistryGrainTests` | `tests/Agent42.Tests/` |
| AC13 Subscribe-before-snapshot is exactly-once; a slow subscriber cannot grow memory unbounded | `CanvasEventHubTests` | `tests/Agent42.Tests/CanvasEventHubTests.cs` |
| AC14 Owner API is Easy Auth only, owner-scoped (another user's canvas id → 404), and `MapAgentApi` reaches it | `CanvasApiTests`, `AgentApiReachabilityTests` | `tests/Agent42.Tests/` |
| AC15 Local (file) blob store behaves like Azure for the canvas key layout | `FileCanvasBlobsTests` | `tests/Agent42.Tests/FileCanvasBlobsTests.cs` |
| AC16 Canvas frame carries the artifact CSP verbatim, `nosniff`, `no-store`; artifact frame unchanged | `CanvasFrameTests`, existing `ArtifactsApiTests` | `tests/Agent42.Tests/` |
| AC17 Images: oversize, wrong magic bytes, SVG and cross-canvas access refused; served with sniffed type + `nosniff` | `CanvasImageTests` | `tests/Agent42.Tests/CanvasImageTests.cs` |
| AC18 Share link: unknown/revoked token 404; exposes only its canvas; no agent keys/list in any payload; no `GetUserId()`; html/image widgets and their routes absent unless the owner enabled them; a conversation token on a canvas route (and the reverse) 404s | `CanvasShareApiTests` | `tests/Agent42.Tests/CanvasShareApiTests.cs` |
| AC19 Owner page shows a widget added over MCP live, positions survive reload, an html widget cannot reach the parent page | Playwright DevHost spec | `tests/e2e` (DevHost project; executor picks the spec filename next to the existing devhost specs) |
| AC20 `sw.js` bypasses `/canvas` and `CACHE` is bumped; every test that pins `agent42-shell-v107` is updated | `PwaAssetsTests` and the five other `*AssetsTests` named in S8 | `tests/Agent42.Tests/` |
| AC22 DevHost serves the Canvas MCP surface with the gate above static files; entra mode gates `/canvas/` but not `/api/canvas-mcp` | amended `ProjectLayoutTests` host theory, an entra gate test | `tests/Agent42.Tests/ProjectLayoutTests.cs` |
| AC21 Self-host (`Storage:Provider=local`) can create a canvas, add a widget and render it | **Manual**, recorded: `docker compose up`, then the MCP call and `/canvas/` | S8 |
| M1 Production: Easy Auth passes `/api/canvas-mcp` POST for a keyed external client; share viewer loads anonymously | **Manual, post-deploy, recorded not automated** (the `infra/smoke-test.sh` curl layer may add the 401 check) | after MR-A / MR-D |
| M2 Production: a **GET with `Accept: text/event-stream` streams through the ingress on an excluded path** (test against `/api/share/canvas/{token}/...` after MR-D, or any excluded path); the precondition for plan 3 item D | **Manual, post-deploy, recorded in Progress** (agent prepares the curl, user runs it) | after MR-D |
| AC23 Limiter rejections, cap refusals and share polls are emitted as metrics | `CanvasServiceTests` (meter listener) | `tests/Agent42.Tests/CanvasServiceTests.cs` |

## Quality gate checklist (copied from `.agentic/quality-gates.yaml` at plan time, 2026-12-12)

| Gate | Threshold | Measured by |
|------|-----------|-------------|
| New-code coverage | `coverage_new_code_pct_min: 80` | `node .agentic/scripts/check-new-code-coverage.mjs` (coverlet × git diff) |
| Cognitive complexity | `cognitive_complexity_max: 15` | SonarAnalyzer S3776, build error |
| Method length | `method_lines_max: 80` | SonarAnalyzer S138, build error |
| Method parameters | `method_params_max: 11` | SonarAnalyzer S107, build error |
| E2E failures | `e2e_failing_tests_max: 0` | Playwright exit status (`e2e-devhost`, `e2e-selfhost.yml`) |
| Vulnerable packages | `vulnerable_packages: 0` | CI `vulnerable-packages` job |
| Also run | `dotnet build Agent42.slnx`, `dotnet test Agent42.slnx`, `dotnet format Agent42.slnx --verify-no-changes`, `az bicep build`, doc-path integrity | CI hard blocks |

Report an "Actual" only from a command run; otherwise SKIPPED (hard rule 3). No new package should be needed; if one is, resolve
it with `dotnet add package` (hard rule 4).

## Out of scope

- Agent 42 **chat → canvas** push, a `canvas_push` selectable tool, and the chat link to a canvas (follow-up plan; rule 11
  makes the tool-key rollout its own piece of work).
- Live SSE for the public share viewer (it polls); public comments/edits; multi-user shared ownership of one canvas.
- Widget history/undo, retention sweeps, and per-user storage quotas beyond the caps above.
- Server-side fetching of image URLs or link previews (SSRF surface).
- Any change to Azure RBAC (hard rule 5), the Foundry account, or operator model settings.
- Android app and chat-gateway surfaces.

## Review

Critic pass 1 (12 findings, none rejected; each folded into the spec):
1. HIGH `MapMcp(` single-call-site guard → S6 amends `ProjectLayoutTests`, branch depends on S0 outcome. **Adopted.**
2. HIGH blob-then-grain breaks update atomicity → K5 unique blob key per write, delete superseded after commit; AC10 update case. **Adopted.**
3. HIGH share route shape open → fixed `/api/share/canvas/{token}/...`, cross-token 404 test (K4, AC18). **Adopted.**
4. MED public html phishing / tracking pixel → D7: html and images off in share view by default, owner switch (S10, AC18). **Adopted.**
5. MED key header unspecified → `X-Api-Key` (K3, S6). **Adopted.**
6. MED credential namespaces crossing untested → AC4b. **Adopted.**
7. MED in-process limiter/SSE caps → K12, S5, S10; ADR lists them under rule 12. **Adopted.**
8. MED provider/Cosmos domain deferred → K6/S2 name `agent-state` concretely; caps sized against 2 MB. **Adopted.**
9. MED stale `Program.cs` lines → fixed to 181/315/336. **Adopted.**
10. LOW `CanCreate` test → S6 verify. **Adopted.**
11. LOW unnamed CACHE-pinning tests → named in S8, AC20. **Adopted.**
12. LOW DevHost/entra gate → S6, S8, AC22. The `compose.yaml` `Auth:Mode` question stays K11(b) because the Canvas gate does not depend on it. **Adopted (partly resolved by design).**

Roadmap: this plan is step 1 of 3, see `.agentic/specs/canvas-roadmap.md`.

## Progress and divergences

**S0 (spike, 2026-12-12) — K11(a) answered.** Measured on `ModelContextProtocol.AspNetCore` **2.4.1** (the repo's pin in
`Directory.Packages.props`, not the 2.2.0 the plan quotes), SDK 11.0.100, stateless transport. Spike file in the session scratchpad
(`spike-mcp/app.cs`).
- A second `AddMcpServer()` **leaks**: both `/api/agent-mcp` and `/api/canvas-mcp` listed both tool sets, no error, no DI conflict.
- **One** `AddMcpServer().WithHttpTransport(o => o.ConfigureSessionOptions = ...)` with both tool types registered and the tool
  collection filtered by request path **works**: each endpoint lists only its own tools, and a cross-call (`canvas_get` on
  `/api/agent-mcp`) answers `Unknown tool`. One `UseWhen` key gate per prefix works; anonymous → 401 on both.
- **Chosen approach: one server + per-path filtering.** Make the filter a three-way decision (canvas path → canvas tools, agent
  path → agent tools, anything else → none), keyed on tool type/explicit name set, never fail-open. `opts.ToolCollection` is
  nullable-annotated (CS8602 warning without `!`). A test pins disjointness.
- Consequence for S6: the agent-MCP registration file owns the single server, so `MapMcp(` call sites stay in the registration
  file(s); check `ProjectLayoutTests.cs:705-710` before widening.
- Not measured: stateful mode, Easy Auth interaction (K11 c still open, post-deploy M1/M2).

## Implementation divergences (closed 2026-12-13, MR-A #357, MR-B #358, MR-C #359, MR-D this MR)

- **MCP package version:** the repo pins `ModelContextProtocol.AspNetCore` 2.4.1, not 2.2.0. S0 chose one `AddMcpServer()` narrowed per path (`McpSurfaceScope`); there is no `AddCanvasMcpServer`, and `CanvasMcpTools` resolves `CanvasService` lazily.
- **Widget record:** `AuthorId/AuthorName/AuthorKind` instead of `AuthorAgentId`; `Kind` and `AuthorKind` are stored as strings.
- **Service:** `CanvasService` takes an `ICanvasGrains` seam (for failure injection) and adds an `Unavailable` outcome. Writes are serialised per canvas by an in-process lock. Owner writes are exempt from the write rate limit. An agent that creates a canvas is added to its own access list.
- **Owner API:** `SubscribeAsync` does not check existence for an Owner author, so the SSE endpoint checks `Snapshot.Exists`. Owner content route sends `nosniff` (critic finding, MR-A).
- **Canvas URL in MCP results** is `/canvas/?canvas={id}`; the owner page reads it.
- **S9:** helper extraction was a no-op (the artifact helpers are members of the same `AgentApi` partial). Uploaded images are stored as the widget's content blob under an `.img` suffix; `content` became optional on `canvas_add_widget`.
- **S10:** share state is a per-user grain (`UserCanvasSharesGrain`) instead of fields on `CanvasGrain`; the public limiter covers snapshot polls only; share routes are their own `AgentApi` partial (`AgentApi.CanvasSharing.cs`).
- **Gates:** full suite 5361 passed; only the 3 `LiveCopilotTests` fail (Copilot SDK `MissingMethodException`, outside this plan). New-code coverage 92.9% (MR-A), 94.8% (MR-C), MR-D below.
- **Still open (manual):** AC21 (self-host `docker compose` run), M1 (Easy Auth passes a keyed `/api/canvas-mcp` POST in production; share viewer loads anonymously), M2 (a GET `text/event-stream` through the ingress on an excluded path; probe route out of scope, see the ADR 0166 MR-D amendment).
