# Plan: tell the user to reconnect when GitHub rejects the Copilot token at model listing

planned-against: main @ a10cf26
branch to create: `fix/copilot-models-reconnect-hint` (small urgent fix, direct; regression test mandatory)

## Overview

A connected user whose stored GitHub token was revoked sees an empty GitHub Copilot section in the picker and no
explanation. `models.list` fails with `401 Unauthorized: {"message":"Bad credentials"}`, `CopilotModelDirectory` swallows
every exception into an empty list plus a warning log, and nothing reaches the UI. The chat run path already handles the
same failure (`GitHubAuthFailureAgent` answers "Sign in with GitHub again in Settings → Providers"), so only model
listing is silent. Goal: separate "GitHub rejected the credential" from every other listing failure, carry that to
`/api/models`, and show a reconnect hint in the UI.

## Affected areas (verified against the tree)

- `src/Agent42.Backend/Copilot/CopilotModelDirectory.cs` — `CopilotModelDirectory.GetAsync` (catch-all, cache keyed by token hash,
  `FailureTtl`), `CopilotModelCatalog.GetAsync` (builds the `ModelCatalogResult`).
- `src/Agent42.Backend/Copilot/GitHubAuthFailureAgent.cs` — `IsGitHubAuthFailure(Exception)` (public static, already pinned by
  `CopilotGitHubAccountTests.IsGitHubAuthFailure_MatchesTheMeasuredTexts`). Reuse it, do not write a second matcher.
- `src/Agent42.Backend/Models/ModelCatalog.cs` — `ModelCatalogResult` (trailing-default record) and `CompositeModelCatalog.GetAsync`
  (merges per-provider results, today drops everything but `Models`).
- `src/Agent42.Backend/Models/AgentApi.Models.cs` — `GetModelsAsync` serves `/api/models`; the `result with { Auto = ... }` path must keep the flag.
- `src/Agent42.Backend/wwwroot/js/models.js` (loads `/api/models`), `providers.js` (GitHub row, `renderProviders`, ~line 243),
  and the Copilot agent model picker in `agents.js`.
- `src/Agent42.Backend/wwwroot/sw.js` — `CACHE` (currently `agent42-shell-v102`), bump per CLAUDE.md cross-cutting rule 3.
- Tests: `tests/Agent42.Tests/CopilotModelDiscoveryTests.cs`, `CopilotGitHubAccountTests.cs`; a `/api/models` endpoint test (find the existing one, grep `"/api/models"` in `tests/`).

## Context & constraints

- Decision (user-approved in conversation): scope is the hint only; no token refresh, no auto-disconnect. OAuth App tokens never
  expire (ADR 0108 line ~45), so a 401 means revoked/secret reset/SSO, and the fix is the user signing in again.
- The directory must still never throw (its doc comment promises "the picker degrades, it does not fail"). Keep that.
- Keep the failure TTL behaviour: an auth failure is cached like any failure (`FailureTtl`, 1 min) so a revoked token cannot stall every picker load. The cache entry must therefore carry the auth flag, otherwise the hint flickers off on the cached call. This is the easy-to-miss part.
- The flag must be keyed by token hash like the models, never by user, and never log or return the token.
- `ModelCatalogResult` gets a TRAILING default parameter (`bool GitHubReconnect = false`) so every existing construction stays valid
  (same convention as `Auto`/`AutoDefault`). It is serialized to the browser; check the JSON naming matches the other flags (camelCase).
- `CompositeModelCatalog` currently ignores everything but `result.Models`; it must OR the flag in, and `GetModelsAsync`'s
  `with { ... }` already preserves it.
- Frontend rule: any `wwwroot/js/` change bumps `CACHE` in `sw.js`; tests pin that file (see memory note "4 tests pin sw.js CACHE"), so grep `tests/` for `agent42-shell-v` and update every pin.
- Not an egress change (no new third-party call), so no ADR 0013 extension. This amends ADR 0108's behaviour description; add an amendment line there, no new ADR.
- Read before editing: `.agentic/gotchas.md` entries "The GitHub token goes on every Copilot session create AND resume…" and "A disconnected `github-copilot:` id must refuse…".

## Steps

