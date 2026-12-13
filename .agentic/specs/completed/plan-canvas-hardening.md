# Plan — Canvas follow-up 3: hardening, gated on production measurements

planned-against: main @ 96a2fb5 (**plan 1 not merged and not deployed at plan time** — see S0)
Order: this is **plan 3 of 3**, see `.agentic/specs/canvas-roadmap.md`. **Starts after plan 2 is merged and plan 1 is deployed with its post-deploy checks M1 and M2 recorded** (M2 is the SSE-through-ingress check item D needs). The series runs one plan at a time.

## Overview

Plan 1 ships with deliberately conservative choices that were made without production numbers: a polling share viewer, latest-only
widget content, hard caps instead of retention, in-process rate limits. This plan turns each into a **go/no-go decision from observed
data**. Nothing here is built on a guess: S1 collects the numbers; each item below is executed only if its criterion is met, and
dropped (with the reason recorded in the ADR) otherwise.

## Decisions (mine; flag any you disagree with at approval)

- **H0** Each item is independent and **individually optional**. The executor decides go/no-go per item at S1 and records it.
- **H1** Item order when several go: quotas (A) → retention (B) → history/undo (C) → live share viewer (D). Reason: A and B bound
  cost and storage, C changes the storage shape (do it before more content exists), D is purely a UX upgrade.
- **H2** Any new reminder-based sweep follows ADR 0140's shape (reserved reminder name, state-driven period, skip while a run is in
  flight), and any new persisted field is a trailing `[Id(n)]` with a default (rule 2).

## Affected areas

All of it is plan-1 code that does not exist at plan time, so **nothing below is verified against the tree**; S0 re-verifies. Expected
homes: `src/Agent42.Agents/Canvas/` (grains, limits), `src/Agent42.Backend/Canvas/` (service, event hub, share routes, blob adapters),
`src/Agent42.Backend/wwwroot/shared/canvas.html` (share viewer), `infra/modules/storage.bicep` (a lifecycle rule or a second
container only if needed), `infra/smoke-test.sh`, docs. Existing exemplars that **do** exist: the retention sweep
(`src/Agent42.Agents/Conversations/AgentGrain.RetentionSweep.cs`, `RetentionLimits.cs:76-95`, ADR 0140, gotchas `:292`), fleet SSE
(`src/Agent42.Backend/Fleet/AgentApi.Fleet.cs:231-250`), the fleet canvas version pruning (`FleetCanvas.cs:247-257`, 20 versions,
manifest first then blob delete).

## Context & constraints

**C1 — What to measure (S1) and the criteria.** Numbers come from the owner's production telemetry/`/dashboard` (ADR 0009/0010/0031) and
a one-off Blob/Cosmos listing run by the user (the agent never touches prod IAM or runs sensitive prod lookups itself; memory
`iam-changes-need-explicit-user-execution`):

| Item | Go when (initial thresholds, adjust with the user at S1) | Else |
|------|-----------------------------------------------|------|
| A Quotas (per-user total canvas bytes, per-user write budget) | a user's total canvas bytes across canvases exceed a number agreed in S1, or the write-rejected / cap-refusal metrics (required by plan 1 S5, AC23) show repeated hits | keep plan 1's caps, record why |
| B Retention (idle canvases) | the count of canvases with no write for 30+ days, or the `canvas` container size, exceeds a number agreed in S1 | keep manual delete |
| C History/undo | the owner says they want it (a decision, not a metric) | keep latest-only |
| D Live share viewer (SSE) | the share-poll metric shows load worth removing **and** M2 proved a GET `text/event-stream` streams through the ingress on an excluded path | keep polling |

Every threshold is a placeholder to be set with the user in S1; none of these numbers is a measured fact. If a metric named here is missing in the merged plan 1 code, S0 adds it (a prerequisite commit) before S1 collects anything.

**C2 — A. Quotas.** (If C, history, also goes, the byte counters must include retained revisions, or C updates this logic: do A and C together or make C own the change.) Per-user total blob bytes and canvas count are checked in `CanvasService` (single writer, plan 1 S5). Counters
that must survive a restart live in the **index grain** (trailing `[Id(n)]` field, Cosmos JSON-path test); a purely in-process counter
is wrong across a restart and a rollover overlap (rule 12 covers only *single-writer* state; this one is a billing-style limit).
Refuse, never truncate; the refusal text tells the agent what to delete.

