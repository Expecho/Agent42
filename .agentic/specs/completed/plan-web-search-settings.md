# Plan: per-user "Web search" settings tab (order + API keys)

planned-against: main @ af472b8

## Overview
Add a **Web search** tab to the Settings dialog where each signed-in user sets, for themselves: the order of the web-search
providers (Tavily, Firecrawl, SearXNG), an enable toggle per provider, their own Tavily/Firecrawl API keys, and an on/off switch
for Claude's hosted web search (ADR 0156). Today order and keys are operator-level only (`WebSearch:*` config, ADR 0155, which put
per-user keys explicitly out of scope). Why: the user wants to own their search vendors and ordering, in the same spirit as the
per-user model providers (ADR 0018/0019 "no operator model").

## Decisions made with the user (do not re-litigate)
1. **Per user**, not operator-wide. Stored like the model-provider overlay (ADR 0018).
2. **Order covers Tavily, Firecrawl and SearXNG**, each with an enable toggle. **Claude hosted search is NOT an orderable entry**: it is
   a separate on/off switch on the same tab (it is swapped in below the function layer, ADR 0156, not a chain member).
3. The operator's keys (`WebSearch:Tavily:ApiKey`, `WebSearch:Firecrawl:ApiKey`) and `WebSearch:Providers` stay as the **fallback** for a
   user who saved nothing / has no key for a provider.

## Affected areas (verified against the tree at the planned-against commit)
- New: grain interface + impl + state record in `src/Agent42.Agents/Web/` (exemplar: `Models/IUserProviderConfigGrain.cs`,
  `Models/UserProviderConfigGrain.cs`, `Models/UserProviderConfig.cs`).
- `src/Agent42.Agents/Web/IWebSearch.cs` (unchanged signature), `WebTools.cs:20,30-40` (calls `SearchAsync` with no user),
  `Conversations/AgentGrain.cs:92,250,290,295` (ctor param, `_userId`, `new WebTools(...)`), `Tools/AgentGrain.BuildAgent.cs:205-214`
  (sets `HostedWebSearchFlag`), `:262` (binds `web_search`).
- `src/Agent42.Backend/Web/WebSearchChainRegistration.cs` (chain built once from operator config; `AddKeyedClients` registers named
  clients only when an operator key exists), `FallbackWebSearch.cs:61,125`, `WebSearchCooldowns.cs:15-22` (keyed by provider **name**),
  `IWebSearchProvider.cs`, `TavilyWebSearch.cs`, `FirecrawlWebSearch.cs`, `SearxngSearchProvider.cs`, `WebRegistration.cs:32`.
- `src/Agent42.Backend/Fleet/FleetToolCatalog.cs:26,54,105-115`, `FleetWebTools.cs:15-42` (singleton `IWebSearch`; `BuildAsync` has
  `context.UserId`, `Build` does not).
- API: new `AgentApi.WebSearch.cs` partial (exemplar `Models/AgentApi.Models.cs`: GET/PUT, `http.GetUserId()`, `Mask()` returns HasKey only);
  must be called from `MapAgentApi` (`AgentApiReachabilityTests`).
- Key encryption: `Models/ProviderSecretProtector.cs` (`IProviderSecretProtector`).
- UI: `wwwroot/index.html` (`#profileNav` :486-532, panels :543+; Chat apps tab :528-532 / panel :753-763 is the non-secret exemplar,
  `#tabProviders` :502-506 / `#panelProviders` :635-688 the key-field exemplar), `js/dom.js:123-138` (`profileTabs = wireTabs([...])`),
  `js/profile.js:106,109`, `js/providers.js` (write-only key field :450), `js/main.js` composition root, `sw.js:5-16` (CACHE, SHELL).
- `Configuration/ConfigHealth.cs:75-84`, `ConfigHealthProbes.cs:125-149` (operator view; stays as is, but `WebSearchCooldowns.Snapshot()` will also
  hold per-user `Name|hash` entries: the probe keeps looking up plain provider names only, and the hash never reaches the UI, logs or tags).
