---
id: 0178
date: 2026-12-23
status: accepted
tags: [orleans, multi-replica, sse, canvas, office, mailbox, fan-out]
supersedes: []
extends: [0166, 0173, 0176]
amends: []
---

# Cross-replica fan-out of the live streams (Phase 3, step 16 of the multi-node plan; spike S2b)

## Context
`CanvasEventHub` (canvas SSE, share-live) and `OfficePresenceHub` (the virtual office) are in-process: a write applied on replica A never reached a subscriber attached to replica B. The fleet event log needed no fan-out: step 12 routes a fleet task's stream to its owner replica.

## Decision
**Mechanism (S2b): the replica mailbox of ADR 0176, one call per peer.** `ReplicaBroadcast` queues a change `(kind, key, JSON)` and a single consumer sends it, in order, to the mailbox of every OTHER `Active` silo of the membership table (all peers in parallel, 5 s each). The mailbox's new `BroadcastAsync` hands it to `IReplicaBroadcastSink`, which looks the kind up and calls the hub's LOCAL publish (`CanvasEventHub.PublishLocal`, `OfficePresenceHub.ReportLocal`), which never sends again, so a broadcast cannot loop.

**Why not the alternatives.** Orleans streams need a provider and a new store (and a new role on Azure). Polling the store is slow and costs a read per subscriber per tick. The clients already tolerate a gap by re-reading by revision (canvas) or by resnapshot (office), so a lossless transport buys nothing a re-sync does not already give; the mailbox is proven (S2) and needs nothing new.

**Semantics.** Best effort. A full queue (4096) drops the new message, a peer that does not answer is skipped, a silo that has not activated its mailbox yet misses it. Per sender the order is kept; across senders it is not (two replicas writing one canvas can publish revisions in either order; a subscriber's stream drops only events at or below its snapshot, so a late lower revision is delivered after a higher one, and the client's re-read by revision is what repairs it). `CanvasService._locks` stays per replica on purpose: it only orders one replica's own blob write + grain write; the revision is assigned by the canvas grain, which serialises across replicas.

## Not covered
- Caps counted per hub (SSE subscribers per canvas/user, the share-live gate, the office's subscriber and avatar caps) stay per replica: each replica enforces them for the subscribers it holds.
- The office's idle/question timers run on each replica from the signals it received, so they can differ by the broadcast delay.
- A replica started after a change does not replay it (a new subscriber takes a snapshot from the grain/store).

## Consequences
- With `maxReplicas` > 1 a canvas edit or an avatar state change shows on every replica's streams. `maxReplicas` stays 1 until Phase 4.
- A change costs one grain call per peer; with one replica there are no peers and nothing is sent.