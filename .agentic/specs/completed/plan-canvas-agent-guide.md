# Plan: canvas agent guide (fetchable guide, MCP instructions, setup prompt)

Goal: an outside agent learns to use the canvas with no pointer to the repo. Extends ADR 0166 (amendment).

## Decisions
1. **Path `/shared/canvas-agent-guide.md`, no Bicep change.** `/shared/*` is already an Easy Auth excluded entry and a
   `PublicPaths` entry (ADR 0035/0042), so the guide needs no new `excludedPaths` entry and the deploy has nothing new to get
   wrong. Rejected: `/canvas/agent-guide.md` (`/canvas/*` is owner-gated, a new `/canvas/agent-guide.md` exact entry would be a Bicep
   change that deploys on merge). `EasyAuthExclusionTests` pins the path against the Bicep list.
2. **One source of truth**: `src/Agent42.Backend/Canvas/canvas-agent-guide.md`, an embedded resource, served by one
   `MapGet` (GET and HEAD only, no DI parameters so the ten `MapAgentApi` hosts are unaffected, never `GetUserId()`, reads only
   the embedded resource, no user input). `ONBOARDING.md` becomes a pointer.
   Headers: `text/markdown; charset=utf-8`, `Cache-Control: public, max-age=300`, `X-Content-Type-Options: nosniff`.
3. **MCP `instructions`** via the existing `ConfigureSessionOptions` hook (`McpSurfaceScope.NarrowAsync`): set
   `ServerInstructions` only under `CanvasMcpLimits.RoutePrefix`, null elsewhere. Cross-tool conventions only, no tool description
   duplicates; a host-relative path to the guide.
4. **"Copy setup prompt"** button in the Agents drawer next to the one-time key; builds the text from `location.origin`, the
   key in the DOM and the guide path; clipboard on click only; no innerHTML; no log, storage or network.

## Steps and tests
- S1 guide + endpoint + route golden. Tests: every canvas tool name (`CanvasToolDescriptions.*Name` of the MCP surface) and every
  `CanvasWidgetKinds.All` wire name appears in the guide; endpoint headers, HEAD, POST 405, anonymous 200 with the auth gate installed.
- S2 instructions. Tests: end-to-end handshake (`initialize` on both prefixes, via the SDK client if it works, else raw JSON-RPC).
- S3 drawer button + Playwright. Test: canvas spec clicks it and reads the clipboard.
- S4 docs: `docs/features/canvas.md`, ADR 0166 amendment, gotcha if one appears, `sw.js` CACHE if a shell file changes.

## Acceptance
Guide fetchable without sign-in, instructions only on the canvas path, button copies a block with URL, header, key and guide URL.

## Critic round (applied)
- Route lives in `AgentApi.CanvasGuide.cs` (`MapCanvasGuideEndpoints`, called from `MapAgentApi`), `MapMethods` GET+HEAD; csproj embeds the file.
- `EasyAuthExclusionTests` is a no-op here (no Bicep change); `PublicPathsTests`/an anonymous-200 test under the entra gate proves publicness.
- Handshake test interleaves canvas, agent-mcp and an unknown path; raw JSON-RPC (the fixture's way).
- `/shared` is no longer static-only: gotcha + ADR amendment say so. The service worker has no `/shared` guard; a non-navigate fetch
  from a browser could see the guide stale-while-revalidate. Considered, not guarded (outside agents bypass the SW; avoids a CACHE bump).