**C3 — B. Retention.** Copy ADR 0140's reserved-reminder shape, **per user** (one `__canvassweep` reminder on the canvas index grain,
period clamped like `SweepPeriod`), not per canvas (a reminder per canvas would multiply registrations; the retention gotcha
`:292` says the sweep is a reserved reminder and a delete leaves dangling ids, so the sweep must remove index entry, share-link
directory entry and blobs in the order plan 1's delete uses: grain first, then blobs). A canvas with an active share link or a recent
write is not idle. Opt-in per canvas with a preset (like `RetentionLimits.Presets`), default **off**: deleting a user's data by default
is the wrong direction for a feature that is about keeping evidence.

**C4 — C. History/undo.** Plan 1 stores the latest content only and deletes the superseded blob after the grain commit. History
means keeping the last N revisions' blobs (fleet precedent: 20 per page, `ArtifactLimits.MaxVersionsPerArtifact`) and a per-widget
revision list in the grain, bounded against the 2 MB grain item limit (the reason plan 1 kept widget content out of the grain).
Restore = a new write of old content by the owner, attributed to the Owner author, never an in-place rewind. Agents cannot see or
restore history in the first cut (keeps the MCP surface unchanged).

**C5 — D. Live share viewer.** Only if M1 proved the ingress passes an SSE GET on an excluded path (ADR 0070 measured POST only). If it
does: a public SSE route inside `/api/share/canvas/{token}/...`, with the snapshot-then-live rule (plan 1 K9), a **per-token connection
cap and an idle timeout** (public, unauthenticated: a slow-loris surface), and `Cache-Control: no-cache` + `X-Accel-Buffering: no` like
fleet. Revoke must close open streams (revoke-via-directory-first means new connections fail; add an explicit close for live ones).
If the measurement shows it does not work, record that in a gotcha and drop D.

**C6 — Rule 12 list.** Whatever in-process state items A–D add (SSE per-token counters, sweep skip flags) joins the ADR's list of
single-replica state.

## Steps

Branch per item: `feature/canvas-<item>`; one MR per item that goes. Docs/ADR rides with each.

**S0 — Drift check (no code).** Re-read plan 1's *Progress* and the merged code; confirm every path in *Affected areas* and the names
used here. Fix this plan first where they differ.

**S1 — Measure and decide (no code merged).** Confirm M2 was recorded in plan 1's Progress; if it was not, prepare the curl for the user to run now (item D is no-go without it). With the user: collect the C1 numbers (the user runs any prod listing/IAM-adjacent command;
the agent prepares it), set thresholds, and write a **go/no-go table into Progress** for A–D. Items marked no-go are removed from
Steps and recorded in the ADR as "considered, not needed because <number>". *Verify:* the table exists with a source for each number.

**S2 (A) — Quotas.** Per-user counters in the index grain, `CanvasService` checks, owner-page usage meter, refusal texts.
*Verify:* `CanvasQuotaTests` (cap hit refuses, delete frees, restart keeps the count, Cosmos JSON-path test for the new fields).

**S3 (B) — Retention.** Per-canvas preset (owner API + page control), per-user reserved reminder sweep, delete in plan 1's order.
*Verify:* `CanvasRetentionSweepTests` modelled on `tests/Agent42.Tests/AgentRetentionSweepTests.cs` (idle deleted, share-linked kept,
recent write kept, sweep skipped while a write is in flight, dangling ids cleaned).

**S4 (C) — History/undo.** Keep last N blobs, per-widget revision list, owner "history" drawer, restore-as-new-write.
*Verify:* `CanvasHistoryTests` (N bound, oldest pruned manifest-first then blob, restore attributed to Owner, grain stays under size with
the max count of widgets × N).

**S5 (D) — Live share viewer.** Per C5. *Verify:* `CanvasShareSseTests` (snapshot then live exactly-once, cap per token, revoke closes
streams, unknown token 404) and a recorded **manual** post-deploy check against the real ingress.

