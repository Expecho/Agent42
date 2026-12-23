---
id: 0180
date: 2026-12-23
status: accepted
tags: [orleans, multi-replica, local-bridge, mcp, revocation, mailbox]
supersedes: []
extends: [0076, 0176, 0178]
amends: []
---

# The local bridge across replicas (Phase 3, step 14 of the multi-node plan; R7, R8)

## Context
A helper's WebSocket lives on one replica (`LocalBridgeRegistry`, in process). The MCP client that wants it lives wherever the conversation grain runs. With two replicas the call found no socket ("not connected"), and a revocation (Regenerate, delete, disable, mode switch) closed only the sockets of the replica that served the write: **a revoked helper kept serving** on the other one (a security gap).

## Spike (the plan's go/no-go): can the mailbox carry bridge calls?
Measured in the shared 2-silo `TestCluster` (a throwaway test, not committed): a cross-silo mailbox call with a 2 KB payload took **median 0.09 ms, p95 0.13 ms, p99 0.18 ms, max 0.21 ms** (same silo: 0.03 ms). That is loopback inside one process, so it is a floor, not a production number: a real network adds on the order of a millisecond or a few. A bridge call already crosses the internet to the user's machine and back (tens to hundreds of ms) and runs inside a model turn, so one extra silo-to-silo hop per message is far inside any reasonable budget. Go.

## Decision
- **Reach (R7).** `ReplicaBridgeClient` (consumer) asks every other `Active` replica `BridgeOpenAsync(keyHash, ownName)`; the one that holds the socket opens a channel on it and returns a random handle (the others answer 0). The MCP client gets a `RemoteBridgeTransport`. A message the client sends is a mailbox call to the owner (`BridgeSendAsync`); what the helper answers is pushed by the owner to the consumer's own mailbox (`BridgeDeliverAsync`), one at a time per channel so the order is kept. No directory of sockets exists: a directory entry can go stale, a fan-out of N-1 calls cannot, and N is a handful.
- **Mailbox is `[Reentrant]`.** It holds no state, and the bridge's calls are many and interleaved; a non-reentrant mailbox would serialise every replica's traffic through one turn at a time.
- **Revocation (R8).** Every management write already called the local `EvictAsync`; it now also asks every other replica to evict (`BridgeEvictAsync`, 5 s each, best effort per peer, failures logged at Warning). A helper that connects to one replica also evicts the same server's socket on the others (a second helper replaces the first, as on one replica). The key directory check at upgrade time is unchanged.
- **No leak from a dead consumer.** The owner's sweep (every 30 s) closes channels whose consumer replica is no longer an Active member, so a crashed replica cannot pin the helper's `MaxChannels`. A socket lost or a channel closed on the owner faults the consumer's transport and the MCP client's pending call.

## Not covered / limits
- A revocation reaches a peer that is Active and answers within 5 s. A replica that is partitioned (still Active in the table, unreachable) keeps its socket until its own next key check: the key directory is re-read only at upgrade time, as before. A revocation also does not reach a replica started after it; that replica has no socket for the revoked key (a helper connecting there re-checks the key).
- **A revision rollover.** The mailbox gained methods in this change; a replica still running the previous revision cannot dispatch `BridgeEvictAsync`, so for the overlap of the first rollover to this version a revocation does not reach it (a Warning is logged and the write still succeeds). Phase 4 should deploy this version at one replica before the scale-out is lifted. The same holds for any later mailbox method.
- **Two helpers at once.** A helper that connects to a replica while the same server's helper is connected to ANOTHER one does not displace it (a connect-time evict would let two simultaneous connects close each other). Both keep serving; the consumer opens a channel on one and closes the extra if two answer. Replacement stays per replica.
- An idle MCP session over a remote channel has no keep-alive of its own beyond the socket's.
- Not measured over two real replicas on ACA (Phase 4).

## Consequences
- With more than one replica a bridge tool call works from any replica; `maxReplicas` stays 1 until Phase 4.
- Each remote channel costs a mailbox call per message and a channel slot on the owner.