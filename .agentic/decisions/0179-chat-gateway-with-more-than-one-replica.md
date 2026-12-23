---
id: 0179
date: 2026-12-23
status: accepted
tags: [orleans, multi-replica, chat-gateway, signal, lease, broadcast]
supersedes: []
extends: [0111, 0176, 0178]
amends: []
---

# The chat gateway with more than one replica (Phase 3, step 13 of the multi-node plan; R5, R6, R11)

## Context
Only the replica that holds the gateway lease (a Blob lease, ADR 0111) runs chat sessions. With two replicas: a connection saved or deleted through the replica WITHOUT the lease was applied to nobody (`RestartAsync` is a no-op off the lease), the status endpoint on that replica showed every connection as not live, and a delivery (an away reply, the model's notification) raised on that replica found no live session and was dropped. Signal's daemon and its store are single-replica by design.

## Decision
1. **Control reaches the holder (R5).** `ClusterChatGatewayControl` is the `IChatGatewayControl` the endpoints use. A restart or stop runs locally and is broadcast over ADR 0178's mailbox mechanism; the holder applies it, elsewhere it is a no-op.
2. **The directory is the desired state, the holder reconciles.** On each successful lease renewal the holder starts a reconcile in the background (never on the renewal path, so a hung session dispose cannot delay the renewal past the lease; one at a time) that compares the persisted connection directory with its running sessions: it starts the missing and stops the ones no longer listed. The broadcast is only the fast path; a lost message costs at most one renewal interval.
3. **Live state.** The holder broadcasts which connections have a live session every 10 s and right after each applied change (the new session is usually not connected yet, so it shows up on the next tick); every replica answers `IsLive` from its own sessions or that report while it is under 35 s old. `HoldsLease` stays local (the Signal endpoints answer on the holder only).
4. **Delivery routes to the holder (R6).** `ChatDeliverySender` on a replica that does not hold the lease broadcasts the delivery; the holder, and only the holder, sends it through its own sessions. A delivery raised while nobody holds the lease, or lost, is dropped as it was before (Web Push still ran).
5. **Signal refuses more than one replica (R11).** `SignalReplicaAssert` fails the start when `ChatGateway:Signal:Enabled` is true and `Scale:MaxReplicas` (set by the Bicep from `maxReplicas`; unset means 1) is above 1. The lease already covers a rollover overlap; this is about a configured fleet.

## Consequences
- Telegram, Slack and Discord connections can be managed from any replica. Signal stays a single-replica feature.
- Reconcile does not revive a connection whose supervisor gave up (an auth fault, a missing token): that needs a restart, as before. A report from a replica that lost the lease is trusted for up to 35 s.
- The status of a freshly started connection can lag by up to 10 s on a replica that is not the holder.
- A holder that dies is replaced when its lease expires (ADR 0111); the new holder starts every listed connection.