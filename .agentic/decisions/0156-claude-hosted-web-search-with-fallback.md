---
id: 0156
date: 2026-11-28
status: accepted
tags: [web-search, anthropic, claude, tools, egress, fallback, no-migration]
supersedes: []
amends: [0103, 0011]
extends: [0015, 0013, 0155]
amended_by: [0157]
---

# Claude uses Anthropic's hosted web search, with automatic fallback to the function

## Context
A Claude model reached the web through the `web_search` function shim (SearXNG, or the ADR 0155 chain). Anthropic offers its own
server-side web search tool. ADR 0015 did this for OpenAI's Responses API (`SupportsHostedTools`), and ADR 0103 listed Claude's
server tools as out of scope. This ADR brings web search in. The user asked for it default ON, with an automatic fallback when
Anthropic rejects the tool.

## Decision
1. **Default ON for every Anthropic-kind model that supports tools**, with **automatic fallback**: on a classified rejection the
   request is retried once without the hosted tool, the `web_search` function stays in the request so the model uses it, and
   hosted search is remembered as unavailable for an hour.
2. **The swap is at the provider boundary, below the function-invoking layer.** `AnthropicHostedWebSearchChatClient` replaces the
   `web_search` function with `HostedWebSearchTool` per request. The grain keeps registering the shim, so the fallback needs no
   second tool path and the shim's URL bookkeeping still works. Registering both would give the model two `web_search` tools.
3. **Flag-gated.** The chat grain sets `HostedWebSearchFlag` (in `ChatOptions.AdditionalProperties`, the `PromptCacheKey` shape)
   from the new `ModelCapabilities.SupportsHostedWebSearch`. The wrapper strips it on every call. Without it, nothing changes:
   the fleet (ADR 0097 d4 refuses hosted tool kinds) and any other caller of the Claude client are untouched.
   `SupportsHostedTools` keeps meaning OpenAI's Responses tools and stays false for Claude.
4. **Interactive turns only.** Hosted search is billed per search on the user's own key and no `max_uses` is set, so the wrapper
   also requires `TurnContext.CurrentOrClosed.Interactive` (CLAUDE.md rule 6). Stored agents and `/api/agent-run`, the research
   agent, reminders and inbound email (untrusted input, ADR 0096) keep the shim and so the ADR 0155 chain. The fleet gets the
   closed context, so it is excluded twice.
5. **Result URLs become fetchable.** `read_web_document` says a URL must be one that came back from `web_search`. On the hosted
   path nothing calls the function that remembers them, so the stream projection remembers the URLs of
   `WebSearchToolResultContent` (the search results), never a URL in answer text or a citation (ADR 0011/0067 allowlist rule).
6. **The bench is keyed by provider identity, not by model.** A rejection is a property of one Anthropic organization and its
   Console setting, so the key is `kind|endpoint|` plus a short hash of the API key (never the key, never logged). The
   `kind|endpoint|model` key of `ReasoningSummaryFallbackChatClient` is right for a model property and wrong here: one user with web
   search off would turn it off for everyone.
7. **A rejection is an HTTP 400 or 403 whose message names web search and says it is unavailable** ("not enabled", "not supported",
   ...). Naming the tool alone is not enough: a 400 about malformed server-tool history also names it. In-band `web_search_tool_result_error` results (HTTP 200:
   `too_many_requests`, `max_uses_exceeded`, `unavailable`, ...) are not rejections: no retry, no bench; the model sees the error.