1. **Directory carries the auth flag** (`CopilotModelDirectory.cs`). Add a record `CopilotListing(IReadOnlyList<CopilotListedModel> Models, bool AuthRejected)` and a method `ListAsync`-style
   `GetListingAsync(token, ct)` that holds the cache and sets `AuthRejected = GitHubAuthFailureAgent.IsGitHubAuthFailure(ex)` in the catch. Keep `GetAsync` as a thin wrapper returning `.Models` so current callers compile. Log line stays a warning; for an auth rejection log a distinct message at information/warning without the exception stack.
   Verify: `dotnet test --filter CopilotModelDiscoveryTests`.
2. **Catalog + composite + record** (`CopilotModelCatalog`, `ModelCatalogResult`, `CompositeModelCatalog`). Add the trailing `GitHubReconnect` field, set it in `CopilotModelCatalog` from the listing, OR it in `CompositeModelCatalog`.
   Verify: new catalog/composite tests (below).
3. **Endpoint** (`AgentApi.Models.cs`). Confirm `/api/models` returns the flag both with and without an Auto router (the early `return result` and the `with` path).
   Verify: endpoint test.
4. **UI** (parallelizable with 1-3 once the field name is fixed). `models.js` keeps the flag from the last `/api/models` response; the Copilot agent model picker (`agents.js`) shows a one-line note with a link/button to `/api/providers/github/start` ("GitHub rejected your sign-in. Reconnect"); `providers.js` shows the same on the GitHub row's sub text. Use `textContent`, never `innerHTML`. Match the existing import direction between these modules (`main.js` is the composition root, ADR 0041), and do not create a module unreachable from `main.js`. Bump `CACHE` in `sw.js` and fix the tests that pin it.
   Verify: `dotnet test` (sw/UI source-text guards), then DevHost manual check below.
5. **Docs**. One amendment line in `.agentic/decisions/0108-github-copilot-provider.md` (listing failure is flagged as auth-rejected, shown as a reconnect hint). Update the `CopilotModelDirectory` doc comment ("any failure gives an empty list" stays true, add the flag). Run `/sync-docs`. Consider `/gotcha`: "the directory's failure cache must carry the auth flag".
6. **Manual check** (DevHost, offline): DevHost has a canned runtime, so exercise the flag through a test lister that throws the measured 401 text; if DevHost cannot reach this path, say so in the MR and rely on the tests. Prod check is the user's after deploy.

## Acceptance criteria → test mapping

| AC | Test | File |
|----|------|------|
| A 401/"Bad credentials" listing failure gives no models and `AuthRejected = true` | `Directory_AuthFailure_IsFlagged` | `CopilotModelDiscoveryTests.cs` |
| Other failures (timeout, generic exception) stay `AuthRejected = false` | `Directory_OtherFailure_IsNotFlaggedAsAuth` | `CopilotModelDiscoveryTests.cs` |
| The flag survives the failure cache (second call within `FailureTtl` still flagged, lister called once) and clears after a successful relist with a new token | `Directory_AuthFailure_FlagSurvivesFailureCache` | `CopilotModelDiscoveryTests.cs` |
| `CopilotModelCatalog` sets `GitHubReconnect`; success path leaves it false | `Catalog_AuthRejected_SetsReconnect` | `CopilotModelDiscoveryTests.cs` |
| `CompositeModelCatalog` ORs the flag from any child | `Composite_PropagatesGitHubReconnect` | `ModelCatalog` test file (grep `CompositeModelCatalog` in `tests/`) |
| `/api/models` JSON carries `gitHubReconnect` with and without an Auto router | `GetModels_CarriesGitHubReconnect` | existing `/api/models` endpoint test file |
| Same token fails, then succeeds after `FailureTtl`: the flag resets (split from the cache test) | `Directory_AuthFailureThenSuccess_ClearsFlag` | `CopilotModelDiscoveryTests.cs` |
| A different token never reads another token's flagged entry | `Directory_AuthFlag_IsPerToken` | `CopilotModelDiscoveryTests.cs` |
| The UI references the flag and shows the hint in `models.js`, `providers.js`, `agents.js` | `GitHubReconnectHint_IsWiredInTheUi` | new `*AssetsTests.cs` (existing pattern) |
| The directory still never throws | covered by the existing `Directory_TimeoutAndFailure_AreEmpty_AndBrieflyCached` | `CopilotModelDiscoveryTests.cs` |
| `sw.js` `CACHE` bumped and pins updated | existing sw pin tests | `tests/` (grep `agent42-shell-v`) |

