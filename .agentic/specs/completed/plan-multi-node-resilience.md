# Plan — Multi-node Agent42: real clustering, durable in-flight work, graceful drain, scale-out

planned-against: main @ c8d020d

Supersedes `completed/plan-orleans-clustering.md` (planned 2026-11-19 against a5d20e9, never executed). Its still-valid
parts are carried into this plan; do not read it as authority (it has stale ADR numbers and file facts).

## Overview

**Goal:** run Agent42 as 2+ replicas in production so that (a) a silo shutdown (graceful or crash), a cluster-wide
rollover, or a grain re-placement never leaves work silently lost or wrongly reported, and (b) the in-process state that
CLAUDE.md rule 12 lists no longer forces `maxReplicas = 1`.

**Why now:** the repo already has the durable pieces for chat turns (ADR 0153: blob turn log, owner + heartbeat) and
background runs (ADR 0165: `__bgrun` reminder backstop), but nothing is re-driven, there are no Orleans lifecycle hooks,
the silo is still `UseLocalhostClustering()` (every replica is its own one-silo cluster, so a rollover overlap
split-brains grains), and fleet tasks have no owner or heartbeat at all (a plain GET on replica B can rewrite a live task
to *Interrupted*).

**Phasing (one spec, one MR per phase, each shippable alone):**

| Phase | Content | `max` stays |
|---|---|---|
| 0 | Spikes for unverified platform behaviour (throwaway files outside the repo) | 1 |
| 1 | Real clustering (Cosmos / Postgres membership) + graceful-drain lifecycle + ACA grace period | 1 |
| 2 | Durable in-flight work: one owner/heartbeat shape, fleet ownership, "Continue" primitive, single-owner recovery janitor, auto re-drive for the safe kinds | 1 |
| 3 | Multi-replica readiness of the remaining process-local state (owner routing, leases, SSE fan-out) | 1 |
| 4 | Scale-out: Bicep, probes, docs, rule 12 rewrite | **> 1** |

**Phase 4 is gated:** every Phase 3 row green, and spikes S1 and S2 passed. If S1 or S2 fails, stop after Phase 2 (still a
real improvement: correct interrupt reporting and recovery at one replica) and say so.

## Decisions taken in the planning interview (2026-12-22)

User's explicit calls. Don't relitigate.

- **D1 — Hybrid by work kind.** An in-flight **chat turn** that is cut off becomes *Interrupted* and the user gets a
  **Continue** action (a new turn seeded from the interrupted turn's log; never an automatic LLM re-run, so tool side
  effects are not repeated unasked). **Reminder-driven turns** (`schedule_prompt`, the `__mailwatch` Gmail watch) and
  **background runs** are **auto re-driven once** (a system-initiated Continue, attempt counter in the durable record).
  **Fleet tasks** keep the existing manual Recover (ADR 0152) but gain owner + heartbeat and correct interrupt reporting.
  This **amends ADR 0165** ("never re-driven", and its rejected alternative "auto re-driving would run tools twice") and
  **ADR 0153** (turns are not re-driven); both need an ADR amendment note. **Consequence the plan adds to keep D1 safe
  (a narrowing, flagged for the user):** an auto re-drive happens only when (i) a turn log exists to seed the Continue framing
  ("do not repeat finished actions"), and (ii) the log shows no completed side-effecting tool call; otherwise the work ends
  *Interrupted* with a notice. The user is always told a re-drive happened. A kind with no turn log (a reminder-driven turn
  that runs inside `ReceiveReminder`) is re-driven only if it is `__mailwatch` (draft-only, tool allowlist, ADR 0162);
  `schedule_prompt` turns without a log end *Interrupted* and notify.
- **D2 — Replace the old clustering plan** with this one (done: the old spec is moved to `completed/` with a superseded
  header).
