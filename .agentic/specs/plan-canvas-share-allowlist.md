# Plan — Canvas share view: flip the kind filter to default-deny

planned-against: main @ 60b6632
Series: `.agentic/specs/canvas-widgets-roadmap.md` (prerequisite, **recommended first**, ~1 hour). Dependencies: none. Touches only
`AgentApi.CanvasSharing.cs` and tests, so it conflicts with nothing except the one-line arms the kind plans would otherwise add.

## Overview

Public share links show a canvas to people who are not the owner. `IsShownToViewer` decides which widget kinds appear there, and
today it is **default-allow**: a known kind not named in the switch is shown (`_ => true`). Every new widget kind we are about to add
(metric, checklist, log, code, map, question) would be visible on a public link the moment its enum member exists, before anyone has
decided whether it should be. This plan makes the filter **default-deny** and adds a test that fails until each kind has an
explicit decision, so a future kind cannot leak by omission.

## Decisions

- **S1** Explicit allow-set: the seven inert kinds (markdown, text, status, url, table, chart, diagram) are shown; html and image
  stay behind `includeHtmlAndImages` (D7 of plan 1); **every other enum member returns false** until its plan adds an arm. No
  behaviour change for the nine existing kinds. **At execution** the allow-set is "the explicit arms that exist on `main` plus these
  seven": if a kind plan merged first and added its own arm, keep that arm (the plans are order-independent).
- **S1b Make the decision a function over the enum** so it can be tested: `internal static bool IsShown(CanvasWidgetKind kind,
  bool includeHtmlAndImages, bool allowHtml)`, and `IsShownToViewer(string kindName, ...)` becomes parse-then-call. **Keep the
  `allowHtml` parameter**: the public content route calls it with `allowHtml: false` (`AgentApi.CanvasSharing.cs` ~`:126`) so html
  source is never served as text.
- **S2** A test enumerates `CanvasWidgetKinds.All` and asserts each kind appears in an expected-visibility table in the test, so
  adding an enum member fails the test until the author classifies it (this is the guard; the default-deny is the backstop).

## Affected areas (verified 2026-12-13)

- `src/Agent42.Backend/Canvas/AgentApi.CanvasSharing.cs` `IsShownToViewer` (~`:160-175`, the `_ => true` arm is the defect);
  `AgentApi.CanvasShareLive.cs` `ShapeWidget` calls the same function (no edit; it already turns a not-shown widget into
  `widget-removed`).
- Tests: `tests/Agent42.Tests/CanvasShareApiTests.cs` (~`:216-281`) and `CanvasShareSseTests.cs` (~`:254-432`) only cover html and
  image hiding today.

## Context & constraints

- Unparseable or unknown kind names already return false (`IsShownToViewer` ~`:162-165`); only a parsed, unclassified kind falls
  through to `true`.
- The public snapshot is an allowlist of fields already (`SharedCanvasWidgetResponse`), so this is only about which widgets appear.
- ADR 0166 (D7, MR-D amendment) governs; record this as a dated amendment section, never edit decided text.

## Steps

1. **Change the switch.** Replace `_ => true` with `_ => false` and list the seven inert kinds explicitly; keep the html/image arm.
   *Verify:* `dotnet test --filter CanvasShare` (all existing share tests stay green).
2. **Add the guard tests** in `CanvasShareApiTests`: `Every_Kind_Has_An_Explicit_Share_Decision` (a table kind → shown with switch
   off → shown with switch on → the `allowHtml: false` case, built from `CanvasWidgetKinds.All`, so a new member fails until it is
   classified) and **`An_Unclassified_Kind_Is_Hidden`**, which calls `IsShown((CanvasWidgetKind)999, true, true)` and asserts false
   (this is the test that fails before the flip and passes after; the old `"nonexistent"` name is already rejected by `TryParse`
   and would pass either way, so it is not the proof). *Verify:* run it against the unchanged `_ => true` switch first and record
   that it fails, then flip.
3. **Docs.** ADR 0166 amendment (one short section: default-deny, the guard tests, the trigger: seven new kinds planned).
   `.agentic/gotchas.md` (~`:5361`) currently says "a new widget kind is hidden from the share view until it is added to
   `IsShownToViewer`": that is false on `main` today and becomes true with this plan, so re-read it and reword it to cite the guard
   test. No `docs/features/canvas.md` change (no user-visible change).

## Acceptance criteria → tests

| AC | Test | File |
|----|------|------|
| AC1 The seven inert kinds are shown with the switch off and on; html and image only with it on; `allowHtml: false` still hides html | `Every_Kind_Has_An_Explicit_Share_Decision` | `tests/Agent42.Tests/CanvasShareApiTests.cs` |
| AC2 A kind with no decision is hidden (fails before the flip, passes after) | `An_Unclassified_Kind_Is_Hidden` | same |
| AC3 An enum member with no table row fails the tests | the enum-driven table (adding a member without a row fails) | same |
| AC4 The live (SSE) shaping follows the same rule | existing `CanvasShareSseTests` plus one row via `ShapeWidget` | `tests/Agent42.Tests/CanvasShareSseTests.cs` |

## Quality gates (from `.agentic/quality-gates.yaml`, re-copy at execution)

coverage_new_code_pct_min 80 (`check-new-code-coverage.mjs`), cognitive_complexity_max 15 (S3776), method_lines_max 80 (S138),
method_params_max 11 (S107), e2e_failing_tests_max 0, vulnerable_packages 0; plus `dotnet build`, `dotnet test`,
`dotnet format --verify-no-changes`. Report measured values only.

## Out of scope

Any new widget kind; changing what a shared payload contains; the share-limiter and the live route.

## Review

Critic pass 1, **all adopted**: the `"nonexistent"` name proves nothing (`TryParse` already rejects it), so the decision became a function over the enum with an `(CanvasWidgetKind)999` test that fails before the flip (S1b, AC2); the `allowHtml` parameter must survive (S1b, AC1); the allow-set is "existing explicit arms plus the seven" so the plan stays order-independent (S1); the `gotchas.md` (~`:5361`) claim is false today and is reworded (step 3).
