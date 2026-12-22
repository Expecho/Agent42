planned-against: main @ d63836a

# Plan: chat can read a fleet task's shared canvas (`read_fleet_task_canvas`)

## Overview
A chat with the `fleet` key ON can list a task's workspace files (`read_fleet_task_files`, ADR 0158) but not the task's
shared canvas (ADR 0102), because the canvas is stored OUTSIDE the workspace prefix (gotchas: "The fleet canvas lives
OUTSIDE the workspace prefix"). Reports, diagrams and pages the team shows the user live are therefore invisible to the
chat. Add one read-only tool, `read_fleet_task_canvas`, shaped exactly like the files tool.

## Affected areas (verified against the tree)
- `src/Agent42.Agents/Fleet/FleetToolLimits.cs` — tool name const, description, `ChatReadToolNames`.
- `src/Agent42.Agents/Fleet/FleetTools.cs` — `Functions()` entry + method next to `ReadFleetTaskFilesAsync`.
- `src/Agent42.Agents/Fleet/IFleetLauncher.cs` — new port method; `DisabledFleetLauncher` (same file) implements it.
- `src/Agent42.Backend/Fleet/FleetLauncher.Analyze.cs` — implementation beside `ReadWorkspaceAsync` (line ~91).
- `src/Agent42.Agents/Tools/ToolCatalog.cs` — map the new name to `Fleet` (near line 292); update the `Fleet` doc comment ("three read tools" -> four).
- `src/Agent42.Agents/Copilot/AgentGrain.Copilot.cs` — NO change expected: `IsExcludedFromCopilot` already uses `ChatReadToolNames.Contains`. Verify by test only.
- `tests/Agent42.Tests/FakeFleetLauncher.cs` — implement the new method (every test silo registers it, rule 7).
- `tests/Agent42.Tests/ToolSchemas.golden.txt` — regenerate (a tool was added; `get_fleet_task` description may change if the consent text is touched).
- `src/Agent42.Agents/Tools/ToolCatalog.cs:375` — the `fleet` descriptor's consent text ("read their files and logs"); change it to "read their files, canvas pages and logs" (ADR 0158 decision 7 precedent). Pinned by `tests/Agent42.Tests/ToolCatalogTests.cs:313-315` (asserts `"read their files and logs"`; update the comment and assertion in the same step). No `wwwroot/` file carries this text, so NO `sw.js` `CACHE` bump.
- `.agentic/decisions/0158-chat-fleet-read-tools.md` — amendment: add decision 8, and follow the amendment convention in `/decide` for the frontmatter (`amended_by` is `[]` today).

## Context & constraints
- **Where the data is:** `IFleetStore.GetCanvasManifestAsync(userId, workspaceId)` returns `FleetCanvasManifest` (pages: Name, Kind,
  Title, Language, Versions, `LatestVersion`); `GetCanvasVersionAsync(userId, workspaceId, name, version)` returns bytes or null.
  Evidence: `src/Agent42.Agents/Fleet/IFleetStore.cs:41-54`, `FleetCanvasManifest.cs`. The live `FleetCanvas` class needs a
  running task's in-memory state and an event sink, so do NOT construct it; read the store directly (a finished task has no
  `FleetCanvas`). The workspace id comes from `FleetTaskRecord.WorkspaceId`, as `ReadWorkspaceAsync` does.
