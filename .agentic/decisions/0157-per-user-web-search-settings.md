---
id: 0157
date: 2026-11-28
status: accepted
tags: [web-search, settings, per-user, secrets, egress, turncontext, no-migration]
supersedes: []
amends: [0155, 0156]
extends: [0013, 0018, 0019, 0106]
amended_by: [0159]
---

# Web search: per-user order, API keys and Claude hosted switch

## Context
ADR 0155 made the web-search chain (Tavily, Firecrawl, then SearXNG) operator-level and put per-user keys explicitly out of scope.
The project has no operator model for providers (ADR 0019): users bring their own. The user wants to own the order of the search
vendors, their keys, and whether Claude's hosted search (ADR 0156) is used.

## Decision
1. **Per user.** A new `IUserWebSearchConfigGrain` (key = user id, state `"websearch"` on the shared `agent-state` provider) stores
   an ordered list of `{Provider, Enabled}`, the Tavily and Firecrawl key **ciphertext**, a `HostedClaude` flag (default true) and a
   `Version` bumped on every write. The shape follows `UserProviderConfigGrain` (ADR 0018). New fields are trailing `[Id(n)]`.
2. **The operator config stays as the fallback.** Order = the user's saved order, else `WebSearch:Providers`. Key per provider =
   the user's key, else the operator's. A provider that is enabled but has no effective key is skipped (zero calls). With nothing
   saved and no operator keys the result is the bare SearXNG, as before.
3. **SearXNG is orderable and toggleable (amends 0155 d5 "always last").** It is still **never benched** and still runs under its
   own 10 s client timeout, not the hosted budget. It may be disabled only while at least one enabled keyed provider has an
   effective key; otherwise it stays on. Enforced in the API (400) and again in the resolver (force on), because a key can be
   deleted later.
4. **A seam, not a signature change.** `IWebSearch.SearchAsync` still has no user. `IUserWebSearchResolver.ResolveAsync(userId)`
   returns the user's chain; `WebTools` and the fleet tool resolve **per call** (version poll + cache by `(userId, version)`), never
   at activation. The default resolver (registered with `TryAdd` by `AddAgent42Silo`) returns the singleton `IWebSearch`, so
   DevHost and test silos need no change (ADR 0105).
5. **Per-identity cooldowns.** A provider has a `BenchKey` (default its name; a per-user keyed provider is `name|<12 hex of SHA-256
   of the key>`, the `HostedWebSearchAvailability.IdentityOf` precedent). One user's rejected key never benches another user.
   Expired entries are evicted when benching. The hash is never logged, tagged or shown; config health looks up plain names only.
6. **Claude hosted switch is per run (amends 0156 d3/d4, follows 0106).** `TurnContext.HostedWebSearchAllowed` is filled by the grain
   from one resolver read per turn; the closed context is **false** (fail closed). `AnthropicHostedWebSearchChatClient` requires
   `Interactive && HostedWebSearchAllowed` besides the flag. The operator kill switch `WebSearch:AnthropicHosted` still wins.
7. **Keys are write-only.** Encrypted with `IProviderSecretProtector` (the model-provider Data Protection purpose is reused on
   purpose: one key ring, one rotation story) before the grain. Responses carry `hasKey` and `operatorKey` (a bool), never a value.
   Base URLs are constants, so a per-user key is not an SSRF sink.
8. **Egress (ADR 0013 extension).** A user key sends that user's queries to the vendor under the user's own account. Unattended
   paths (stored agents, `/api/agent-run`, reminders, inbound email, fleet) run on that user's grain and spend that user's credits;
   inbound email is untrusted input spending the user's credits, the same exposure as the operator key today.
9. **Fail closed on a settings read.** If the hosted-switch read fails at the start of a turn, the turn uses the `web_search` function and a warning is logged; the user's "on" is ignored for that turn only.
10. **Out of scope:** a per-user health view, a "test key" button, new vendors, Claude hosted search as an orderable chain member.

## Consequences
- `AddWebSearchChain` registers both vendor named clients unconditionally, each with the retry pipeline removed (rule 8).
- No migration: an absent state reads as `UserWebSearchConfig.Empty`.
