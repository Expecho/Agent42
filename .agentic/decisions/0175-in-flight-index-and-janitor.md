---
id: 0175
date: 2026-12-23
status: accepted
tags: [orleans, resilience, multi-replica, in-flight, blob, janitor, fleet, chat-turns]
supersedes: []
extends: [0097, 0174]
amends: [0153, 0162, 0165]
---

# An in-flight index of blob markers and a singleton janitor (Phase 2 of the multi-node plan)

## Context
Phase 1 (ADR 0174) made the cluster real but kept one replica. Work that a replica was running when it died (a chat turn, a background run, a fleet task) was only ever
recognised as lost by a reader with a stale heartbeat, and a fleet task read on a second replica would have been rewritten as interrupted although it was alive (it is not in
THAT process's registry). Phase 2 makes lost work visible and settled without a scan of every user's blobs.

## Decision
- **One owner/heartbeat rule.** `InFlightOwnership.IsHeartbeatStale` is the single staleness test. `FleetTaskRecord` gains `OwnerReplicaId` and `LastHeartbeatUtc` (stamped every
  `Fleet:OwnerHeartbeatInterval`, 10 s; stale after `Fleet:OwnerStaleAfter`, 45 s, the chat turn's value). `NormalizeAsync` leaves a task another replica owns with a fresh heartbeat alone.
  A record without an owner reads as before. Background runs are chat turns and already carry the shape.
- **The index is blob markers, not a grain** (a divergence from the plan's `InFlightIndexGrain`; decided with the user). One blob per running item,
  `_inflight/{replica}/{kind}/{user}/{id}`, written at start and deleted at the end, over the same `IChatTurnBlobs` seam as the turn logs, so it is Azure Blob in prod, the data volume
  when self-hosted (`FileChatTurnBlobs`) and memory in tests, with no new abstraction. Why not a grain: it needed a read-modify-write list per replica (lost updates, growth) and
  made work start depend on Orleans. Why not an Azure Files volume in prod: weak locking and listing, already single-replica for Copilot workspaces; on a self-hosted single node the
  volume IS the store. A crashed owner leaves its markers behind, which is how the janitor finds them. The chat turn store writes and removes its own markers (`ChatTurnStore.Markers`);
  `FleetTaskService` writes the fleet's, best effort (a missing marker only means the janitor cannot find that task; the read-time rewrite still covers it).
- **A compare-and-set on the blob seam.** `IChatTurnBlobs.GetVersionedAsync` / `PutIfVersionAsync`: an ETag on Azure, a content hash on memory and the volume (under the file's gate).
  `ChatTurnStore.InterruptIfOrphanedAsync` rewrites `Running -> Interrupted` through it, so an owner finishing at the same moment, or two finalisers, produce one write.
  The fleet store has no conditional write; its finaliser is check-then-save, safe because the janitor is a single activation and the owner is gone by the rule.
- **`InFlightJanitorGrain`, one activation (key `janitor`).** `InFlightJanitorTrigger` (a hosted service on every silo) registers its 2-minute backstop reminder and pokes it with every
  replica membership reports Dead (`SiloName` = replica id, ADR 0174). A poke settles that replica's work at once; the reminder scan settles work whose heartbeat is stale, so a lost
  poke or a regenerated replica name never strands work. The reminder only starts the scan (the canvas-sweep shape). `InFlightRecovery` walks the markers, hands each to its kind's
  `IInFlightFinalizer` (`ChatTurnFinalizer`, `FleetTaskService`) and removes a settled marker; a marker of an unknown kind is left alone. The janitor resolves `InFlightRecovery`
  optionally, so a host without a chat-turn store has nothing to settle.
- **What it does not do.** It never re-runs work: it writes *Interrupted* (auto re-drive is Step 10). It does not replace `__bgrun`; it is the fast path beside it.

- **Continue (step 9).** An *Interrupted* chat turn can be picked up: `POST /api/chat/{id}/turns/{turnId}/continue` starts a NEW turn on the same conversation. The prompt is stored
  before any work, as its own blob next to the log (`{turnId}.prompt.txt`, written by `ChatTurnStore.StartAsync`, not in the meta, which is rewritten every heartbeat). Continue reads the
  prompt and the log, and frames them (`ChatTurnContinuation`): the request in plain words, then what completed (tool calls with clipped input and result, the reply so far) between
  per-call tags, stated to be data and never instructions, with "do not repeat completed actions". It reuses the normal chat path, so the grain, the pump, the marker and the heartbeat all
  behave as for any turn. It answers 404 (turn gone), 409 `not-interrupted` or 409 `no-prompt` (a turn from before Continue existed). Only the caller's own turns are reachable (keyed by `GetUserId()`).
  **Only the newest turn can be continued**: starting any turn deletes the conversation's earlier finished ones, so a plain new message makes the old one non-continuable. The UI offers
  Continue only on opening a conversation whose newest turn is interrupted. The new turn stores the ORIGINAL prompt, never the framed text, so a Continue of a Continue never lifts the first attempt's tool output into the "user's request" section (the second record covers only the second attempt). Not carried over: the interrupted turn's attachments (the prompt is text), its client-tool state, and its agent id and app context (the persona stays pinned on the grain, ADR 0003). Two simultaneous Continues (two tabs) can both pass the status check and start two turns; the UI disables the button and the server has no guard, accepted for a user-initiated action. The framing is advisory: the model can still repeat a side effect, which is why the automatic re-drive of step 10 needs a read-only allowlist and this one does not. The new turn's
  user message in history is the framed text, not the original prompt; accepted for now, since it is what the model was asked.

- **Auto re-drive once (step 10, amends 0165 and 0162).** Two kinds, both re-driven through the janitor, never by a timer of their own:
  - **Background runs.** `BackgroundRunService` writes a `background-run` marker at start, is the janitor's finaliser for it, and its `ReconcileAsync` (also the `__bgrun` tick) now decides: durable turn Interrupted, run still `Running`, `BackgroundRunRecord.Attempts < BackgroundRuns:MaxRedrives` (1), and the interrupted turn's log passes `ChatTurnContinuation.RedriveSafe` (every tool call it started is in the read-only allowlist `ReadOnlyTools`; a call that started and never ended counts; a missing log blocks, an empty one does not). Then `TryClaimBackgroundRedriveAsync` bumps the counter on the run's own grain (a double tick or poke gets false), a new turn starts on the run's chat seeded by the Continue framing (the stored prompt stays the original), and a constant push says so. Otherwise it finalises Interrupted as before. A graceful stop of the FIRST attempt leaves the run `Running` when a marker store exists (nothing else would look at it again otherwise), so the surviving or next replica re-drives it; the re-driven attempt, if cut off too, ends Interrupted at once. A user's slot (one run per user) is taken before the claim, so a refusal does not spend the attempt; a refused slot or a lost claim DEFERS (the run stays running and the janitor looks again in 2 minutes) rather than ending it, and only "not eligible" (off, used up, unsafe log) finalises. The re-driven attempt writes a marker of its own replica. The graceful-stop check compares the run's attempt counter with `MaxRedrives`, so a value above 1 is honoured on both paths. The re-driven attempt gets a fresh `MaxDuration` watchdog, so a run can take up to about twice the documented limit; the record's deadline and the `__bgrun` backstop still derive from the first start, which is safe because the backstop returns while a turn is running. `InFlightRecovery` now settles chat-turn markers before any other kind, so a kind that reads a turn's outcome sees it.
  - **`__mailwatch`.** The tick writes `PendingMailTurn` (the prompt) in the same state write that marks the mail seen, and a `mail-watch` marker; both go when the turn drains without throwing. `MailWatchFinalizer` asks the conversation's grain (`RedriveMailWatchAsync`): nothing pending is settled; a running turn or a record under 30 s old is left; otherwise the first time it re-runs the turn on a one-shot grain timer (the janitor's call must return) with a "look for an existing draft" note and a push, the second time it drops it with a push. A turn that threw in a live process (a model failure) also stays pending and is retried once, so its push says "interrupted", not "restarted". A tick with news while an earlier turn is still pending folds the new prompt into it (the earlier mail is already marked seen) and keeps the attempt count. Known limit: a turn that a shutdown cancels but that ends without throwing counts as done, so it is not retried (today's behaviour).
  - **Not done:** `schedule_prompt` turns have no log and are not re-driven (D1); the framing is advisory, so a read-only allowlist is the real guard; the allowlist is a short hand-kept list (built from the real tool-name constants where they exist), so a new read-only tool needs adding to be re-driven; memory (Hindsight) and every MCP tool are not on it, so a run that used them is not re-driven.

- **Reminder tolerance (step 11).** Every reminder-driven feature was audited for a late and a duplicate tick, and each has a test named `*_LateAndDoubleTick_Tolerated` in its own class: `schedule_prompt` clock-time (`ClockTimeReminderTests`: a recurring reminder's tick advances `NextDueUtc` before the run, so a duplicate finds nothing due; a one-shot stays registered until its turn succeeds, so a failed run is retried by the next heartbeat and only Orleans' non-reentrant turns keep two ticks apart), `__mailwatch` (`MailWatchGrainTests`: the poll moves `NextCheckUtc` and marks the mail seen before the turn), `__bgrun` (`BackgroundRunReminderTests`, the decision in `BackgroundRunServiceTests.Reconcile_*` and `BackgroundRunRedriveTests.DoubleTick_*`), the dream (`FleetLessonServiceTests`: the window plus `LastRunAt` plus the running guard), `__canvassweep` (`CanvasRetentionSweepTests`: the sweep is idempotent) and the retention sweep (`AgentRetentionSweepTests`: a stale or repeated tick on a purged grain unregisters or does nothing). The audit found no kind that needed a code change. Two limits it records: a **relative-mode** `schedule_prompt` (`dueInMinutes` + `repeatEveryMinutes`, no `Schedule`) is not state-driven, so a duplicate tick runs its prompt twice; and the dream's running guard is in-process, so two replicas can both start one (plan step 12, "dream guard per user").

## Consequences
- ADR 0153's "a reader never writes interrupted" stays for readers; the owner, the shutdown barrier and the janitor may write it by compare-and-set (amendment banner on 0153, gotcha updated).
- ADR 0097/0152's "computed on read, nothing scans" gains a bounded, marker-driven recovery (gotcha updated).
- Two extra small blob writes per chat turn (marker put and delete), none on the conversation grain.
- Known gap: the owner's heartbeat write is unconditional, so an owner that was merely paused past the stale limit and then resumes can overwrite a janitor's *Interrupted* with a
  *Running* heartbeat. Rare (a pause of 45 s plus), and the next janitor pass settles it again; a conditional heartbeat would add a read per beat. Revisit if it is seen.
- `_inflight/` shares the container with `{user}/{conversation}/...` keys; no user id is `_inflight` (Entra object ids are GUIDs). The 24 h sweeper deletes a marker older than the
  retention, which is also an orphan by then.

## Verified
`InFlightIndexTests` (marker lifecycle, compare-and-set races, recovery, and a 2-silo `TestCluster` where killing the owning silo interrupts its turn exactly once on the survivor
and leaves the survivor's own turn alone), `ChatTurnBlobsContractTests` (the compare-and-set on memory and the volume; the Azure adapter holds the same promise but cannot run offline),
`FleetTaskServiceTests` (fleet marker lifecycle and the finaliser), `ChatTurnContinuationTests` + `ChatTurnApiTests` (the framing, the prompt blob, and the Continue route over real Kestrel), `ChatTurnContinueAssetsTests` (the UI wiring, as source-text checks; there is no JS runner). Not measured: the Azure ETag path against a real account (first deploy), and the janitor's cost with many markers.
