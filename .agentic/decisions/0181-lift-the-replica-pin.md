---
id: 0181
date: 2026-12-23
status: accepted
tags: [orleans, multi-replica, infra, bicep, scale, rollout]
supersedes: []
extends: [0174, 0176, 0177, 0178, 0179, 0180]
amends: []
---

# Lift the replica pin (Phase 4, steps 18-20 of the multi-node plan)

## Context
Phase 1-3 made a second replica correct: real clustering (0174), durable in-flight work (0175), owner routing through the replica mailbox (0176), cluster leases (0177), fan-out (0178), the chat gateway (0179) and the local bridge (0180). `infra/main.bicep` still pinned `minReplicas` and `maxReplicas` to 1 with `@maxValue(1)`, so nothing could scale.

**Observed live (read-only `az containerapp show`, 2026-12-23):** `minReplicas` 1, `maxReplicas` 1, `scale.rules` null (no rule declared), `activeRevisionsMode` Single. So the app has run on the Container Apps default scale behaviour with a ceiling of one.

## Decision
- `maxReplicas` is a real parameter: **default 1**, `@maxValue(10)`. The default is deliberately unchanged, so merging this deploys no second replica; raising it is the operator's call through the `MAX_REPLICAS` repo variable (validated 1-10 in `deploy.yml`, passed as `maxReplicas`), not a side effect of a merge. The deploy is declarative: a count set with `az containerapp update` is reset by the next push, so use the variable.
- `minReplicas` stays pinned to 1: scale to zero would drop the only silo and every reminder with it.
- The HTTP scale rule is **declared**: `httpScaleConcurrentRequests` defaults to 10, which is what Container Apps applies when no rule is declared, so declaring it changes nothing until max is above 1. Open SSE streams (canvas, fleet, chat turns) count as requests, so tune it from observation, not from this default.
- `SiloName` already follows `CONTAINER_APP_REPLICA_NAME` (`ReplicaIdentity`, ADR 0174); nothing new is needed.
- **No HTTP probes.** The platform's default TCP probes stay. A health endpoint exists only in Development (`MapDefaultEndpoints`), and an HTTP probe in production would need a new public path in Easy Auth `excludedPaths` (a public endpoint, CLAUDE.md rule 4). The graceful-drain barrier (ADR 0174) runs on SIGTERM, after ingress has already stopped sending traffic to the replica, so a TCP readiness probe is consistent with it. Revisit if a replica is seen serving traffic while unhealthy.
- `Scale__MaxReplicas` (already emitted, ADR 0179) keeps Signal from starting above 1.

## What stays single-replica on purpose (read before raising max)
- **Copilot chat workspaces** (ADR 0107/0177): the SessionFs write gates are in-process and the share is one mount; they are correct only while a conversation's grain is one activation. Two replicas are safe in practice only because one grain activation owns a conversation, but this was never measured with two real replicas. Treat Copilot chats as the first thing to watch.
- **Signal** (refuses to start above 1) and the signal-cli store.
- Per-replica state listed in CLAUDE.md rule 12 (`/logs` buffer, usage counters, caches): documented per replica, not fixed.

## Rollout notes (step 20; the deploy and every `az` write are the operator's)
1. **Deploy this version at `maxReplicas` 1 first.** A revision rollover overlaps the old and the new revision for a moment. The old revision lacks the bridge mailbox methods (ADR 0180), so a revocation cannot reach it during that overlap. Do this one rollover before scaling.
2. Changing `scale.rules` may create a new revision on the next deploy even at max 1 (not verified); expect it. Run `what-if` on the Bicep and confirm the diff is the scale rule only (`az deployment group what-if`, run by the operator).
3. Raise `maxReplicas` to 2 (not 10) and watch: membership rows (one per replica, `Active`), the `/dashboard` silo count, `/logs` per replica, and a Copilot chat while two replicas are up.
   Set `MAX_REPLICAS` (repo variable) to 2 for this step, and keep `signalEnabled` false: Signal refuses to start above 1, which would crash-loop the new revision. Consider the Copilot shell kill switch (ADR 0107) for the first two-replica window.
4. **The first rollover with two replicas is a one-time split brain risk window**: the membership table is shared, so old and new revisions join the same cluster. Orleans handles it, but `ClusterId` and `ServiceId` are pinned (ADR 0174), so verify there is exactly one `ClusterId` among the membership rows (the Cosmos membership container, or the Postgres membership table) before and after.
5. Roll back by setting `maxReplicas` back to 1; the extra replica drains through the interrupt barrier (ADR 0174) and its in-flight work is written down as Interrupted.

## Not verified
Two real replicas on Azure Container Apps: S2b latency over a real network, the managed-identity token after SIGTERM (S6), Cosmos AAD membership with two silos, and the Azure ETag path. All four are only checkable at the first two-replica deploy; steps 2-3 above are where.