- **D3 — `minReplicas` stays 1.** Scale-to-zero is out of scope (the old plan's `0..N` widening is dropped). Reminders,
  bot connections and fleet work need a live replica.
- **D4 — No grain-side "turn started" write.** The grain keeps writing history at the end of the turn
  (`PersistTurnUnlessEphemeralAsync`). Continue therefore resumes from the **Blob turn log** (swept after 24 h). Consequence
  to design for, not hide: after the sweep (or for incognito turns, which live in memory) a turn cannot be continued;
  the UI says so and the user re-sends. Spike S5 must prove the log alone carries enough (the user prompt, tool results so
  far, the partial reply).
- Carried from the old plan, still binding: hosts that are not the Azure/local Backend keep their clustering (DevHost and
  every `TestCluster` stay on localhost/test clustering; Aspire AppHost keeps `WithDevelopmentClustering()` through the
  existing `Orleans:Clustering:ProviderType` guard in `Program.cs`). Self-host (`compose`) stays one app container but its
  restart must recover over a stale membership row (D2 of the old plan: Postgres membership too).

## Affected areas

Verified against the tree at `c8d020d`.

- Clustering/silo wiring: `src/Agent42.Backend/Program.cs` (silo block; the only clustering call is
  `UseLocalhostClustering` guarded by `Orleans:Clustering:ProviderType`), `src/Agent42.Backend/Storage/{StorageRegistration,
  AzureStorageRegistration,LocalStorageRegistration,PostgresSchema}.cs`, `src/Agent42.Backend/Storage/Sql/*.sql`,
  `Directory.Packages.props` (Orleans 10.4.2; **no** `Microsoft.Orleans.Clustering.*` package yet),
  `src/Agent42.Backend/Agent42.Backend.csproj`.
- Dev/test hosts that must keep working: `tools/Agent42.DevHost/Program.cs`, `src/Agent42.AppHost/AppHost.cs`,
  `tests/Agent42.Tests/{SharedClusterFixture,TestSiloConfigurator,PostgresFixture}.cs`. A two-silo `TestClusterBuilder`
  already exists in `tests/Agent42.Tests/AgentGrainTests.cs` (`NewClusterAsync(initialSilosCount = 2)`).
- In-flight work today: `src/Agent42.Agents/ChatTurns/{ChatTurnStore,ChatTurnMeta,ChatTurnOptions,IReplicaIdentity}.cs`,
  `src/Agent42.Backend/Conversations/{ChatTurnRunner,ChatTurnPump,ChatTurnWriter,ChatTurnRegistry,TurnFeed,StoreReader,
  ChatTurnRegistration}.cs`, `src/Agent42.Backend/BackgroundRuns/BackgroundRunService.cs`,
  `src/Agent42.Agents/BackgroundRuns/{AgentGrain.BackgroundRun.cs,BackgroundRunRecord.cs}`,
  `src/Agent42.Backend/Fleet/{FleetTaskService,FleetTaskService.Run,FleetRecovery,FleetEventLog,FleetLessonService,
  FleetDreamRegistry}.cs`, `src/Agent42.Agents/Fleet/{FleetStore,FleetTaskRecord}.cs`,
  `src/Agent42.Agents/Conversations/AgentGrain.cs`, `src/Agent42.Agents/Scheduling/AgentGrain.Scheduling.cs`,
  `src/Agent42.Agents/MailWatch/AgentGrain.MailWatch.cs`, `src/Agent42.Agents/Fleet/FleetDreamGrain.cs`.
- Phase 3 rows (see Context 4): `src/Agent42.Backend/ChatGateway/*`, `src/Agent42.Backend/Mcp/{LocalBridge*,
  McpOAuthTokenResolver,AgentApi.Mcp}.cs`, `src/Agent42.Backend/Email/{MailgunReplayGuard,PlainEmailRateLimiter}.cs`,
  `src/Agent42.Backend/Canvas/*` (hub, limiters, locks, sweeper, share gate), `src/Agent42.Backend/Office/OfficePresenceHub.cs`,
  `src/Agent42.Backend/StoredAgents/AgentEvalRunner.cs`, `src/Agent42.Backend/Copilot/*` (`_writeGates`, SessionFs),
  `src/Agent42.Backend/{Documents,Search}/*Registration.cs`.
- Infra: `infra/main.bicep` (`minReplicas`/`maxReplicas` params, currently 1/1), `infra/modules/container-app.bicep`
  (scale block, no probes, no `terminationGracePeriodSeconds`, Azure Files mounts "one replica"), `infra/modules/cosmos.bicep`
  (containers `agent-state`, `reminders`, `doc-chunks`, `chat-messages`), `compose.yaml`, `compose.azure.yaml`
  (no `stop_grace_period`), `docs/features/azure-deployment.md`.
- Bicep-reading tests that trip on infra edits (all `tests/Agent42.Tests`): `CopilotFilesMountTests` (relies on the
  `scale: {` boundary), `InfraPortabilityTests`, `EasyAuthSessionTests`, `AppInsightsWiringTests`,
  `CompositeIndexMatchesTheSearchQueryTests`, `DeployTriggerTests`. Re-grep at execution time.
- Doc claims of "single replica / localhost clustering" to fix in Phase 4: CLAUDE.md rule 12 and prerequisites table, the
  gotchas that say it (headings: "Container Apps bills the per-replica total…", "A fleet task's `interrupted` status is
  computed on read…", "The chat gateway holds outbound connections…", "Docnet.Core DocLib.Instance…"), ADRs 0001, 0031, 0049,
  0054, 0066, 0076, 0096, 0097, 0107, 0111, 0124, 0127, 0135, 0153, 0165, 0166, 0172, 0173, plus source comments. Grep
  again; do not trust this list.

## Context & constraints

Read `.agentic/gotchas.md` for: replica/rollover/single-replica entries (grep those words), the chat-gateway lease entry,
the fleet `interrupted`-on-read entry, "A reminder tick must not await work that calls back into the same grain",
"Clock-time reminders (ADR 0161)" (Orleans never replays missed ticks), the Cosmos `$type`/pre-declared-container entries,
and the shared-`TestCluster` entries. Governing ADRs: 0001, 0016, 0068, 0097, 0105, 0106, 0111, 0124, 0127, 0152, 0153,
0161, 0162, 0165, 0166, 0168, 0172, 0173 (grep for amendments before relying on any).

1. **Today nothing is re-driven and there are no Orleans lifecycle hooks.** Evidence: scout sweep at `c8d020d` found no
   `OnDeactivateAsync`, `ILifecycleParticipant<ISiloLifecycle>`, `AddStartupTask`, `ShutdownTimeout`, or
   `terminationGracePeriodSeconds`; shutdown is only `IHostedService.StopAsync` + `ApplicationStopping` in
   `ChatTurnRunner`/`ChatTurnPump`, `FleetTaskService`, `ChatGatewayService`, `FleetDreamRunner`. The ordering of those
   hooks against the Orleans silo's own stop is **unmeasured** (spike S6): a pump that writes *Interrupted* through a
   grain call after the silo stopped would fail.
2. **What is already durable.** Chat turn: Blob log + meta created before work starts; `OwnerReplicaId` +
   `LastHeartbeatUtc` (10 s heartbeat, stale after 45 s); crash reads as *Interrupted* at read time, never written back.
   Background run: record in the child grain, `__bgrun` reminder at deadline + grace reads durable state. Fleet: record
   saved *Running* at submit but **no owner and no heartbeat**; *Interrupted* only computed on read from the local
   `_running` dictionary. Reuse the chat-turn owner/heartbeat shape; do not invent a second one.
3. **The "owner" identity is unverified.** `IReplicaIdentity` reads `CONTAINER_APP_REPLICA_NAME`, which no infra sets and
   whose existence is unproven (S1); a GUID is generated otherwise (regenerated on a local-mode restart, so orphan owner
   records rely on heartbeat staleness). Prefer making `SiloName` (Orleans `SiloOptions`) equal the replica id so a
   membership "silo X is Dead" event maps straight to "work owned by replica X" (S2 proves membership entries carry it).
4. **Phase 3 inventory (re-verified at `c8d020d`, not just copied).** Rows R1–R13 of the old plan are all **unchanged**
   except R4 (dream guard moved to `FleetDreamRegistry`, still process-local); the "refuse `signalEnabled` with
   `maxReplicas > 1`" guard and the R12 fail-fast do not exist. New since the old plan:

   | State | Failure at 2 replicas | Fix class |
   |---|---|---|
   | Fleet `NormalizeAsync` + `_running`, stop/answer/SSE tail, caps (R1–R3) | live task rewritten *Interrupted* by another replica; stop/answer Conflict; caps multiply | owner + heartbeat in the record; owner-routed calls; caps counted from the store. **R1 first, alone: it is silent corruption** |
   | Fleet dream guard (R4), fleet per-task state (`FleetPushCounter`, `FleetWorkspace` notes, Copilot permission policy) | double dream; per-task state tied to the owning replica | one grain-owned dream per user; per-task state follows owner routing |
   | Chat gateway control + delivery (R5, R6), Signal daemon (R11) | no-ops off the lease holder; deliveries skipped | desired state persisted, holder reconciles; delivery to the holder; startup refusal for `signalEnabled` with max > 1 |
   | Local bridge registry + revocation (R7, R8) | helper socket on A, call on B finds none; **revoked helper keeps serving (security)** | owner directory record + forward + eviction through the owner |
   | `MailgunReplayGuard` (R9), `PlainEmailRateLimiter` | replay accepted once per replica; cap multiplies | persisted conditional insert with TTL; rate limit in store or accept multiplied |
   | `McpOAuthTokenResolver._gates` (R10) | two replicas refresh one rotating token | refresh in the user's config grain or conditional save |
   | Azure provider falls back to in-memory index when a Cosmos name is empty (R12) | a replica with a missing env var gets a private RAG/search store | startup assert in prod (DevHost/tests exempt) |
   | Background runs caps (`_running`, per-user busy, global cap) | caps multiply; per-user rule bypassable | count from the run index grain |
   | `AgentEvalRunner` per-user gate, `CanvasSweeper` per-user set | parallel runs/sweeps (cost; idempotence unverified) | store-backed gate or accept + document |
   | Canvas `CanvasEventHub`, `FleetEventLog` subscribers, `OfficePresenceHub`, share-live SSE gate | **SSE on replica B never sees a write applied on A** | cross-node fan-out (S2b picks the mechanism) |
   | `CanvasService._locks` per-canvas semaphores | RMW serialisation only per replica; grain-level sufficiency unverified | verify the grain already serialises; else conditional write |
   | Copilot `_writeGates` (SessionFs) | two replicas can race one conversation's Blob writes during rollover | lease or `If-Match` |
   | Canvas/limiter counters, model/web caches and benches, `/logs` ring (R13), usage channel | multiply or relearn; harmless | leave, document per-replica |

   Checked safe (do not re-check): `ChatTurnRegistry`/`TurnFeed` (the store is authoritative), `CanvasQuestionWaiters`
   (accelerator, re-reads the grain), grain-instance fields (single activation), Data Protection ring, version-keyed
   per-user caches, `PostgresSchemaInitializer`, chat-gateway dedupe/queues (lease holder only), `LocalFileStore`
   (self-host, one container by design).
5. **`ServiceId` is a data key; do not change it.** Nothing sets `ClusterOptions` today, so `UseLocalhostClustering`'s
   development constants are the effective `ServiceId`. On Postgres `ServiceId` is in the grain-state filters and in the
   reminders primary key; on Cosmos grain state is **not** keyed by it (ADR 0061) and reminders are unverified. Real
   clustering forces `ClusterOptions` to be explicit: pin `ServiceId` to the measured localhost value (S0) and prove
   visibility with a write-under-old/read-under-new round-trip test. `ClusterId` only affects membership.
6. **The silo must advertise a reachable address** (not 127.0.0.1) with `ConfigureEndpoints(advertisedIP, siloPort,
   gatewayPort, listenOnAnyHostAddress: true)`; silo traffic is raw TCP replica-to-replica, not through ACA ingress.
7. **A rollover now runs mixed versions in ONE cluster.** A breaking grain-interface change fails calls instead of
   silently splitting: gotcha + reviewer rule, no new code. The first deploy of this change is a one-time split brain
   (old revision still localhost-clustered); accept and say so in the ADR.
8. **Reminders are not "safe by default" under real membership**: ranges redistribute on every join/leave (every
   rollover), so a tick can be late or fire twice. `schedule_prompt`, `__mailwatch`, `__bgrun`, the dream and the retention
   sweeps must tolerate both; the auto re-drive attempt counter must make a duplicate tick a no-op.
9. **Single-owner recovery should come from Orleans' single activation, not an election.** Design: a singleton
   `InFlightJanitorGrain` (one well-known key). Each silo's membership listener (`IClusterMembershipService.MembershipUpdates`)
   pokes it with "replica X is Dead"; a janitor reminder is the correctness backstop (events are not durable and a poke may
   be missed). The janitor scans the in-flight index for records whose owner is dead or whose heartbeat is stale and
   finalises them (Interrupted for chat/fleet; auto re-drive once for the D1 kinds). It must be idempotent and must
   never write from a reminder tick into a grain that calls back (gotcha at "A reminder tick must not await…").
   **Index (decided here, not deferred):** one small `InFlightIndexGrain` per owner replica id holding the ids of work that
   replica owns (conversation/turn, background run, fleet task, reminder claim). Written on work start and end (a different
   grain from the conversation grain, so D4's "no conversation-grain write at turn start" holds); the cost is one small
   write per work item, spread per replica, not a global hot spot. The janitor reads the dead replica's index grain instead of
   scanning blobs. **Dead-owner rule:** an owner is dead if membership says its silo is Dead OR its heartbeat is stale
   (45 s); the heartbeat alone is sufficient, membership (via `SiloName` = replica id, S2) is only the accelerator, so a
   regenerated local-mode GUID never strands work. Two clocks exist: Orleans' documented default detection (about 15 s) is
   faster than the 45 s heartbeat, so membership is the real accelerator and the heartbeat the fallback (S3 measures both).
   The janitor acts on the earlier signal and finalises idempotently.
   **Finalisation rule (one finaliser, many callers):** every finaliser (owner on graceful stop, drain participant, janitor,
   the existing `__bgrun` reminder, read-time evaluation) uses the same ETag-guarded compare-and-set transition
   `Running → Interrupted` that is a no-op if already terminal. The janitor does not replace `__bgrun`; it is the fast path.
   The janitor's reminder tick only starts a fire-and-forget scan (as `CanvasIndexGrain.ReceiveReminder` does for the sweep)
   and never awaits a call into a conversation grain.
   **Invariants this changes, each needing an explicit amendment (not just the Phase 4 sweep):** ADR 0153 ("one writer per
   turn; a reader never writes *Interrupted* back", mirrored in `ChatTurnMeta` and the gotcha near line 5247) becomes "the
   owner, the drain participant and the janitor may write *Interrupted* via the CAS"; ADR 0097 decision 3 / ADR 0152 / the
   gotcha "A fleet task's `interrupted` status is computed on read, and nothing scans at startup" gain a bounded, index-driven
   recovery (not a blob scan) beside read-time normalisation.
10. **No Azure RBAC change.** The Cosmos data-plane grant is account-scoped, so a new membership container needs none
    (hard rule 5 not engaged). Any `az` observation/what-if is prepared for the user to run, never executed.
11. **Dependency versions are resolved, not recalled** (hard rule 4): `dotnet add package Microsoft.Orleans.Clustering.Cosmos`
    and `Microsoft.Orleans.Clustering.AdoNet`, pinned in `Directory.Packages.props` at the same version as the other
    Orleans packages (currently 10.4.2). The ADO.NET packages ship **no SQL**: embed the membership script for that exact
    version via the existing `PostgresSchema` sentinel pattern (S4 retrieves it).
12. **The next ADR number is 0174** (0173 is the highest; the old plan's "0136" is taken). One ADR for the cluster
    foundation (clustering, ServiceId pin, mixed-version rollover, graceful drain), one for in-flight work (owner/heartbeat,
    Continue, janitor, re-drive policy), plus amendment notes on 0153 and 0165. Use `/decide`.

## Steps

**[P]** = parallelizable with other [P] steps in the same phase. Tests are written in the same step (hard rule 3). Run the
narrowest test first, then `dotnet test Agent42.slnx`.

### Phase 0 — Spikes (use `spike-dotnet` for .NET ones; Azure ones need the user to run commands). Results go in **Spike results** below before Phase 1 starts.

**Documented expectations (Microsoft Learn, read 2026-12-22; these are what the docs say, NOT measurements: every spike still measures).**
Pages: ACA "Application lifecycle management", "Ingress in Azure Container Apps", "Communicate between container apps",
"Manage environment variables"; Orleans "Server configuration", "Cluster management", "Silo lifecycle", "Kubernetes hosting",
"Troubleshoot deployments", "Shut down Orleans silos".

- **S1, the biggest risk: ACA docs say apps never talk to each other's pods directly.** "Container apps never communicate
  directly with each other's pods. All traffic passes through the proxy layer" (Envoy). `additionalPortMappings` exposes a
  *load-balanced* TCP endpoint per app (max 5 extra ports per app; Easy Auth does **not** protect them), not a
  per-replica address. Orleans needs a specific silo's `ip:port` to be directly reachable. The docs neither promise nor
  forbid replica-to-replica pod-IP traffic inside one app, so S1(a) decides whether the whole plan is viable on ACA. **If S1(a)
  fails, Phases 1–2 still ship (one replica) and Phase 4 is replaced by a hosting decision for the user (for example AKS,
  where Orleans has first-class support); say so instead of forcing it.** If `additionalPortMappings` were ever used, treat
  the silo port as unauthenticated inside the environment (Orleans silo traffic has no auth unless mTLS is configured).
  **Counter-evidence (Orleans quickstart "Deploy and scale an Orleans app on Azure"):** Microsoft's own sample runs an Orleans
  app on Container Apps with Azure Table or Cosmos clustering and tells the reader to set min and max replicas to **4**, then
  says it "continues to work as expected across several instances". Its silo configuration sets **no**
  `ConfigureEndpoints`, no advertised IP and no extra port mapping, only the clustering provider and `ClusterId`/`ServiceId`.
  So silo-to-silo traffic between ACA replicas very likely works with Orleans' default endpoint resolution. This raises the
  odds for S1(a) but is not proof: the sample is a .NET 8 / Orleans 8 quickstart whose only check is HTTP requests, and it never
  shows two silos exchanging grain calls. S1(b) must therefore record which address a replica actually advertises by default
  before Step 2 adds `ConfigureEndpoints` (it may be unnecessary; only add what S1 shows is needed).
  The same page confirms the identity rule this plan relies on: `ServiceId` "should remain consistent across deployments",
  `ClusterId` "can change across deployments".
- **S1(c) replica name:** `CONTAINER_APP_REPLICA_NAME` IS documented as a built-in variable ("the name of the container app
  replica", example `my-containerapp--20mh1s9-86c8c4b497-zx9bq`, so it embeds the revision name and is unique per replica and
  per revision). Remaining job: confirm it at runtime and update the "unverified" comment in `IReplicaIdentity.cs` in Phase 1.
- **S1(e)/S6 grace period:** SIGTERM, then SIGKILL after **30 s** by default (ACA lifecycle page). `terminationGracePeriodSeconds`
  is configurable (via ARM/REST; a Microsoft Q&A answer says it isn't in the portal). The documented maximum for the *app*
  level was not found (the 3600 s figure is the probe-level field): measure it. The .NET generic-host `ShutdownTimeout` is also
  ~30 s by default (from memory, verify in S6): it must be raised together with the platform grace, or the host gives up
  first.
- **S6 managed-identity sidecar hazard (Q&A answer, not official docs; verify):** in ACA the managed-identity token endpoint is a
  sidecar that receives SIGTERM at the same time as the app and may stop listening at once. Agent42 reaches Cosmos
  (`disableLocalAuth`) and Blob by AAD, so the drain participant's *Interrupted* writes could fail on a token fetch/refresh
  during shutdown. S6 must test a Cosmos and a Blob write made after SIGTERM with a cold and a warm credential; mitigation
  candidates are a credential/token that is already cached and fresh at shutdown, or doing the writes as early as possible
  in the stop sequence.
- **S6 stage ordering (Orleans docs):** stages start in ascending and stop in **descending** order: First, RuntimeInitialize,
  RuntimeServices, RuntimeStorageServices, RuntimeGrainServices, ApplicationServices, BecomeActive, Active, Last. A participant
  that must still call grains and storage on stop should subscribe at `ServiceLifecycleStage.Active` (or `ApplicationServices`):
  its `OnStop` then runs before the grain and storage runtime stop. Silo graceful shutdown awaits in-flight requests and
  deactivates grains.
- **S3/S2 failure-detection timing (corrects an earlier assumption that detection takes minutes):** with defaults, probes every
  10 s, 3 missed probes raise a suspicion, 2 suspicions declare death: **typically about 15 s**. `IAmAlive` is written every 30 s by
  default and is "for diagnostics and disaster recovery" (the same page also says every 5 minutes: contradictory, measure);
  `NumMissedTableIAmAliveLimit` default 3 governs how long a stale row is ignored at startup; `DefunctSiloCleanupPeriod` removes
  defunct rows hourly by default. So membership detection (~15 s) is *faster* than the 45 s chat-turn heartbeat: membership is a
  real accelerator for the janitor, the heartbeat is the fallback.
- **S3 perfect failure detection:** a silo declared dead terminates itself ("everyone considers it dead, even if it isn't truly
  dead"), so a false positive kills in-flight work on a healthy process; ACA restarts it as a new epoch. While the membership
  table (Cosmos) is unreachable, nothing is declared dead and new silos cannot join. Delivery is **at-most-once** by default
  (retries are opt-in): idempotency stays the app's job.
- **Pattern confirmation:** the Orleans Kubernetes package sets `SiloName` = pod name, `AdvertisedIPAddress` = pod IP, listens on any
  address with ports 11111/30000, and takes `ServiceId`/`ClusterId` from labels. That is the same shape this plan chooses
  (`SiloName` = replica name), so S2(b) should find the name in membership entries. `ServiceId` must be identical for every host in
  a cluster; blue/green can share a `ServiceId` across clusters, but a rolling replace keeps both fixed (our case).
- **Phase 4 probes:** Orleans' troubleshooting page says to align the startup-probe duration with
  `ClusterMembershipOptions.MaxJoinAttemptTime`.
- **Cosmos clustering API (matches Step 2):** `UseCosmosClustering(options => { ConfigureCosmosClient(endpoint, credential);
  DatabaseName; ContainerName; IsResourceCreationEnabled })`.

- **S0 [P]** `ServiceId`/`ClusterId` effective values under `UseLocalhostClustering()` (in-process silo, `IOptions<ClusterOptions>`).
- **S1 [P] — ACA reachability, replica identity, SIGTERM.** Throwaway 2-replica app in the prod managed environment (name
  from the `CAE_NAME` repo variable, never into a repo file): replicas reach each other by pod IP on a non-ingress TCP port;
  the address to advertise; `CONTAINER_APP_REPLICA_NAME` exists and is unique; whether `additionalPortMappings` is needed;
  the SIGTERM → SIGKILL grace period and whether a silo can drain inside it. **The user runs or approves the
  `az containerapp create`/delete**; prepare the exact commands. Gates Phase 4.
- **S2 [P] — addressing one silo + membership events.** In a 2-silo `TestCluster`: (a) a call can reach the silo owning a
  replica id (per-replica mailbox grain that its owner activates and keeps alive, or a placement hint), survives
  deactivation, and behaves cleanly when the owner is dead; (b) `SiloName` appears in membership entries and
  `MembershipUpdates` reports a killed silo as Dead (how fast); (c) a singleton grain survives the death of the silo hosting
  it. Pick one mechanism, record why. Gates Phase 4.
- **S2b (after S2, same mechanism family) — cross-node SSE fan-out mechanism** for the canvas hub, fleet event log and office hub: candidates are
  per-replica mailbox broadcast with client re-sync by revision, Orleans streams (needs a provider), or store polling.
  Measure latency and failure behaviour; the clients already tolerate gaps by re-reading (`rev`). Pick one.
- **S3 [P] — Cosmos membership** (the Orleans quickstart also documents **Azure Table Storage** clustering, the most
  conventional provider on Azure, with `UseAzureStorageClustering`. The plan keeps Cosmos because the account-scoped Cosmos data
  grant needs **no new role assignment**, whereas Table clustering needs a Table data role on the storage account, an Azure RBAC
  change the agent must hand to the user (hard rule 5). Record this trade-off in the ADR; switch only if S3 finds a Cosmos
  blocker). Partition key path the provider needs, AAD auth with `IsResourceCreationEnabled = false`,
  whether Cosmos reminder documents carry `ServiceId`; stale-row cold start (`kill -9`, start another silo: does it start and
  how long until the stale row is Dead; `IAmAlive`, `DefunctSiloCleanupPeriod`); a reminder owned by a killed silo: does it
  fire on the survivor, how late, can it fire twice. Decide the `ClusterMembershipOptions` values.
- **S4 [P] — ADO.NET membership.** Resolve the package from the feed, get the Postgres membership script for that exact
  version, record sentinel table + idempotence + registration API (`NpgsqlDataSource` support mirroring `UseLocalStorage`);
  repeat S3's restart-over-stale-row measurement (a self-host silo that restarts gets a new IP and leaves a stale `Active` row).
- **S5 [P] — Is the blob turn log enough for Continue (D4)?** Does it carry the user prompt, tool calls/results so far and
  the partial reply? Can a new turn be seeded from it within the 2 MB session budget (ADR 0004)? What exactly is lost on a
  crash between 250 ms log flushes? If the prompt is not in the log, the plan must add it (a small, pre-work log write, NOT a
  grain write); record which. Also record: does the log name completed tool calls so a side-effect check is possible
  (D1 narrowing), and can a reminder-driven turn (inside `ReceiveReminder`, no turn log today) be given a minimal
  claim/attempt record written before work.
- **S6 (after S1) — graceful-shutdown ordering and timing.** Measure, in a real silo: order of `ApplicationStopping`, hosted
  `StopAsync`, and Orleans silo stop stages; the default silo shutdown/deactivation timeouts; whether a pump can still make
  grain/Blob calls while the silo stops. Decide the lifecycle stage(s) for the drain participant and the
  `terminationGracePeriodSeconds` / `ShutdownTimeout` values (must fit S1's platform grace).

### Phase 1 — Real clustering + graceful drain (`max` still 1; branch `feature/orleans-clustering`)

1. **Packages + ADR 0174 skeleton** (`dotnet add package`, pin centrally; `/decide`). Verify: `dotnet build Agent42.slnx`.
2. **`ClusteringRegistration`** (new, `src/Agent42.Backend/Storage/`, flat namespace). One method replacing the bare
   `UseLocalhostClustering()`; keeps the `ProviderType` guard; Azure → Cosmos membership, local → ADO.NET membership; pinned
   `ServiceId` (S0), `ClusterId` constant, `SiloName` = replica id (S2), advertised endpoints (S1), `ClusterMembershipOptions`
   (S3). Split into small methods (S3776/S138 are build errors; follow `HindsightRegistration`). Verify: `ClusteringRegistrationTests`.
3. **[P] Cosmos membership container** in `cosmos.bicep` + `main.bicep` param + `AppHost.cs` seed + a code-name-equals-Bicep test.
   **[P] Postgres membership**: embed the script, `OrleansScripts` entry in `PostgresSchema`, register in `LocalStorageRegistration`,
   update `PostgresFixture`.
4. **Graceful interrupt lifecycle participant** (`ILifecycleParticipant<ISiloLifecycle>`, stage from S6). This is an
   **interrupt, not a drain**: nothing lets a live turn finish; every deploy cuts in-flight work (Continue and Phase 2 make
   that recoverable; a bounded finish-wait is a possible later option, not in scope). Chat turns are already interrupted on
   `ApplicationStopping` (`ChatTurnRunner`/`ChatTurnPump`); the participant's new value is a **barrier**: it awaits the chat
   pumps, `FleetTaskService`, `BackgroundRunService` and the dream runner finishing their *Interrupted* writes before storage
   and grains stop. Then it releases the in-flight index entries for this replica. Set `ShutdownTimeout` / ACA `terminationGracePeriodSeconds`
   (and compose `stop_grace_period`) per S6/S1. Verify: a test that stops a silo with a running chat turn, a background run and
   a fleet task and asserts each ends Interrupted with a record (extends `Shutdown_PersistsInterrupted`).
5. **Cross-silo proof** on a 2-silo `TestCluster`: a streaming `ChatAsync`, a client-tool result submit and a stop request
   that originate on the silo that does NOT host the grain work; a reminder owned by a shut-down silo fires on the survivor
   (tolerating late/double fire).
6. **`/gotcha`** for mixed-version rollover and for shutdown ordering; **`/sync-docs`** for Phase 1 docs (CLAUDE.md rule 12
   stays true, add a pointer to ADR 0174). Hand the user the first-deploy split-brain note.

### Phase 2 — Durable in-flight work (`max` still 1; branch off merged Phase 1)

7. **One owner/heartbeat shape.** Extract the chat-turn `OwnerReplicaId`/`LastHeartbeatUtc`/staleness rule into one shared
   type; add it to `FleetTaskRecord` and the background-run record; heartbeat while running. **Fleet R1 first and alone**:
   `NormalizeAsync` interrupts only a task whose heartbeat is stale or whose owner is dead, never one live on another replica.
   Verify: two `FleetTaskService` instances over one in-memory store (start on one; get/list/stop on the other; live task is
   never rewritten; dead owner IS interrupted).
8. **In-flight index + `InFlightJanitorGrain`** (Context 9): index in-flight records per owner replica id; the janitor
   finalises dead-owner/stale records, idempotently, pokes from the membership listener on every silo, reminder as backstop.
   Record the index shape in the ADR. Verify: 2-silo test that kills the owning silo mid-work and asserts exactly one
   recovery (no duplicate across survivors) within the S2 timing.
9. **Continue primitive.** Interrupted chat turn exposes `Continue` (API + UI action; frontend change bumps `CACHE` in `sw.js`):
   starts a new turn seeded from the turn log (S5), framed as untrusted data ("a previous attempt was interrupted; here is
   what completed; do not repeat finished actions"), only while the log exists; incognito/expired turns say why not.
   Verify: API test + a JS module test; DevHost e2e smoke for the button (not feasible, see the Phase 2 divergence section: API test over Kestrel + source-text asset tests instead).
10. **Auto re-drive once (D1, with the narrowing in D1)** for background runs and `__mailwatch` through the Continue
    primitive, with an attempt counter in the durable record (a duplicate reminder tick or janitor poke is a no-op). Skip and
    end *Interrupted* + notify when no log exists or the log shows a completed side-effecting tool call; always push/notice
    that a re-drive happened. Reminder-driven turns get the claim/attempt record from S5 written before work. Amend ADR
    0165/0153. Verify: kill the owner mid-run, assert one re-drive and that a second kill gives *Interrupted*; assert a run
    with a completed side-effecting tool call is NOT re-driven; assert the framing text is delivered as untrusted data.
11. **Reminder tolerance audit.** `schedule_prompt`, `__mailwatch`, `__bgrun`, the dream, `__canvassweep` and the retention
    sweep each get their own late-tick and double-tick test (one parameterised test per kind, named per kind in the table).
    Also `/sync-docs` the Feature map row for Conversations (Continue, janitor) now, not only in Phase 4.

### Phase 3 — Multi-replica readiness (`max` still 1; one MR per cluster of rows)

12. **Mailbox + fleet (R2–R4 + per-task state), sequential, first in this phase:** build the per-replica mailbox from S2,
    then owner-routed stop/answer/subscribe (fleet owns `FleetEventLog` owner routing; step 16 only adds the cross-node
    fan-out on top of it), caps counted from the store, dream guard per user. Steps 13–16 depend on this mailbox and are
    parallel only to each other.
13. **[P] Chat gateway (R5, R6, R11):** persist desired connection state, holder reconciles on its tick; delivery routes to the
    holder; startup refuses `signalEnabled` with `maxReplicas > 1`.
14. **[P] Local bridge (R7, R8):** directory record + forward through the owner; eviction reaches the owner. Riskiest (request/
    response latency). **If the S2 mechanism cannot carry bridge calls in a reasonable budget, stop and report: leave `max = 1`.**
15. **[P] Small ones (R9, R10, R12):** persisted replay claims (conditional insert + TTL); single refresh gate; prod-store
    startup assert (DevHost/test silos exempt). Also: background-run caps from the index grain, eval gate, email limiter,
    Copilot SessionFs lease or `If-Match`.
16. **[P] Cross-node fan-out (S2b mechanism)** for `CanvasEventHub`, `FleetEventLog` subscribers and `OfficePresenceHub`; verify
    `CanvasService._locks` is covered by grain serialisation. Verify: a write applied on silo A reaches an SSE/stream subscriber on B.
17. `/logs` (R13): document as per-replica, no code.

### Phase 4 — Scale-out (one MR)

18. **Lift the pin.** First re-observe the live scale rule (`az containerapp` read, handed to the user), record it, declare THAT.
    `maxReplicas` a real parameter (decorators widened and the `@description` text about "localhost clustering only
    supports one instance" in `main.bicep` and `container-app.bicep` rewritten; `minReplicas` stays default 1); declare the HTTP scale rule; set
    `CONTAINER_APP_REPLICA_NAME`-equivalent / `SiloName` env; add readiness/liveness probes consistent with graceful drain;
    keep the `scale: {` boundary `CopilotFilesMountTests` reads. Verify: `bicep build`, the Bicep-reading tests, `what-if` (user runs).
19. **Rule 12 rewrite + doc sweep** (CLAUDE.md, gotchas, ADR amendment notes, source comments; also repoint the references to
    the old plan path in ADR 0153 and `plan-model-proxy.md` to `completed/plan-orleans-clustering.md`). Verify: run
    `/audit-docs`; it must report no stale claim.
20. **Rollout notes for the user, not executed by the agent:** the deploy is theirs; first rollout is the one-time split brain;
    watch membership rows and the `/dashboard` silo count.

## Acceptance criteria → test mapping

| AC | Test (new unless noted) | File |
|---|---|---|
| Effective `ServiceId` equals the localhost value (data stays visible) | `ClusterIdentity_ServiceId_IsPinned`; `Postgres_RoundTrip_VisibleAcrossClusteringSwitch` | `tests/Agent42.Tests/ClusteringRegistrationTests.cs`, `PostgresClusteringTests.cs` |
| Provider chosen by config; Aspire untouched; silo advertises a non-loopback address | `Registration_SelectsProviderByConfig`, `Registration_AdvertisesConfiguredEndpoints` | `ClusteringRegistrationTests.cs` |
| Two Postgres silos form one cluster; one grain is single-activation across them; membership script idempotent | `PostgresTwoSilos_FormOneCluster`, `Grain_SingleActivation_AcrossTwoSilos`, `PostgresSchema_Membership_AppliedOnce` | `PostgresClusteringTests.cs`, `PostgresSchemaTests.cs` |
| A single Postgres silo restarts over its own stale row and recovers | `PostgresSilo_RestartOverStaleRow_Recovers` | `PostgresClusteringTests.cs` |
| Membership container name equals the Bicep default | `MembershipContainer_MatchesBicep` | `tests/Agent42.Tests/ClusteringInfraTests.cs` |
| Graceful silo stop leaves chat turn, background run and fleet task Interrupted with a record | `SiloShutdown_DrainsInFlightWork` | `tests/Agent42.Tests/InFlightLifecycleTests.cs` |
| Stream, client-tool submit and stop work from the non-hosting silo; a dead silo's reminder fires on the survivor | `CrossSilo_StreamClientToolAndStop`, `CrossSilo_Reminder_FiresOnSurvivor` | `tests/Agent42.Tests/CrossSiloTests.cs` |
| Fleet read/list on another replica never writes Interrupted while the owner heartbeats; a dead owner IS interrupted | `Fleet_ReadOnOtherReplica_DoesNotInterruptLiveTask`, `Fleet_StaleOwner_IsInterrupted` | `tests/Agent42.Tests/FleetOwnershipTests.cs` |
| Killing the owning silo mid-work yields exactly one recovery across survivors | `Janitor_DeadOwner_RecoveredExactlyOnce` | `InFlightLifecycleTests.cs` |
| Interrupted chat turn can be continued from the log; expired/incognito says why not | `Continue_FromTurnLog_StartsSeededTurn`, `Continue_Expired_IsRefused` | `tests/Agent42.Tests/ChatTurnContinueTests.cs` |
| Background run and reminder-driven turn re-drive once, never twice; duplicate tick is a no-op | `AutoRedrive_Once_ThenInterrupted`, `Redrive_DuplicateTick_NoOp` | `InFlightLifecycleTests.cs` |
| Reminder-driven features tolerate a late and a double tick | `*_LateAndDoubleTick_Tolerated`, one per kind (`SchedulePrompt_`, `MailWatch_`, `BackgroundRun_`, `Dream_`, `CanvasSweep_`, `RetentionSweep_`) | `ClockTimeReminderTests.cs`, `MailWatchGrainTests.cs`, `BackgroundRunReminderTests.cs`, `FleetLessonServiceTests.cs`, `CanvasRetentionSweepTests.cs`, `AgentRetentionSweepTests.cs` |
| Fleet stop/answer from a non-owner reach the owner; caps hold across replicas | `Fleet_StopAndAnswer_RoutedToOwner`, `Fleet_Caps_CountAcrossReplicas` | `FleetOwnershipTests.cs` |
| One finaliser rule: owner, drain, janitor, `__bgrun` and read-time all finalising the same run leave one terminal status | `Finalise_ConcurrentCallers_SingleTransition` | `InFlightLifecycleTests.cs` |
| Auto re-drive skips a run with a completed side-effecting tool call or no log; a re-drive is always notified | `AutoRedrive_SideEffectOrNoLog_EndsInterrupted`, `AutoRedrive_Notifies` | `InFlightLifecycleTests.cs` |
| Continue framing is delivered as untrusted data | `Continue_Framing_IsUntrustedData` | `ChatTurnContinueTests.cs` |
| Continue UI action works end to end; sw.js `CACHE` bumped | Source-text asset tests (no JS runner; DevHost e2e not feasible, see Phase 2 divergence) | `tests/Agent42.Tests/ChatTurnContinueAssetsTests.cs`, existing sw.js pin tests |
| Cosmos: `ServiceId` visibility of grain state and reminders (spike result, not CI) | S3 spike record + `ClusteringRegistrationTests` options built without network | spec Spike results, `ClusteringRegistrationTests.cs` |
| OAuth refresh single-flight across replicas (R10) | `McpOAuthRefresh_TwoReplicas_SingleRefresh` | `tests/Agent42.Tests/McpOAuthTokenResolverTests.cs` |
| Background-run caps, eval gate, email limiter hold across replicas | `BackgroundRunCaps_AcrossReplicas`, `EvalGate_AcrossReplicas`, `PlainEmailLimiter_AcrossReplicas` | `tests/Agent42.Tests/CrossReplicaLimitsTests.cs` |
| Copilot SessionFs writes from two replicas cannot clobber each other | `SessionFs_TwoReplicas_NoLostWrite` | `tests/Agent42.Tests/CopilotSessionFsTests.cs` |
| Revoked bridge helper stops serving on every replica (security) | `Bridge_Revoke_ClosesSocketOnOwner` | `LocalBridgeOwnershipTests.cs` |
| Gateway save/delivery on a non-holder reaches the holder; `signalEnabled` with max > 1 refuses to start | `Gateway_SaveOnNonHolder_AppliedByHolder`, `Delivery_FromNonHolder_ReachesHolder`, `Signal_RefusesMultiReplica` | `tests/Agent42.Tests/ChatGatewayServiceTests.cs` |
| Bridge call and revocation from another replica reach the socket's owner | `Bridge_CallAndEvict_RoutedToOwner` | `tests/Agent42.Tests/LocalBridgeOwnershipTests.cs` |
| Replayed signed email rejected by every replica; Azure provider never falls back to in-memory | `MailgunReplay_RejectedAcrossReplicas`, `AzureProvider_MissingIndexConfig_FailsStartup` | `MailgunReplayGuardTests.cs`, `StartupAssertTests.cs` |
| A canvas/fleet/office write on one silo reaches a subscriber on another | `CrossNode_FanOut_ReachesRemoteSubscriber` | `tests/Agent42.Tests/CrossNodeFanOutTests.cs` |
| Bicep builds with the pin lifted and the existing Bicep-reading tests still pass | existing suite + CI `bicep build` | `CopilotFilesMountTests`, `InfraPortabilityTests`, … |

## Quality gate checklist

Thresholds copied from `.agentic/quality-gates.yaml` at plan time (re-read at execution; never write numbers from memory):

- `coverage_new_code_pct_min`: **80**, measured by `node .agentic/scripts/check-new-code-coverage.mjs`.
- `cognitive_complexity_max`: **15** (S3776 is a build error); method length (S138) and parameter count (S107) are build errors
  too per CLAUDE.md. `ClusteringRegistration`, the janitor and fleet ownership are the likely offenders: split early.
- `vulnerable_packages`: **0** (hard block); the new clustering packages come from the feed.
- `dotnet format Agent42.slnx --verify-no-changes`, `dotnet build Agent42.slnx`, `dotnet test Agent42.slnx`, CI `bicep build`;
  Phase 2 step 9 has no DevHost e2e smoke (see the Phase 2 divergence section).

Coverage honesty: the Cosmos membership path has no CI emulator, so its new lines are covered only by the registration
test that builds options without the network. If the coverage gate fails there, report the measured number; never estimate it
or edit the gate file.

## Out of scope

- Scale-to-zero (`minReplicas = 0`), per D3.
- Automatic re-run of **chat turns** (D1: Continue is user-triggered) and of fleet tasks (manual Recover stays).
- A grain-side "turn started" write (D4); extending the 24 h turn-log retention.
- Scale-out of the Signal daemon (stays dormant), the `local` file stores (self-host stays one app container; compose is not
  made multi-replica), and `/logs` (per replica by design).
- Changing DevHost/`TestCluster`/Aspire clustering.
- Running any Azure change: the agent prepares commands (S1, the live scale-rule read, the `what-if`), the user runs them.
  No RBAC is involved. Any new egress (ADR 0013) is not engaged.

## Spike results

*(Filled in by the executor during Phase 0.)*

- **S0 (2026-12-22, measured):** `UseLocalhostClustering()` on Orleans 10.4.2 yields `ClusterOptions.ServiceId = "default"`, `ClusterId = "default"` (spike printed `ServiceId=default ClusterId=default`; `SiloName` is a random `Silo_xxxxx`). Nothing in `src/` or `tools/` sets `ClusterOptions`. Pin `ServiceId = "default"` in `ClusteringRegistration`.

- **S4 (2026-12-22, measured: Orleans 10.4.2 + `Microsoft.Orleans.Clustering.AdoNet` 10.4.2 + Npgsql, pgvector/pg17 container, silos as real processes hard-killed with `Stop-Process -Force`):**
  - Packages `Microsoft.Orleans.Clustering.AdoNet` and `.Clustering.Cosmos` resolve at 10.4.2. The AdoNet nupkg ships no SQL. The Postgres script is `src/AdoNet/Orleans.Clustering.AdoNet/PostgreSQL-Clustering.sql` at tag `v10.4.2` of dotnet/orleans (374 lines; tables `OrleansMembershipVersionTable`, `OrleansMembershipTable`, keyed by `DeploymentId` = `ClusterId`, plus `update_membership` and others).
  - **Order matters and it is not idempotent:** the script `INSERT`s into `OrleansQuery`, so it must run AFTER `PostgreSQL-Main.sql` (`ERROR: relation "orleansquery" does not exist` otherwise), and a re-run fails (`function "update_membership" already exists`, plus `42P07` on tables). So a new `OrleansScripts` entry `("PostgreSQL-Clustering.sql", "orleansmembershiptable")` AFTER Main, the same sentinel pattern as the three existing scripts (those are v10.3.1's own: re-check the Persistence/Reminders scripts did not change in 10.4.2 while there).
  - Registration API that worked: `UseAdoNetClustering(o => { o.Invariant = "Npgsql"; o.ConnectionString = ... })` with explicit `ClusterOptions` and `SiloOptions.SiloName`. A `NpgsqlDataSource` overload was not looked for: Step 2 reads the connection string from the same source `UseLocalStorage` uses, or checks the options type.
  - **Restart over a stale row, SAME endpoint (compose restart with a fixed address): fine.** Silo A hard-killed (row stayed `Active`, status 3); a new silo on the same address/port started in **0.8 s** and the old row was marked `Dead` (6) at join. A graceful stop marks the row `Dead` itself.
  - **Restart over a stale row, DIFFERENT address (new container IP, a new replica after a crash): the start BLOCKS ~100 s.** Silo B hard-killed, silo C on another port started **99.5 s** later (STARTED after 99,5s), and B's row went `Dead` at about the same moment (13:49:13 start, Dead seen by 13:50:51). With no other live silo to vote, the joiner waits for its own probe/suspect cycle. Consequences: (1) self-host compose with a changing container IP can take ~100 s to boot after a crash/kill (not after a graceful stop): document, or pin the silo to a fixed hostname/address; (2) Phase 4 startup probe must outlast `MaxJoinAttemptTime` (default 5 min per the docs) plus this; (3) in ACA with a surviving replica the dead one is voted out by the survivor, so the delay should be shorter (S3 measures it for Cosmos; not measured on ACA).
- **S5 (code reading, 2026-12-22; not a runtime measurement):** the turn log (`{turnId}.ndjson`) holds only the serialised `AgentStreamEvent`s the pump drains (`ChatTurnPump.DrainAsync`: `TextDelta`, `ToolCallStart` with `ToolInput`, `ToolCallEnd` with `ToolResult`, `Reasoning`, `Suggestions`, `Done`...). **The user prompt is NOT in the log or the meta**: `ChatTurnRunner.StartAsync(userId, conversationId, ephemeral, source, ...)` never receives it. So Step 9 must add a small pre-work write (a `prompt` field on `ChatTurnMeta` or a first log line written by `StartAsync`, NOT a grain write, per D4). Completed tool calls ARE named (`ToolCallEnd` carries `ToolName`/`ToolCallId`), so the D1 side-effect check is possible, but nothing marks a tool read-only vs side-effecting: Step 10 needs an explicit read-only allowlist (unknown tool = side-effecting). Loss window on a crash is up to one flush (`FlushInterval`/`FlushBytes`) of events plus the partial text delta. Trap: `ChatTurnStore.StartAsync` calls `DeleteTerminalTurnsAsync`, so once an Interrupted status is WRITTEN (new in this plan), the next turn start in that conversation deletes that turn's log; Continue must read the log before it starts its own turn, and a plain new message makes the old turn non-continuable. Still open: the 2 MB session budget check and the reminder-turn claim record.
- **S1 (2026-12-22, measured in the prod managed environment; throwaway app `s1-spike-1222` in `AZURE_RESOURCE_GROUP`, environment in `CAE_RESOURCE_GROUP`, deleted afterwards):**
  - **(a) PASSES: replicas reach each other directly by pod IP on a non-ingress TCP port, both directions** (`100.100.195.203` <-> `100.100.193.41`, port 9000, an echo through `nc` came back from each side). No ingress, no `additionalPortMappings`. Orleans silo-to-silo traffic is viable on ACA; the Phase 4 gate for S1 is open. The pod IPs are in `100.100.x.x`.
  - **(b)** advertised address: `hostname -i` inside the replica returns the pod IP (`100.100.x.x`), so `ConfigureEndpoints(advertisedIP: <that>, ...)` is needed and `Dns.GetHostName`-style resolution may or may not pick it: Step 2 must set it from the NIC/`hostname -i` equivalent and not rely on Orleans' default. Not yet verified with an Orleans silo on ACA (needs the Phase 1 build).
  - **(c)** `CONTAINER_APP_REPLICA_NAME` exists at runtime and is unique: `s1-spike-1222--ayc4igs-797f4c6954-f75j6` / `...-wjvh9` (revision name + hash + suffix; a revision restart/new revision gives new names). `CONTAINER_APP_REVISION` also set. Update the "unverified" comment in `IReplicaIdentity.cs` in Phase 1.
  - **(e) grace period:** default SIGTERM -> SIGKILL is exactly **30 s** (SIGTERM at 13:38:27, last log line `grace 29` at 13:38:56). Setting `template.terminationGracePeriodSeconds: 120` via `az containerapp update --yaml` is accepted and honoured in full (SIGTERM 13:41:26, `grace 119` at 13:43:25, 120 lines). The maximum was not probed; >= 120 s works. Not settable with `az containerapp create` flags (YAML only), and Bicep must declare it under `template` (Phase 1 step 4 / Phase 4 step 18).
  - Not measured: whether a managed-identity token fetch still works after SIGTERM (S6, needs the real app).
- **S2 (2026-12-22, measured on a 2-silo `TestCluster`, Orleans 10.4.2; spike printed the lines quoted):**
  - **(a) mechanism: a per-replica mailbox grain keyed by the silo name, `[PreferLocalPlacement]`, activated by its owner at startup.** `mailbox[Primary] lives on Primary`, `mailbox[Secondary_1] lives on Secondary_1`: a call from anywhere (here the client) reaches the owner. **Trap, measured: after the owner is killed the same call does NOT fail**: `mailbox[Secondary_1] after owner death lives on Primary`. The survivor silently activated a new mailbox for a dead replica. So the mailbox grain MUST compare its key with its own `ILocalSiloDetails.Name` in `OnActivateAsync` and refuse (throw) when they differ; callers treat that as "owner gone" and fall back to the janitor/store path. Without that guard a stop/answer/bridge call to a dead owner would be swallowed by a ghost mailbox.
  - **(b) `SiloName` IS the membership entry's `Name`** (`names in membership: Secondary_1/Active, Primary/Active`), so setting `SiloName` = replica id (Step 2) lets "member X is Dead" map straight to "work owned by replica X". `IClusterMembershipService.MembershipUpdates` delivered the `Dead` snapshot for the killed silo. **Timing is NOT representative**: `TestCluster.KillSiloAsync` reports the death immediately (0.1 s); the real ~15 s detection must come from S3 (real membership table) or the S1 environment.
  - **(c) a grain with default placement survives the death of its host**: `j3` lived on `Secondary_1`, after the kill it lived on `Primary` (re-activated on first call; its in-memory state is gone, so a singleton janitor must keep its truth in storage and rescan on activation). Caveat: in a `TestCluster` the Primary hosts the membership table, so only the secondary can be killed here; the Primary-death case is covered by S3's real provider.
  - **S2b: not yet measured.** Leading candidate stays the mailbox broadcast with client re-sync by `rev` (the mailbox mechanism above is already proven); streams and store polling are not evaluated.
- **S3 (2026-12-22, PARTIAL: source reading at tag v10.4.2 + one `TestCluster` measurement; no Cosmos emulator or real account was used, so the Cosmos-specific timings and AAD behaviour are NOT measured):**
  - **Container shape (source):** `UseCosmosClustering` default container name `OrleansCluster`, partition key path **`/ClusterId`** (`CosmosMembershipTable.PARTITION_KEY`); one version entity plus one entity per silo, all in the `ClusterId` partition, updated with transactional batches. With `IsResourceCreationEnabled = false` the provider only does `GetContainer(db, container)` and then reads/creates the version entity with `CreateItemAsync`: the container must pre-exist (Bicep, declared `/ClusterId`) and the grant needs only item read/write, which the account-scoped data grant already gives (hard rule 5 not engaged). Not verified against real AAD.
  - **Cosmos reminders ARE keyed by `ServiceId` (source):** `CosmosReminderTable` uses partition key `"{ServiceId}_{grainHash:X}"` and filters queries with `entity.ServiceId == _clusterOptions.ServiceId`, container path `/PartitionKey`. So the `ServiceId = "default"` pin (S0) protects existing Cosmos reminders as well as Postgres state; a different ServiceId would make every existing reminder invisible (`schedule_prompt`, `__mailwatch`, `__bgrun`, the dream and sweeps). Cosmos GRAIN state is not keyed by it (ADR 0061, unchanged). Add a unit test that builds the options without the network and asserts `ServiceId`.
  - **A reminder owned by a killed silo fires on the survivor (in-memory reminder table, `TestCluster`, 16 reminders at a 4 s period, secondary killed):** every one ticked again on the survivor within **2.9 s** of the kill and kept a 4 s cadence (3 ticks by +13 s, no duplicate ticks seen). Caveats: the in-memory table and `KillSiloAsync` declare death instantly, so this proves the mechanism (grain re-activates on the survivor and its reminder resumes), not the real lateness. Real lateness = failure detection (~15 s documented, S4 saw ~100 s for a lone joiner) plus reminder range re-balance; double-fire not provoked. The minimum reminder period is 1 minute by default (`ReminderOptions.MinimumReminderPeriod`, in namespace `Orleans.Hosting`), so test spikes lower it.
  - **Cosmos membership measured on the Linux Cosmos emulator (2026-12-22; `mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator:latest`, key auth, real silo processes hard-killed with `Stop-Process -Force`):**
    - **Works with resource creation disabled:** a container pre-created as `OrleansCluster` / `/ClusterId` was enough; `UseCosmosClustering(o => { ConfigureCosmosClient(...); DatabaseName; ContainerName; IsResourceCreationEnabled = false })` started the silo and wrote its rows. Documents: one `ClusterVersion` plus one per silo with id `{address}-{port}-{generation}` and fields `SiloName`, `Status` (3 Active, 6 Dead), `IAmAliveTime`, `StartTime`. `SiloName` = our replica id is stored (S2(b) confirmed on the real provider). Needs the emulator's HTTPS cert bypassed in the spike only; prod uses the shared `CosmosClient` (AAD) like `AzureStorageRegistration`.
    - **`IAmAlive` is written about every 30 s** (rows moved 14:02:16 -> 14:03:15 with the last write 25 s before the dump).
    - **A lone joiner over a stale `Active` row blocks ~101 s** (silo B started 101,0 s after A was hard-killed: same as Postgres in S4, so the ~100 s is provider-independent Orleans behaviour, not a Cosmos effect).
    - **With a survivor present it is fast:** silos B and D alive, F hard-killed at 14:06:20; F's row was `Dead` and the replacement silo E started 13,6 s after launch (about 10 s of that is process start), i.e. detection by the survivors in **<= ~20 s**, consistent with the documented ~15 s. This is the ACA case (one replica always survives a single replica's death); the ~100 s case only occurs when the LAST silo dies (min = max = 1 today, or all replicas gone), and a graceful stop avoids it (row marked Dead).
    - **Phase 1 `ClusterMembershipOptions` decision:** keep the Orleans defaults (a measured ~15-20 s detection already beats the 45 s chat-turn heartbeat); do not shorten probes. Because `minReplicas`/`maxReplicas` is 1 until Phase 4, every crash of the single replica takes the ~100 s lone-joiner path: **the first deploy of Phase 1 adds up to ~100 s to a crash restart and to a rollover where the old silo did not stop gracefully.** A graceful stop (the Active-stage participant, S6) marks the row Dead, so normal deploys are unaffected. Say this in ADR 0174 and in the user's rollout note; consider `ClusterMembershipOptions.MaxJoinAttemptTime` only if S1 shows the startup probe is shorter.
    - **Not re-measured on Cosmos:** same-endpoint restart (S4 measured 0.8 s on Postgres; logic is provider-independent), AAD with `disableLocalAuth` (the emulator only does key auth: the first prod deploy is the check), reminder takeover timing on the real table.
  - **S3 status: closed for the decisions Phase 1 needs; the AAD check moves to the first deploy.**
- **S6 (2026-12-22, measured: generic host + Orleans 10.4.2 silo, `StopApplication()` as SIGTERM does; probes made a grain call at each point):**
  - **Order (one run):** `ApplicationStopping` fires -> hosted services registered AFTER `UseOrleans` stop (reverse registration order) with grain calls still working (`After.StopAsync grain call OK`) -> silo stage `Active` (20000) `OnStop`, grain call OK -> stage `ApplicationServices` (10000) `OnStop`: grain call **FAILS** (`OrleansException: No active nodes are compatible with grain ping ...`: the silo has already left the placement set) -> `RuntimeGrainServices` (8000) fails the same way -> hosted services registered BEFORE `UseOrleans` stop last, grain call fails (`SiloUnavailableException: The local Orleans host is shutting down and can no longer process the request`). The whole sequence took ~1.1 s on an idle silo.
  - **Decision for Step 4:** the interrupt/barrier participant subscribes at `ServiceLifecycleStage.Active` (the last stage at which grain calls work). Anything that must call a grain while stopping must be a participant at `Active` or a hosted service registered AFTER `UseOrleans`.
  - **Trap found in today's code:** in `Program.cs` every hosted service (`ChatTurnRunner`, `ChatTurnSweeper`, `FleetTaskService`, `ChatGatewayService`, `UsageIngestionService`, via `AddChatTurns` l.173, `AddBackgroundRuns` l.177, `AddFleet`, `AddChatGateway` l.152, l.31) is registered BEFORE `builder.UseOrleans` (l.199), so on shutdown they stop AFTER the silo and any grain call in their `StopAsync` fails. Blob-only writes (chat-turn *Interrupted*) are unaffected; a grain-backed finaliser (background-run record, in-flight index grain) would silently fail. The participant at `Active` fixes this without reordering registrations; do not rely on `StopAsync` for grain work.
  - **Timeouts:** `HostOptions.ShutdownTimeout` default is **30 s** (printed), equal to ACA's default grace (S1: exactly 30 s), so with the platform default the host gets no head room. With a raised `terminationGracePeriodSeconds` (S1 accepted 120 s) set `HostOptions.ShutdownTimeout` a few seconds below it. The silo's own stop timeout and `SiloMessagingOptions` shutdown values were not measured here (idle silo, ~1 s), so no value is claimed for a silo with long-running turns: measure in Step 4's test with a running turn.
  - **NOT measured:** the managed-identity token-endpoint hazard after SIGTERM (needs the real app on ACA with a Cosmos/Blob write after SIGTERM; the throwaway app was deleted). Carry it into Phase 1 Step 4 as the first thing to check on the first deploy: do the *Interrupted* writes in the `Active`-stage `OnStop`, i.e. as early in the stop sequence as possible, with a credential that is already warm.

## Phase 1 — where the implementation diverged from the plan (2026-12-22)

Branch `feature/orleans-clustering-phase1` (the name `feature/orleans-clustering` was taken by a stale pointer at an old main commit). Steps 1-6 done; ADR 0174.

- **Barrier files** live in `src/Agent42.Backend/Orleans/` (the existing feature folder; a new `Lifecycle` folder fails `ProjectLayoutTests.FeatureFolderSet_*`).
- **The dream runner is NOT in the barrier.** Its registry is private to `FleetLessonService`, it writes no *Interrupted* record, and it already stops on `ApplicationStopping`. Only `ChatTurnRunner` (which includes background runs through their completion callback) and `FleetTaskService` implement `IInFlightWork`.
- **No "release the in-flight index entries" step**: the index is Phase 2.
- **Step 4 test** is `InFlightLifecycleTests` (the Active-stage barrier calls a grain while a hosted service registered before `UseOrleans` provably cannot; budget exhaustion; one failure not blocking the rest; a real `ChatTurnRunner` turn written as *Interrupted*). Fleet and background runs are covered by the existing `FleetTaskServiceTests.Shutdown_PersistsInterrupted` and the runner callback, through the interface forwarders, not by a new three-kinds test.
- **Step 5** `CrossSiloTests`: the reminder test uses a probe grain and a graceful `StopSiloAsync` (the app's own reminders have a one-minute minimum period), and each scenario runs from both silos' factories instead of locating the hosting silo.
- **Step 3** also pinned the timeouts together (`ClusteringInfraTests.ShutdownTimeouts_AreOrdered_*`: 20 < 50 < 60 across C#, Bicep and both compose files).
- **`ClusterMembershipOptions` left at the Orleans defaults** (S3/S4: ~20 s detection with a survivor, ~100 s for a lone joiner; neither is improved by tuning).
- **Unplanned fixes in this MR (gates):** `YamlDotNet` 18.1.0 -> 18.1.2 plus an AppHost `PackageReference` (GHSA-r5w3-c3gf-w53h, `vulnerable_packages` gate; the feed search showed no newer version, nuget.org did); ADR 0153 and `plan-model-proxy.md` repointed to `completed/plan-orleans-clustering.md` (`check-doc-paths`); infra `@description` and gotcha text that blamed "localhost clustering" for the single-replica pin.
- **Found by the critic, recorded in ADR 0174:** the silo and gateway ports now listen on the pod IP with no TLS (accepted risk, Phase 4 decision: Orleans mTLS before `maxReplicas` is lifted); shutdown write failures are only logged (check the log line after the first deploys); `ReceiveBackgroundResultAsync` is not covered by the barrier.
- **Still open for the first deploy (not measurable before):** managed-identity token after SIGTERM, Cosmos membership under AAD, the one-time split brain.

## Phase 2 — where the implementation diverged from the plan (2026-12-23)

- **Step 8: blob markers, not `InFlightIndexGrain`.** The in-flight index is one small blob per running item under `_inflight/{replica}/...` over the `IChatTurnBlobs` seam (Azure Blob in prod, the data volume when self-hosted, memory in tests), as decided with the user after the grain was questioned. `IChatTurnBlobs` gained a compare-and-set (`GetVersionedAsync`/`PutIfVersionAsync`). ADR 0175.
- **Step 8: the fleet finaliser is check-then-save**, not a compare-and-set (the fleet store has no conditional write); safe because the janitor is one activation and the owner is gone by the staleness rule.
- **Step 8: the owner's heartbeat write is unconditional.** A paused owner can overwrite the janitor's *Interrupted* with a heartbeat; the next janitor pass settles it again. Recorded in ADR 0175 as a known gap.
- **Step 9: the prompt is its own blob** (`{turnId}.prompt.txt`), not a `prompt` field on `ChatTurnMeta` (the meta is rewritten every heartbeat). Continue reuses the normal chat path with a framed message, so the new turn's user message in history is the framed text. A continued turn stores the original prompt, so a Continue of a Continue stays correctly framed.
- **Step 9: only the newest turn can be continued** (starting any turn deletes earlier finished ones), and the UI offers it on opening the conversation. Attachments, agent id and app context are not carried over. Documented in ADR 0175.
- **Step 9: no DevHost e2e smoke for the button.** DevHost's canned LLM cannot produce an interrupted turn; the route is covered over real Kestrel (`ChatTurnApiTests`) and the UI wiring by source-text asset tests (the repo has no JS runner, so "a JS module test" is those).
- **Step 8 -> 11, Phase 2 closing notes.** Step 10 re-drives through the janitor and the `__bgrun` tick rather than a timer of its own; a refused slot or lost claim defers instead of ending the run; `__mailwatch` re-runs on a one-shot grain timer. Step 11: the six tolerance tests live in each kind's own test class (they need that class's helpers), not in `InFlightLifecycleTests`; the audit needed no code change; two limits are recorded in ADR 0175 (relative-mode `schedule_prompt` is not deduplicated; the dream guard is per process until step 12). The Conversations and cluster feature-map rows in CLAUDE.md now name 0175.

- **Step 12 (Phase 3), as built (ADR 0176).** The mailbox is `IReplicaMailboxGrain` (Agents) over a port, `IReplicaWorkEndpoint`, that `FleetTaskService` implements; it carries only the fleet calls now (stop, answer, the whole event subscription), and steps 13 to 16 add their methods. Caps: the per-user cap reads the user's store records, the global cap reads the `fleet-task` in-flight markers (the plan said "from the store"; the store has no cross-user list, the markers are that list), both outside the submit lock, so a simultaneous submit on two replicas can overshoot by one each. Dream: a persisted per-user claim grain (`IFleetDreamClaimGrain`, TTL = dream timeout + 2 min), not "one grain-owned dream", because the dream is long and runs on a background task, not inside a grain call. `DeleteAsync` of a task another replica runs is now a Conflict (found while routing: it deleted the live record). Per-task state needed no code (it is only read by the owner's own run). The mailbox is not yet exercised on a real 2-replica deployment (Phase 4). Found and fixed on the way: `FleetApiTests.Api_Conflicts` failed on clean `main` (the registry removal follows the `task.finished` event); `ILocalSiloDetails` joins the framework-supplied constructor types of the silo registration check.

- **Step 15 (Phase 3), as built (ADR 0177).** Two generic in-memory grains (`IClusterLeaseGrain`, `IClusterWindowGrain`) carry R9 (replay claim), the plain-name email cap, R10 (OAuth refresh lease inside the process gate), the eval gate and the background-run caps (a user lease plus `MaxConcurrentRuns` slot leases, held by the run id); R12 is `ProdStoreAssert` on the same "production" branch as the Data Protection ring. Not built, with reasons in the ADR: the Copilot SessionFs write gates (a conversation's grain is one activation and Copilot chats stay on one replica) and `CanvasSweeper`'s set (idempotent, step 11). The plan's test names differ: `MailgunReplay_RejectedAcrossReplicas` and `PlainEmailLimiter_AcrossReplicas` are in `CrossReplicaLimitsTests`, `EvalGate_AcrossReplicas` in `AgentEvalRunnerTests`, `BackgroundRunCaps_AcrossReplicas` in `BackgroundRunServiceTests`, `McpOAuthRefresh_TwoReplicas_SingleRefresh` in `McpOAuthTokenResolverTests`, `AzureProvider_MissingIndexConfig_FailsStartup` in `StartupAssertTests`; there is no `CopilotSessionFsTests` row.

- **Step 16 (Phase 3), as built (ADR 0178).** S2b chose the mailbox broadcast with client re-sync (the leading candidate): `ReplicaBroadcast` + `IReplicaMailboxGrain.BroadcastAsync` + `IReplicaBroadcastSink`, wired into `CanvasEventHub` and `OfficePresenceHub`. `FleetEventLog` needed nothing (step 12 routes a fleet stream to its owner). `CanvasService._locks` is covered by the canvas grain's serialisation (the grain assigns the revision); the lock only orders one replica's own writes. The plan's `CrossNode_FanOut_ReachesRemoteSubscriber` is split by hub in `CrossNodeFanOutTests` (`..._Canvas`, `..._Office`), plus an order/no-echo test and a no-peer test. Not measured: latency over two real replicas (Phase 4).

- **Step 13 (Phase 3), as built (ADR 0179).** R5/R6 ride ADR 0178's broadcast instead of a new persisted desired-state record: the persisted connection directory already IS the desired state, so the holder reconciles with it on each lease renewal and the broadcast is the fast path. R11 is `SignalReplicaAssert` on a new `Scale__MaxReplicas` env (Bicep from `maxReplicas`), not a runtime replica count, because a rollover overlaps two replicas by design. Plan test names: `Gateway_SaveOnNonHolder_AppliedByHolder`, `Delivery_FromNonHolder_ReachesHolder`, `Signal_RefusesMultiReplica` are in `ChatGatewayReplicasTests` (not `ChatGatewaySe...`), plus reconcile and stop tests. Not verified against a real Blob lease with two replicas.

- **Step 17 (Phase 3), as built.** Documentation only, as planned: `docs/features/usage-and-diagnostics.md` now says the `/logs` console, the usage counters and the model/web caches are per replica. No ADR (a documented limitation, not a decision with alternatives).

- **Step 14 (Phase 3), as built (ADR 0180).** The go/no-go was measured, not argued: a cross-silo mailbox call is ~0.09 ms median in the 2-silo test cluster (a floor; ADR 0180 records it), so the mailbox carries bridge calls. Built as a fan-out open (no socket directory), an owner-to-consumer push through the consumer's own mailbox, a `[Reentrant]` mailbox, revocation and replacement carried to every peer, and a sweep of channels whose consumer left. The plan's tests are in `ReplicaBridgeTests` (not `LocalBridgeOwnershipTests`): `Bridge_CallOnNonOwner_...` (= `Bridge_CallAndEvict_RoutedToOwner`, call half) and `Bridge_EvictOnNonOwner_ClosesTheSocketWhereverItIs` (= `Bridge_Revoke_ClosesSocketOnOwner`). Not verified over two real replicas.

## Review

Critic verdict (2026-12-22): not a clean pass; 3 high, several medium, some low. Facts the plan cites (`IReplicaIdentity`,
`ChatTurnMeta` 10 s / 45 s, `NormalizeAsync`, no lifecycle hooks, ADR 0174 free) verified. D1–D4 were not relitigated.

| # | Finding | Handling |
|---|---|---|
| 1 | Reminder-driven turns run in `ReceiveReminder`, have no turn log or marker, so "same primitive" re-drive is a full re-run | **Accepted.** D1 narrowing + S5 claim record: only `__mailwatch` (draft-only) re-drives without a log; `schedule_prompt` without a log ends Interrupted + notify |
| 2 | Auto re-drive of background runs repeats tool side effects (ADR 0165 rejected this) | **Accepted.** Re-drive requires a log and no completed side-effecting tool call, always notifies, framing as untrusted data; tests added |
| 3 | Missing amendments: 0153 single-writer invariant, 0097/0152 + gotcha "no startup scan", `__bgrun` vs janitor | **Accepted.** Context 9 names each amendment and the single ETag-guarded finalisation rule; janitor does not replace `__bgrun` |
| 4 | Janitor index deferred; hot spot; reminder-tick gotcha; two death clocks; `SiloName` mapping only "preferred" | **Accepted.** Index decided (per-replica `InFlightIndexGrain`); fire-and-forget tick; dead = membership OR stale heartbeat, heartbeat alone sufficient |
| 5 | "Drain" mislabelled; participant redundant for chat; barrier missing; S6 depends on S1 | **Accepted.** Renamed interrupt; barrier is its purpose; bounded finish-wait left out of scope and said so; S6 after S1 |
| 6 | AC/test and verification gaps | **Accepted.** Rows added (finaliser, side-effect skip, untrusted framing, e2e, OAuth, caps, SessionFs, revoke, Cosmos note); Step 19 names `/audit-docs`; per-kind reminder tests |
| 7 | Wrong parallelism (12 vs 13–16, S2/S2b, 12/16 overlap on `FleetEventLog`) | **Accepted.** Step 12 sequential and first; fleet owns event-log routing, step 16 only adds fan-out; S2b after S2 |
| 8 | `ClusterId`/Cosmos `ServiceId` coverage | **Partly accepted:** Cosmos covered by S3 + options-without-network test, stated honestly in the gate section; `ClusterId` change on first deploy remains "accept" (it only affects membership) |
| 9–11 | Stale path references, wrong paths, bicep `@description`, Feature-map row | **Accepted.** Fixed in Affected areas, Step 11, 18, 19 |

## Phase 4 as built (steps 18-20, ADR 0181)

- **Step 18:** live scale observed read-only (min 1, max 1, no rules, Single). `maxReplicas` is a parameter (default 1, max 10), `minReplicas` stays 1, the HTTP scale rule is declared at ACA's own default of 10 (no behaviour change until max > 1), `CopilotFilesMountTests`' `scale: {` boundary kept. **Diverged: no HTTP probes**, because a production health endpoint would be a new Easy Auth exclusion; the default TCP probes stay (reasoning in the ADR). `SiloName` needed no change. `ClusteringInfraTests.ReplicaScale_...` pins the defaults and the rule. `bicep build` passes; `what-if` is the user's.
- **Step 19:** CLAUDE.md rule 12, the onboarding line and two gotcha claims rewritten from "single replica" to "per replica". The ADR 0153 / `plan-model-proxy.md` repoints were already done in Phase 1.
- **Step 20:** rollout notes are in ADR 0181 (first rollover at max 1, then 2, what to watch).
- **Still open (only checkable on two real replicas):** S2b real-network latency, S6 token after SIGTERM, Cosmos AAD membership with two silos, the Azure ETag path, Copilot chats on two replicas.
