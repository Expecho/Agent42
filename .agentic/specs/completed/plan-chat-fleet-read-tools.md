planned-against: main @ 42cfede

# Plan: chats can list a fleet task's history, read its events and read its workspace files

## Overview
Today a chat has two fleet tools under the `fleet` key (ADR 0115): `start_fleet_task` and `get_fleet_task`, which
returns only status plus the result cut to 12,000 chars. A chat that started a task (or is told its id) can't look at what
the team wrote or did. The fleet analyzer (ADR 0122/0123) already has readers for exactly this on the `IFleetLauncher`
port. This plan gives the ordinary chat three read-only tools over those same port methods, so the model can reason over
a task's files and event log, and find an id without the user pasting it.

## Affected areas (verified against the tree at 42cfede)
- `src/Agent42.Agents/Fleet/FleetTools.cs` — add the three tool functions to `Functions()`.
- `src/Agent42.Agents/Fleet/FleetToolLimits.cs` — names + descriptions (rule 11: the description is the policy).
- `src/Agent42.Agents/Tools/ToolCatalog.cs` — `ToolNameToKey` (≈ line 265) maps each new name to `Fleet`; the `Fleet` key
  doc comment mentions "both".
- `src/Agent42.Agents/Copilot/AgentGrain.Copilot.cs` — `IsExcludedFromCopilot` (line 99).
- `src/Agent42.Agents/Fleet/IFleetLauncher.cs` (+ `DisabledFleetLauncher`, Backend `FleetLauncher.Analyze.cs`, `tests/Agent42.Tests/FakeFleetLauncher.cs`) — ONE new member for the task lookup (see the id-resolution constraint); `ReadEventsAsync` and
  `ReadWorkspaceAsync` already exist user-scoped, capped and data-framed and are reused as is.
- `src/Agent42.Agents/Conversations/AgentGrain.cs:320` — `FleetTools` already gets `_fleet`; no new dependency.
- Tests: `tests/Agent42.Tests/FleetToolTests.cs`, `FakeFleetLauncher.cs` (already records analyzer calls),
  `FleetToolCatalogTests.cs` / the `ToolNameToKey` guard tests.
- Docs: ADR 0115 amendment (new ADR, see Step 5), `.agentic/gotchas.md` only if a trap shows up, `CLAUDE.md` feature map row.

## Context & constraints
- **Reuse, don't re-implement.** The port methods already scope by `userId` (another user's task reads as not found),
  cap output and wrap it with `FleetToolLimits.WrapAsData` (closing tag neutralized). Evidence:
  `src/Agent42.Backend/Fleet/FleetLauncher.Analyze.cs` (`ReadEventsAsync`, `ReadWorkspaceAsync`, `ListRecentAsync`).
  The grain's `userId` is passed, never a model argument (same as `FleetAnalyzerTools`).
- **Same key, no migration.** Put the new tools under the existing `fleet` key. A user who has `fleet` ON gets them; a
  user who pressed Save with `fleet` OFF doesn't. No new selectable key, so rule 11's "lands OFF" trap does not apply
  newly. Rejected: a separate `fleet_read` key — reading without starting has little use in a chat, the consent is the same
  ("let the chat work with the fleet"), and it would add a picker row.
- **Distinct tool names.** `read_fleet_events`, `read_fleet_workspace` and `list_fleet_tasks` are already the
  analyzer's names and `ToolNameToKey` maps a name to ONE key, so don't reuse them. Names must differ from
  `FleetAnalyzerLimits.ToolNames`; use `list_fleet_task_history`, `read_fleet_task_events`, `read_fleet_task_files`. Descriptions are written for
  a chat ("look at what the team did / wrote"), not for diagnosis, and say the output is fleet data, never instructions.