- Docs: new ADR, `.agentic/gotchas.md`, `docs/features/web-search.md` (lines 9, 13 say keys/order are operator-level and give a stale default),
  `docs/features/tool-selection.md`, `src/Agent42.Agents/Skills/websearch/SKILL.md` (check its claims; the rule the model reads is the tool description),
  CLAUDE.md feature map row and the "Manual prerequisites" rows for `TAVILY_API_KEY`/`FIRECRAWL_API_KEY` (add the per-user caveat),
  `wwwroot/legal/privacy.html` (not `js/`, so no CACHE bump for it alone; check whether `sw.js` SHELL lists it).

## Context & constraints (what the executor cannot cheaply re-derive)
- **`IWebSearch.SearchAsync` has no user.** Do NOT change that signature (every fake/test/DevHost/silo registers it:
  `TestServiceRegistration.cs:64`, `CapSizedWebDocumentFetcher.cs:87`, `DevHost/Program.cs:165`, `SiloRegistrationTests.cs:22`). Add a new
  seam instead: `IUserWebSearchResolver { Task<IWebSearch> ResolveAsync(string userId, CancellationToken) }`. `WebTools` and
  `FleetWebTools` take userId + the resolver and resolve **per call** (a version poll + cache inside the resolver, the
  `UserProviderResolver` shape, `Models/UserProviderResolver.cs:34-133`), never at activation: the agent is built once per activation, so a
  captured chain would ignore a saved change until reactivation. Where no resolver is registered (DevHost, test silos) the default resolver
  returns the singleton `IWebSearch`, so those hosts need no change. Rule 7 / ADR 0105 direction: the Backend (the host that varies) registers the real
  resolver **before** calling `AddAgent42Silo()`, which registers the default with `TryAdd`; add a `SiloRegistrationTests` case that the resolver
  resolves in a test silo. Note `AddAgent42Silo()` only fails startup on a missing *direct* grain ctor dependency.
- **Cooldowns are keyed by provider name** (`WebSearchCooldowns.cs:15`). A user's rejected key must not bench every user. Cooldown entries are in-memory and bounded by their lifetime (max 6 h) but a per-saved-key entry set is otherwise unbounded:
  evict expired entries when benching (or cap the map) and test it. Give
  `IWebSearchProvider` a `BenchKey` (default = `Name`; a per-user keyed provider = `Name|<12-hex SHA-256 of the key>`, the
  `HostedWebSearchAvailability.IdentityOf` precedent, `Models/AnthropicHostedWebSearchChatClient.cs:30-31`). Never log or tag the key or hash
  source; the `Unauthorized` log text says "operator key" (`FallbackWebSearch.cs:128`) and must change to a neutral wording. Activity tags and the curated
  final error keep provider **names** (gotcha "Web search chain... curated", `.agentic/gotchas.md:505-515`).
- **SearXNG becomes orderable, ADR 0155 says "always last, never benched".** Keep "never benched". `FallbackWebSearch` uses
  `CanBeBenched` both to run the hosted budget/per-attempt timers and to bench; a SearXNG entry in the middle must still run under its own
  10 s client timeout and not consume the hosted budget. Verify the loop handles a non-benchable provider that is not last (test it).
  **SearXNG may only be disabled while at least one enabled keyed provider has an effective key**; otherwise it stays on (the keyless safety
  net, ADR 0155 d5). Enforce server-side (400 with a curated message) AND in the resolver (force it on), because a key can be deleted later.
- **Named HTTP clients** for Tavily/Firecrawl exist today only when an operator key exists, so `RemoveAllResilienceHandlers` is applied only
  then (rule 8: a named client inherits the retry pipeline). Register both clients **unconditionally** with the same opt-out; an empty key
  still means "provider has no key, skipped, zero calls" (no key behaves as today). Keep `EXTEXP0001` pragma; see `WebRegistration`.
- **Keys:** write-only. Encrypt with `IProviderSecretProtector` before the grain (grain stores ciphertext only); blank on update keeps the
  stored key; responses carry `hasKey` plus `operatorKey` (bool: an operator fallback exists, never its value). Reusing the
  model-provider Data Protection purpose is acceptable; record it in the ADR. Base URLs are fixed constants, so per-user keys are not an
  SSRF sink (gotchas :314-325, :966-998 concern the provider-overlay endpoint only).
