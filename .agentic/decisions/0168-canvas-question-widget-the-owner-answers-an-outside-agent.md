---
id: 0168
date: 2026-12-13
status: accepted
tags: [canvas, question, input, owner, agents, egress, clickjacking, grains]
supersedes: []
extends: [0166, 0133, 0089]
amends: []
---

# Canvas question widget: the owner answers an outside agent

## Context
Until now a canvas (ADR 0166) was one-way: agents write, the owner reads. An outside agent often needs a human decision ("deploy to prod?", "which
of these three?", "what is the ticket number?") and has no way back: elicitation does not exist on the stateless canvas MCP surface (ADR 0133).
This is the first widget where the owner's input flows to an outside agent, so it changes the standing assumption and gets its own record. Two
milestones: part 1, the kind, the grain state, the owner answer route and the page card (an owner can answer; nothing reads it yet, this record's
first half); part 2, the agent read `canvas_get_answer` with its in-process waiters (appended below as an amendment when it ships).

## Decision
1. **A fourteenth kind, `question`** (default size 4x4). Content JSON `{"prompt","type":"choice","choices":[{"id","label"}],"expiresInMinutes"}` or
   `"type":"form"` with `"fields":[{"id","label","kind":"text|number|bool|select","options","required"}]`. Prompt 500 characters; 2 to 6 choices
   (id `[a-z0-9_-]{1,32}`, label 60); 1 to 5 fields (label 80, a text answer up to 500 characters, a `select` has 2 to 10 options);
   `expiresInMinutes` 1 to 10 080 (default 1 440). **There is no password, secret or file field kind** (phishing: a form on our trusted origin must not
   harvest secrets). One parser, `CanvasQuestionSpec.TryParse`, serves the validator, the owner's answer and the page.
2. **One answer per question, first wins, final.** States `open`, `answered`, `declined` (the owner can always decline so the agent can proceed) and
   `expired`. The expiry is **stamped at creation** into the record (`ExpiresUtc`) and never moves: an update of an open question may reword it but
   never extends it, and the state is derived lazily from `ExpiresUtc` (no sweeper). The same answer again is idempotent; a different one is a 409.
   An answered question's content **cannot be updated** (`CanvasWriteStatus.Answered`; the agent asks a new one); a title can.
3. **The answer lives in the grain, not in Blob.** Five trailing `CanvasWidgetRecord` fields `[Id(16..20)]` with defaults (`Answer`, `AnsweredUtc`,
   `ExpiresUtc`, `QuestionState`, `AnsweredRev`: no bool, no collection), proven on the Cosmos JSON path with a legacy document
   (`GrainStorageSerializerTests`). The answer is stored in one canonical JSON form (`{"choice":"yes"}` or `{"values":{...}}`, fields in schema order)
   and capped at **4 KB** (`MaxQuestionAnswerBytes`: five 500-character text fields are 2 500 characters before the JSON, so 2 KB would make a valid form
   unsubmittable; an over-cap answer is refused with a message, multibyte text can reach it). 100 questions at the cap stay far under 1 MB of the 2 MB item
   (`CanvasQuestionGrainTests`). A question **keeps no revisions** (`CanvasWidgetKinds.KeepsHistory`, shared with the log) and orphans the superseded blob.
   Open questions are capped at 10 per canvas (`MaxOpenQuestionsPerCanvas`); an answer counts as a write for the retention clock.
4. **Only the signed-in owner answers, through a new owner route** `POST /api/canvases/{id}/widgets/{widgetId}/answer` `{rev, answer | declined}`
   (Easy Auth default-deny, `GetUserId()`, another user's canvas is a 404, an agent or chat author is Forbidden). **The request carries the widget `Rev` the
   card was drawn from and the grain answers 409 on a mismatch**, so an agent that swaps the prompt (same choice ids) cannot inherit the owner's "yes";
   the stored `AnsweredRev` is what the agent will read. The server validates the answer against the question's own schema (choice id in the set, field types
   and caps, required fields, unknown fields refused). `GET .../answer` returns the stored answer to the owner for the "Answered: ..." display; the widget
   response carries only the state and the times, never the answer text. Nobody but the author agent may reword a question (the banner names the asker).
5. **Write-protection, stated precisely.** In Easy Auth mode there is no cross-site Origin check; the defence is that the route takes a JSON body, which a
   cross-site form cannot send without CORS (`<meta name="referrer" content="same-origin">` on `/canvas/` only stops Easy Auth rejecting `Origin: null`, it is not
   CSRF protection). In Entra mode `AuthGateMiddleware.IsCrossSite` rejects cross-site writes. **Clickjacking:** the page had no frame protection and this is its
   first one-click consequential action, so `/canvas/*` now answers `Content-Security-Policy: frame-ancestors 'self'` (`CanvasPageHeaders`, installed before the
   static files in both hosts). The share viewer and `/fleet/` are untouched.
6. **Live UI.** A new hub event `widget-answered` (`{rev, widget}`); the card shows the prompt, the banner "**Asked by <name>, an outside agent. Your answer is sent
   to it.**" (the key's name, never the content), the buttons or a small form, Decline, the time left, and the result. Only `textContent` and real controls.
7. **Never on a public link.** `IsShown` has an explicit arm returning false for `question` on every switch value, so the snapshot omits it and the live stream
   (default-deny for unknown event types, and `widget-answered` is not forwarded) never carries it.
8. **Not chat-pushable** in v1 (a chat can simply ask in the conversation): `question` is not in `CanvasToolLimits.AllowedKinds`, and the chat tools cannot read or answer.
9. **Egress (ADR 0013 extension, rule 13).** The owner's answer goes to an outside agent the owner themselves keyed on their own canvas; that is the feature. It is the
   owner's own reply to one specific question, bounded (4 KB), and shown to the owner beside the asker's name before they send it.

## Alternatives considered
- **MCP elicitation.** Rejected: the canvas surface is stateless (no server push), ADR 0133 already records why it cannot work here.
- **Store the answer as a blob or in the widget content.** Rejected: the agent owns the content and rewrites it; the answer is the owner's and must survive and bind to a revision.
- **Answer without a revision.** Rejected: the prompt-swap bait-and-switch (the owner reads v1, the agent sets v2 with the same ids).
- **A sweeper for expiry.** Rejected: a derived state on read is enough and needs no timer (rule 12).

## Consequences
- The page now has a consequential owner action and a frame-ancestors header; a future static page under `/canvas/` inherits it.
- Part 2 adds `canvas_get_answer` with process-local waiters (single replica, rule 12); until then an answer is visible to the owner only.
- Web push when a question is posted (ADR 0028) is a valuable follow-up and is out of scope.
