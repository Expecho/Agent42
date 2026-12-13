# Plan — Canvas widget: ask the owner a question and read the answer (input back)

planned-against: main @ 60b6632
Series: `.agentic/specs/canvas-widgets-roadmap.md`. Recipe: `.agentic/specs/canvas-widget-kind-recipe.md` (kind rows apply; this plan
adds persisted state, an owner route, an event, a new MCP tool and a waiter registry). Dependencies: none required;
`plan-canvas-share-allowlist.md` first is recommended (a question must **never** appear on a public link). The largest and riskiest
of the series: it changes the standing assumption "agents write, the owner only reads", so it gets **its own ADR** (next free number
from `origin/main` at merge time; 0167 at plan time). Two shippable milestones: **MR-1** the kind, grain state, owner answer
route and page card (an owner can answer; nothing reads it yet); **MR-2** `canvas_get_answer` with the waiter registry (rule 12 risk
isolated in the second MR).

## Overview

An outside agent often needs a human decision ("deploy to prod?", "which of these three?", "what is the ticket number?"). Today it
has no way back: elicitation does not exist on the stateless canvas MCP surface (ADR 0133). This plan adds a `question` widget the
**owner** answers on `/canvas/`, and an MCP tool the agent uses to read the answer (optionally waiting a short while).

## Decisions

- **Q1 Kind `question`.** Content JSON: `{"prompt": "Deploy 1.4 to prod?", "type": "choice", "choices": [{"id":"yes","label":"Yes"},{"id":"no","label":"No"}], "expiresInMinutes": 60}`
  or `"type": "form"` with `"fields": [{"id":"ticket","label":"Ticket number","kind":"text|number|bool|select","options":[...],"required":true}]`.
  Caps: prompt 500 chars; 2-6 choices (id `[a-z0-9_-]{1,32}`, label 60); 1-5 fields (label 80, text answer up to 500 chars, `select` 2-10
  options); `expiresInMinutes` 1 to 10 080 (default 1 440). **No password/secret/file field kind** (Q8).
- **Q2 One answer per question, first wins, final.** States: `open`, `answered`, `declined` (the owner can always press **Decline**
  so the agent can proceed), `expired`. Expiry is **stamped at creation** into a record field `ExpiresUtc` from `expiresInMinutes`;
  an update of an open question may change prompt and choices but **never the expiry** (the content's `expiresInMinutes` is read
  only on create). State is evaluated lazily from `ExpiresUtc` on read (no sweeper). Re-sending the identical answer is idempotent
  (200); a different answer after the first is `409`.
- **Q3 Where the answer lives:** per-widget **metadata in the grain**, not content: new trailing `CanvasWidgetRecord` fields (after
  `[Id(15)] Revisions`): `Answer` (JSON string), `AnsweredUtc`, `ExpiresUtc`, `QuestionState`, `AnsweredRev`, `[Id(16..20)]` with
  defaults (rule 2: no default-true bool, `List<T>`, no collection expressions), proven on the Cosmos JSON path incl. a legacy
  document. `MaxAnswerBytes = 4 KB` (five 500-char text fields are 2 500 characters before JSON overhead and multibyte text is
  larger; a 2 KB cap would make a valid form unsubmittable). Sizing arithmetic in a `CanvasLimits` doc comment (100 widgets x
  ~5 KB worst case stays under the 2 MB item; re-run the grain-size test in `CanvasHistoryTests` against it). A `question` **keeps no
  revisions** via `CanvasWidgetKinds.KeepsHistory` and **must orphan the superseded content blob** exactly as the log plan's L4
  describes (if the log plan has not merged, this plan adds the predicate **and** the orphan fix and its one-blob test; the grain
  only avoids deleting a superseded blob when it becomes a revision). An answered question's content **cannot be updated** (the agent
  asks a new one): that needs a new `CanvasWriteStatus` value and a `CanvasService.Refusal` arm (`CanvasService.cs:~377-396`) so the new
  blob is discarded; removing the widget drops the answer.