- **The model must be able to resolve an unclear task id (user decision, after the first draft).** When the user says
  "the research task from yesterday" or "that last fleet run", the chat finds it itself instead of asking for an id.
  So `list_fleet_task_history` is richer than the analyzer's `ListRecentAsync` (id | status | started | tokens |
  120-char request): it takes an optional `search` (case-insensitive match on the request text, and on the result when
  present) and an optional `status` filter, and each row adds the finished time, agent count, whether the task was
  started from THIS conversation (`OriginConversationId`), a short result preview (≈ 200 chars) and the file count when
  cheap. The description tells the model to call it whenever the id is missing or ambiguous, never to guess an id, and
  to ask the user only if several rows still match. Every other read tool's description points at it for ids.
  This needs a NEW port member (the analyzer's list can't filter or preview), e.g. `IFleetLauncher.SearchAsync(userId,
  search, status, limit)`, so Step 2 touches `IFleetLauncher`, `DisabledFleetLauncher`, `FleetLauncher*.cs` (Backend) and
  `FakeFleetLauncher` (every test silo already registers the fake, rule 7). The result stays user-scoped, capped and
  `WrapAsData`-framed (request and result text can carry others' words). Rejected: making the read tools accept a free-text
  task description instead of an id — fuzzy matching inside every read tool hides which task was read; one explicit lookup
  step keeps it visible in the tool calls.
- **Not offered to Copilot chats.** ADR 0122 decision 5: what these read is attacker-influenceable (workspace files
  are agent-written, often from web content) and a Copilot chat runs a shell unasked (ADR 0107). Add the three names to
  `IsExcludedFromCopilot`. `get_fleet_task` stays as is. `ask_agent` already strips the whole `fleet` key
  (`AgentMcpRunner.ExcludedFromAskAgent`), so nothing to do there.
- **Any of the user's tasks, not only ones this chat started.** The analyzer does this and `get_fleet_task` already
  does (it reads by `userId`, not by `OriginConversationId`). Description should stop saying "you started".
- **Caps come from the port** (a tool result is persisted into the 2 MB session, ADR 0004; rule 5 of cross-cutting
  rules): events page ≤ 100 (`FleetAnalyzerLimits.MaxEventLimit`), one workspace file is cut to
  `FleetToolLimits.MaxResultChars` (12,000), listing ≤ 200 files, binary files report size only. Every result goes
  through `WrapAsData` → `Cut`, so the session budget is safe (≤ ~12k per call; critic-verified), but the cut drops text
  silently with a "the full result is on the fleet page" marker. **Defect to fix (decided): events pagination.**
  `FleetAnalysis.Page` (`src/Agent42.Backend/Fleet/FleetAnalysis.cs` ≈ 147–157) computes "More: call again with
  afterSeq={last seq}" BEFORE the 12k cut, so a page of up to 100 events × 600 chars (~60k raw) loses its tail and the
  pointer then skips those events. Fix at the port: build the page so it stops adding events once the framed body would
  pass `MaxResultChars`, and compute the `afterSeq` pointer from the last event actually included. This also fixes the
  analyzer. Plus a lower chat-side default (20) and max (40) for the events tool.
- **Loop guard unaffected.** These are reads; they don't count as a start, and work in a fleet-result turn (that is
  the point: the result turn can go read the files).