## Quality gate checklist (from `.agentic/quality-gates.yaml`)

- `coverage_new_code_pct_min`: 80 (`node .agentic/scripts/check-new-code-coverage.mjs`)
- `cognitive_complexity_max`: 15 (S3776, build error)
- `method_lines_max`: 80 (S138, build error)
- `method_params_max`: 11 (S107, build error)
- `e2e_failing_tests_max`: 0 (CI e2e jobs)
- `vulnerable_packages`: 0 (no package changes expected)
- Local: `dotnet build Agent42.slnx`, `dotnet test Agent42.slnx`, `dotnet format Agent42.slnx --verify-no-changes`.

## Out of scope

- Token refresh or expiry handling (OAuth App tokens do not expire; ADR 0108).
- Auto-disconnecting a provider whose token is rejected.
- Changing `GitHubAuthFailureAgent`'s run-time behaviour.
- Surfacing non-auth listing failures (runtime missing, GitHub down) in the UI.
- The Android app and fleet UI, unless they read `/api/models` and break on the new field (it is additive).

## Review

Critic verdict: no blockers; evidence paths verified (single production caller of `GetAsync`, all `ModelCatalogResult`
constructions positional, Android `ignoreUnknownKeys = true`, fleet picker ignores the field, `/api/providers/github/start` is a GET).
Findings handled:

1. UI had no named test — **accepted**. Added AC row: a new source-text asset test (follow the `*AssetsTests.cs` pattern)
   asserting `gitHubReconnect` is referenced in `models.js`, `providers.js` and `agents.js` and the hint text exists.
2. Five test files pin `sw.js` `CACHE` — **accepted**. Executor greps `agent42-shell-v102` in `tests/` and updates every hit
   (known: `AgentRetentionAssetsTests`, `ClientToolsAssetsTests`, `PwaAssetsTests`, `ResearchAssetsTests`, `SearchAssetsTests`,
   the last also has a `DoesNotContain` pin). New value `agent42-shell-v103`.
3. `GetAsync` wrapper is dead code — **accepted**. Convert the five `GetAsync` uses in `CopilotModelDiscoveryTests` to the new
   method and delete `GetAsync`; no wrapper.
4. Conflated AC — **accepted**. Split into: (a) same token fails then succeeds after `FailureTtl` → flag resets;
   (b) a different token never reads the old entry. The flag lives in the cache tuple.
5. Hint re-render — **accepted**. Step 4: `providers.js` re-renders the GitHub row after `loadModels` completes (name the hook at
   implementation time); a non-auth empty list shows no hint (already out of scope).
6. Doc debt — **accepted**. Also update the doc comment on `ModelCatalogResult`.
7. Endpoint test location — **accepted**. Put `GetModels_CarriesGitHubReconnect` in `ModelRouterApiTests.cs` (exercises the Auto
   `with` path), via a stub `IModelCatalog` returning `GitHubReconnect: true`.

Rejected: none.

## Divergences from the plan

- Step 3 needed no code change: `result with { ... }` already preserves the flag; the endpoint test pins both paths.
- `Composite_PropagatesGitHubReconnect` lives in `CopilotModelDiscoveryTests.cs`, not a separate composite test file.
- `GetModels_CarriesGitHubReconnect` is a Theory (with and without a router) using a `ReconnectingCatalog` stub added to `ModelRouterApiFixture`.
- `Directory_AuthFlag_IsPerToken` uses one shared directory and a lister that fails only for one token (critic finding).
- Gotcha added for the failure-cache flag; ADR 0108 got an amendment line. No new ADR.
- Step 6: DevHost can't reach the 401 path; the rendered hint was NOT verified in a browser (tests only).
- Full suite: 4 failures, none from this change: 3 `LiveCopilotTests` (`MissingMethodException` on `SessionConfigBase.get_RemoteSession`, a Copilot SDK/runtime mismatch in this environment) and the known OTel flake `TelemetryRedactionTests`, which passes alone.