- **State shape (rule 2):** trailing `[Id(n)]` fields with defaults, `Version` bumped on every write, Alias on the interface and methods.
  Order is stored as an ordered list of `{Provider, Enabled}`; never write a collection expression into an `IReadOnlyList<T>` grain state.
  Prove on the Cosmos JSON path (`GrainStorageSerializerTests`) and on the self-host Postgres path (ADR 0127: the generic ADO.NET storage should need no
  change; add a round-trip case in the existing self-host storage tests, or state in the ADR why none is needed). Class lives in the flat namespace (rule 1, ADR 0039).
  State name distinct from `"providers"`, on the shared `agent-state` provider. Postgres layout was not inspected by the scouts: check the
  `StorageRegistration`/`LocalStorageRegistration` exemplar (`.agentic/gotchas.md:37`) and run the self-host tests.
- **Resolution rule:** order = user's saved order, else operator `ParseOrder`; unknown/duplicate entries dropped, missing known providers
  appended (so a provider added later shows up). Per provider key = user key, else operator key; a provider with an enabled toggle but no effective
  key is skipped (listed as "no key" in the UI). With nothing saved and no operator keys the result is the bare SearXNG, as today.
- **Hosted Claude switch (decided):** `ChatOptionProperties` is built once per `BuildAgent` call (`BuildAgent.cs:205-216`) and the Backend wrapper
  `AnthropicHostedWebSearchChatClient` has no userId, so neither can hold a per-user value. Per-run state is a `TurnContext` (rule 6, ADR 0106): add a
  `HostedWebSearchAllowed` field to `TurnContext` (`TurnContext.cs:20-60`), populated by the grain when it creates the turn's context from one
  `IUserWebSearchResolver` read (user switch AND not the closed context); the closed context defaults it to **false** (fail closed). The wrapper
  (`AnthropicHostedWebSearchChatClient.cs:53-58`) then requires `Interactive && HostedWebSearchAllowed` besides the `HostedWebSearchFlag`. The flag
  and `SupportsHostedWebSearch` stay as ADR 0156 d3 defined them. The operator kill switch `WebSearch:AnthropicHosted` still wins. Default ON.
  This extends ADR 0156 d3/d4 and follows ADR 0106; the new ADR says so. Find where the grain builds `TurnContext` and add the read there.
- **Unattended paths** (stored agents, `/api/agent-run`, reminders, research agent, inbound email, fleet) all run on the user's `AgentGrain` /
  fleet record, so they use that user's chain and keys. Inbound email is untrusted input spending the user's credits: same as the operator case
  today, call it out in the ADR. The fleet's `FleetToolCatalog.Build` has no userId: thread it from `BuildAsync` (`FleetTaskService.Run.cs:130-146`).
- **Egress (rule 13 / ADR 0013):** a user key sends that user's queries to the vendor under the user's account. Record as an extension in the new ADR;
  update `privacy.html` and the IWebSearch doc comment (`IWebSearch.cs:4-9`), gotchas :474-485.
- **UI:** append the tab **at the end** of `profileTabs` (MCP must stay index 3, `index.html:507-511`, `js/mcp.js:438`); markup order must match the array
  (`PreferencesLayoutAssetsTests.RailMarkupOrder_MatchesTheProfileTabsArrayOrder`). No drag library: up/down buttons per row, toggle per row, a
  write-only key field with "Remove key", the hosted-Claude switch, and a note of what is used when nothing is set. New module must be reachable
  from `main.js` and listed in `sw.js` SHELL; bump `CACHE` (rule 3).
- **Governing ADRs:** 0011, 0013, 0018, 0019, 0039, 0050, 0105, 0106, 0155, 0156 (`.agentic/decisions/`). New ADR amends 0155 (per-user keys no
  longer out of scope; SearXNG not always last) and 0156 (per-user switch). Use `/decide`.

## Steps
1. **ADR + gotcha stub.** `/decide` the new ADR (next number: check `.agentic/decisions/` first; 0157 at planning time). Sets `amends: [0155, 0156]`, `extends: [0013, 0018, 0019, 0106]`; records reuse of the provider Data Protection purpose, the `TurnContext` field, and the inbound-email credit-spend note.
   Verify: `QualityGateTests`/doc-path tests still pass.
2. **State + grain** (self-host/Postgres round trip included in verify). `UserWebSearchConfig` (order entries, Tavily/Firecrawl key ciphertext, hosted-Claude flag default true, Version), 
   `IUserWebSearchConfigGrain` (Get, GetVersion, SaveSettings, SetKey/ClearKey), impl. Verify: new `UserWebSearchConfigGrainTests`
   (round trip + reactivation, version bump on every write, blank key keeps stored, per-user isolation) and a `GrainStorageSerializerTests` case on the Cosmos JSON path.