- **Q4 Who may answer: only the signed-in owner, via a new owner route** `POST /api/canvases/{id}/widgets/{wid}/answer`
  `{rev, answer}` (Easy Auth default-deny, `GetUserId()`, 404 for another user's canvas). **Never** a share viewer, an agent or chat.
  **The request carries the widget `Rev` the card was rendered from; the grain answers `409` on mismatch** and the page re-renders.
  This closes a bait-and-switch: the owner reads prompt v1, the agent swaps in prompt v2 with the same choice ids, and the owner's
  "yes" would otherwise land on v2. The stored `AnsweredRev` is returned to the agent. The server validates the answer against the
  question's schema (choice id in the set, field types and caps, required fields, unknown fields refused). **Write-protection,
  stated precisely:** in Easy Auth mode there is no cross-site Origin check; the defence is that the route takes a JSON body, which a
  cross-site form cannot send without CORS (and `meta referrer same-origin` on `/canvas/` only stops Easy Auth rejecting
  `Origin: null`, gotchas `:4428-4436`, it is not CSRF protection); in Entra mode `AuthGateMiddleware.IsCrossSite` rejects
  cross-site writes. **Clickjacking:** the page has no `frame-ancestors`/`X-Frame-Options` today and this is its first one-click
  consequential action, so `/canvas/` gets `Content-Security-Policy: frame-ancestors 'self'` (a response header on the static page,
  with a test; add it for `/canvas/*` only so the share viewer and `/fleet/` are untouched).
- **Q5 How the agent reads it:** `canvas_get_answer(canvasId, widgetId, waitSeconds?)` returns
  `{status: open|answered|declined|expired, answer?, answeredRev?, answeredAt?}`. `waitSeconds` 0-30 (default 0). **The in-process
  waiter is only an accelerator**: each wait is a `TaskCompletionSource` per widget woken by the answer event, but on every wake
  **and** on a 2 s backstop interval the waiter **re-reads the grain** and **re-runs `MayAccessAsync` and the author-id check** before
  returning anything. That makes three problems free: a rollover overlap (the owner answers on replica B while the agent waits on
  replica A: the backstop sees it within 2 s; rule 12), key revocation or agent deletion (the next re-check refuses; no release hook
  into `AgentApi.Canvas.cs` is needed), and widget removal / canvas delete / retention sweep (the re-read finds nothing).
  Caps: 3 concurrent waiters per key and 10 per user, refused with a clear message. The static MCP method takes a
  `CancellationToken`. Why 30 s: precedent for a held MCP POST exists (`ask_agent` blocks up to `AgentMcpLimits.RunTimeout` = 120 s,
  ADR 0070) and the client-tool broker waits up to 120 s for a human (ADR 0089, `{"status":"timeout"}`), but the ingress limit for
  **this** surface is unmeasured (ADR 0089 only quotes a documented 240 s), so stay well under. Only the **author agent** may read
  its question's answer (D9-style); another agent with canvas access gets the same refusal as an unknown widget.
  `canvas_get` additionally reports `questionState` for question widgets (never the answer text).
- **Q6 Live UI and owner read-model.** New hub event `widget-answered` (`{rev, widget}`; a new `CanvasEventTypes` const, a payload arm
  in `AgentApi.Canvas.cs` and a `delta()` listener in `canvas.js:331-350`). `CanvasWidgetResponse` (a positional record in
  `AgentApi.Canvas.cs`) gains `questionState`, `expiresUtc` and `answeredUtc` (not the answer text) so the card is correct after a
  reload; the owner-only `GET /api/canvases/{id}/widgets/{wid}/answer` returns the stored answer for the read-only "Answered: ..."
  display (route golden updated). The card shows the prompt, the author banner, buttons (choice) or a small form, Decline, remaining
  time, and the result; `textContent` only, real `<button>`/`<input>`, keyboard accessible, no `alert/confirm/prompt`.
- **Q7 Share view: question widgets are never shown.** `IsShownToViewer` gets an explicit arm returning `false` for every switch value.
  The share live stream already default-denies unknown event types (`AgentApi.CanvasShareLive.cs:~214-216`), so `widget-answered` never
  reaches a viewer; the public snapshot omits the widget (a kind change makes `ShapeWidget` send `widget-removed`).
- **Q8 Threat model.**
  - *Phishing by an agent:* a form on our trusted origin could harvest secrets. No password/secret/file field kinds; the card always
    shows "**Asked by <agent name>, an outside agent. Your answer is sent to it.**" (name from the key, not content); text caps 500.
  - *Owner text flowing back into an agent:* the answer is the owner's own reply, but the tool frames it as data from the canvas,
    escapes any closing tag inside it (`</canvas-answer>` becomes `&lt;/canvas-answer>`) and says it is the owner's reply to *this*
    question, not a system instruction (precedents: ADR 0165 `<background-result>` framing `BackgroundRunToolLimits.cs:26-29`, the web
    page `UNTRUSTED` note `WebTools.ReadPage.cs:102`, `FleetDigest` one-line flattening). 4 KB cap bounds the volume.
  - *Spoofing/replay:* only the owner route writes an answer, first wins, transitions are atomic in the grain, answers are bound to
    `Rev` (Q4).
  - *Waiter abuse:* caps and re-authorisation on every wake (Q5).
  - *Expired* questions answer `409`/"expired" and cannot be revived.
- **Q9 Chat:** not chat-pushable in v1 (a chat can simply ask in the conversation); the chat tools cannot read or answer.
- **Q10 Retention, quotas, history:** answering counts as a write for the retention idle clock (`LastWriteUtc`); an unanswered question is
  an ordinary widget (the 100-widget cap); open questions per canvas are capped at 10 (`MaxOpenQuestionsPerCanvas`); the owner route is
  exempt from the write rate limit like all owner writes; no revisions (Q3).
- **Q11 Notifying the owner** (a web push when a question is posted, ADR 0028) is valuable but **out of scope**; a follow-up.

## Affected areas (verified 2026-12-13)

Recipe rows 1-13 plus: `src/Agent42.Agents/Canvas/CanvasGrainModels.cs` (`CanvasWidgetRecord` ends at `[Id(15)]` `Revisions`),
`CanvasGrain.cs` (a new `AnswerAsync`; the update refusal; `TryReplaceContent` orphan rule; `RemoveWidgetAsync`), `ICanvasGrain.cs`,
`CanvasWidgetKind.cs` (`KeepsHistory`), `CanvasEvent.cs` (`CanvasEventTypes`, `:8-13`), `CanvasResult.cs`/`CanvasService.cs`
(`CanvasWriteStatus` value, `Refusal` arm `~:377-396`), `AgentApi.Canvas.cs` (`CanvasWidgetResponse`, the payload mapping
`~:370-386`, the answer routes), `canvas.js` (`delta(...)` `:331-350`, `RENDERERS` `:638`, `api()` `:50-58`), the `/canvas/` static
response header (a small middleware or `StaticFileOptions.OnPrepareResponse` for `/canvas/*`; read `Program.cs:~337-339`),
`src/Agent42.Backend/Mcp/McpSurfaceScope.cs` (`CanvasTools` `:20-28`), `CanvasMcpTools.cs`, `CanvasToolDescriptions.cs`,
`tests/Agent42.Tests/CanvasMcpServerTests.cs:18-20`, a new `CanvasService.Questions.cs` and `CanvasQuestionWaiters` (Backend),
`AgentApi.CanvasQuestions.cs` if the routes are their own part (a `ProjectLayoutTests.AgentApiParts` row and the route golden).

## Context & constraints

- The canvas MCP surface is **stateless**: no elicitation, no server push; a bounded wait is the only waiting primitive.
- Easy Auth `Origin: null` writes get a bare 403: `/canvas/` already carries `<meta name="referrer" content="same-origin">`; keep it.
- Reads are not rate-limited today; the waiter caps are the only new read-side limit.
- Public share routes resolve from the directory only; this plan adds no public surface.

## Steps

**MR-1 — kind, grain state, owner answer, page card**
1. **Grain state + answer op** (fields, `AnswerAsync` state machine with the `Rev` check, update refusal after answer, expiry
   evaluation, open-question cap, `KeepsHistory` + orphan rule). *Verify:* `CanvasQuestionGrainTests` (first wins, idempotent repeat,
   conflict on a different answer, **409 on a stale `Rev`**, expired, declined, remove drops it, update refused after answer, one blob
   left after repeated updates of an open question) and `GrainStorageSerializerTests` cases incl. a legacy document without the fields.
2. **Kind + validator + limits + descriptions** (recipe 1-5; not chat-pushable; example in `CanvasAddWidget`). *Verify:* validator rows
   for both types and every cap (4 KB answer cap vs five 500-char fields incl. multibyte).
3. **Owner routes + event + page card + `frame-ancestors`.** *Verify:* `CanvasApiTests` (answer route 404 for others, 409 rules, owner GET answer),
   a header test for `/canvas/` (`frame-ancestors 'self'`) and that `/shared/canvas.html` and `/fleet/` are unchanged, route golden,
   `CanvasPageAssetsTests`.
4. **Share + live hiding** (Q7). *Verify:* `CanvasShareApiTests`/`CanvasShareSseTests`: a question never appears, switch on or off.
5. **E2E:** seed a question via MCP, the card appears with the author banner, answer it in the page, a second answer is refused, Decline
   works, a stale card (the agent updated the question) gets 409 and re-renders, a fresh-context share viewer never shows it.

**MR-2 — the agent reads the answer**
6. **Service + waiter registry** (`CanvasService.Questions.cs`, `CanvasQuestionWaiters`, Q5). *Verify:* `CanvasQuestionServiceTests`:
   owner-only answer, author-only read, wait returns promptly on answer, on expiry, on delete, on cancellation, the 2 s backstop sees
   an answer written without the event (simulating the other replica), a revoked agent is refused on the next re-check, waiter caps.
7. **MCP tool + scope + `canvas_get` state** (name const and description, `McpSurfaceScope.CanvasTools`, the exact array in
   `CanvasMcpServerTests`, answer framing with closing-tag escaping, `CancellationToken`). *Verify:* `CanvasMcpServerTests` (tool lists
   still disjoint; author-only; wait 0 and wait > 0; framing escapes a closing tag; the answered `rev` is returned).
8. **E2E:** an agent call with `waitSeconds` started before the owner answers returns promptly after.
9. **ADR (new), docs, CLAUDE.md** (feature-map row, rule 12: the waiter registry is process-local).

## Acceptance criteria → tests

| AC | Test | File |
|----|------|------|
| AC1 Schema validation: both types, every cap, no secret field kinds, a valid 5x500-char form fits the answer cap | `CanvasWidgetValidatorTests` | `tests/Agent42.Tests/CanvasWidgetValidatorTests.cs` |
| AC2 State machine: first wins, idempotent repeat, conflict, expiry, decline, update refused after answer | `CanvasQuestionGrainTests` | `tests/Agent42.Tests/CanvasQuestionGrainTests.cs` |
| AC3 An answer for a stale `Rev` is refused (bait-and-switch) and the agent sees the answered `Rev` | `CanvasQuestionGrainTests`, `CanvasMcpServerTests` | `tests/Agent42.Tests/` |
| AC4 Only the owner can answer (404 for another user; no agent/chat/share route) | `CanvasApiTests`, `CanvasQuestionServiceTests` | `tests/Agent42.Tests/` |
| AC5 Only the author agent reads the answer; others get the unknown-widget refusal; the answer is framed as data | `CanvasMcpServerTests` | `tests/Agent42.Tests/CanvasMcpServerTests.cs` |
| AC6 Waiting returns on answer/expiry/delete/cancel, re-authorises on every wake, sees a cross-replica answer within the backstop, respects caps | `CanvasQuestionServiceTests` | `tests/Agent42.Tests/CanvasQuestionServiceTests.cs` |
| AC7 A question never reaches a share viewer (snapshot, content route, live stream) | `CanvasShareApiTests`, `CanvasShareSseTests` | `tests/Agent42.Tests/` |
| AC8 New persisted fields round-trip on the Cosmos JSON path; legacy documents default correctly | `GrainStorageSerializerTests` | `tests/Agent42.Tests/GrainStorageSerializerTests.cs` |
| AC9 The card works end to end and shows the author banner; a stale card re-renders | e2e | `tests/e2e/canvas.spec.mjs` |
| AC10 Open-question cap, answer size cap, expiry bounds, no expiry change on update | `CanvasQuestionServiceTests` | same |
| AC11 `/canvas/` carries `frame-ancestors 'self'`; other pages are unchanged | header test | `tests/Agent42.Tests/` |
| AC12 A question widget leaves exactly one content blob (no leak) | `CanvasQuestionGrainTests` | same |

## Quality gates (from `.agentic/quality-gates.yaml`, re-copy at execution)

coverage_new_code_pct_min 80, cognitive_complexity_max 15, method_lines_max 80, method_params_max 11 (`CanvasMcpTools` methods take
many parameters: watch S107), e2e_failing_tests_max 0, vulnerable_packages 0; `dotnet build`, `dotnet test`,
`dotnet format --verify-no-changes`. Measured values only.

## Out of scope

Push notification on a new question (follow-up), answering from a share link or from chat, editing an answer, multi-select and
file-upload fields, webhooks back to the agent, MCP elicitation, answer history, a "waiting for you" badge in the main chat UI,
per-question retention windows.

## Review

Critic pass 2 on this plan (6 medium, 1 low group), **all adopted**:
- M5 bait-and-switch on an open question → `Rev` in the answer request, 409 on mismatch, `AnsweredRev` returned, expiry fixed at creation (Q2, Q4, AC3). **Adopted.**
- M6 waiter wake-up and revocation → grain re-read on wake plus a 2 s backstop, `MayAccessAsync` and author check each time, no release hooks needed, `CancellationToken`, ADR 0089 precedent cited (Q5, AC6). **Adopted.**
- M7 answer cap vs schema → 4 KB (Q3, AC1). **Adopted.**
- M8 CSRF wording and clickjacking → precise statement plus `frame-ancestors 'self'` on `/canvas/` (Q4, AC11). **Adopted.**
- M9 incomplete affected areas → response fields, owner GET, `CanvasWriteStatus`/`Refusal` arm, golden (Q3, Q6, Affected areas). **Adopted.**
- H1 (shared with the log plan) the no-history rule must orphan the superseded blob → Q3, AC12. **Adopted.**
- Low: Q7 wording corrected; the plan split into two MRs. **Adopted.**