- **Mirror `ReadWorkspaceAsync` exactly:** ownership via `fleet.GetAsync(userId, taskId)` -> `FleetAnalyzerLimits.NotFound(taskId)`;
  no `page` argument = a listing (`name (kind, "title", version N)` per page, capped like `MaxFileListing`, wrapped with
  `FleetToolLimits.WrapAsData`, so a hostile title or name is neutralized too); with `page` = latest version content via
  `WrapAsData` (cut to `MaxResultChars`, note comes from `FleetToolLimits.Cut`; `FleetCanvas.Read` itself does not truncate).
  **The argument is called `page`** (clearer for a chat than the in-task `canvas_read`'s `name`); it goes into the schema golden.
- **Order (ADR 0102 decision 8):** validate the name with `FleetCanvasPage.IsValidName` (return text, never let the store throw),
  resolve it against the manifest, and only then read the blob. Unknown page = text naming the valid pages, as `FleetCanvas.UnknownPage` does.
- **Manifest/blob can disagree:** the commit writes the blob first, the manifest second, and a prune or crash can leave a listed
  version with no blob (`GetCanvasVersionAsync` returns null). A page with `LatestVersion == 0` (empty `Versions`) or a null blob
  reads as text ("page X is listed but has no stored content"), never an exception or an empty frame.
- **The canvas is the task's WORKSPACE canvas:** a Recover task shares the old task's workspace and canvas
  (`docs/features/agent-fleet.md:41`), so a task's canvas can hold pages a later recovered task wrote. The description and the ADR
  must say "the task's workspace canvas, shared with its follow-ups and recoveries", not a per-task snapshot.
- **Page content is untrusted:** html/markdown pages are agent-written, often from web content. The data frame is mandatory
  (rule: ADR 0158 decision 6 / residual). An html page is returned as SOURCE TEXT in the frame, never rendered.
- **Scope:** latest version only, no version argument (YAGNI; older versions stay readable in the fleet UI). Say so in "Out of scope".
- **Single catalog key:** a tool name maps to ONE key; it joins `Fleet`, so no picker row and no ON-by-default concern: it follows
  `fleet` (rule 11). No new key => the "lands OFF after Save" trap does not newly apply beyond what `fleet` already is.
- **Copilot chats:** excluded through `ChatReadToolNames` membership (ADR 0158 decision 6), same reason (agent-written text +
  unasked shell). `ask_agent` already strips the whole `fleet` key.
- **No new egress** (rule 13): reads our own Blob via the store.
- **Governing docs:** ADR 0158 (extend), ADR 0102 (canvas storage), ADR 0122 (analyzer family), gotchas entry on canvas location.
  Exemplar for shape: `FleetLauncher.Analyze.cs` `ReadWorkspaceAsync` + `FleetTools.ReadFleetTaskFilesAsync`.
- **Decisions made with the user:** build it (yes, 2026-12-22); tool shaped like the files tool (their go-ahead on that proposal).
- **Worktree/branch:** `feature/chat-fleet-canvas-read` off `main`. Note `.claude/worktrees/blog-mailing-the-agent` holds a stale
  copy of these files; ignore it, do not edit it.

## Steps
1. **Constants + description** (`FleetToolLimits.cs`): add `CanvasToolName = "read_fleet_task_canvas"`, `CanvasDescription`
   (what it is, the task's workspace canvas shared with its follow-ups and recoveries: the pages the team put on the task's shared canvas, the thing the user watched live; list when `page` empty, one
   page's latest source when given; points at `HistoryToolName`; ends with `ReadDataRule`), append to `ChatReadToolNames`.
   Verify: `dotnet build Agent42.slnx`.
2. **Port**: `IFleetLauncher.ReadCanvasAsync(string userId, string taskId, string? page, CancellationToken ct = default)`;
   `DisabledFleetLauncher` returns `Unavailable` (same as the sibling reads); `FakeFleetLauncher` gets a canned/inspectable impl.
   Verify: build.
3. **Implementation** (`FleetLauncher.Analyze.cs`): per the constraints. Keep the method under S138/S3776 limits (split a helper
   for the listing if needed). Verify: Step 5 tests.
4. **Tool wiring** (`FleetTools.cs`): `ReadFleetTaskCanvasAsync(taskId, page?)` through `FleetTaskReadAsync` (blank id handling +
   never-brick-the-turn catch come free); register in `Functions()`; map in `ToolCatalog.cs`; fix the `Fleet` doc comment.
   Verify: `ToolCatalogTests` (line ~314 and ~378 loops over `ChatReadToolNames` pick it up).
5. **Tests** (write alongside, see mapping): launcher tests in `FleetAnalyzerTests.cs` (it already builds a store + tasks, see its
   workspace tests around line 241), tool tests in `FleetToolTests.cs`, Copilot exclusion in `CopilotAgentTests.cs` (the existing
   `Assert.All(ChatReadToolNames ...)` at line 278 covers it once the name is in the list; confirm, don't duplicate).
6. **Golden + docs**: regenerate `ToolSchemas.golden.txt` (find the regen switch in the test that owns it; never hand-edit);
   ADR 0158 amendment (decision 8: `read_fleet_task_canvas`, why the canvas is separate from the workspace, latest-version only,
   data-framed source text, Copilot excluded, consequences: fake + disabled launcher implement it); update the descriptor/consent
   text if it enumerates "files and logs" (+ `sw.js` `CACHE` bump only if a `wwwroot/js/` file changes); `/sync-docs`.
7. **Gate**: `dotnet test Agent42.slnx` then `dotnet format Agent42.slnx --verify-no-changes`; `node .agentic/scripts/code-shape.mjs`
   as a report.

Steps 1-4 are sequential (each compiles against the last); tests (5) can be drafted in parallel with 3 but share files, so run sequentially.

## Acceptance criteria -> tests
| AC | Test | File |
|----|------|------|
| Listing returns each page with kind, title, latest version, inside the data frame | `ReadCanvas_ListsPages` | `FleetAnalyzerTests.cs` |
| Named page returns latest version content, framed; long content is truncated with `FleetToolLimits.Cut`'s fleet-page note | `ReadCanvas_ReadsLatest_AndTruncates` | `FleetAnalyzerTests.cs` |
| A page listed in the manifest whose blob is missing, or with no versions, reads as text, not an exception | `ReadCanvas_ListedButNoContent` | `FleetAnalyzerTests.cs` |
| Empty/missing canvas reads as "no pages", not an error | `ReadCanvas_NoPages` | `FleetAnalyzerTests.cs` |
| Another user's / unknown task id reads as not found | `ReadCanvas_OtherUsersTask_NotFound` | `FleetAnalyzerTests.cs` |
| Invalid page name (`../x`, uppercase, trailing newline) is refused as text without a store call; unknown page lists valid names | `ReadCanvas_InvalidOrUnknownPage` | `FleetAnalyzerTests.cs` |
| A page body, title or name containing `</fleet-result>` cannot break the frame | `ReadCanvas_NeutralizesCloseTag` | `FleetAnalyzerTests.cs` |
| The `fleet` consent text mentions canvas pages | update the assertion at line 315 | `ToolCatalogTests.cs` |
| Chat tool is exposed with the `fleet` key, blank id answers "Pass the fleet task id.", failure becomes `"<tool> failed: ..."` text | `CanvasTool_*` | `FleetToolTests.cs` |
| Description points at `list_fleet_task_history` and carries the data rule | extend the existing description test (line ~283) | `FleetToolTests.cs` |
| Name maps to `Fleet`, no collision with analyzer names, absent from a Copilot chat | existing `ChatReadToolNames` loops | `ToolCatalogTests.cs`, `CopilotAgentTests.cs`, `FleetToolTests.cs:287` |
| Disabled launcher returns `Unavailable` | extend `FleetAnalyzerToolTests.cs:246` | `FleetAnalyzerToolTests.cs` |
| Schema golden updated | `ToolSchemas` golden test | `ToolSchemas.golden.txt` |

## Quality gate checklist (from `.agentic/quality-gates.yaml`, read at plan time)
- coverage_new_code_pct_min: 80 (`node .agentic/scripts/check-new-code-coverage.mjs`)
- cognitive_complexity_max: 15 (S3776, build error)
- method_lines_max: 80 (S138, build error)
- method_params_max: 11 (S107, build error)
- e2e_failing_tests_max: 0 (CI job; no UI change expected)
- vulnerable_packages: 0 (no package added)
Report actual values from the tools only; mark SKIPPED if a tool did not run.

## Out of scope
- Older canvas versions, writing/editing a canvas from a chat, rendering html pages in the chat.
- A bulk "attach the whole run" reference (workspace + canvas auto-loaded into context).
- Reading the canvas from the analyzer family (`FleetAnalyzerLimits`): a separate decision (ADR 0122).
- Copilot chats; the fleet share link; any change to canvas storage.

## Review
Critic verdict: no blocking findings; five items, all accepted and applied above.
1. Consent text location wrong (it is `ToolCatalog.cs:375`, pinned by `ToolCatalogTests.cs:315`, no `wwwroot`, no `sw.js` bump) — fixed in Affected areas.
2. Manifest/blob disagreement and `LatestVersion == 0` unhandled — added to Context, plus AC and test `ReadCanvas_ListedButNoContent`; ADR 0102 decision 8 order cited.
3. `name` vs `page` inconsistency — settled on `page`, stated in Context.
4. Shared canvas across recoveries — added to Context; the description and ADR must say so.
5. Test gaps (`Cut` note, hostile title/name, ADR frontmatter convention) — AC rows and Affected areas updated.
Rejected: none.

## Divergences from the plan (as built)
- The `page` argument is validated **untrimmed** (only a blank one is a listing): `IsValidName` is strict on purpose, and the AC
  names a trailing newline as refused. The files tool trims its `path`; this one does not.
- No `FleetCanvas` helper reuse: the unknown-page text is rebuilt in `FleetLauncher.Analyze.cs` because `FleetCanvas.UnknownPage` is
  private to the live-canvas class and needs its state.
- Step 6 added a `ListCanvasPages` helper (listing split out, S3776/S138 headroom). The ADR change is an in-place
  `## Amendment` section on 0158 plus `0102` in `extends` (the repo's amendment shape for same-ADR growth; `amended_by` stays `[]`).
- No new gotcha: the canvas-location gotcha already states the constraint this tool works around.
- Gate run: 3 `LiveCopilotTests` fail with a `MissingMethodException` in the Copilot SDK (package/runtime mismatch in this
  environment, untouched by this change); `OtelConfigurationTests.WithAppInsights_GrpcEnvEndpoint_...` is the known flake and
  passed on rerun.