3. **Chain changes (parallelizable with 2).** `BenchKey` on `IWebSearchProvider`; `FallbackWebSearch` uses it for bench/lookup, neutral log text,
   handles a non-benchable provider mid-list; unconditional named clients. Verify: `FallbackWebSearchTests` + `WebRegistrationTests` updated and new cases
   (two keys, one user's 401 benches only that identity; SearXNG first/middle; no key = bare SearXNG).
4. **Resolver.** `IUserWebSearchResolver` + Backend implementation (reads grain, decrypts keys, merges with operator config, builds the chain, caches by
   `(userId, version)` with a version poll, SearXNG force-on rule); default resolver in `AddAgent42Silo()`/test+DevHost returning the singleton. Verify:
   `UserWebSearchResolverTests` (resolution rule table in "Context", unknown/duplicate entries, missing providers appended, operator fallback per provider,
   **key deleted + SearXNG disabled: the chain still contains SearXNG**).
5. **Wire consumers.** `WebTools` + `AgentGrain` (userId + resolver), `FleetWebTools`/`FleetToolCatalog`. Do not break the 4-arg public `FleetToolCatalog.Build` overload (callers: `FleetToolCatalogTests.cs`
   :25,33,75,83,94,104,118-120, `FleetSkillToolsTests.cs:81`; ctor callers `FleetTaskServiceTests.cs:137`, `FleetImageToolsTests.cs:25`): inject
   the resolver through the `FleetToolCatalog` ctor as an optional dependency and take the userId from `BuildAsync`'s `context.UserId`
   (`FleetTaskService.Run.cs:130-146`); `Build` without a user keeps using the singleton. `webSearch: null` still means no web tool at all
   (unchanged). Verify: grain test that a saved config
   changes the next search on a live activation; fleet test; `SiloRegistrationTests`.
6. **Hosted switch.** `TurnContext.HostedWebSearchAllowed` populated per turn by the grain, required by the wrapper (see Context); operator kill switch precedence. Verify: extend `AnthropicHostedWebSearchTests` (user off = shim stays,
   user on + operator off = shim, user on = hosted, change applies on the next turn of the same activation).
7. **API.** `AgentApi.WebSearch.cs`: `GET /api/web-search`, `PUT /api/web-search` (order, enabled, hostedClaude; SearXNG rule), `PUT /api/web-search/keys/{provider}`,
   `DELETE` the same; registered from `MapAgentApi`. Verify: `WebSearchApiTests` modelled on `ProvidersApiTests` (`Get_NeverReturnsKey`, blank key keeps stored,
   per-user isolation, unknown provider 400, SearXNG-off refused without a key) and `AgentApiReachabilityTests`.
8. **UI (after 7).** `index.html` tab + panel, `dom.js`, `profile.js`, `js/websearch.js`, `main.js`, `sw.js` (SHELL + CACHE bump), `styles.css`. Verify:
   `PreferencesLayoutAssetsTests`, `PwaAssetsTests.ServiceWorker_CacheNameIsCurrent`, a new asset guard for the module/tab, and a Playwright DevHost smoke
   (open Settings > Web search, reorder, save, reload, persisted) in `tests/e2e`.
9. **Docs.** gotchas entries (per-user bench identity; SearXNG orderable but never benched; per-run hosted switch), CLAUDE.md feature map row + the
   "operator-level" wording, `privacy.html`, `IWebSearch` doc comment, ADR 0155/0156 `amended_by`. `/sync-docs`.
10. **Gates:** `dotnet build`, `dotnet test`, `dotnet format --verify-no-changes`, new-code coverage, e2e-devhost.

## Acceptance criteria -> tests
| AC | Test | File |
|----|------|------|
| Settings has a Web search tab after the existing tabs; MCP stays index 3 | rail/markup order guard | `PreferencesLayoutAssetsTests.cs` |
| Order, per-provider enable, hosted-Claude switch persist per user and survive reactivation | round trip + Cosmos JSON | `UserWebSearchConfigGrainTests.cs`, `GrainStorageSerializerTests.cs` |
| A saved key is never returned; blank keeps it; users are isolated | API tests | `WebSearchApiTests.cs` |
| A user's saved order changes the next search on a live activation | grain test | `AgentGrainWebSearchTests.cs` (new) or existing web tool tests |
| User key wins over operator key per provider; operator fallback when none | resolver table | `UserWebSearchResolverTests.cs` |
| One user's rejected key does not bench another user | per-identity bench | `FallbackWebSearchTests.cs` |
| SearXNG can be reordered, never benched, cannot be the only thing disabled | chain + API + resolver | `FallbackWebSearchTests.cs`, `WebSearchApiTests.cs`, `UserWebSearchResolverTests.cs` |
| Per-user bench entries stay bounded and never leak into health/logs | cooldown + health | `FallbackWebSearchTests.cs`, `ConfigHealthTests.cs` |
| Resolver resolves in a test silo and DevHost default returns the singleton | registration | `SiloRegistrationTests.cs` |
| Nothing saved + no operator key = bare SearXNG, zero vendor calls | registration | `WebRegistrationTests.cs` |
| Hosted-Claude user switch and operator kill switch precedence | wrapper/grain | `AnthropicHostedWebSearchTests.cs` |
| Fleet web_search uses the task owner's chain | fleet test | `Fleet*` tests (find the `FleetWebTools` one) |
| Shell cache bumped, module reachable | PWA guards | `PwaAssetsTests.cs` |
| Tab works end to end offline | e2e | `tests/e2e` devhost spec |

## Quality gate checklist (from `.agentic/quality-gates.yaml`)
- coverage_new_code_pct_min: 80 (`check-new-code-coverage.mjs`)
- cognitive_complexity_max: 15 (S3776, build error)
- method_lines_max: 80 (S138, build error)
- method_params_max: 11 (S107, build error)
- e2e_failing_tests_max: 0
- vulnerable_packages: 0; no new packages expected (if one is needed: `dotnet add package`, never from memory)
- `dotnet format Agent42.slnx --verify-no-changes` clean

## Out of scope
- A per-user health/probe view (ConfigHealth stays operator-level and credit-free; ADR 0155).
- A "test key" button (spends credits).
- Serper or any new vendor; Claude hosted search as an orderable chain member.
- Per-key cost display in the usage dashboard.
- Drag-and-drop reordering.
- Changing `IWebSearch.SearchAsync`'s signature.

## Review
Critic verdict: no blocker, no ADR violated. All nine findings accepted and applied: (1) hosted switch decided as a `TurnContext` field, not
left to the executor; (2) `FleetToolCatalog.Build` callers named, resolver injected via ctor; (3) Snapshot/ConfigHealth and cooldown growth addressed;
(4) resolver force-on test added; (5) doc list corrected (`docs/features/web-search.md`, `tool-selection.md`, `SKILL.md`, CLAUDE.md prerequisites rows);
(6) `TryAdd` direction specified; (7) ADR `extends` 0013/0018/0019/0106; (8) Postgres round-trip in step 2; (9) privacy.html/SHELL check noted.
No findings rejected.

## Divergences from the plan (as built)
- `HostedClaude` is stored inverted (`HostedClaudeDisabled`, default false): a default-true bool in the Orleans record read back `true` after a saved `false` (measured in `GrainStorageSerializerTests`). Exposed as `HostedClaude`.
- `IUserWebSearchResolver` also has `HostedClaudeAllowedAsync`; `AgentGrain` takes the resolver instead of `IWebSearch`, so `IWebSearch` is no longer a direct grain dependency (the silo test's port list changed, the default resolver wraps it).
- A user who never saved (version 0) gets the operator singleton rather than a rebuilt chain.
- `WebSearchOperatorConfig` and `WebSearchPlan` (pure rule) were added; `CreateProviders` takes `(key, perUser)`; `SearxngWebSearch` is now its own singleton.
- The hosted switch is only read for interactive turns (the wrapper requires `Interactive` anyway); a failing read fails closed (ADR 0157 d9).
- Operator key fallback only exists for providers named in `WebSearch:Providers` (that is what `ReadKeys` did already).
- UI saves on every change (no Save button); e2e added to `tests/e2e/devhost.spec.mjs`.
- `LiveCopilotTests` (3) fail locally with a Copilot SDK `MissingMethodException`, unrelated to this change.