8. **Server-tool blocks are not persisted.** `StripReasoningFromStorage` also drops `WebSearchToolCallContent` and
   `WebSearchToolResultContent` (one shared `IsLiveOnly` predicate, so the fleet analyzer's use is unchanged). The SDK drops them on
   replay anyway (measured), so storing them only spends the 2 MB session item (ADR 0004). The answer text and its citation
   annotations stay.
9. **Kill switch:** `WebSearch:AnthropicHosted` (blank or garbage means on; only a value that parses as false turns it off),
   set by the `WEB_SEARCH_ANTHROPIC_HOSTED` repo variable / compose env.
10. **Known limits:** the swap matches the function by name, so a user's own MCP tool named exactly `web_search` would be replaced
    (MCP tool names are normally prefixed). The fleet analyzer's storage filter now also drops the server-tool types, which the fleet
    never produces.

## Anthropic facts (docs read 2026-11-28; the SDK is `Anthropic` 13.12.0)
| | |
|---|---|
| Tool the SDK sends | `{"name":"web_search","type":"web_search_20250305"}` (measured on the stub). The docs list newer versions (`web_search_20260209` dynamic filtering, `web_search_20260318`); not used. |
| Models | The docs list every current Claude model and say the tool is available on every model. |
| Console | Enabled by default; an org admin can disable it at `platform.claude.com/settings/capabilities`. |
| Rejection | "fails with a 400 `invalid_request_error` that says web search is not enabled". **The exact message is not documented**, and neither is the unsupported-model status. So the classifier matches a 400/403 whose `ApiMessage` or body names web search (`web search` / `web_search`). This is a guess to confirm with the live check. |
| `pause_turn` | "The API can pause a long-running search turn"; the client "send[s] the paused assistant message back unchanged". Not handled here: how the SDK and M.E.AI surface it is unverified (live check). |
| Usage | `usage.server_tool_use.web_search_requests`; surfaces as `UsageDetails.AdditionalCounts["WebSearchRequests"]`. A failed search is not billed. |
| Price | $10 per 1,000 searches, plus the result tokens as input. Not shown in the usage dashboard (follow-up). |
| In-band errors | `web_search_tool_result_error` with `error_code` `too_many_requests`, `invalid_tool_input`, `max_uses_exceeded`, `query_too_long`, `request_too_large`, `unavailable`, inside a 200. |
| `max_uses` | Optional; not set. |

Streaming spike (stub transport, SSE shaped from the docs): the SDK maps `server_tool_use` to `WebSearchToolCallContent`,
`web_search_tool_result` to `WebSearchToolResultContent` (result URLs as `UriContent`, the encrypted payload is not surfaced) and
`citations_delta` to a `CitationAnnotation` on the answer text. **It throws `'web_fetch_requests' cannot be absent` when
`usage.server_tool_use` has only `web_search_requests`**: the SDK's generated type treats the field as required, so the real API is
expected to send it, but this was **not verified against the live API**, and the docs example shows only `web_search_requests`. The
docs do not document `citations_delta` in streaming at all. The stub JSON is written from the documentation, not captured, so every
shape here is unproven against the real service until the live check.

## Consequences
- **Billed per search by Anthropic**, counted in `WebSearchRequests`, on the user's own key. Per-search cost in the usage
  dashboard is a follow-up.
- **Egress (ADR 0013):** the query goes to Anthropic, which already holds the whole conversation (ADR 0103), so this is not a new
  destination; recorded in the ADR 0013 chain regardless. The query no longer goes to SearXNG or the ADR 0155 providers on
  interactive Claude turns.
- Interactive Claude turns no longer use the ADR 0155 chain; every other entry point still does.
- **No persisted-state change** (CLAUDE.md rule 2): no new grain-state field. `SerializedSession` is an opaque JSON string, so the
  Cosmos `$type` proof does not apply; the stored session simply loses blocks it never needed.
- **Divergence from the plan:** the kill switch travels `ModelProvidersRegistration` → `MultiProviderChatClientFactory` /
  `UserChatClientFactoryProvider` constructors, not through `ModelProviderBuilder` → `Provider.Anthropic`, because
  `UserProviderResolver` builds per-user providers with an empty configuration, so a builder parameter would never see the setting.
  The wrapper is applied in `MultiProviderChatClientFactory.Build` (which has the logger and the provider options), outside
  `AnthropicCompatibilityChatClient`, not inside `Provider.Anthropic`.

## Alternatives considered
- **A per-model opt-in flag.** Rejected by the user's choice: default ON with automatic fallback.
- **Registering both the hosted tool and the function.** Rejected: two tools named `web_search` (the HostedWebSearchTool name
  collision gotcha).
- **Doing the swap in `BuildAgent`'s tool list.** Rejected: the fallback would need a second tool path and a rebuilt agent.
- **A model-keyed cooldown.** Rejected: see Decision 6.
- **Hosted search on every entry point.** Rejected: unattended and untrusted paths would spend the user's searches.
