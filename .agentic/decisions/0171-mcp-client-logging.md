---
id: 0171
date: 2026-12-14
status: accepted
tags: [mcp, logging, observability, no-migration]
supersedes: []
amends: []
extends: [0070, 0166]
---

# MCP server: log which client calls it

## Context
`/api/agent-mcp` and `/api/canvas-mcp` are public paths behind an API key, and nothing recorded which client (Claude Code, Cursor,
a script) was calling. The transport is stateless (ADR 0070), so the SDK only learns `clientInfo` on the `initialize` request.

## Decision
- Both key gates call `McpClientLog.Log`: one Information line per request with the `User-Agent`, `MCP-Protocol-Version`, the
  resolved agent id (or `-`) and whether the key was accepted. Rejected requests are logged too.
- A message filter (`WithMessageFilters` on the single MCP server) logs the SDK's `clientInfo` name and version on `initialize`
  and on any request carrying the per-request `_meta` clientInfo of the 2026-07-28 protocol revision.
- Both values are caller-controlled: control characters are stripped and the length is capped. They are diagnostics, never
  authorization. The API key is never logged.

## Consequences
A `tools/call` under the older handshake has no `clientInfo` on a stateless server, so it is identified by its User-Agent line only.
No stored data changes.
