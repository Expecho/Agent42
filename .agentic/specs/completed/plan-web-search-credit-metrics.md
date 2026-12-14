planned-against: main @ e372475

# Plan: web-search credit metrics

## Overview
The operator cannot see how fast the hosted web-search keys (Tavily, Firecrawl, Exa; ADR 0155/0157/0159/0160) are being spent.
The only signal today is the chain benching a provider once it is already out of credits. This plan adds three counters on
the app's existing meter: estimated credits consumed, billable requests and out-of-credit refusals. The credits are counted
from checked-in per-vendor rules, so no extra vendor call is made and no vendor response field is parsed. Why now: the free
tiers are small (about 1,000 credits a month, ADR 0159), and the operator wants to see consumption before the bench kicks in.

## Affected areas (verified against the tree at e372475)
- `src/Agent42.Backend/Web/WebSearchMetrics.cs`: **new**, the instruments (shape copied from `Canvas/CanvasMetrics.cs`)
- `src/Agent42.Backend/Web/KeyedWebSearchProvider.cs`: counts around `SearchAsync`, plus a virtual credit rule
- `src/Agent42.Backend/Web/KeyedWebPageReader.cs`: counts around `ReadAsync`, plus a virtual credit rule
- `src/Agent42.Backend/Web/TavilyWebSearch.cs`, `FirecrawlWebSearch.cs`: credit rule overrides (Exa has none)
- `src/Agent42.Backend/Web/TavilyWebPageReader.cs`, `FirecrawlWebPageReader.cs`: credit rule overrides (Exa has none)
- `tests/Agent42.Tests/WebSearchMetricsTests.cs`: **new**
- `tests/Agent42.Tests/WebSearchMetricCapture.cs`: **new** test helper (see the constraint on parallel tests)
- `.agentic/decisions/0170-*.md`: **new** ADR via `/decide`, amending 0155 and 0160 (update their `amended_by`)
- `docs/features/web-search.md`, `CLAUDE.md` (web-search row of the feature map: add 0170)

## Context & constraints
- **User decisions (interview, 2026-12-14):**
  - **Exa gets a request count only, with no credits or dollars.** Exa bills in dollars. Its `costDollars` response field was
    explicitly not chosen for now.
  - **Count both search and page reads**, with tag `operation` = `search` | `read`.
  - **Count both operator and per-user keys**, with tag `key` = `operator` | `user`. **Never a user id and never the
    key-identity hash** (`WebSearchProviderSupport.KeyIdentity`). This keeps tag cardinality fixed and keeps personal data
    out of metrics.
  - **Add an out-of-credits counter** for the vendor exhausted statuses (Tavily 432/433, Firecrawl and Exa 402).
- **Rejected alternatives** (the ADR records them):
  - Vendor-reported usage: Tavily `include_usage` and `GET /usage`, Exa `costDollars`.
  - Polling Firecrawl `GET /v2/team/credit-usage` as a balance gauge. It needs a background tick, and with per-user keys it
    would poll with users' secrets.
  - A mixed-unit single counter.
- **Instruments** (names are a proposal; `/decide` may refine them, then keep them consistent everywhere):
  - `websearch.credits`: `Counter<double>`, unit `{credit}`, an **estimate**. It is a double because Tavily extract is
    1 credit per 5 successful URLs, so one read adds 0.2.
  - `websearch.requests`: `Counter<long>`, unit `{request}`. A billable request is a vendor 2xx that produced our result.
  - `websearch.exhausted`: `Counter<long>`, unit `{failure}`.
  - Tags on all three: `provider` (`tavily` | `firecrawl` | `exa`, from the existing `Provider` constants), `operation` and
    `key`.
- **Credit rules (from ADR 0155/0160 vendor tables; Step 0 re-checks them):**

  | Operation | Tavily | Firecrawl | Exa |
  |---|---|---|---|
  | Search | 1 per basic request | 2 per 10 results | none |
  | Read | 0.2 per successful URL (1 per 5) | 1 per page | none |

  For Firecrawl search: `WebToolLimits.MaxSearchResults` is 5 (`src/Agent42.Agents/Web/WebToolLimits.cs`), and `take` is
  clamped to it, so a search is always one block of 2. Don't hardcode 2 blindly: derive it from `take`, as 2 × ceil(take / 10),
  so a raised cap stays right.
