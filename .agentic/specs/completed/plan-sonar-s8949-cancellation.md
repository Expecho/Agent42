# Plan — Resolve the SonarCloud S8949 / S9426 findings (explicit cancellation tokens)

planned-against: main @ 87ae39c

## Overview
SonarCloud's new rule **S8949** ("pass the CancellationToken to this method, or use `CancellationToken.None` to opt out explicitly") flags
about 45 calls in older `AgentGrain` partials and a few other places, and **S9426** flags one `await foreach` in `AgentApi.Conversations.cs`.
They are MAJOR, but they are what keeps `main`'s SonarCloud reliability rating down. S8949 is a SonarCloud-only rule here (it appears in no
`.editorconfig`, props or ruleset; CLAUDE.md names exactly S3776/S138/S107 as build-enforced), so this is about the external gate and
about making every cancellation choice explicit, not about a build error.

The point is **not** to silence the rule. The point is that Sonar's suggested token (`_turnCts.Token`) is wrong at almost every site, so each
call is given the token it should have, and that token is written down at the call.

## Affected areas (verified against the tree on 87ae39c; the line numbers drift, so FETCH THE LIVE LIST first)
The open list lives in SonarCloud, project `Expecho_Agent42`, branch `main`, rules `csharpsquid:S8949` and `csharpsquid:S9426`. Fetch it with
`mcp__sonarqube__search_sonar_issues_in_projects` (it has no rule filter, so page through `issueStatuses: [OPEN, CONFIRMED]` and keep those two rules).
Do not work from this plan's counts. Files at plan time:
- `src/Agent42.Agents/Conversations/AgentGrain.cs` (state writes, `PurgeAsync`, lambda at ~311), `AgentGrain.RetentionSweep.cs`, `AgentGrain.EditFork.cs`
- `src/Agent42.Agents/Scheduling/AgentGrain.Scheduling.cs` (about 17 sites: reminders + state writes)
- `src/Agent42.Agents/MailWatch/AgentGrain.MailWatch.cs`, `BackgroundRuns/AgentGrain.BackgroundRun.cs`
- `src/Agent42.Agents/SharedState/AgentGrain.SharedState.cs`, `Documents/AgentGrain.Documents.cs`, `ImageGeneration/AgentGrain.ImageTurn.cs`,
  `ChatGateway/AgentGrain.ChatDelivery.cs`, `Tools/AgentGrain.BuildAgent.cs`
- `src/Agent42.Backend/BackgroundRuns/BackgroundRunService.cs` (~456), `src/Agent42.Backend/Conversations/AgentApi.Conversations.cs` (~240-242)

## Context & constraints
**The decision (made here, from the investigation; the user asked for "None on writes that must finish, the turn token only where cancelling is wanted").**
Walking every site found **no place where cancelling is wanted**, so the answer is `CancellationToken.None` everywhere except the two HTTP sites below:
1. `_turnCts` is the **stop button's handle**, not a general turn token. It is a nullable field, published by identity only for an interactive or background-run turn, and at any non-turn site it is
   null or *another turn's* handle (`AgentGrain.cs` remarks near `_turnCts`; gotcha "four traps in wiring cancellation into `AgentGrain`", `.agentic/gotchas.md` ~3877). Passing
   `_turnCts.Token` to a state write or reminder call would let one user's Stop press cancel an unrelated write, or throw an NRE.
