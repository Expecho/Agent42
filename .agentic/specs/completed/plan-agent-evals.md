planned-against: main @ f4a9c76

# Per-agent evals for stored agents (slice 1: deterministic trajectory + output assertions)

## Overview

Stored agents (prompt + tool selection + model) change often and nothing tells the owner when a change makes one worse:
a prompt edit, a model swap, a tool-description edit (cross-cutting rule 11: the description IS the rule), or a
dream-proposed edit (ADR 0143/0146) the user approves blind. Slice 1 lets an owner attach test cases to a stored agent and
run them on demand: each case is one prompt, run N times against a throwaway conversation, with **deterministic** checks on
the tool-call trajectory and the answer. No LLM judge, no new egress, no stubbing of tool results.

Why now: the dream-proposed edits (0143/0146) are the first feature that changes agents without the user writing the diff.

## Affected areas (verified against the tree at f4a9c76)

- `src/Agent42.Agents/StoredAgents/AgentRegistryGrain.cs` (`AgentRegistryState`, trailing `[Id(2)]` for cases; delete-agent path
  must drop the cases), `IAgentRegistryGrain.cs`.
- `src/Agent42.Agents/Evals/` (new): `EvalCase`/`EvalAssertion` records, `EvalAssertionEvaluator` (pure, no grain).
- `src/Agent42.Backend/StoredAgents/` (new `AgentEvalRunner`, new `AgentApi.AgentEvals.cs` partial; **must be called from
  `MapAgentApi`** or its endpoints vanish silently, rule 7, `AgentApiReachabilityTests`).
- `src/Agent42.Backend/Mcp/AgentMcpRunner.cs` (`ExcludedFromAskAgent` + `WithoutOwnerScopedTools` move to a shared helper).
- `src/Agent42.Backend/wwwroot/js/` agent editor (an "Evals" section) + `sw.js` `CACHE` bump (rule 3).
- `tests/Agent42.Tests/` (`FakeChatClient.cs` already scripts tool calls and faults). State-shape pins that must be updated for the new registry field:
  `GoldenStates.cs:38` (`AgentRegistry()`), `SerializationCompatibilityTests.cs:61,153` (`AgentRegistryStateBlob`, `AgentRegistryState_RoundTripsFieldForField`),
  `GrainStorageSerializerTests.cs:43` (type list).
- `tools/Agent42.DevHost/CannedChatClient.cs` (a tool-call trigger for the e2e case).
- Docs: `.agentic/decisions/0172-*.md` (new ADR), `.agentic/gotchas.md` (new entry, and the existing `AgentRegistryGrain` entry near line 1961 for the delete order),
  `CLAUDE.md` feature map + rule 12, `docs/features/`, and the ADR/doc-comment pointers to `AgentMcpRunner.ExcludedFromAskAgent` (ADR 0115, 0122, 0123, 0166; grep for more).

## Context & constraints

Findings the executor cannot re-derive cheaply (each has evidence; **re-verify the "to verify" ones in step 1**):

