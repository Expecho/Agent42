---
id: 0176
date: 2026-12-23
status: accepted
tags: [orleans, multi-replica, mailbox, fleet, dream, caps, owner-routing]
supersedes: []
extends: [0097, 0124, 0174, 0175]
amends: []
---

# A per-replica mailbox, owner-routed fleet calls, store-counted caps and a cluster-wide dream claim (Phase 3, step 12 of the multi-node plan)

## Context
ADR 0175 made a task read from another replica no longer be rewritten as interrupted. It did not make that task *reachable*: a running fleet task lives only in its owner's process (the registry, the event log's live subscribers, the budget that a stop cancels, the open question an answer completes). With a second replica a stop, an answer or an SSE subscription that lands on the other one found nothing and answered Conflict or an empty log, a delete removed the record of a live task, and the caps (one task per user, `MaxConcurrentTasks`) and the one-dream-per-user guard counted only their own process. `maxReplicas` stays 1 until Phase 4; this is what makes more than one safe for the fleet.

## Decision
1. **A mailbox grain per replica** (`IReplicaMailboxGrain`, spike S2): keyed by the replica id (which is the Orleans `SiloName`, ADR 0174), `[PreferLocalPlacement]`, activated by its owner at startup (`ReplicaMailboxTrigger`) and kept alive. A call from any replica reaches the owner. It serves the owner's `IReplicaWorkEndpoint` (implemented by `FleetTaskService`, resolved optionally by the grain like the other ports). **It refuses to activate on any silo but the one it is named after**: S2 measured that after the owner dies the same key silently activates a *ghost* mailbox on a survivor, which would swallow a stop to a dead owner. A caller reads the refusal as "owner gone" and answers Conflict (stop, answer) or serves the stored log (subscribe), and the janitor settles the task.
2. **Fleet owner routing.** `StopAsync`, `AnswerAsync` and `SubscribeAsync` run locally when the task is in this process's registry; otherwise, when the stored record is Running with a live heartbeat on ANOTHER replica, the call goes to that replica's mailbox. The whole subscription is forwarded (stored replay plus live), as an `IAsyncEnumerable` over the grain call, after a ping that proves the owner is reachable. The request's cancellation travels to the owner, and an idle follower does not hold the mailbox (a stop is served while a stream waits): both are tested. `DeleteAsync` answers Conflict for any record that is still Running after the read-time normalisation (before this it would delete a live task's record, events and workspace). The routing is by the record's `OwnerReplicaId` (ADR 0175), and the mailbox methods work on their own process only and never forward again.
3. **Caps count the other replicas.** The per-user cap reads the user's tasks from the store (a Running record with a fresh heartbeat on another replica); the global cap adds the `fleet-task` in-flight markers (ADR 0175) written by other replicas. Both are read once per submit, outside the local submit lock. Two replicas submitting at the same instant can each pass; the overshoot is bounded by one task per replica. A marker whose owner died lingers until the janitor settles it (about two minutes) and only makes the cap more cautious.
4. **The dream guard is cluster-wide.** `IFleetDreamClaimGrain` (per user, persisted: owner replica + expiry) is taken before a dream starts and released when it ends; the claim's TTL is the dream's own timeout plus two minutes, so a replica that dies mid-dream does not hold it for ever (30 minutes when the operator set no dream timeout). Release is best effort: a failed release is logged and the claim expires by itself, and a claim that THIS replica holds for a dream not in its own map (a restart that kept the replica id) does not count as a running dream. The in-process registry still serves `WhenIdleAsync`. A dream entry stored as `running` reads as interrupted only when it runs on NO replica (before: when it was not in this process, which would have rewritten a live dream of the other replica).
5. **Per-task state follows the owner without code.** The push counter, the workspace notes and the Copilot permission policy live on the `RunningFleetTask` and are only ever read by that task's own run; every cross-replica entry point above goes to the owner, so none is read elsewhere (workspace downloads and the task record come from the store).

## Alternatives considered
- **Counting caps in a grain** (a slot per user, a global counter): exact, but a second place for the truth to disagree with the store after a crash, and a hot singleton. The store plus markers are already the truth the janitor settles; the bounded overshoot is accepted.
- **Orleans streams or store polling for the event stream:** step 16's question (S2b) for fan-out to many subscribers. A single owner-forwarded subscription needs neither.
- **An in-memory dream claim:** loses the claim when the claim grain moves while the dream still runs; persisted costs one write per dream.

## Consequences
- The fleet works with two replicas for: stop, answer, follow, caps and the dream. A delete is not routed: it answers Conflict while another replica runs the task (a stop comes first), which `FleetTaskService.DeleteAsync` does on purpose (corrected by the 2026-12-23 audit). Still single-replica (steps 13 to 17): the chat gateway, the local bridge, the replay guards, the canvas/office hubs' fan-out.
- A call made in the few seconds before the owner has activated its mailbox (the replica is just starting) reads as "owner gone": a stop answers Conflict and the user retries.
- `ReplicaMailboxTrigger` skips hosts whose silo name is not the replica id (the Aspire resource's own clustering, DevHost, test silos): they have no second replica.