2. A stop must still persist: ADR 0078 ("keeps what it streamed"; a cancelled run otherwise persists nothing). A state write after Stop is exactly the write that must finish.
3. Gotcha ~3533: do not wire a token into a detached turn; cancelling is what loses it.
4. Category of the ~45 sites: grain `_state.WriteStateAsync()` / `ClearStateAsync()` (about 25), reminder register/unregister/get (about 17), one document-index delete, two attachment calls in the image turn,
   one `ReconcileAsync`. None has a token in scope except two (below). Precedent already in the repo: `WriteStateAsync(CancellationToken.None)` in `AgentGrain.BackgroundRun.cs:91`, `AgentGrain.MailWatch.cs:289/340/347` (added in PR #420).
5. Orleans overloads are **unverified** (the Orleans XML docs are not on disk). The reminder methods and `ClearStateAsync` may or may not take a token in 10.4.2; **the compiler decides**: if
   `X(args, CancellationToken.None)` does not compile, there is no overload, and Sonar is wrong at that site (see "False positives").

**Per-site rules**
| Category | Action |
|---|---|
| `_state.WriteStateAsync()` / `ClearStateAsync()` | `…(CancellationToken.None)` |
| `RegisterOrUpdateReminder` / `UnregisterReminder` / `GetReminder(s)` | pass `CancellationToken.None` only if an overload with a token compiles; otherwise mark the finding False positive with a comment |
| `_documentIndex.DeleteAsync`, `_attachments.OpenReadAsync/SaveAsync`, `_backgroundRunLauncher.ReconcileAsync` | `CancellationToken.None` (writes and a reconcile must finish; they are not tied to a turn) |
| `AgentGrain.cs:~311` lambda `() => _state.WriteStateAsync()` (a deferred delegate given to `WebDocumentTool`) | `CancellationToken.None`. **Not** the `OnActivateAsync` token: it is cancelled when activation ends, and the lambda runs later |
| `BackgroundRunService.cs:~456` (`_ = Task.Run(async () => {`, in `RunHandle.StartWatchdog`; line ~455 is the property read `var token = _watchdog.Token;`, and the token only reaches `Task.Delay` inside the lambda) | pass `token` (the watchdog token) to `Task.Run`: the one site where a token IS wanted. Safe: if the run ended first, the task is cancelled before it starts, nothing observes it (`_ =`), and the lambda's own `OperationCanceledException` catch is unaffected. (Corrected by the critic: it is NOT a property-read false positive) |
| `AgentApi.Conversations.cs:~242` `http.Response.WriteAsync(string)` | `CancellationToken.None`, matching the `FlushAsync` two lines below that already does it |
| `AgentApi.Conversations.cs:~240` `await foreach` (S9426) | **do not** add `WithCancellation(http.RequestAborted)`: this is the `ChatTurns:Enabled=false` direct-stream path (D7), and aborting the enumeration cancels the grain's stream and therefore the turn (gotcha ~3533, ADR 0153). Use the repo's existing convention `// NOSONAR S9426: <reason>` (precedent: `AgentGrain.cs:516,595,660,722`) |

**Rejected alternatives**
- Blanket `sonar.issue.ignore.multicriteria` for S8949 in `.sonarcloud.properties`: hides future real findings; the user asked for no blanket silencing.
- Do what Sonar suggests (`_turnCts.Token`): wrong, see 1 to 3.
- A helper (`SaveAsync() => _state.WriteStateAsync(CancellationToken.None)`) to shrink the diff: tempting, but it adds an indirection across 12 files for a one-token change; the mechanical edit is easier to review.

**Governing notes:** ADR 0078 (stop generation), ADR 0106 (TurnContext; `_turnCts` stays a field), ADR 0153 (resumable turns), ADR 0165 (background runs); gotchas "four traps in wiring cancellation into `AgentGrain`" and the no-token-into-a-detached-turn entry.
**Doc debt found while planning:** `.agentic/gotchas.md` ~3882 says a background turn never publishes `_turnCts`; the code publishes it for `interactive || turn.BackgroundRun` (`AgentGrain.cs` ~767, ~931), and the later entry ~5330 already says so. Fix the older one (verify first).

## Steps
Steps 1-4 touch different files, so they are parallelizable only with worktree isolation; they are small, so run them sequentially in one branch `fix/sonar-s8949-cancellation`.
1. **Fetch the live list** from SonarCloud (both rules, `main`), group by file, and re-read each site; the plan's table above is the expectation, not the contract. Verify: the list is saved in the PR description.
2. **Grain partials, state writes** (`AgentGrain.cs`, `.EditFork`, `.SharedState`, `.Documents`, `.ChatDelivery`, `.BuildAgent`, `.Scheduling`, `.MailWatch`, `.BackgroundRun`): `WriteStateAsync(CancellationToken.None)`, `ClearStateAsync(CancellationToken.None)`. Verify: `dotnet build` per file group; `dotnet test --filter "FullyQualifiedName~AgentGrain|FullyQualifiedName~Scheduling|FullyQualifiedName~MailWatch|FullyQualifiedName~BackgroundRun"`.
3. **Reminder calls and other grain-side calls** (`Scheduling`, `MailWatch`, `BackgroundRun`, `RetentionSweep`, `PurgeAsync`, `ImageTurn`): add `CancellationToken.None` where the overload exists. Where it does not compile, leave the code and list the site for False-positive triage (step 6). Verify: build; the same filtered tests plus `ClockTimeReminderTests`, `AgentRetentionSweepTests`, `ImageGenerationTests` (find the exact names with grep first).
4. **Backend sites** (`BackgroundRunService.cs:~456`, `AgentApi.Conversations.cs:~240-242`) as in the table. Verify: build; `BackgroundRunServiceTests`, the conversations API tests, `AgentApiReachabilityTests`.
5. **Doc**: one new gotcha via `/gotcha` ("Sonar S8949 suggests `_turnCts.Token`: wrong, it is the stop handle of one turn; use `CancellationToken.None` for state writes and reminder calls", evidence `AgentGrain.cs`), and correct gotchas ~3882. Verify: `node .agentic/scripts/check-doc-paths.mjs`.
6. **Triage the leftovers** after the PR's own SonarCloud analysis: any S8949 left (no token overload; property-read false positive) gets `change_sonar_issue_status` → `falsepositive` with a comment naming the reason. **Ask the user before changing statuses in bulk** (the earlier S6378 one-off was approved).
7. **Full validation + PR** per `/execute-plan` (full `dotnet test`, format, the coverage script, critic, PR with the real gate table).

## Acceptance criteria → test mapping
| AC | Proof | Where |
|---|---|---|
| No behaviour change: stop still persists what streamed | existing `Stop_*` tests stay green (they cover the persist-on-stop path) | `tests/Agent42.Tests/AgentGrainTests.cs` (stop tests; grep `Stop_`) |
| State writes still complete after a stop | existing stop-then-state tests; no new test is needed for a token that is `None` | same |
| The two HTTP sites are unchanged in effect | existing conversation endpoint tests | `tests/Agent42.Tests/` (grep `AgentApi.Conversations` tests) |
| S8949/S9426 findings gone or triaged | SonarCloud re-analysis of the PR and of `main` after merge: no open S8949/S9426 except triaged false positives | SonarCloud (not a local test) |
| Doc claims correct | `check-doc-paths.mjs`; gotcha text re-read against `AgentGrain.cs` | `.agentic/gotchas.md` |

A pure token argument is not worth a new unit test (the value is `None`, which is the previous behaviour); the real check is the unchanged existing suite plus SonarCloud.

## Quality gate checklist (from `.agentic/quality-gates.yaml` at plan time)
- coverage_new_code_pct_min: **80** (`check-new-code-coverage.mjs`). **Risk:** every edited line counts as changed; lines in rarely-tested methods (`PurgeAsync`, `CancelAllScheduledPromptsAsync`) may drop the percentage. If it fails, add focused tests for the uncovered methods; do not edit the gate.
- cognitive_complexity_max (S3776): **15**; method_lines_max (S138): **80**; method_params_max (S107): **11** (all build errors). Adding an argument cannot change complexity; adding `// NOSONAR` lines does not count as code.
- e2e_failing_tests_max: **0**; vulnerable_packages: **0** (unaffected).
- Also: `dotnet format --verify-no-changes`, `dotnet build Agent42.slnx`, full `dotnet test`.

## Out of scope
- The other ~200 open SonarCloud issues on `main` (CS8602/CS8631 nullability warnings in tests, a JS `isFinite`, etc.).
- Turning S8949 into a build-enforced analyzer rule (CLAUDE.md deliberately limits the enforced set to three rules).
- Any change to when a turn is cancelled or what Stop does.
- `sonar.issue.ignore.multicriteria` exclusions.

## Review
Critic verdict: the central decision is sound (verified: `_turnCts` is a nullable stop handle, published by identity only for `interactive || BackgroundRun`, disposed by `using var turnCts` at the end of its turn, so `.Token` on a stale handle would throw `ObjectDisposedException`; every call today uses the default token, so `None` is a behaviour no-op; no site wants cancellation except the watchdog `Task.Run`; the two HTTP decisions are right). It could not reach SonarCloud or the Orleans overloads. Findings and handling:
1. **Wrong claim at `BackgroundRunService.cs:~456`** (accepted): the flagged line is the `Task.Run`, not a property read. Table row and step 4 rewritten; the "property-read false positive" triage text is dropped.
2. **Doc debt mislocated and incomplete** (accepted): the stale gotcha text is at `gotchas.md:~3884` ("only when `turn.Interactive`"), not ~3882, and the same staleness sits in code comments: `AgentGrain.cs:~236`, `:~534-536`, and check `AgentGrain.ClientTools.cs:~37` and `AgentGrain.Research.cs:~41`. Step 5 now covers the gotcha AND these comments, and checks what `Stop_DoesNotCancelABackgroundTurn` (`StopGenerationTests.cs:~219`) still guards now that a background-run turn publishes the handle.
3. **Coverage risk understated** (accepted): SonarCloud's own `new_coverage` gate counts every touched line as new code too, not only the local script. Decision, not a fallback: after the edits, run the local coverage script; for any touched method under-covered (likely `PurgeAsync`, the `Scheduling` reminder-cancel paths, `RetentionSweep`, `EditFork`) add a focused test in the same PR. No gate override.
4. **Overload logic muddled** (accepted): Sonar only raises S8949 where a token overload exists, so a flagged call with no compiling overload means the message names a different overload; read the rule message before triaging as a false positive. Step 3 amended.
5. **Smaller** (accepted): amend the existing gotcha (~3875-3901) instead of adding a new one; `check-doc-paths.mjs` checks paths not claims, so the doc AC is verified by re-reading; the live list may include `WriteStateAsync()` in other grains (112 occurrences in 41 files), step 1 governs; the "state writes complete after a stop" AC names `StopGenerationTests.cs` (15 tests).
Rejected: none.

## As built (divergence from the plan)
- Executed as planned in one branch. The site list was the one fetched from SonarCloud just before planning (after PR #422), not re-fetched at step 1; the PR's own SonarCloud analysis is the re-check.
- **Overloads:** the compiler accepted a trailing `CancellationToken.None` on `WriteStateAsync`, `ClearStateAsync`, `RegisterOrUpdateReminder`, `GetReminder(s)`, `UnregisterReminder`, `_documentIndex.DeleteAsync`, `_attachments.OpenReadAsync/SaveAsync`, `ReconcileAsync`, and `Response.WriteAsync`. No site needed the false-positive path, so step 6 was not needed.
- **`BackgroundRunService.StartWatchdog`:** `Task.Run(..., token)` with the watchdog token read before disposal, as the critic corrected.
- **`AgentApi.Conversations.cs` S9426:** `// NOSONAR S9426` with the reason, following the `AgentGrain.cs` precedent.
- **Docs:** the existing `_turnCts` gotcha was amended (a new point 5 and the `interactive || turn.BackgroundRun` correction) instead of adding a new entry; the two stale comments in `AgentGrain.cs` were fixed. No stale text was found in `AgentGrain.ClientTools.cs` or `AgentGrain.Research.cs`.
- **No new tests:** the argument is `None`, the previous behaviour; the existing suite (full run) and SonarCloud are the checks. New-code coverage of the touched lines: 51/51 = 100%.
- **Not in scope, may surface later:** other grains with a bare `state.WriteStateAsync()` or reminder call that SonarCloud has not flagged (`CanvasGrain`, `CanvasIndexGrain`, `CanvasAgentRegistryGrain`, `BackgroundRunRegistryGrain`).
