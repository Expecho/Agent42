---
id: 0170
date: 2026-12-14
status: accepted
tags: [web-search, telemetry, tavily, firecrawl, exa, metrics, no-migration]
supersedes: []
amends: [0155, 0160]
extends: [0009, 0010, 0157, 0159]
---

# Web search: count estimated vendor credits, requests and out-of-credit refusals on the app meter

## Context
The operator cannot see how fast the hosted web-search keys (Tavily, Firecrawl, Exa) are being spent. The only signal is the
chain benching a provider once it is already out of credits (ADR 0155). The free tiers are small (about 1,000 credits a month,
ADR 0159), so consumption should be visible before the bench kicks in.

## Decision
Three counters on the meter named `LiveTelemetryCaptureExtensions.OtelSourceName` (already exported, so no registration change),
all tagged `provider` (`tavily`|`firecrawl`|`exa`), `operation` (`search`|`read`) and `key` (`operator`|`user`):
- `websearch.credits` (`Counter<double>`, `{credit}`): an **estimate** from checked-in per-vendor rules.
- `websearch.requests` (`Counter<long>`, `{request}`): a vendor 2xx that produced our result (an empty result list counts).
- `websearch.exhausted` (`Counter<long>`, `{failure}`): the vendor's out-of-credits statuses (Tavily 432/433, Firecrawl and Exa 402).

Credits come from a `protected virtual SearchCredits(take)` / `ReadCredits` on the keyed base classes (default 0 = "no credit
measurement", the request is still counted). The exhausted exception is counted and rethrown unchanged, so the chain's bench and
curated message do not change. A reflection test requires every concrete keyed vendor to override its rule or be in the
dollar-billed set (Exa), instead of a gotcha entry.

Credit rules, re-read on 2026-12-14:

| Operation | Tavily | Firecrawl | Exa |
|---|---|---|---|
| Search | 1 per basic request | 2 per started block of 10 results | none |
| Read | 0.2 per successful URL (1 per 5, basic) | 1 per page | none |

Sources, read 2026-12-14: the Tavily rows come from https://docs.tavily.com/documentation/api-credits (basic search 1 credit per
request; basic extract 1 credit per 5 successful URLs, failed URLs free; one stray "2 credits" line on that site contradicts its own
per-endpoint numbers, and the per-endpoint figure is used). The Firecrawl rows come from https://docs.firecrawl.dev/billing (search 2
credits per 10 results, rounded up per started 10; scrape 1 credit per page, add-ons extra). The Firecrawl search "Cost Implications"
page was not opened separately, and the billing page agrees with the ADR 0155 value.

Tags never carry a query, URL, key, key-identity hash or user id.

## Alternatives considered
- **Vendor-reported usage** (Tavily `include_usage` and `GET /usage`, Exa `costDollars`) — needs an extra call or response parsing
  that can drift; not chosen for now.
- **Polling Firecrawl `GET /v2/team/credit-usage` as a balance gauge** — needs a background tick, and with per-user keys it
  would poll with users' secrets.
- **One mixed-unit counter** — credits, requests and dollars do not add up.
- **Exa credits in dollars** — Exa bills in dollars, and `costDollars` was explicitly not chosen, so Exa gets a request count only.

## Consequences
- The operator can chart credit use per vendor, per operation and operator vs user keys, from the existing OTLP export.
- Credits are an **under-count** when the vendor bills something we do not count (non-2xx other than exhausted, a timeout, an
  `Unreadable` page); the instrument description says so.
- A vendor changing its pricing needs a one-line edit to its rule; nothing detects drift.
- Per-user attribution, a remaining-balance gauge and any UI are out of scope.