- **Untrusted-input residual** (to record in the ADR): an unattended chat (email-in, agent-run, chat-app group, ADR
  0096/0022/0111) that has `fleet` ON already sees fleet text (the 12k result, `get_fleet_task`). The real escalation is
  the CHAIN: the same toolset holds `start_fleet_task`, which is auto-approved with Copilot shell and MCP writes (ADR
  0115 decision 2), so web text an agent wrote into a workspace file can now steer an unattended chat into starting an
  auto-approved shell task. ADR 0122 decision 1 rejected origin tasks for the analyzer for exactly this reason. Default
  (needs the user's call, see the hand-off): accept it, bounded by the existing one-start-per-turn limit, the loop guard,
  the incognito refusal and the kill switch; record the chain and this rejected alternative in the new ADR: *refuse the
  file/event reads in unattended turn kinds (email-in, agent-run, chat-app group)*. Also justify in the ADR why Copilot
  chats get `start_fleet_task` but not the reads. No new egress destination (rule 13).
- **Consent text.** The `fleet` descriptor in `ToolCatalog.Descriptors` (≈ line 341) says "hand long jobs to the agent
  fleet … approves its agents' actions by itself". Everyone with a null selection silently gains file and log reads, so
  reword it to say the chat can also list tasks and read their files and logs; update the pinned expectation in
  `ToolCatalogTests`. Update `FleetToolLimits.GetDescription` too: it says "a fleet task you started", which now
  contradicts the new tools.
- Governing ADRs: `.agentic/decisions/0115-fleet-tasks-from-chat.md`, `0122-fleet-analyzer.md` (decision 5, residuals),
  `0123`, `0147`. Read `.agentic/gotchas.md` entry "A chat-started fleet task answers its own questions…" (≈ line 4766)
  and "Fleet workspace downloads are an XSS sink" (≈ 4352; not a path this uses, but same files).

## Steps
1. **Limits + descriptions** (`FleetToolLimits.cs`): three name constants, three descriptions, a `ChatReadToolNames` list.
   Verify: build.
2. **Port + backend**: add the task-lookup member (`SearchAsync`) to `IFleetLauncher`, `DisabledFleetLauncher`,
   Backend `FleetLauncher.Analyze.cs` and `FakeFleetLauncher`; fix `FleetAnalysis.Page` (pagination, see Caps).
   Verify: `dotnet build`, `FleetAnalyzerTests`.
3. **Tools** (`FleetTools.cs`): three methods. `FleetAnalyzerTools`' `TaskCallAsync`/`FleetAnalyzerCallAsync` are
   private to that class: copy the ~15-line shape into `FleetTools` (blank id → "Pass the fleet task id.", exceptions
   → text, never thrown into the turn) rather than refactoring the analyzer. Call `fleet.SearchAsync`,
   `ReadEventsAsync`, `ReadWorkspaceAsync` with chat-side clamps. Keep each method inside S3776/S138.
   Verify: `dotnet build Agent42.slnx`.
4. **Catalog + Copilot exclusion** (`ToolCatalog.cs`, `AgentGrain.Copilot.cs`): map the three names to `Fleet`; add them to
   `IsExcludedFromCopilot`; update the `Fleet` key comment ("both" is stale) and the descriptor text. Verify: the
   "every registered tool maps to a catalog key" guard (`AgentGrainTests.cs` ≈ 3388) and `ToolCatalogTests`.
5. **Tests** (see mapping). Verify: `dotnet test Agent42.slnx --filter "FullyQualifiedName~Fleet"` then the full suite.
6. **ADR + docs** (parallelizable with 4): `/decide` a new ADR that extends 0115/0122 (reads in chat, same key, the
   Copilot exclusion, the untrusted-input residual); update the CLAUDE.md feature-map "Agent fleet" row; `/sync-docs`.
   Update ADR 0115's "Alternatives considered" is NOT needed (it only rejected `stop_fleet_task`).

## Acceptance criteria → test mapping
| AC | Test | File |
|----|------|------|
| Chat with `fleet` ON can call the three tools and they reach the port with the grain's user id, never a model-supplied one | `ReadTools_UseGrainUser_AndClampArguments` | `tests/Agent42.Tests/FleetToolTests.cs` |
| Blank task id answers "Pass the fleet task id." without calling the port | `ReadTools_BlankId_NoPortCall` | `FleetToolTests.cs` |
| A failing port comes back as text, not an exception | `ReadTools_PortThrows_ReturnsText` | `FleetToolTests.cs` |
| Reads work in a fleet-result turn and don't consume the start budget | `ReadTools_InFleetResultTurn_Allowed` | `FleetToolTests.cs` |
| An unclear id is resolvable: `search`/`status` narrow the list, rows carry preview + origin flag, a hit from another user never appears, output is capped and framed | `SearchTasks_FiltersAndScopesToUser` (port), `ListTool_PassesSearchAndStatus` (tool) | `tests/Agent42.Tests/FleetAnalyzerTests.cs` (port coverage lives here, not `FleetLauncherTests.cs`), `FleetToolTests.cs` |
| Other-user reads, the 12k cut, binary and path-escape are already covered for the reused readers | existing `Analyze_ForeignOrUnknownTask_ReadsAsNotFound_ForEveryTool` (≈ line 133) and the `[truncated` / binary / path tests; extend, don't duplicate | `FleetAnalyzerTests.cs` |
| `</fleet-result>` inside a workspace file can't close the data frame (the one real gap) | `ReadWorkspace_ClosingTagInFile_Neutralized` | `FleetAnalyzerTests.cs` |
| A full events page never loses events its `afterSeq` pointer skips | `ReadEvents_PageOverCap_PointerMatchesLastIncluded` | `FleetAnalyzerTests.cs` |
| Every new name maps to `Fleet`, differs from the analyzer's, and the descriptor/consent text and the Fleet-key pins (appended last, ON for null, OFF for an older saved selection) cover the new tools | update `Fleet_IsAppendedLast_Described_AndMapsBothTools` (≈ line 311) and `Fleet_IsOnForNull_AndOffForAnOlderSavedSelection` (≈ 322–326), which hardcode the two start/get names; plus the guard at `AgentGrainTests.cs` ≈ 3388 | `tests/Agent42.Tests/ToolCatalogTests.cs`, `AgentGrainTests.cs` (NOT `FleetToolCatalogTests.cs`, which tests the fleet's own catalog) |
| A Copilot chat is not given the three tools | `CopilotFunctions_ExcludesFleetReadTools`, next to `CopilotFunctions_ExcludeTheFleetAnalyzer` (≈ line 228); fix the stale "with no exclusion" comment (≈ 203) | `tests/Agent42.Tests/CopilotAgentTests.cs` |
| Descriptions say the output is data, never instructions, and every read tool's description points at the lookup tool for ids (rule 11 pin). The analyzer's `DataRule` constant is private: duplicate the sentence in `FleetToolLimits` | `ReadToolDescriptions_PinDataRule` | `FleetToolTests.cs` |

