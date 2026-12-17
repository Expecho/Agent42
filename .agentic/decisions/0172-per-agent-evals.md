---
id: 0172
date: 2026-12-17
status: accepted
tags: [agents, evals, testing, ephemeral, tools, mcp, egress, no-migration]
supersedes: []
extends: [0016, 0034, 0070, 0094, 0106, 0134]
amends: []
---

# Per-agent evals: deterministic checks over an ephemeral throwaway conversation, tools narrowed at bind time

## Context
A stored agent (prompt, tool selection, model) changes often and nothing tells its owner when a change makes it worse: a prompt edit, a model
swap, a tool-description edit (rule 11: the description IS the rule), or a dream-proposed edit (ADR 0143/0146) approved blind. Slice 1 lets an
owner attach test cases to an agent and run them on demand.

## Decision
- A case is one prompt, run N times (1 to 5), with **deterministic** assertions on the tool-call trajectory and the answer: `toolCalled`,
  `toolNotCalled`, `toolOrder`, `toolArgContains`, `maxToolCalls`, `answerContains`, `answerNotContains`, `answerMatches` (regex,
  `NonBacktracking` plus a 250 ms timeout, because it runs in the server), `answerIsJson`, `maxOutputTokens`. No judge model, no stubbing of tool results.
- **A run is an ephemeral turn on a bound-then-purged throwaway conversation** (`{userId}/eval-{guid}`): `BindAgentAsync(..., ephemeral: true)` writes no state and
  registers no retention sweep (ADR 0134), `ChatAsync(ephemeral: true, interactive: false)` skips memory, push, canvas, fleet, background runs, scheduling and the
  webhook (ADR 0034, 0094), nothing is listed in the conversation index, and `PurgeAsync` frees the activation afterwards.
- **No new `TurnContext` flavour.** `ChatAsync` builds its own context, so a caller cannot inject one, and a `ForEval` flavour would be far more surface than the
  bind-time precedent (`AgentMcpRunner.WithoutOwnerScopedTools`, ADR 0070): a per-run value dies with the run, a binding holds for every rebuild.
- **Tools are narrowed at bind time** by `AgentToolNarrowing.ForEval`: the agent's selection minus the owner-scoped keys (`ExcludedFromAskAgent`) minus every MCP key.
  By default **no MCP tool runs**, because MCP tools are live writes (mail, tickets). A case may opt back in with `allowTools`, only `mcp:{id}`, `mcp:{id}:{tool}` and `skill:{name}`
  keys, and only if the agent itself already selected them. An MCP opt-in runs for real, and the editor says so. `ExcludedFromAskAgent` and `WithoutOwnerScopedTools` moved
  from `AgentMcpRunner` to `AgentToolNarrowing` (behaviour unchanged); the pointers to them in ADR 0070, 0112, 0115, 0122, 0123 and 0166 now name the new home.
- **The timeout races the wait, never the turn.** `ChatAsync` takes no token and a non-interactive turn never publishes its stop handle, so a timed-out run cannot be
  cancelled. The drain runs on a detached task, the purge runs from that task's own tail (the grain is non-reentrant and the purge ends in `DeactivateOnIdle`), and the
  per-user "one eval run at a time" gate is held until every drain has finished, not until the wait expired. A run that exceeds 90 s, or starts after the 5 minute request
  deadline, is `errored`.
- **Errors are not failures.** A provider fault, a timeout and the "no provider configured" notice (which reads like an answer) are `errored`, so a flaky provider never reads as a regression.
  An assertion on a tool the eval removed is `refused`: neither pass nor fail. Whether a tool name was removed is a heuristic for MCP tools, whose names are not derivable from their keys.
- **Refused before any model call:** Copilot-kind agents (they refuse incognito, ADR 0108) and agents on an image model (an ephemeral image turn still writes bytes to the attachments blob).
- **Cases live on the registry state** (`AgentRegistryState.EvalCases`, trailing `[Id(2)]`, no migration), not in a separate grain. **The risk:** the registry is ONE grain document (ADR 0004's
  2 MB Cosmos limit; the in-memory store has no cap, so it fails in prod only) and nothing bounds agents per user or prompt size, so a full document would refuse every registry
  write, including the API-key run path. Mitigation: a per-user total cap on case bytes (256 KB) enforced inside the grain before the write, on top of 20 cases per agent, a 4 KB prompt,
  10 assertions and 10 `allowTools`; and deleting an agent drops its cases in the same write. A separate per-user grain on the same `agent-state` provider (no new container) is the
  alternative: one more grain type and a second delete path. The user chose the registry on 2026-12-17; revisit only if the cap proves too tight.
- **Results are not persisted.** The HTTP response carries per-case pass rate, per-assertion counts and the first failing run's bounded trajectory (rule 5).
- **Endpoints** `GET/PUT /api/agents/{id}/evals` and `POST /api/agents/{id}/evals/run` are owner-only on the signed-in session (`GetUserId()`), not key-authenticated and not in the Easy Auth
  `excludedPaths` (rule 4): a holder of an agent key (ADR 0022/0070) cannot run the owner's evals. Another user's agent is a 404.
- **Single replica is load-bearing (rule 12):** the per-user "eval running" gate is in-process state.
- **Egress (ADR 0013):** none new. A run sends the case prompt to the model the agent is already pinned to, on the owner's own provider, exactly as a chat turn. Billed tools are **not**
  narrowed: `web_search`, `read_web_page` and hosted web search or code interpreter on Responses models still call their vendors (ADR 0155), so a run has real spend. A judge model would be a
  new egress and a later slice.
- **Usage attribution:** the binding name is `"{agent} (eval)"`, so the usage dashboard's "application" (ADR 0031/0110) separates eval spend from real use. A "run" is one case x one repeat
  and is many model calls (tool loops, and the research kind's judge loop, ADR 0082); the cap is on **runs** (30 per request), and the UI estimate says so.

## Alternatives considered
- A `TurnContext.ForEval` flavour: rejected, see above.
- Cases in a separate per-user grain: rejected by the user for now, see the risk above.
- LLM-judge rubrics, record/replay of tool results, scheduled runs, persisted history, gating dream-proposed edits on an eval: later slices.

## Consequences
- An eval is not identical to production: it runs without memory recall, past chats and push, and (by default) without MCP tools. State that when reporting a result.
- `ClearStateAsync` on a grain whose record never existed (the purge of an ephemeral conversation) is safe on the providers the tests run; a failing purge is logged and ignored.
- The assertion regex dialect is .NET's non-backtracking subset: no lookaround or backreferences, which is why a pattern using them is refused at save time.