- **What counts and what doesn't:**
  - Counted: a 2xx that returned results, including an empty result list (empty is a success, gotcha "Web search chain"), and
    a page actually returned.
  - Not counted:
    - a non-2xx that isn't exhausted (401/403/429/5xx);
    - schema drift (Transient);
    - a timeout or cancellation;
    - a page read that ends `Unreadable`.

    Some of these may still be billed by the vendor, so the counter can under-count. That is accepted and must be stated in
    the ADR and the instrument description.
- **Exhausted:** catch `WebSearchProviderException { Kind: Exhausted }` in the base class, count it, and **rethrow
  unchanged**. The chain's bench and curated message (`FallbackWebSearch`, `FallbackWebPageReader`) must not change.
- **Where the rule lives:** a `protected virtual double SearchCredits(int take)` on `KeyedWebSearchProvider` and a
  `protected virtual double ReadCredits` on `KeyedWebPageReader`, both defaulting to 0. 0 means "no credit measurement",
  and the request is still counted. Keep each vendor's rule next to its request, where the class summaries already state
  the cost.
- **Enforcement over docs:** a new keyed vendor that forgets its credit rule would silently emit requests only. A reflection
  test enumerates every concrete subclass of `KeyedWebSearchProvider` and `KeyedWebPageReader` in `Agent42.Backend`. Each
  must either override the rule or appear in an explicit "dollar-billed / not credit-counted" set (today: Exa). This replaces
  a gotcha entry.
