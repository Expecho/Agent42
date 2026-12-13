# Canvas roadmap — execution order

Three plans, executed **strictly in this order**, each in a fresh session (`/clear`), each starting from an up-to-date `main`
and a branch off it. A later plan may not start until every MR of the one before it is merged, because it reads code the
earlier plan creates (its Context section cites paths that do not exist until then).

| # | Plan | Depends on | Delivers | Status |
|---|------|------------|----------|--------|
| 1 | [`plan-canvas.md`](completed/plan-canvas.md) | nothing | Canvases, named canvas agents + API keys, external-agent MCP endpoint, owner page (infinite canvas, live SSE), html + image widgets, read-only share link | **merged 2026-12-13** (MR-A #357, MR-B #358, MR-C #359, MR-D); M1, M2 and AC21 still manual |
| 2 | [`plan-canvas-chat-push.md`](completed/plan-canvas-chat-push.md) | plan 1 fully merged (uses `CanvasService`, `CanvasAuthor`, the shared tool descriptions and the `/canvas/` page) | A selectable chat tool that pushes output to a canvas, and a link to it in the chat | **merged 2026-12-13**; AC10 (link renders in a chat bubble) still manual |
| 3 | [`plan-canvas-hardening.md`](completed/plan-canvas-hardening.md) | plan 2 merged; plan 1 **deployed** with post-deploy checks M1 and M2 recorded | Things that need production measurement first: live share viewer, widget history/undo, quotas, retention | **built 2026-12-13 without the measurements** at the user's instruction (A-C unmeasured defaults; D ships off behind a flag until M2 is run) |

## Order inside plan 1 (its MRs)

`MR-A` (S0–S7: backend, MCP, no UI) → `MR-B` (S8: owner page) → `MR-C` (S9: html + image widgets) → `MR-D` (S10: share link).
S0 (the MCP two-surface spike) runs first and its outcome is recorded in plan 1's Progress section before S6 starts.

## Why this order

**One rule, no parallel plans: plan 1 (all four MRs) -> plan 2 -> plan 3, one at a time.** They share registration files
(`Program.cs`, `ToolCatalog`, the silo/host registrations), the ADR numbering and the docs, so parallel work would collide.
Changing the order needs the user's say and an edit to this file and to the affected plans' headers.

- Plan 2 reads code plan 1 creates (`CanvasService`, `CanvasAuthor`, `CanvasToolDescriptions`, the `/canvas/` page). It does not need
  sharing or html/image widgets itself (it pushes neither in v1), but running after them keeps the rule simple.
- Plan 3 is deliberately last: each item is a decision to be made from numbers observed in production, and its item D needs plan 1's
  post-deploy check M2 (SSE through the ingress).

## Rules that apply to every plan in the series

- One ADR per plan: 0166 for plan 1, then the next free number from `origin/main` at merge time for the others.
- Each plan's out-of-scope list is the next plan's scope; if you move something, update both plans in the same MR.
- Never commit to `main`; branch `feature/canvas-*`; run test + lint before reporting completion; `/sync-docs` before the MR.