1. **No new `TurnContext` flavour is needed. This changes the earlier sketch.** `ChatAsync` creates its own
   `TurnContext.ForChat(ephemeral, interactive, ...)` (`TurnContext.cs:441`), so a caller cannot inject a flavour. But
   `ephemeral: true` already makes memory, push, canvas, fleet, background runs, scheduling, artifacts, shared state, web-document
   ingest and the agent webhook refuse or skip (grep `Ephemeral` in `src/Agent42.Agents`; webhook pinned by
   `tests/Agent42.Tests/AgentWebhookTurnTests.cs` `EphemeralTurn_NeverDelivers_NextTurnDoes`; gotchas "The webhook fires on the
   PERSISTED flag"). The turn is not persisted. What `ephemeral` does NOT cover: **MCP server tools** (live writes: email, tickets)
   and hosted web search/fetch (read-only, costs money). Those are narrowed at **bind time**, the exact precedent of
   `AgentMcpRunner.WithoutOwnerScopedTools` (`AgentMcpRunner.cs:237`, rationale in its doc comment: a per-run value dies with the
   run, a binding holds for every rebuild). Hosted web search and `web_search`/`read_web_page`/`code_interpreter` are **not** narrowed: see point 12.
2. **Runner shape = `AgentMcpRunner.DrainWithinBudgetAsync` with the events kept.** Drain `IAgentGrain.ChatAsync(prompt, model: null,
   attachments: null, ephemeral: true, interactive: false)` (`IAgentGrain.cs:101`) and keep `AgentStreamEventType.ToolCallStart/End`
   (`ToolName`, `ToolInput`, `ToolResult`), `TextDelta`, `TextReset` (research loop: clear the buffer), `Done` (tokens). Do NOT use
   `EnqueuePromptAsync`/`/api/agent-run`: it is `[OneWay]`, discards the stream and answers 202 (`AgentApi.StoredAgents.cs:183`, verified).
   **Timeout and cancellation (the part that is easy to get wrong).** `ChatAsync` takes no `CancellationToken`, and a non-interactive turn never
   publishes its stop handle (`AgentGrain.cs:763`, `PublishStopHandle(turnCts, interactive || turn.BackgroundRun)`), so `StopAsync` is a no-op for an eval and a
   timed-out run cannot be cancelled: it spends tokens to completion. `AgentMcpRunner` accepts that because it wants the turn persisted; an eval does not.
   Therefore: (a) the drain runs on a detached task; (b) the wait is bounded but the **per-user "eval running" gate is held until every drain task has actually finished**,
   not until the wait expires, so abandoned drains cannot pile up; (c) `PurgeAsync` runs from the drain task's own continuation, after the turn ended, never
   concurrently with it (the grain is non-reentrant and `PurgeAsync` ends in `DeactivateOnIdle`, `AgentGrain.cs:1714-1757`); (d) a case still unfinished at the
   request's overall deadline is reported `errored: timed out`, and the request returns while the gate stays held until the stragglers finish.
   Evals use a smaller per-run timeout than `AgentMcpLimits.RunTimeout`.
3. **Throwaway conversation:** fresh GUID key `{userId}/{guid}`; `BindAgentAsync(binding, ephemeral: true)` with the agent's persona and the narrowed tools.
   An ephemeral bind **skips the state write and the retention-sweep registration** (`AgentGrain.cs:453-460`, doc at `IAgentGrain.cs:186-190`, ADR 0134, the incognito-agent shape;
   `AgentWebhookTurnTests.cs:130-141` pins "ephemeral bind + ephemeral turn fires no webhook"). Do NOT `TouchAsync` the conversation index (never listed). `PurgeAsync()`
   afterwards only frees the activation and the search/document stores (empty in an ephemeral turn: `AgentGrain.cs:1421`, `WebDocumentTool.cs:96`). **To verify in the
   test:** `ClearStateAsync` on a grain whose record never existed is safe on the Cosmos and Postgres providers; if it is not, skip the purge and rely on
   `DeactivateOnIdle`.
   **Refused up front, with no model call:** Copilot-kind agents (point 5), and agents whose pinned model is an image model (`ChatTurnAsync` branches to
   `GenerateImageTurnAsync`, `AgentGrain.cs:714-724`; an ephemeral image turn still writes bytes to the attachments blob and purge leaves blobs alone, `ImageTurn.cs:138-141`,
   `AgentGrain.cs:1745`). **No provider configured** yields a text notice plus `Done` (`AgentGrain.cs:678-687`): the runner treats that as `errored`, never as an answer.
4. **Tool narrowing rule (the safety property).** Eval tools = (agent's `EnabledTools` ?? all) minus the `ExcludedFromAskAgent` set
   (memory, push, past chats, fleet, background, canvas) minus every `mcp` wildcard and `mcp:*` key, plus the case's explicit
   `allowTools` keys. **`allowTools` accepts only `mcp:{id}` / `mcp:{id}:{tool}` and `skill:*` keys** (`ToolCatalog.Sanitize` keeps those, `ToolCatalog.cs:509-516`);
   the owner-scoped keys (memory, push, fleet, canvas, background, past chats) cannot be opted in, because an ephemeral turn makes them refuse or skip regardless
   (`AgentGrain.Memory.cs:75`, `PushTools.cs:96`, `FleetTools.cs:88`, `CanvasTools.cs:128`, `BackgroundRunTools.cs:71`). Exact algorithm: start from `agent.EnabledTools ?? AllSelectableToolKeys`;
   drop `ExcludedFromAskAgent` keys and every `mcp` wildcard / `mcp:*` key; then add back each `allowTools` key **only if the agent's own selection already covers it**
   (a wildcard `mcp` or `mcp:{id}` on the agent covers `mcp:{id}:{tool}`); never add a key the agent lacks. Default: no MCP tool runs in an eval. A `toolCalled`
   assertion on a tool that was refused in the eval is reported "refused in eval", neither pass nor fail. UI warning when `allowTools` holds an MCP key: it runs for real.
   Result stubbing / record-replay is deliberately out of scope (below).
5. **Unsupported kinds:** a Copilot-kind agent refuses incognito (`AgentGrain.Copilot.cs:149`, `CopilotIncognitoRefusal`), so evals
   report "not supported for Copilot agents". The research kind (ADR 0082) runs a judge loop, so one case costs several model calls:
   count that in the cost estimate.
6. **Cases live on the registry state**, as the user chose (trailing `[Id(2)] Dictionary<string, List<EvalCase>> EvalCases`, default empty,
   no migration, rule 2). **Risk, recorded in the ADR:** the whole registry is one grain document (ADR 0004's 2 MB Cosmos item limit; the in-memory store has no cap, so it
   fails in prod only) and nothing bounds agents per user or system-prompt size. A full registry would brick `SaveAsync`/`InsertAsync`/`DeleteAsync` for every agent of that
   user, including the API-key run path. So there is a **per-user total cap on case bytes** (AC8) enforced inside `IAgentRegistryGrain`, on top of the per-agent caps, and
   **deleting an agent drops its cases in the same write as the registry write** (before directory deregistration, gotchas ~line 1961). If the user would rather not carry
   this risk, the alternative is a separate per-user grain on the same `agent-state` provider (no new container); the cost is one more grain type and a second delete path.
   Results are NOT persisted in slice 1 (returned in the HTTP response only).
12. **Billed tools are not narrowed (same egress as chat, ADR 0013/0155).** `web_search`, `read_web_page` and, on Responses models, hosted web search and code
    interpreter stay available (`ToolCatalog.cs:258-262`, `AgentGrain.BuildAgent.cs:344-347`); non-interactive turns turn Claude hosted search off (`AgentGrain.cs:510`) but the
    functions still call SearXNG/Tavily/Firecrawl. A run therefore sends the case prompt to those vendors exactly as the same chat turn would: no new egress, but real
    spend. State it in the ADR and show it in the cost estimate.
13. **Usage attribution.** Ephemeral turns reach the usage spans, and `PublishUsageApplication` (`AgentGrain.cs:637-643`) stamps the agent's name as the dashboard "application", so
    eval spend is indistinguishable from real use. Stamp `"{name} (eval)"` for an eval conversation (step 5) and record it in the ADR.
14. **Cost unit.** A "run" is one case x one repeat, and is many model calls (tool loops; the research kind's judge loop, ADR 0082). The cap is on **runs**, not model calls, and
    the UI estimate says "runs" and flags research-kind agents as multiplying. No per-run tool-iteration limit in slice 1 (`BackgroundRunMaxToolIterations` also changes the
    `TurnContext` flavour, so it is not a drop-in); the per-run timeout is the bound.
7. **No new egress (ADR 0013).** A run sends the case prompt to the model the agent is already pinned to, on the owner's own provider (ADR 0018/0019),
   exactly as a chat turn does. A judge model would be a new egress and is a later slice.
8. **Single replica is load-bearing (rule 12).** The per-user "eval running" gate is in-process state; add it to the rule 12 list in `CLAUDE.md`
   (the same edit the other in-process gates got; that list is the evidence).
9. **Auth.** Owner endpoints on the signed-in session, `GetUserId()`, like `/api/agents`. NOT key-authenticated and NOT in Easy Auth
   `excludedPaths` (rule 4): a key holder (ADR 0022/0070) must not be able to run the owner's evals.
10. **Usage.** Eval runs are real model calls and show in the usage dashboard (ADR 0054/0110): ephemeral turns reach the usage spans (`Telemetry/` has no ephemeral
    handling). Wanted; attribution is point 13.
11. **Spans:** `ChatClientFactory.cs:280` sets `EnableSensitiveData = true`, so `gen_ai.tool.call.*` spans carry arguments and results. Not needed
    here (events carry them) but relevant to the later "save a turn as a case" slice.

Governing ADRs/gotchas: 0016, 0022, 0034 (incognito), 0070 (`AgentMcpRunner` precedent), 0094 (webhook), 0099 (a per-task tool override resolves
`task override ?? profile ?? all` and is never written back: the same "narrow for one run" shape), 0106 (TurnContext), 0140, 0165. Gotchas: "Per-run
state is a `TurnContext`", "The webhook fires on the PERSISTED flag", "The background (agent-run) run must drain `ChatCoreAsync`", the
registry-grain entry (`AgentRegistryGrain.cs`).

## Steps

0. **Resolved during review, no work left:** `BindAgentAsync(ephemeral: true)` skips the write (point 3), ephemeral turns reach usage spans (point 10), `ToolCatalog.Sanitize`
   keeps `mcp:{id}` and `mcp:{id}:{tool}` (point 4). Record them in the ADR. **Still open, settled by a test in step 5:** `ClearStateAsync` on a never-written grain on Cosmos/Postgres.
1. **`/decide` ADR 0172** "Per-agent evals: deterministic checks over an ephemeral throwaway conversation, tools narrowed at bind time".
   Records: no new `TurnContext` flavour (alternative rejected: a `ForEval` flavour, because `ChatAsync` builds its own context and
   `DraftOnly` works by wrapping tools and the chat client per run, far more surface than the bind-time precedent); no results stored; no judge;
   MCP excluded by default; registry-vs-separate-store trade-off for the cases (H2). Cites 0134 (ephemeral bind), 0034, 0070. **Amends** 0070/0112/0115/0165/0166
   only in their pointers to `AgentMcpRunner.ExcludedFromAskAgent` (step 2): update those references (ADR 0115, 0122, 0123, 0166 name it) in the same MR.
   Records the fidelity caveat: an eval runs without memory recall, past chats and push, so it is not identical to production. *Verify:* `QualityGateTests` / doc-path checks pass.
2. **Shared tool-narrowing helper** (parallelizable with 3). Extract `ExcludedFromAskAgent` and `WithoutOwnerScopedTools` from
   `AgentMcpRunner` to a public helper next to `ToolCatalog` and add `ForEval(enabledTools, allowTools)`. `AgentMcpRunner` calls the helper;
   behaviour unchanged. *Verify:* existing `AgentMcpRunner` tests still pass; new `EvalToolNarrowingTests`.
3. **Model + evaluator** (parallelizable with 2). `EvalCase { Id, Name, Prompt, Assertions[], AllowTools[], Repeats? }`, `EvalAssertion` kinds:
   `toolCalled`, `toolNotCalled`, `toolOrder`, `toolArgContains`, `maxToolCalls`, `answerContains`, `answerNotContains`, `answerMatches` (regex, built with
   `RegexOptions.NonBacktracking` and a match timeout: a user regex runs in the server), `answerIsJson`, `maxOutputTokens`. `EvalAssertionEvaluator.Evaluate(trajectory,
   answer, tokens)` returns per-assertion pass/fail + a one-line reason. Pure and grain-free, so it is unit-testable without a silo. Serializer attributes:
   `[GenerateSerializer]`, trailing `[Id(n)]`. *Verify:* `EvalAssertionEvaluatorTests`.
4. **Persistence.** Trailing `[Id(2)] EvalCases` on `AgentRegistryState`; `IAgentRegistryGrain` get/set per agent with the per-agent and **per-user total** caps (AC8);
   `DeleteAsync` drops the agent's cases in the same registry write. *Verify:* `AgentRegistryGrainTests` plus a **Cosmos JSON path** round-trip in `GrainStorageSerializerTests`
   (rule 2: not only the binary path); a registry written without the field reads an empty dictionary; update the three state-shape pins named under Affected areas.
5. **`AgentEvalRunner`** (depends on 2, 3). Per case x repeats: `BindAgentAsync(..., ephemeral: true)`, drain with events kept on a detached task, purge from the drain's
   continuation (point 2). Errors (provider failure, timeout, no provider configured) mark the run **errored**, never failed: a flaky provider must not read as a regression.
   Per-run timeout, a per-request cap on **runs** (cases x repeats), and the per-user "one eval run at a time" gate held until all drains finish. Refuses Copilot-kind and
   image-model agents before any model call. Stamps the usage application `"{name} (eval)"`. Result: per case, `runs`, `passes`, `errors`, per-assertion pass counts, "refused in eval"
   tool notes, the first failing run's trajectory (tool names + truncated args/results, answer truncated: results are not persisted but must stay bounded, rule 5). *Verify:*
   `AgentEvalRunnerTests` with `FakeChatClient` (`CallToolPrompt`, faulting marker, plus a **never-completing** client for the hung-provider case): trajectory captured, MCP tool absent
   from the bound tools, nothing listed in the conversation index, webhook not delivered (reuse the `AgentWebhookTurnTests.cs:130-141` harness), no grain state written, gate held until
   the hung drain is released, purge never runs concurrently with the turn.
6. **HTTP surface** (depends on 4, 5). `GET/PUT /api/agents/{id}/evals`, `POST /api/agents/{id}/evals/run` (optional case id, repeats 1..5). Owner only; unknown agent or
   another user's agent = 404. Register in `MapAgentApi`. *Verify:* `AgentApiTests` (+ `AgentApiReachabilityTests` stays green; a test that a second user gets 404 and an
   `sk_` agent key gets 401/404).
7. **UI** (depends on 6). An "Evals" section in the agent editor: case list, add/edit/delete, assertion picker, "Run" with the estimated model-call count shown first, per-case pass rate
   and the failing trajectory. A visible warning when `allowTools` contains an MCP key ("runs for real"). Bump `CACHE` in `sw.js`. *Verify:* `dotnet test` source-text guards (4 tests pin
   `sw.js` CACHE per memory; update those the way the last wwwroot PR did) and one Playwright DevHost smoke case (`tests/e2e`, DevHost canned LLM).
   **Sub-step 7a (first):** add a tool-call trigger to `tools/Agent42.DevHost/CannedChatClient.cs` (the `PushTrigger`/`ArtifactTrigger` pattern) so the e2e case has a trajectory to assert on.
8. **Docs.** `/gotcha`: "an eval run is an ephemeral turn on a bound-then-purged throwaway conversation; MCP is narrowed at bind time". `/sync-docs`: `CLAUDE.md` feature map row (Stored agents)
   + rule 12 in-process gate, `docs/features/` page. *Verify:* `check-doc-paths`.

## Acceptance criteria -> tests

| AC | Proof | File |
|----|-------|------|
| AC1 `toolCalled/NotCalled/Order/ArgContains/maxToolCalls` evaluate correctly on a captured trajectory | `Evaluator_ToolAssertions_*` | `tests/Agent42.Tests/EvalAssertionEvaluatorTests.cs` |
| AC2 answer assertions incl. regex with a hostile pattern (no hang) | `Evaluator_AnswerMatches_HostilePattern_TimesOutAsFail` | same |
| AC3 an eval never runs an MCP tool and drops the owner-scoped keys; only `mcp:*`/`skill:*` keys can be opted in; an opt-in never adds a key the agent lacks; a refused tool is "refused in eval" | `ForEval_*` | `tests/Agent42.Tests/EvalToolNarrowingTests.cs` |
| AC4 `AgentMcpRunner` behaviour unchanged by the extraction | existing + `AskAgent_StillExcludesOwnerScopedTools` | `AgentMcpRunnerTests.cs` |
| AC5 a run leaves nothing behind: not in the conversation index, no grain state written, no webhook delivered, no memory retained; `ClearStateAsync` on a never-written grain is safe | `EvalRun_*` | `tests/Agent42.Tests/AgentEvalRunnerTests.cs` |
| AC6 a provider fault, timeout or no-provider notice is `errored`, not `failed`, and does not abort the other runs | `EvalRun_ProviderFault_IsErroredNotFailed`, `EvalRun_NoProvider_IsErrored` | same |
| AC6b a hung provider: the wait is bounded, the per-user gate stays held until the drain finishes (a second run is refused meanwhile), and purge never overlaps the turn | `EvalRun_HungProvider_HoldsGateAndPurgesAfter` | same |
| AC6c an image-model agent and a Copilot agent are refused before any model call | `EvalRun_ImageModelAgent_Refused` | same |
| AC7 the `ChatAsync` trajectory (tool names, args, results) and the research-loop `TextReset` are reflected in what is asserted | `EvalRun_ResearchTextReset_AssertsOnFinalAnswer` | same |
| AC8 caps: 20 cases per agent, 4 KB prompt, 10 assertions per case, 5 repeats, 30 runs per request, **a per-user total byte cap across all agents' cases**, one run at a time per user; a save over the total cap is refused and the registry stays writable | `Evals_Caps_*`, `EvalCases_TotalCap_DoesNotBrickRegistry` | `AgentApiTests.cs`, `AgentRegistryGrainTests.cs` |
| AC9 cases round-trip on the Cosmos JSON path and an old registry reads empty; deleting an agent deletes its cases | `EvalCases_RoundTrip_CosmosJson`, `DeleteAgent_DropsEvalCases` | `GrainStorageSerializerTests.cs`, `AgentRegistryGrainTests.cs` |
| AC10 owner only: another user's agent = 404; an agent API key cannot reach the endpoints | `Evals_*_OtherUser_404`, `Evals_AgentKey_Rejected` | `AgentApiTests.cs` |
| AC11 a Copilot-kind agent reports "not supported" without a model call | `EvalRun_CopilotKind_NotSupported` | `AgentEvalRunnerTests.cs` |
| AC12 the Evals UI runs a case against DevHost and shows a pass rate | e2e smoke | `tests/e2e/devhost/*` |

## Quality gate checklist (copied from `.agentic/quality-gates.yaml` at f4a9c76)

- `coverage_new_code_pct_min: 80`: `node .agentic/scripts/check-new-code-coverage.mjs`
- `cognitive_complexity_max: 15`: S3776 at build (the evaluator's switch over assertion kinds must be a dispatch table or small methods, not one long switch)
- `method_lines_max: 80`: S138 at build
- `method_params_max: 11`: S107 at build (the runner takes a request record, not a long parameter list)
- `e2e_failing_tests_max: 0`: Playwright layers
- `vulnerable_packages: 0`; no new package is expected (nothing to resolve, rule 4)
- `dotnet format Agent42.slnx --verify-no-changes`, `dotnet build`, `dotnet test`

## Out of scope (named, for later slices)

- "Save this turn as a case" from a conversation.
- LLM-judge rubrics (reuse `AIJudgeLoopEvaluator`, user's own provider): a new egress, so its own ADR 0013 extension.
- Gating dream-proposed edits (0143/0146) on an eval run.
- Stubbing or record/replay of tool results, so MCP-dependent agents can be evaluated without live calls.
- Persisting results or a run history, scheduled/nightly runs, cross-model comparison, Copilot-kind agents.
- A `/api/agent-run`-style key-authenticated eval endpoint for CI.

## Review

`critic` pass on f4a9c76. Verdict: idea holds; two blocking problems, all fixed above.

- **H1 (timed-out run cannot be cancelled; purge ordering)**: accepted, and re-verified at `AgentGrain.cs:763`. Point 2 now defines the gate, purge-after-drain and the hung-provider test (AC6b).
- **H2 (registry has no total size bound)**: accepted. Per-user total cap (AC8) + same-write delete + the risk and the separate-grain alternative recorded in point 6 and the ADR.
  The user's choice of the registry is kept, and **the user confirmed it (2026-12-17): keep the registry with the per-user total cap.** The separate-grain alternative stays rejected;
  revisit only if the cap proves too tight.
- **H3 (bind claim wrong)**: accepted, re-verified at `AgentGrain.cs:456-460`. Point 3 rewritten to `ephemeral: true`; ADR 0134 added.
- **M1 image models / no provider**: accepted (refused up front, no-provider is errored). **M2 billed tools**: accepted as "same egress as chat, not narrowed", point 12.
  **M3 meaningless opt-ins**: accepted, `allowTools` limited to `mcp:*`/`skill:*`. **M4 usage attribution**: accepted, point 13. **M5 cost unit**: accepted, point 14 (runs, not calls).
- **L1 test pins, L2 delete order, L3 unevidenced claims, L4 ADR pointers/amends, L5 DevHost trigger**: all accepted (Affected areas, point 6, points 1/8/10, step 1, step 7a).
- Rejected: none.

## Divergences from the plan (as built)

- **Folder:** `EvalCase`, `EvalAssertionEvaluator`, `EvalLimits` and `AgentToolNarrowing` sit in `src/Agent42.Agents/StoredAgents/` and `Tools/`, not a new `Evals/` folder: `ProjectLayoutTests` pins the feature-folder set to ADR 0039, so a new folder would have meant amending that ADR for no gain. Namespaces are flat, so nothing else changed. The endpoint partial is `StoredAgents/AgentApi.AgentEvals.cs`; `ProjectLayoutTests.AgentApiParts` and the route golden file gained the entry/three routes.
- **ADR links:** ADR 0172 uses `extends: [0016, 0034, 0070, 0094, 0106, 0134]`, not `amends`. The pointers to `ExcludedFromAskAgent`/`WithoutOwnerScopedTools` in ADR 0070, 0112, 0115, 0122, 0123 and 0166 were fixed in place (mechanical, no decision content changed), so no `amended_by` links were needed.
- **Usage attribution** needed no grain change: the binding name `"{agent} (eval)"` is what `PublishUsageApplication` already stamps.
- **Image-model check** reads capabilities through `IUserChatClientFactoryProvider` resolved from `IServiceProvider` (optional, the `/api/speech` pattern): a host without it skips the check.
- **Refused tools** is a heuristic for MCP tool names (not derivable from their keys): an assertion on a tool the catalog does not map, in a run where MCP keys were stripped and the tool was not called, reads "refused". A typo in a tool name therefore reads refused rather than failed.
- **Tests not written as planned:** the webhook-not-delivered and no-memory assertions are not repeated in `AgentEvalRunnerTests`; both rest on the ephemeral bind + turn already pinned by `AgentWebhookTurnTests.IncognitoAgentChat_DoesNotFireWebhook` and by `ForEval` dropping `memory`. `EvalRun_NoProvider_IsErrored` is not reachable in the test host (it always has a default model), so only the marker is pinned (`NoProviderMarker_IsThePrefixOfTheGrainsNotice`). `ClearStateAsync` on a never-written grain is exercised by every run's purge (the in-memory test provider only; Cosmos/Postgres are unmeasured).
- **API key rejection (AC10)** is asserted as "the routes are not in `PublicPaths`" (`Evals_AreNotPublicPaths`): the test host has no auth gate, so a key header cannot be sent through a real gate here.
- **Cases are saved immediately** by the editor (each add/edit/delete PUTs the whole list), not with the agent form's Save.
- The `DevHost` trigger is `EvalTrigger = "check today's date"` (one `get_date` call), pulled into `SingleToolCall` to keep `S3776` under the limit.
