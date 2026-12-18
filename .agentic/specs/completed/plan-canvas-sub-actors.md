# Plan: canvas sub-actors (several actors under one canvas MCP key)

planned-against: main @ 88bf114

## Overview

Today one canvas MCP key is one agent, so a Claude session with subagents (or several terminals sharing a key) shows as ONE
avatar in `/office/` and one author badge on `/canvas/`. Add an optional, display-only **actor** label under a key: each actor
gets its own office avatar (a child of the key's agent) and a badge suffix on its widgets, appears on first write, and
disappears when idle or retired. Creating keys/agents stays owner-only; an actor is **never** a trust principal.
Why now: the office and canvas just shipped (ADR 0166/0173), and agent teams (subagents, multi-terminal) are the main use.

## Interview decisions (user, 2026-12-18)

- **Input:** an optional per-call `actor` argument on the tools whose writes stamp or report an actor (`canvas_add_widget`,
  `canvas_update_widget`, `canvas_append_widget`; set-tags, set-expiry, remove and create change nothing observable per actor, so they take none), plus an optional `X-Canvas-Actor` request header as the
  default for a whole connection (separate terminals). Per-call wins over the header. Read tools (`canvas_list`, `canvas_get`,
  `canvas_get_answer`) take none.
- **Over the cap (8 actor avatars per key):** the write succeeds and the label is still stored on the widget; the extra actor just
  gets no avatar until a slot frees (another actor is purged after `ActorIdleFor` of silence, or retired). Nothing is refused for this reason.
  (Planning refinement: a slot is an avatar not yet purged, so an idle actor holds its slot up to 10 minutes.)
- **Header** `X-Canvas-Actor` is a decision to record in the ADR 0166 amendment (the key stays the only credential; the header is a label).
- Refinement made while planning (NOT what the chat sketch said): the actor is a **separate field**, not folded into the author id
  (`<key-agent>/<actor>`), because `CanvasService` limits an Agent author to widgets whose `AuthorId` equals the key's agent id
  (`MayAccessAsync` looks the agent up by `author.Id`; Agent-kind widget ownership compares ids). A composite id would break both.

## Affected areas (verified in the tree at 88bf114)

- `src/Agent42.Agents/Canvas/CanvasAuthor.cs`: add trailing `[property: Id(3)] string? Actor = null` to the record struct.
- `src/Agent42.Agents/Canvas/CanvasGrainModels.cs`: `CanvasWidgetRecord` trailing `[Id(26)] string Actor = ""` (the CREATOR's actor, stamped once at
  creation like `AuthorName`; ids 0-25 are taken, 26 is next); `CanvasWidgetUpdate` (~lines 290-300) and the restamp block in
  `src/Agent42.Agents/Canvas/CanvasGrain.cs` (~143-146, which copies the author only for the owner restore): the restore must CLEAR `Actor`
  (the owner becomes the author, gotcha ~5403), so `CanvasService.History.cs` (~108) passes an empty actor.
- `src/Agent42.Backend/Canvas/CanvasEvent.cs` + the `toEvent` call sites in `CanvasService.*.cs`: a trailing `WriterActor` (NOT persisted) so the
  office knows WHO wrote this change; `CommitAsync` stays the only report point.
- `tools/Agent42.DevHost/OfficeDemoSource.cs` (add two demo actors under the plotter), `OfficeSignal` XML docs (new id shape, `Parent`).
- `src/Agent42.Agents/Canvas/CanvasToolDescriptions.cs` (+ `CanvasToolLimits.cs` or a new `CanvasActors.cs` beside it): the new
  tool name/description constants, the `actor` argument description, the normaliser and limits.
- `src/Agent42.Backend/Canvas/CanvasMcpTools.cs`, `CanvasMcpKeyGate.cs` (`CanvasMcpCaller.Author` takes the actor; the gate reads the
  header), `src/Agent42.Backend/Mcp/McpSurfaceScope.cs` (the `CanvasTools` name set).
- `src/Agent42.Backend/Canvas/CanvasService.Office.cs` (`ReportOffice`), `src/Agent42.Backend/Office/{OfficeSignal,OfficePresenceHub,OfficeRoster}.cs`.
- `src/Agent42.Backend/Canvas/AgentApi.Canvas.cs` (widget response record gets a trailing `Actor`), `src/Agent42.Backend/wwwroot/canvas/canvas.js`
  (badge, lines ~879-888), `src/Agent42.Backend/wwwroot/office/office.js` (it special-cases `avatarKind` "stored"/"canvas" at ~228, 244, 290),
  `office-scene.js` (parent grouping, only if needed).
- Docs: `src/Agent42.Backend/Canvas/canvas-agent-guide.md` (Connect + Tools tables), ADR 0166 and 0173 amendments, one gotchas entry.
- Tests: `CanvasMcpServerTests`, `CanvasServiceTests`, `OfficePresenceHubTests`, `OfficeApiTests`, `OfficePageAssetsTests`, `CanvasApiTests`,
  `CanvasAgentGuideTests`, `GrainStorageSerializerTests` (all under `tests/Agent42.Tests/`).

## Context & constraints (what the executor cannot cheaply re-derive)

1. **S107 trap (build error).** `CanvasMcpTools.AddWidgetAsync` and `UpdateWidgetAsync` have exactly 11 parameters (`method_params_max: 11`),
   so one more `actor` parameter fails `dotnet build`. Do NOT add a pragma/suppression (CLAUDE.md rule 9, "don't game the metric") and do
   NOT change the existing argument contract (x/y/w/h stay separate). Planned fix: make `CanvasMcpTools` instance methods with a
   constructor-injected `IHttpContextAccessor` (drops the `http` parameter from every method). Step 1 is a spike to prove the SDK activates
   it and the gotcha holds: "a service-typed parameter on an MCP tool is read as a tool argument when the host lacks that service"
   (`.agentic/gotchas.md`, the McpSurfaceScope entry, evidence `CanvasMcpServerTests`); `IHttpContextAccessor` is the one service every
   host that maps the surface has, `CanvasService` is not, so it must stay lazily resolved from `context.RequestServices`. If the spike
   fails, STOP and report to the user: the fallback is header-only for those two tools, which is a contract decision, not the executor's.
2. **The author id stays the key's agent id.** Rate limit (`limiter.TryAcquire(author.Id)`), the per-user budget, `MayAccessAsync`, widget
   ownership, `canvas_get_answer` author-only and the question answer binding all key off `author.Id`; none may read the actor. All actors
   of a key share the key's 60 writes/minute and the user's hourly budget. Any actor of a key may change any widget of that key (same
   principal); say so in the guide.
3. **Label rules.** Normalise in one place: trim, collapse inner whitespace, 1-24 chars, letters/digits/space/`-_.` only, no control
   characters; compare and key avatars case-insensitively (avatar id uses the lower-cased form). Invalid label -> in-band `IsError` refusal
   (like tags), never a silent drop. Empty/omitted -> no actor (current behaviour, byte for byte).
4. **No content in presence (ADR 0173, ADR 0013).** The actor label is agent-supplied text, so it is the same class as widget content:
   the office signal's `Name` is `"{key agent name} / {actor}"` and is allowed ONLY because it is a short, charset-limited, owner-visible
   label the agent chose as an identity (like the agent name); the `Label` caption stays the widget KIND. Record this explicitly in the ADR 0173
   amendment as a decision, and add a canary for `CanvasService.ReportOffice` (the existing `OfficeSignalMapperTests` cover only the chat and fleet mappers).
5. **Office lifecycle is derived and in-process (rule 12).** Actor avatars are hub-only like fleet/background avatars: they are not in the
   canvas agent registry, so `OfficeRoster.BuildAsync` drops any `canvas`-kind signal the registry lacks; use a NEW kind
   `OfficeAvatarKinds.CanvasActor = "canvas-actor"` and keep it only while its parent (`canvas:{agentId}`) is still rostered
   (deleting the key's agent removes its actors). `OfficeRoster` currently ADDS any hub signal whose kind is not Stored/Canvas (line ~62), so the
   parent check, and dropping a null `Parent`, are mandatory. `OfficeSignal` gets one trailing `string? Parent = null` (default null, no content).
6. **Hub rules** (`OfficePresenceHub`): (a) cap `MaxActorsPerAgent = 8` in `OfficeHubOptions`, counted per `Parent` over entries not yet purged; a NEW
   actor over the cap is dropped from presence (existing actors keep updating); a `CanvasActor` signal with a null `Parent` is dropped; (b) `Purge` removes a `CanvasActor` entry idle longer than `ActorIdleFor`
   (default 10 min, `OfficeHubOptions`), except while `Waiting` (an open question; the existing question timer returns it to `Idle`, then the
   idle clock runs); (c) `State == Done` for a CanvasActor is purged after `DoneFor` (the 15 s fade), which is how retire works, reusing the fleet shape.
   **`Purge` never fans a signal** (it runs lazily on Report/Snapshot), so a connected page would keep an idle actor forever. Therefore the CLIENT
   also drops a `canvas-actor` avatar after `ACTOR_IDLE_MS` (11 min, a minute past the server's `ActorIdleFor`) without a signal, using the `heard[id]`
   map the stale watchdog in `office.js` already keeps, and a `Done` signal fades it as it does for fleet. The server purge still governs snapshots and the cap.
7. **Which avatar a report targets (critic finding, wrong in draft 1).** The author, and so `widget.Actor`, is stamped ONLY at creation; an
   update never restamps it. So: `Working` signals (added/updated/appended) target the WRITER's actor from `CanvasEvent.WriterActor`; question
   `Waiting`, `WidgetAnswered` and expiry always target the widget's stored creator actor (`widget.Actor`), because that actor opened the question and
   the timer closure captured it. A writer with no actor targets the parent avatar. The owner restore clears `Actor` (see Affected areas).
8. **Persisted field** follows cross-cutting rule 2: trailing `[Id(n)]` with a default, no migration, prove it on the Cosmos JSON path in
   `GrainStorageSerializerTests`, never a collection expression into `IReadOnlyList` grain state.
9. **Not changed on purpose:** the public share snapshot allowlist (`AgentApi.IsShown`, author NAME and kind only; the actor is
   agent-supplied text and stays off public links unless a later ADR adds it), revision snapshots (`CanvasRevisionRecord`), the key
   directory, `Access:Owners`, Bicep, `excludedPaths` (the route is unchanged), `sw.js` (nothing under `wwwroot/js/` changes; `/canvas/` and
   `/office/` are outside SHELL, ADR 0041/0173).
10. Governing docs: `.agentic/decisions/0166-canvas-boards-written-by-external-agents-over-mcp.md`, `0173-virtual-office-live-view.md`,
    gotchas entries "The virtual office: producers report through an optional `IOfficeActivity`..." and "`wwwroot/office/` is invisible to
    `GetAppScriptAsync`..." and the canvas ones (author/ownership, McpSurfaceScope).

## Steps

1. **Spike: instance-style `CanvasMcpTools` (blocks step 5).** Use the `spike-dotnet` skill or a throwaway test: convert one tool to an
   instance method with ctor `IHttpContextAccessor`, confirm it lists with the same schema (no new argument leaks) and runs in
   `CanvasMcpFixture`, and that a host without `CanvasService` still lists it correctly. Verify: `dotnet test --filter CanvasMcpServerTests`.
2. **Model + normaliser** (parallelizable with 3): `CanvasAuthor.Actor`, `CanvasWidgetRecord.Actor` (`[Id(26)]`), `CanvasActors.Normalize`
   (limits as constants, one place), `SetAuthor`/`Author` carry it; the widget factory stamps it at creation only; an update by another actor leaves the
   stored (creator's) actor alone, exactly as `AuthorName` behaves; `CanvasEvent.WriterActor`, the `toEvent` sites and the owner restore (clears it). Verify: new tests in
   `CanvasServiceTests` (stamped on add, NOT restamped on update by another actor, refused label), `CanvasHistoryTests` (restore clears it) and
   `GrainStorageSerializerTests` (old JSON without the field reads as empty; round-trip on the Cosmos JSON path).
3. **Office model + hub** (parallelizable with 2): `OfficeAvatarKinds.CanvasActor`, `OfficeIds.CanvasActor(agentId, actor)`,
   `OfficeSignal.Parent`, hub options `MaxActorsPerAgent`/`ActorIdleFor`, cap + purge rules, roster rule (drop when parent gone). Verify:
   `OfficePresenceHubTests` (cap, idle purge with a fake `TimeProvider`, waiting exempt, done fades) and `OfficeApiTests` (snapshot contains
   an actor under a live parent, not under a deleted one).
4. **Report path:** `ReportOffice` routes `Working` to the writer's actor avatar (`CanvasEvent.WriterActor`) and `Waiting`/answer/expiry to the
   creator's (`widget.Actor`), the parent when the respective actor is empty. (Only Added/Updated/Answered events report today; confirm which event
   `canvas_append_widget` publishes and that it reports, else drop `actor` from append.) Verify: `CanvasServiceTests` with a recording `IOfficeActivity` (actor write -> `canvas-actor` signal with `Parent`; no actor ->
   unchanged signal; question open/answer/expiry return the actor, not the parent, to idle).
5. **MCP surface** (after 1): instance-style tools; `actor` argument on add/update/append only (description constant
   shared, rule 11); gate reads `X-Canvas-Actor` into `CanvasMcpCaller` (per-call argument wins, both normalised, invalid -> in-band refusal);
   new tool `canvas_retire_actor(actor)` (name set in `McpSurfaceScope`, constant + description in `CanvasToolDescriptions`) that reports
   `Done` for that actor's avatar and nothing else (does not touch widgets; not a canvas write, so it does not use the write limiter or the hourly
   budget; it only reports to the hub, which is bounded by its own caps). Verify: `CanvasMcpServerTests` (tool list incl. the new one, the
   schema of add/update/append gains exactly `actor` and the other tools' schemas do not change, header default, per-call override, invalid label
   refused, retire of an unknown actor is a no-op success; the pinned list `CanvasToolNames` at the top of the file gains the new tool). Separately,
   `dotnet build` proves the S107 limit holds.
6. **Owner UI:** `CanvasWidgetResponse` gains trailing `Actor` (null when empty); `canvas.js` badge shows `Name / actor` and dedupes on both;
   `office.js` treats `canvas-actor` like `canvas` where it special-cases kinds (lines ~228, 244, 290: stale watchdog, idle wander, small talk), adds the
   11-minute removal (context 6) and `office-scene.js`
   places it near its parent if it already has a grouping seam (else a plain desk, no new scene feature). Verify: `CanvasApiTests`,
   `OfficePageAssetsTests` (no colour literals, no `innerHTML`, same-origin links still hold); manual DevHost check with the new demo actors: add an actor, wait out or force the idle drop, retire it (client behaviour has no C# test; if
   a Playwright smoke already covers `/office/`, extend it, otherwise record the manual result in the plan's Progress).
7. **Docs, same MR:** `canvas-agent-guide.md` (Connect: header; Tools: `actor` and `canvas_retire_actor`; one paragraph: an actor is a label,
   not a permission), `CanvasAgentGuideTests` stays green; ADR 0166 and 0173 amendments (use `/decide`); one `/gotcha` entry (S107 + instance
   tools, actor never a principal); update CLAUDE.md rule 12/feature-map rows only if the diff invalidates them (`/sync-docs`).
8. **Verify the whole:** `dotnet build Agent42.slnx`, `dotnet test Agent42.slnx`, `dotnet format Agent42.slnx --verify-no-changes`,
   `node .agentic/scripts/code-shape.mjs` (report only), new-code coverage script.

## Acceptance criteria -> test mapping

| AC | Test | File |
|----|------|------|
| A write with `actor` stores the normalised label; without it nothing changes | `AddWidget_StampsActor`, `AddWidget_NoActor_IsUnchanged` | `CanvasServiceTests.cs` |
| An invalid label (charset, length, control chars) is refused in band and writes nothing | `Actor_Invalid_IsRefused` | `CanvasMcpServerTests.cs` |
| `X-Canvas-Actor` is the default; the per-call argument wins | `Actor_HeaderDefault_PerCallWins` | `CanvasMcpServerTests.cs` |
| The actor never changes access: another key cannot touch the widget, any actor of the same key can; `canvas_get_answer` and answer binding use the key | `Actor_IsNotAPrincipal_*` | `CanvasServiceTests.cs`, `CanvasMcpServerTests.cs` |
| Rate limit and hourly budget are shared by all actors of a key | `Actors_ShareTheKeysWriteBudget` | `CanvasServiceTests.cs` |
| An actor write reports a `canvas-actor` avatar with `Parent`; label is the widget kind | `ReportOffice_Actor_*` | `CanvasServiceTests.cs` |
| Question open/answer/expiry act on the actor's avatar | `Question_Actor_*` | `CanvasServiceTests.cs` |
| 9th active actor of a key gets no avatar, its write succeeds | `Hub_CapsActorsPerParent`, `Actor_OverCap_WriteStillSucceeds` | `OfficePresenceHubTests.cs`, `CanvasServiceTests.cs` |
| Idle actors vanish after `ActorIdleFor`; a waiting one stays | `Hub_PurgesIdleActors`, `Hub_KeepsWaitingActor` | `OfficePresenceHubTests.cs` |
| `canvas_retire_actor` fades the avatar and touches no widget | `RetireActor_*` | `CanvasMcpServerTests.cs`, `OfficePresenceHubTests.cs` |
| Snapshot drops actors whose key agent was deleted | `Snapshot_DropsActorsOfDeletedAgent` | `OfficeApiTests.cs` |
| Old stored widgets (no field) still deserialize; round-trip on the Cosmos JSON path | `Actor_Field_*` | `GrainStorageSerializerTests.cs` |
| Tool list / schemas: only `actor` added to the six write tools, one new tool, surface scope updated | `ToolList_*` | `CanvasMcpServerTests.cs` |
| Office signals from `ReportOffice` carry no content (label = kind, name = agent / actor only; canary in widget title and content) | `ReportOffice_Actor_NoContent` | `CanvasServiceTests.cs` |
| A writer's actor (not the creator's) lights its own avatar; question answer/expiry return the creator's | `Writer_Actor_LightsOwnAvatar`, `Question_Reopened_ByOtherActor_*` | `CanvasServiceTests.cs` |
| Owner restore clears the stored actor | `Restore_ClearsActor` | `CanvasHistoryTests.cs` |
| An actor with a null `Parent` or an unrostered parent never appears | `Snapshot_DropsActorWithoutParent` | `OfficeApiTests.cs` |
| Owner page badge and office page keep their asset guards | existing + `Actor_Badge` | `OfficePageAssetsTests.cs`, `CanvasApiTests.cs` |
| Guide documents header, argument, retire and the non-principal rule | `Guide_Mentions_Actor` | `CanvasAgentGuideTests.cs` |

## Quality gate checklist (from `.agentic/quality-gates.yaml` at plan time)

- [ ] `coverage_new_code_pct_min`: 80 (`node .agentic/scripts/check-new-code-coverage.mjs`)
- [ ] `cognitive_complexity_max`: 15 (S3776, build error)
- [ ] `method_lines_max`: 80 (S138, build error)
- [ ] `method_params_max`: 11 (S107, build error; the reason step 1 exists)
- [ ] `e2e_failing_tests_max`: 0 (Playwright smoke layers, CI)
- [ ] `vulnerable_packages`: 0 (no package added)
- [ ] `dotnet format Agent42.slnx --verify-no-changes`, `dotnet build`, `dotnet test` clean

## Out of scope

- Actors on the public share link, in revision history, or in `Access:Owners`/usage (no per-actor accounting).
- Letting a connection create keys, agents, canvases' access grants or new users (stays owner-only, ADR 0166).
- Persisting actors or office state across restarts (derived, rule 12); persisting a roster of actors in the registry.
- Chat/fleet/stored-agent avatars, a 3D office, Android measurement, and any `wwwroot/js/` change (no `sw.js` CACHE bump needed).
- Per-actor rate limits or quotas.

## Review

Critic pass 1 (2026-12-18): 2 HIGH, 4 MEDIUM, 1 LOW group. All accepted and folded into the plan above:
- HIGH 1 (author stamped only at creation, so `widget.Actor` is the creator's): added `CanvasEvent.WriterActor`, the two-target rule (context 7), `CanvasWidgetUpdate`/`CanvasGrain` restamp and restore-clears-actor.
- HIGH 2 (`Purge` fans no signal): added the client-side 11-minute removal plus the `Done` fade; hub purge stays for snapshots and the cap.
- MEDIUM 3 (cap vs idle slot): reworded to "an avatar not yet purged"; surfaced to the user as a wording change to the interview decision.
- MEDIUM 4 (question owner): question states always target the creator's avatar.
- MEDIUM 5 (tool list): `actor` only on add/update/append; retire is not a write-limiter call.
- MEDIUM 6 / LOW 7: added affected areas (`CanvasToolNames` pin, DevHost demo, `OfficeSignal` docs, null `Parent`), a `CanvasService` canary, and made the build clause a `dotnet build` step.
- Not changed: the instance-style tool approach (critic found it plausible; step 1 still spikes it). After the change add/update sit at exactly 11 parameters, zero headroom while the gate ratchets down; accepted cost.
Rejected: none.

## Divergences from the plan (execute-plan, 2026-12-18)

- Step 1 spike passed first time: `CanvasMcpTools` is an instance type with a primary-constructor `IHttpContextAccessor`; tool schemas are unchanged, add/update sit at exactly 11 parameters.
- No `CanvasWidgetUpdate.Actor` field: the owner restore always clears the stored actor in the grain's existing restamp block (`CanvasGrain`), so no new update field was needed.
- Tests for the service, office-report and cap behaviour live in a new `tests/Agent42.Tests/CanvasActorTests.cs` (plus `CanvasMcpServerTests`, `CanvasHistoryTests`, `OfficePresenceHubTests`, `OfficeApiTests`, `OfficePageAssetsTests`, `CanvasApiTests`, `GrainStorageSerializerTests`), not in `CanvasServiceTests.cs`. `CanvasMcpFixture` now registers a presence hub.
- The hub also drops a retire (`done`) for an actor it is not showing (`ActorRefused`), so `canvas_retire_actor` for an unknown label is a no-op.
- The control-character rule (refuse, never fold tab/newline into a space) was added to `CanvasActors.Normalize` after a failing test.
- `docs/features/canvas.md` and `docs/features/virtual-office.md` were updated (critic finding); an extra test pins that any actor of the asking key can read an answer and another key cannot.
- Not done: the manual DevHost check of the page (idle drop, retire fade) has only source-text guards and the demo feed; no Playwright smoke covers `/office/` actors. The hourly per-user budget sharing is by construction (same `author.Id`), tested only for the per-minute limiter.
- Full suite: 5 failures outside this diff (3 `LiveCopilotTests`: `MissingMethodException` in the Copilot SDK on this machine, opt-in tests that skip on a clean `main` worktree; 2 flakes that passed on rerun: `ChromeExtensionBridgeTests.ExtensionCore_HeartbeatKeepsTheSocketOpen`, `OtelConfigurationTests.WithAppInsights_GrpcEnvEndpoint_ReachesTheCollectorWithHeaders`).