**S6 — Docs, ADR, smoke.** One ADR for the series of items that went (and the no-go reasons for those that did not);
`docs/features/canvas.md`; `CLAUDE.md` rule 12 list; `infra/smoke-test.sh` gets the public `401` check for `/api/canvas-mcp` if plan 1 did
not already add it.

## Acceptance criteria → test mapping

| AC | Proven by | Where |
|----|-----------|-------|
| AC1 The go/no-go table exists, each row cites its measurement and who ran it | **Manual, recorded** (Progress section) | S1 |
| AC2 (A) Per-user byte/canvas caps refuse without truncating; deleting frees quota; the counter survives a restart; new persisted fields round-trip on the Cosmos JSON path | `CanvasQuotaTests`, `GrainStorageSerializerTests` cases | `tests/Agent42.Tests/` |
| AC3 (B) The sweep deletes idle canvases with their blobs, share link and index entry, and spares share-linked, recently written and opted-out canvases | `CanvasRetentionSweepTests` | `tests/Agent42.Tests/CanvasRetentionSweepTests.cs` |
| AC4 (B) Retention is off by default | `CanvasRetentionSweepTests` | same |
| AC5 (C) History keeps at most N revisions per widget, pruned in the safe order; restore is a new Owner-attributed write; grain size stays bounded | `CanvasHistoryTests` | `tests/Agent42.Tests/CanvasHistoryTests.cs` |
| AC6 (D) Public SSE: exactly-once snapshot+live, per-token connection cap, revoke closes streams, unknown token 404 | `CanvasShareSseTests` | `tests/Agent42.Tests/CanvasShareSseTests.cs` |
| AC7 (D) SSE through the real ingress works on the excluded path | **Manual, post-deploy, recorded** | S5 |
| AC8 Every item that went records its in-process state in the rule 12 list | `/sync-docs` review of `CLAUDE.md` | S6 |

## Quality gate checklist (copied from `.agentic/quality-gates.yaml` at plan time, 2026-12-12; **re-copy at execution**)

`coverage_new_code_pct_min: 80` (`check-new-code-coverage.mjs`), `cognitive_complexity_max: 15` (S3776), `method_lines_max: 80` (S138),
`method_params_max: 11` (S107), `e2e_failing_tests_max: 0` (Playwright), `vulnerable_packages: 0`. Plus `dotnet build`, `dotnet test`,
`dotnet format --verify-no-changes`, `az bicep build` if infra changes. Report "Actual" only from a command run, else SKIPPED (hard rule 3).

## Out of scope

- Multi-user shared ownership of one canvas, per-widget comments, and agent-visible history.
- Any Azure RBAC change (hard rule 5: prepare the command, the user runs it).
- Anything plan 2 (chat push) owns.
- Changing plan 1's widget kinds or its MCP tool surface.

## Review

Critic pass (relevant findings; none rejected):
- H3 item D's SSE precondition was never measured → plan 1 adds post-deploy check M2; S1 here confirms it or prepares the curl. **Adopted.**
- M6 go/no-go criteria had holes (undefined N, per-canvas metric for a per-user quota, assumed telemetry) → C1 table rewritten around named metrics that plan 1 S5/AC23 now requires, thresholds set with the user in S1, S0 adds any missing metric. **Adopted.**
- L1 quotas vs history interaction → noted in C2. **Adopted.**
- M1 ordering → roadmap is now strictly sequential; header updated. **Adopted.**

## Progress and divergences

### S0 drift check (2026-12-13, against main after plans 1 and 2 merged)

Names in this plan differ from the tree; the tree wins:

- Grains are in `src/Agent42.Agents/Canvas/` (`CanvasIndexGrain.cs` holds `CanvasIndexState` and `ICanvasIndexGrain`; also `CanvasGrain`, `CanvasAgentRegistryGrain`, `CanvasShareDirectoryGrain`, `UserCanvasSharesGrain`).
- `CanvasService` (split into `.Widgets`, `.Share`, and now `.Quota` partials), `CanvasMetrics.cs`, `CanvasWriteLimiter.cs`, `CanvasShareLimiter.cs` and the owner API (`AgentApi.Canvas.cs`, `AgentApi.CanvasSharing.cs`) are in `src/Agent42.Backend/Canvas/`.
- Limits are in `src/Agent42.Agents/Canvas/CanvasLimits.cs` (no separate quota type). The metrics plan 1 required exist: `canvas.writes.rate_limited`, `canvas.cap.refused` (tag `cap`), `canvas.share.polls`.
- Plan 1 delete order is grain first (`DeleteAllAsync`), then blobs by prefix, then the index row (`DeleteCoreAsync`).
- The share viewer is a polled `/api/share/canvas/{token}` (ADR 0166 MR-D), the chat tools exist (plan 2), no history exists (latest-only).

