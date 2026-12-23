---
id: 0177
date: 2026-12-23
status: accepted
tags: [orleans, multi-replica, lease, replay-guard, rate-limit, oauth, eval, background-runs, startup-assert]
supersedes: []
extends: [0141, 0162, 0165, 0172, 0174, 0176]
amends: []
---

# Cluster leases for the small per-replica guards (Phase 3, step 15 of the multi-node plan)

## Context
Several guards were an in-process dictionary or semaphore, sound only with one replica (CLAUDE.md rule 12): the Mailgun replay guard, the plain-name email cap, the MCP OAuth refresh gate, the eval run gate, and the background-run caps. With two replicas each multiplies or is bypassed: a captured signed email is accepted once per replica, the hourly cap is N times as large, a rotating refresh token is spent twice (the connection is lost), a user runs evals on both replicas, the "one run per user" and "two runs in all" caps double. The Azure provider also fell back to an in-memory document and chat-search index whenever a Cosmos container name was blank, which is right under the emulator and wrong in production.

## Decision
1. **Two small grains in `ChatTurns/`:** `IClusterLeaseGrain` (an exclusive, expiring claim on a name: acquire by holder with a TTL, release by holder, plus "seen once" for replay guards) and `IClusterWindowGrain` (at most N events per window on a name). Both are **in memory**: every use is a guard whose worst case after a silo dies is what it was before the guard existed, and the TTL bounds a holder that never releases. A lease keeps its grain alive until it expires.
2. **Replay guard:** the claim is `TryClaimOnceAsync` on a lease named by the SHA-256 of the Mailgun token, with the webhook's age window as TTL; a failure that must let Mailgun retry clears it. Without a silo the in-process set remains.
3. **Plain-name email cap:** a window grain per agent. A limit of 0 stays "unlimited". Without a silo, in-process.
4. **MCP OAuth refresh:** the process semaphore stays (it queues this replica's callers); inside it the caller takes a lease on `(user, server)` (45 s TTL, polled every 150 ms), re-reads the tokens, refreshes, releases. A caller that has waited out a whole TTL proceeds anyway (the holder has expired).
5. **Eval gate:** the process flag, then a lease `eval-run:{user}` (15 minutes) held by a holder id of its own per run (a constant holder would let every replica re-take it), released when every drain has finished, as the flag already was. The 409 is decided from the refusal text.
6. **Background-run caps:** the process reservation, then a user lease and one of `MaxConcurrentRuns` slot leases (`bgrun-slot:{n}`), all held by the run id with a TTL of the run's deadline plus two minutes. A re-drive of a dead replica's run re-takes its own (same holder) after freeing its old slot. A run leaves the process registry only after its leases are given back, so "no run here" also means "its slots are free".
7. **Startup assert (R12):** `ProdStoreAssert` throws, naming each missing key, when a production Azure deployment has a blank `Cosmos:DocChunksContainerName` or `Cosmos:ChatMessagesContainerName`. Production is the branch the Data Protection key ring already uses: `Storage:BlobEndpoint` set and no Aspire/Azurite `blobs` connection string. DevHost, the AppHost and tests keep their in-memory twins.

## Not done, on purpose
- The replay guard has no hard capacity on the cluster path (the in-process set had 10 000): a lease grain exists per accepted signed request for the window (about 20 minutes), so memory is bounded by the signed-request rate, and only a request that passed the signature check creates one.
- **Copilot SessionFs `_writeGates`** stay in-process. A conversation's grain is one activation, so two writers need two activations at once, which only a silo handoff can produce; the chat workspace mount is single-replica by its own gotcha, which keeps Copilot chats on one replica in Phase 4. Revisit with the first real two-replica rollover.
- **`CanvasSweeper`'s per-user set** stays in-process: the sweep is idempotent (tested, step 11), so two replicas sweeping at once only repeat work.
- A lease that is lost (its silo died) lets a second holder in before the TTL: a replay accepted once after a restart (as before this change), a second refresh (the compare-and-swap in `RefreshAsync` still keeps the winner's bundle), a second eval run.

## Consequences
- The guards hold with any number of replicas; the cost is one grain call each (a lease per name, so a name per signed email, per refresh, per eval run, per run).
- `maxReplicas` stays 1 until Phase 4.