- **Meter:** reuse `new Meter(LiveTelemetryCaptureExtensions.OtelSourceName)`, as `CanvasMetrics` does. The single
  unconditional `AddMeter(OtelSourceName)` already exports it (gotcha "The gen_ai metrics ride a meter named after
  `sourceName`"), so no telemetry registration changes are needed. A `Counter<double>` is handled by `LiveMetricExporter`
  (gotcha "`MetricType` has EIGHT members"). Verify that the `/logs` view shows a double sum and doesn't read NaN.
- **Parallel tests and a static meter:** xUnit runs test classes in parallel, and many classes create Tavily, Firecrawl or Exa
  instances, all of which emit on the same static instruments. A `MeterListener` that counts by instrument name alone is
  flaky. `WebSearchMetricCapture` must record only measurements raised inside its own scope. It sets an `AsyncLocal<object?>` token at
  start, and the measurement callback (which runs synchronously on the emitting flow) checks that the token is its own. Don't
  put the tests in a non-parallel collection: that doesn't stop the other classes from emitting.
- **Privacy:** tags carry only the three fixed vocabularies. No query, URL, key, hash or user id (ADR 0155 item 7; the
  `NonOwnerContentRedactor` concern doesn't arise because there's no content).
- **Untouched:**
  - SearXNG: free, keyless, not a `Keyed*` subclass.
  - The DevHost in-memory search.
  - Claude hosted web search: billed by Anthropic and already counted in usage, ADR 0156.
- **Governing docs:** ADR 0155, 0157, 0159, 0160; gotchas "Web search chain: empty results are not a failure…", "Per-user
  web search (ADR 0157)…", "`read_web_page` (ADR 0160)…", "The gen_ai metrics ride a meter…", "`MetricType` has EIGHT
  members…". Exemplars: `src/Agent42.Backend/Canvas/CanvasMetrics.cs` (instruments), `tests/Agent42.Tests/WebPageReaderTests.cs`
  and `HostedWebSearchProviderTests.cs` (stub-handler construction of keyed vendors).

## Steps

### Step 0: Re-check vendor credit facts (no code)
Read the vendor pages cited in ADR 0155's and ADR 0160's tables: Tavily api-credits, Firecrawl search "Cost Implications" and
billing. Confirm the four non-Exa rules in the table above. As of 2026-12-14 a search showed Tavily's own pages stating both
"2 credits" (older) and "1 credit for basic" (newer) for search. Use the current page. If a rule can't be confirmed, keep the
ADR value and say so in the new ADR.
**Verify:** the ADR's vendor table (Step 4) cites each fact with its URL and read date.

### Step 1: `WebSearchMetrics` + `MetricCapture`
Create `src/Agent42.Backend/Web/WebSearchMetrics.cs` with:
- the three instruments;
- public name constants;
- nested tag-value constants (`Operations.Search` / `Operations.Read`, `Keys.Operator` / `Keys.User`);
- three record methods: `Consumed(provider, operation, perUserKey, credits)`, which emits requests +1 and credits only when
  > 0, and `Exhausted(provider, operation, perUserKey)`.

Create `tests/Agent42.Tests/WebSearchMetricCapture.cs` (AsyncLocal-scoped listener; records name, value and tags). It is named
that way because three private nested `MetricCapture` classes already exist in `CanvasQuotaTests`, `CanvasRetentionSweepTests`
and `CanvasServiceTests`; leave those alone. Set the AsyncLocal token in the constructor, before any await.
`MeterListener.Start()` enumerates instruments that already exist, so the capture must first touch `WebSearchMetrics` (for
example `RuntimeHelpers.RunClassConstructor(typeof(WebSearchMetrics).TypeHandle)`) so its instruments are created before the
listener starts.
**Verify:** `dotnet test Agent42.slnx --filter FullyQualifiedName~WebSearchMetricsTests`, with direct-call tests for the
record methods (AC10, plus the AC4 tag shape).

### Step 2: Count in `KeyedWebSearchProvider` + vendor search rules
Wrap the `WebSearchProviderSupport.SearchAsync` call:
- on return: `Consumed(Name, search, perUserKey, SearchCredits(take))`;
- on `WebSearchProviderException { Kind: Exhausted }`: `Exhausted(...)`, then `throw;`.

Blank queries return before any call and count nothing. Override `SearchCredits` in Tavily (1) and Firecrawl
(2 × ceil(take / 10)). Add the reflection test (AC9) for search providers.
**Verify:** `--filter FullyQualifiedName~WebSearchMetricsTests` (AC1–AC6, AC9), then
`--filter "FullyQualifiedName~FallbackWebSearchTests|FullyQualifiedName~HostedWebSearchProviderTests|FullyQualifiedName~ExaWebSearchTests"`
unchanged and green (AC11).

### Step 3: Count in `KeyedWebPageReader` + vendor read rules (parallelizable with Step 2: different files, same test file, so in one checkout run them sequentially)
Count `Consumed(Name, read, perUserKey, ReadCredits)` only at the point a `WebPage` is returned. Count `Exhausted` on the
exhausted exception from `ThrowIfFailed`. Don't count the `Unreadable` paths (status 400/408, empty extract). Override
`ReadCredits` in Tavily (0.2) and Firecrawl (1). Extend the reflection test to readers.
**Verify:** `--filter FullyQualifiedName~WebSearchMetricsTests` (AC7, AC8, AC9), then
`--filter "FullyQualifiedName~FallbackWebPageReaderTests|FullyQualifiedName~WebPageReaderTests|FullyQualifiedName~ReadWebPageToolTests"`
green (AC11).

### Step 4: Decision + docs
Run `/decide`: a new ADR 0170 "Web-search credit metrics", amending 0155 and 0160. Its content:
- the instruments and tags;
- the estimate semantics and known under-count;
- the Step 0 vendor table;
- the rejected alternatives above;
- the Exa request-count-only choice.

**Append** 0170 to the existing `amended_by` lists (0155 has `[0156, 0157, 0159]`, 0160 has `[0164]`); never replace them. Add a short "Watching credit use" paragraph to `docs/features/web-search.md`
(metric names, that they are estimates, operator vs user keys). Add 0170 to the web-search row of the `CLAUDE.md` feature map.
**Verify:** `dotnet test Agent42.slnx --filter "FullyQualifiedName~AdrLinkTests|FullyQualifiedName~AdrNumberingTests|FullyQualifiedName~DocPathCheckerTests"`,
then `/sync-docs`. Take the next free ADR number just before merging (`.agentic/decisions/README.md`); 0170 is free at e372475.

### Step 5: Full gates
**Verify:**
- `dotnet build Agent42.slnx` (S3776/S138/S107 are build errors);
- `dotnet format Agent42.slnx --verify-no-changes`;
- `dotnet test Agent42.slnx`;
- `node .agentic/scripts/check-new-code-coverage.mjs`.

## Acceptance criteria → tests
All tests are in `tests/Agent42.Tests/WebSearchMetricsTests.cs` unless noted.

| # | Acceptance criterion | Test |
|---|---|---|
| AC1 | Tavily search 2xx on an operator key: `requests` +1 and `credits` +1, tags `provider=tavily, operation=search, key=operator` | `TavilySearch_Success_CountsOneCredit` |
| AC2 | Firecrawl search 2xx: `credits` +2 | `FirecrawlSearch_Success_CountsTwoCredits` |
| AC3 | Exa search 2xx: `requests` +1, **no** `credits` measurement | `ExaSearch_Success_CountsRequestOnly` |
| AC4 | User key: `key=user`. Tags are exactly {provider, operation, key}, with no hash or id | `UserKey_TaggedUser_NoIdentityInTags` |
| AC5 | 401, 500, schema drift and an empty query count nothing. A 2xx with zero results counts (empty is success) | `Failures_CountNothing` (theory), `EmptyResults_StillCounted` |
| AC6 | 432, 433 and 402: `exhausted` +1, no requests or credits, and the same `WebSearchProviderException(Exhausted)` still propagates | `ExhaustedStatus_CountsExhausted_AndRethrows` (theory) |
| AC7 | Page read returned: Tavily credits 0.2, Firecrawl 1, Exa none; `operation=read` | `PageRead_Success_CountsPerVendor` (theory) |
| AC8 | Page read `Unreadable` (400/408, empty extract, Tavily `failed_results`) counts nothing | `PageRead_Unreadable_CountsNothing` |
| AC9 | Every concrete `KeyedWebSearchProvider` and `KeyedWebPageReader` overrides its credit rule or is in the dollar-billed set | `EveryKeyedVendor_DeclaresItsCreditRule` |
| AC10 | The instruments live on the `OtelSourceName` meter (so they are exported) | `Instruments_AreOnTheAppMeter` |
| AC11 | Chain behaviour is unchanged (bench, curated message) | existing `FallbackWebSearchTests`, `FallbackWebPageReaderTests`, `WebPageReaderTests`, `ExaWebSearchTests` |

## Quality gate checklist (from `.agentic/quality-gates.yaml` at e372475)
- [ ] `coverage_new_code_pct_min: 80`: `node .agentic/scripts/check-new-code-coverage.mjs`
- [ ] `cognitive_complexity_max: 15` (S3776, build error)
- [ ] `method_lines_max: 80` (S138, build error)
- [ ] `method_params_max: 11` (S107, build error)
- [ ] `e2e_failing_tests_max: 0`: CI jobs (no UI change expected)
- [ ] `vulnerable_packages: 0`: no new packages are expected (`System.Diagnostics.Metrics` is in the BCL)
- [ ] `dotnet format --verify-no-changes`

## Out of scope
- Vendor-reported usage: Tavily `include_usage`, Tavily `GET /usage`, Exa `costDollars`.
- A remaining-balance gauge (Firecrawl `GET /v2/team/credit-usage` poll).
- Dollar estimates for Exa.
- Any UI (usage dashboard, `/dashboard`), alerts or config-health changes.
- Per-user attribution of web-search spend.
- SearXNG, the DevHost fakes and Claude hosted web search.

## Review
Critic pass (fresh context) found no ADR contradiction, missing caller or tripped gotcha. Subclasses and construction sites are
complete (six vendor classes, built in `WebSearchChainRegistration.cs`), `LiveMetricExporter` handles `Counter<double>`, ADR 0170 is
free, and the AsyncLocal-scoped listener approach is sound. Three findings, all accepted and fixed above:
- **Medium:** the Step 4 verify filter `~Doc` missed the ADR link/numbering tests and matched ~20 unrelated classes. Replaced with
  an explicit filter.
- **Low:** a top-level `MetricCapture` would duplicate three private nested classes of that name. Renamed to
  `WebSearchMetricCapture`; Step 1 now says to force `WebSearchMetrics` initialisation before the listener starts.
- **Low:** `amended_by` lists must be appended to, not replaced. Step 4 says so.
No findings were rejected.

## Divergence from the plan (implementation, 2026-12-14)
- Exhausted is caught with `catch (WebSearchProviderException ex) when (ex.Kind == Exhausted)` and a bare `throw;`: a property pattern
  is not valid in a `catch` clause. Behaviour is as planned.
- Tests added beyond the AC table: `PageRead_Exhausted_CountsExhausted_AndRethrows` (reader side of AC6) and the blank-query and
  schema-drift cases as their own `[Fact]` (`Failures_SchemaDriftAndBlankQuery`) beside the `Failures_CountNothing` theory.
- Step 0: Tavily and Firecrawl rules were all confirmed on 2026-12-14; the Firecrawl search "Cost Implications" page was not opened
  separately (the billing page was). ADR 0170 says so.
- Full suite: 3 `LiveCopilotTests` fail with a `MissingMethodException` inside the GitHub Copilot SDK. They are outside this diff
  (Web/ only) but were not shown to fail on a clean `main` (they skip there). `CanvasQuestionWaitTests` and `OtelConfigurationTests`
  failed under full-suite load and passed in isolation.
