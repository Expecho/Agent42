---
id: 0159
date: 2026-11-29
status: accepted
tags: [web-search, exa, egress, per-user, no-migration]
supersedes: []
amends: [0155, 0157]
extends: [0013]
amended_by: []
---

# Web search: Exa as a third keyed provider

## Context
ADR 0155 built the chain with Tavily and Firecrawl in front of the SearXNG sidecar, and ADR 0157 let each user bring their own
keys. Both vendors' free tiers are small (about 1,000 credits a month), and users asked for another provider with a free tier.
Exa has a recurring free allowance, takes one JSON POST and returns title, url and a short highlight, which is the same shape
as the other two.

## Decision
1. **A third `IWebSearchProvider`, `ExaWebSearch`** over `POST https://api.exa.ai/search`. Cheapest useful mode: one
   two-sentence highlight per result as the snippet, no page text, no summary (page reading stays removed, ADR 0125). The key
   travels in the `x-api-key` header, never the URL. Out of credits is 402; 401/403/429/5xx classify as for the others.
2. **Same plumbing as ADR 0155/0157.** Name `exa` in `WebSearchProviders` and `WebSearchChainRegistration.ParseOrder` (default
   order `tavily,firecrawl,exa,searxng`), a named client with the resilience pipeline removed (CLAUDE.md rule 8), an operator
   key `WebSearch:Exa:ApiKey` (read from config; no Bicep or workflow secret yet, so it is set as an env var or user secret),
   and the user's own key as `ExaKeyCiphertext`, a trailing `[Id(5)]` with a default, so no migration (rule 2).
3. **Existing saved orders** get `exa` appended after SearXNG (`WebSearchPlan` appends missing providers, switched on). It is
   inert until the user adds a key, and they can move it up.
4. **Egress (ADR 0013 extension).** A key for Exa, from the operator or the user, sends search queries to Exa. The privacy page
   and `docs/features/web-search.md` say so.

## Consequences
- The vendor payload shape was taken from third-party summaries of Exa's docs; confirm 402 and the highlight fields with one
  live call before relying on it (the unit tests pin the assumed shape, not the vendor).
- Adding a fourth keyed provider should replace the per-provider switch statements with a table; three is still fine.
