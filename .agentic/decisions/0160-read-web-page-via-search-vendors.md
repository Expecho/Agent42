---
id: 0160
date: 2026-11-30
status: accepted
tags: [web-search, tools, egress, tavily, firecrawl, exa, fleet, no-migration]
supersedes: []
amends: [0125, 0066, 0067, 0097]
extends: [0013, 0126, 0155, 0157, 0159]
amended_by: [0164, 0170]
---

# `read_web_page`: read an HTML page through the keyed web-search vendors

> **Amended by [ADR 0164](0164-per-user-opt-out-of-the-fetch-allowlist.md) (2026-12-08).** A user may switch off the exact-URL fetch allowlist for browser and chat-gateway turns and fleet tasks; a host pre-check and the connect-time guard stay. The default is still strict.

## Context
ADR 0125 removed `fetch_web_page` and context.dev with no replacement, because a separate paid scraper was the cost
problem. Since then ADR 0155/0157/0159 put Tavily, Firecrawl and Exa keys (operator or per user) behind web search. Those
vendors can also fetch and clean a page, so the cost argument no longer holds: the keys are already there. Search snippets
alone are often not enough to answer.

## Decision
1. **A `read_web_page(url)` tool** reads one ordinary web page in full. The vendor fetches and cleans it; **our container
   never dials the URL**, so `PrivateAddressGuard` does not apply (there is nothing to guard on our side). `read_web_document`
   still rejects `text/html` and stays the only in-container fetch.
2. **Gating.** No picker row. `ToolCatalog.ToolNameToKey["read_web_page"] = WebSearch` (ADR 0126 companion key): it is on
   exactly when web search is on. It is additionally **hidden from the model when the user's effective plan has no active
   keyed provider** (SearXNG only). Rejected: always register and answer "needs a key".
3. **Hiding is per request, not per build** (the ADR 0156 shape). `BuildAgent` runs at activation and key changes are
   resolved per call; rebuilding `_agent` under a second in-flight run would break rule 6. The grain registers the function,
   sets a `ChatOptions.AdditionalProperties` flag (`WebPageReaderFlag`) and records `TurnContext.WebPageReaderAvailable` at
   each run start from one resolver read (fail closed). A Backend `WebPageReaderGateChatClient` below the function-invoking
   layer strips the flag and removes the tool when it is flagged and unavailable. Unlike hosted Claude search, availability is
   **not** limited to interactive turns: credit cost is per page and bounded by the model's calls. In DevHost and test fakes
   the Backend pipeline is bypassed, so the tool is always visible there.
4. **URL rule: the exact-URL allowlist `read_web_document` uses** (`FetchableUrlList.IsFetchable`): a URL from a `web_search`
   result in this conversation, one the user typed, or one an opted-in MCP server seeded (ADR 0067). Rejected: any URL,
   because it reopens the "put the conversation in a query string" exfiltration path, now through the vendor. URLs found
   inside returned page text are never added (ADR 0067's rule). The rule lives in the tool **descriptions** and refusal text,
   not only in `SKILL.md`.
5. **Providers.** The user's web-search order (ADR 0157), keyed providers only, falling back to the next. **The bench is
   shared with search** (same `WebSearchCooldowns`, same `BenchKey`): a key out of credits for search is out for reading.
   Rejected: a fixed order. A provider-level failure (401/403, out of credits, 429, 5xx, timeout) benches and moves on. A
   **per-URL failure** (vendor answered 2xx but could not read this page) does not bench; the next provider tries this URL
   (Firecrawl renders JS). All failed → one curated message (names and kinds only, never a response body).
6. **Vendor calls.** Tavily `POST /extract` (`extract_depth: basic`, markdown; out of credits 432/433), Firecrawl
   `POST /v2/scrape` (`formats: [markdown]`; 402), Exa `POST /contents` (`text.maxCharacters`; 402). Page reading gets its own
   named clients with a **30 s timeout** and the resilience handlers removed (rule 8); the 6 s search clients stay as they
   are. Cost per page: Tavily 1 credit per 5 successful URLs (basic), Firecrawl 1 credit per page
   (docs.firecrawl.dev/billing), Exa about $1 per 1,000 pages of text.
7. **Cap (rule 5).** The result is persisted into the 2 MB session (ADR 0004). `WebToolLimits.MaxPageTextLength` = 8 KB of
   page text, truncated with a marker. The payload is `{ url, title, text, truncated, note: "UNTRUSTED ..." }`.
8. **Fleet included (amends 0097).** The fleet regains page reading with a **new per-task allowlist** on its one
   `FleetWebTools` instance, fed by that task's own `web_search` results and URLs in the task request. Availability is decided
   at build time (`FleetToolCatalog.BuildAsync`): `web_search` enabled and the owner has a reader. A key change mid-task is
   not picked up; the tool still resolves its reader per call, so a deleted key fails soft. `read_web_page` is a reserved
   name, so an MCP tool cannot shadow it. **A chat-started task (`OriginConversationId` set, ADR 0115) seeds nothing from its
   request**, because the model wrote that text and a prompt-injected result could otherwise plant `https://x/?q=<conversation>`;
   only a task the user typed on `/fleet/` seeds from its request. The fleet cuts the serialized payload at twice the page cap as a
   safety net (JSON escaping can exceed 8 KB), so an oversized result can end mid-string.
9. **Copilot chats drop it by name** in `CopilotFunctions`, as `read_web_document` is. Copilot has its own built-in URL tools
   (ADR 0107) and its tool set bypasses the chat-client pipeline, so a registered-but-possibly-dead tool is worse than none.
   Fleet Copilot agents use the fleet catalog, not this path.
10. **Hosted models (Responses API).** `web_search` becomes a hosted tool that never feeds the allowlist, yet `read_web_page`
    is registered on both branches: there it can read only URLs the user typed (hosted Claude search remembers its result URLs).
11. **Incognito is allowed.** Nothing durable is written (unlike `read_web_document`, which ingests chunks); the result lives
    in the ephemeral session.

## Egress (ADR 0013 extension)
A vendor that already receives search queries now also receives the **URL of each page read**. Those URLs come from the
allowlist (a URL a search engine or the user produced, not model-authored). Page content flows vendor → us. `privacy.html`,
the consent line in Settings and `docs/features/web-search.md` say so.

## Exposure (stated, accepted)
- Inbound-email and agent-run turns can put attacker-authored URLs into the allowlist through user text
  (`RememberFromUserText`), and a vendor then reads them. This is the exposure `read_web_document` already has; it is now a
  third-party read with **no SSRF guard**, because we never dial the URL.
- ADR 0077: chat spans of a page read carry page text; the existing non-owner redaction covers it.

## Consequences
- Request and response shapes were taken from vendor docs on 2026-11-30; the unit tests pin the assumed shape, not the vendor.
  A live check with real keys is a post-merge manual step.
- Accepted deviations: the operator `IWebPageReader` is registered only when an operator key exists (no key, no tool); HTTP 400 (and
  Firecrawl 408) count as per-URL `Unreadable`; payload property names are PascalCase like `BuildWebDocumentPayload`; the fleet shares the
  chat tool's description, which also mentions MCP-seeded links the fleet never has (its refusal text is fleet-specific).
- No new persisted grain field (availability is per run; the allowlist reuses the existing lists), so no migration.
- Adding a fourth vendor should turn the per-vendor reader classes into a table.
