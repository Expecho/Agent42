---
id: 0174
date: 2026-12-22
status: accepted
tags: [orleans, clustering, cosmos, postgres, shutdown, rollover, single-replica, no-migration]
supersedes: []
extends: [0001, 0105, 0111, 0127, 0153, 0165]
amends: []
---

# Real cluster membership, a pinned ServiceId, and a graceful interrupt barrier (Phase 1 of the multi-node plan)

## Context
The silo used `UseLocalhostClustering()`, so every replica was its own one-silo cluster: during a revision rollover two replicas overlapped without knowing each other and
could activate the same grain twice. Nothing hooked the Orleans lifecycle either, so an in-flight chat turn, background run or fleet task was only ever *read* as interrupted
after its heartbeat went stale. The plan is `.agentic/specs/completed/plan-multi-node-resilience.md` (Phase 0 spike results are recorded there and quoted below). This ADR is Phase 1:
`maxReplicas` stays 1; nothing here scales out.

## Decision
- **Membership in the storage provider's own store**, chosen by `Storage:Provider` in `ClusteringRegistration` (`src/Agent42.Backend/Storage/`): **Cosmos** (`UseCosmosClustering`,
  container `membership`, partition key `/ClusterId`, pre-created in `cosmos.bicep`, `IsResourceCreationEnabled = false`, the same shared `CosmosClient` as the grain storage) for
  Azure, **Postgres** (`UseAdoNetClustering` over the shared `NpgsqlDataSource`, Orleans v10.4.2's `PostgreSQL-Clustering.sql` embedded and applied once by `PostgresSchema` after
  `PostgreSQL-Main.sql`) for local. An explicit `Orleans:Clustering:ProviderType` (the Aspire resource) keeps its own clustering untouched. DevHost and every `TestCluster` never call it.
- **`ServiceId = "default"` is pinned and is a data key.** `UseLocalhostClustering()` left it at "default" (spike S0), Postgres grain state and BOTH reminder tables are filtered by it
  (Cosmos reminders: partition key `{ServiceId}_{hash}` and a `ServiceId` filter, read from the Orleans source), so changing it would hide every stored row and reminder.
  `ClusterId = "agent42"` only partitions membership. `ClusteringRegistrationTests` and `PostgresClusteringTests.Postgres_RoundTrip_VisibleAcrossClusteringSwitch` pin both.
- **`SiloName` = the replica id** on every host that uses `ClusteringRegistration` (under the Aspire resource's own clustering the silo keeps a generated name) (`ReplicaName.Current`, `CONTAINER_APP_REPLICA_NAME`, measured on ACA in spike S1(c); a per-process GUID elsewhere), so a membership entry "X is Dead"
  maps straight to "work owned by replica X" (it appears as the entry's `Name`, spikes S2(b)/S3). `IReplicaIdentity` reads the same static, so the two can never disagree.
- **The silo advertises its own address** (`Orleans:AdvertisedIp`, else the first non-loopback IPv4; ports 11111/30000, `listenOnAnyHostAddress`). Spike S1(a): replicas on ACA reach each
  other by pod IP on a non-ingress TCP port, with no `additionalPortMappings`.
  **Accepted risk, stated plainly:** the same measurement means any container in the shared managed environment can probably reach ports 11111 and 30000 of a replica, and
  Orleans silo and gateway traffic is unauthenticated here (no TLS, no network restriction). Before this change the silo listened on loopback only. A reachable peer could call any
  grain, including ones keyed by `{userId}/{conversationId}`. The assumption is that nothing untrusted shares the environment (it is the owner's own `cae-hosting`). The same holds for
  containers on a shared Docker network in `compose.azure.yaml`. Orleans mTLS (`UseTls`) is the remedy and is a Phase 4 decision before `maxReplicas` is lifted, not a Phase 1 change.
- **A graceful interrupt, not a drain** (`InFlightShutdownParticipant`, `src/Agent42.Backend/Orleans/`): a silo lifecycle participant at **`ServiceLifecycleStage.Active`** that awaits
  every `IInFlightWork` (`ChatTurnRunner`, which includes a background run's completion callback, and `FleetTaskService`) writing its *Interrupted* record, bounded by
  `Shutdown:InterruptBudgetSeconds` (20 s). Nothing lets a live turn finish: every deploy still cuts in-flight work; Phase 2 makes that recoverable.
  **Why `Active`** (spike S6): stages stop in descending order and grain calls fail from `ApplicationServices` down, and every hosted service in `Program.cs` is registered before
  `UseOrleans`, so it stops AFTER the silo: its `StopAsync` cannot call a grain.
- **Timeouts:** ACA `terminationGracePeriodSeconds: 60` (default 30 s, measured; 120 s accepted), `HostOptions.ShutdownTimeout` from `Shutdown:HostTimeoutSeconds` (default 50), compose
  `stop_grace_period: 60s`.

## Alternatives considered
- **Azure Table Storage clustering** (what Microsoft's Orleans-on-Container-Apps quickstart uses): needs a Table data role on the storage account, an Azure RBAC change the agent cannot make
  (hard rule 5). Cosmos reuses the account-scoped data grant, so no role changes. Switch only if the first deploy shows a Cosmos blocker (AAD with `disableLocalAuth` was not testable on the
  emulator).
- **Keep localhost clustering for self-host** (no membership table, no ~100 s case): rejected by the plan (D2), because a second app container would otherwise be a silent split brain.
- **Participant at `ApplicationServices` or reordering hosted-service registration**: grain calls already fail at `ApplicationServices`; reordering every registration around `UseOrleans`
  is a wide change that the next registration would undo.

## Consequences
- **The first deploy is a one-time split brain.** The old revision is still localhost-clustered while the new one joins the Cosmos cluster; they cannot see each other for the overlap.
  Accept it and watch the `/dashboard` silo count and the `membership` container afterwards.
- **Mixed versions now share ONE cluster during a rollover.** A breaking grain-interface change fails calls between the old and new replica instead of silently splitting. Keep grain
  interfaces additive across a deploy (gotcha).
- **A crash restart can take ~100 s.** A lone joiner over a stale `Active` row waits for its own probe cycle (measured 99.5 s on Postgres and 101 s on Cosmos). With a survivor present the
  dead entry is voted out in about 20 s. A graceful stop marks the row Dead, so normal deploys are unaffected; a crash of the only replica is not. Same endpoint restarts (compose
  with a fixed address) start in under a second.
- **Reminders are not "safe by default" under real membership:** ranges move on every join and leave, so a tick can be late or fire twice (Phase 2 step 11 audits each kind).
- **Shutdown writes are best effort and silent on failure.** A failed or timed-out *Interrupted* write is only logged (`Shutdown: ... failed while writing its interrupted records`); the stale
  heartbeat still reads the work as interrupted, so correctness holds, but if the identity endpoint dies at SIGTERM every deploy would lose the markers unseen. Check that log line after the first deploys.
  A result a background run delivers into its origin chat (`ReceiveBackgroundResultAsync`) runs in that grain, not on `ChatTurnRunner`, so a turn it starts during the barrier is not waited for.
- **Not measured:** the managed-identity token endpoint after SIGTERM (it may stop with the app), and Cosmos membership under AAD. The first deploy is the check; if the *Interrupted* writes
  fail there, do them earlier in the stop sequence.
- CLAUDE.md rule 12 stays true: `maxReplicas = 1`. Rule 12 is rewritten in Phase 4.