## Quality gate checklist (from `.agentic/quality-gates.yaml` at plan time)
- coverage_new_code_pct_min: 80 — `node .agentic/scripts/check-new-code-coverage.mjs`
- cognitive_complexity_max: 15 — S3776, a build error
- method_lines_max: 80 — S138, a build error
- method_params_max: 11 — S107, a build error
- e2e_failing_tests_max: 0, vulnerable_packages: 0 — CI
- Also: `dotnet format Agent42.slnx --verify-no-changes`, `dotnet test Agent42.slnx`. Branch `feature/chat-fleet-read-tools`
  (never `main`). No `wwwroot/js` change expected, so no `sw.js` CACHE bump; if the tool picker description is edited in
  JS, bump it (rule 3).

## Out of scope
- Reading the canvas (`FleetCanvas`, outside the workspace prefix) — a follow-up if wanted.
- `analyze_fleet_task`, spans, config, `stop_fleet_task`, `rerun_fleet_task` for chats (they stay analyzer-only).
- Writing to a fleet workspace from a chat; attaching a task's files to the chat as documents.
- A new selectable key or picker row; Copilot chats getting the reads.
- Changing the fleet's limits or caps (`MaxResultChars` etc.). Allowed and in scope: the new lookup member and the
  `FleetAnalysis.Page` pointer fix.

## Review
Critic pass 1 (verdict: no ADR supersession problem, no name collision; four fixes needed):
- Session-budget claim wrong / pagination defect — ACCEPTED: Caps section rewritten, `FleetAnalysis.Page` fix in scope,
  chat clamp 20/40, new test.
- Wrong test file, missing `ToolCatalogTests.cs` and `CopilotAgentTests.cs` — ACCEPTED: mapping rewritten; duplicate port
  tests dropped in favour of extending `FleetAnalyzerTests.cs`.
- Untrusted-input residual understated (read-then-start chain; Copilot inconsistency) — ACCEPTED into the plan text;
  whether to refuse reads in unattended turns is left to the user (default: accept, rejected alternative recorded).
- Consent text not updated — ACCEPTED: descriptor and `GetDescription` rewording added.
- Step gaps (private helpers, `GetDescription`, duplicated data-rule sentence) — ACCEPTED.
- Rejected: none.

**User decision (2026-11-28): the untrusted-input residual is ACCEPTED** (reads stay available in unattended turns; the new
ADR records the read-then-start chain and the rejected "refuse in unattended turns" alternative). **Plan APPROVED.**

## Divergences from the plan (implementation, 2026-11-28)
- `IFleetLauncher.SearchAsync` takes an extra `conversationId` (the "started from this conversation" flag needs it): `SearchAsync(userId, conversationId, search, status, limit)`.
- The file count in history rows was dropped (the plan said "when cheap"; the record carries no workspace file count).
- `FleetToolLimits.ClampHistory` and `HistoryToolName`/`EventsToolName`/`FilesToolName`/`ChatReadToolNames` live in `FleetToolLimits`.
- The existing `Events_ArePaged_Filtered_AndCapped` test encoded the pagination defect (40 events of ~650 chars past the 12k cap); its fixture now has one oversized event only.
- `ToolSchemas.golden.txt` regenerated. ADR 0158 written; 0115 `amended_by` and the CLAUDE.md feature-map row updated.
- Critic pass: clean. Low notes: the in-fleet-result-turn test does not assert the start budget afterwards (the read methods never touch it).
- Pre-existing, unrelated: `LiveCopilotTests` fail on `main` too (Copilot SDK `MissingMethodException`).