### S1 go/no-go table (decided WITHOUT production data)

The user instructed "build plan 3 anyway" on 2026-12-13 although no production measurements exist (no `/dashboard` numbers, no M2 result). So AC1's "cites its measurement" cannot be met; every row below is an owner decision and every threshold is a default that is **unmeasured**.

| Item | Decision | Basis |
|------|----------|-------|
| A Quotas | GO (built without production data at the user's instruction 2026-12-13; threshold = default value 100 MB per user and 600 writes/hour per user, unmeasured, revisit with /dashboard numbers) | none; defaults |
| B Retention | GO (built without production data at the user's instruction 2026-12-13; threshold = default value 30 idle days, preset off by default, unmeasured, revisit with /dashboard numbers) | none; defaults |
| C History/undo | GO, owner decision | the owner asked for it |
| D Live share viewer | GO (built without production data at the user's instruction 2026-12-13; threshold = default per-token cap, unmeasured, revisit with /dashboard numbers); **built OFF by default behind a config flag until M2 is run by the user** | none; M2 (SSE GET through the ingress on an excluded path) not yet run |

### S2 (A, quotas) progress

Built on `feature/canvas-quotas`. Design and defaults are in the ADR 0166 amendment "quotas (plan 3, item A)". Divergences from C2: none in substance; the canvas-count cap already existed (`MaxCanvasesPerUser`), so only the byte counter and the per-user write budget are new. The byte cap is an optional `CanvasService` constructor argument so tests can use a small cap.

**S3 (item B, retention), 2026-12-13:** built per C3. Preset (off/30/90/365 days) on the index row, `LastWriteUtc` on the canvas (legacy canvases with no timestamp are never idle), per-user `__canvassweep` reminder on the index grain that only starts `ICanvasSweeper` (a tick awaiting the sweep would wait on its own mailbox), the sweep re-decides under the per-canvas lock and deletes through `DeleteCoreAsync`. Optional constructor parameter for the port (an `IServiceProvider` parameter fails the silo's required-services check). Thresholds unmeasured.

**S4 (item C, history/undo), 2026-12-13:** built per C4: last 10 revisions per widget (`CanvasLimits.MaxRevisionsPerWidget`, measured about 480 B per revision record), retained revision bytes count toward the per-canvas and per-user caps (C owns the accounting change via `StoredBytes()`), history yields to the per-canvas cap, restore is a new Owner-authored write (so the owner becomes the widget author), owner-only routes, image revisions listable and restorable but without preview. Unmeasured default.

**S5 (item D, live share viewer), 2026-12-13:** built per C5 WITHOUT the M2 measurement: the route ships OFF (`Canvas:ShareLive:Enabled`, env `Canvas__ShareLive__Enabled`, default false, bare 404 when off) and the viewer falls back to polling. Caps: 3 streams per token, 100 global, 10 min max age, 10 s write deadline, named `ping` heartbeat every 15 s, stall watchdog 40 s. Revoke: re-resolve before each data frame (1 s cache) plus a 5 s idle recheck; no data frame is written more than about 1 s after a revoke. Public viewers count against the owner's hub caps (20 per canvas, 50 per user).

## Closed 2026-12-13

All four items built (PRs #362 A, #363 B, #364 C, D this series), each without production data at the user's instruction; thresholds are unmeasured defaults. Still open and manual: M1, M2 (then flip the D flag), AC21, plan 2's AC10, and the go/no-go table's AC1 (no measurements exist). A stray `.claude/worktrees/*/SonarLint.xml` makes `QualityGateTests` fail locally; it is not part of the repo.
