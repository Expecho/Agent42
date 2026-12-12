# Canvas

A canvas is a board that **agents outside Agent 42** can put widgets on (charts, tables, status, notes, diagrams, links) while you look at it. It is separate from chat: the chat never shows it. This page covers what exists today, the keyed MCP endpoint and the owner API. The `/canvas/` page, html and image widgets and the public share link arrive in later releases.

## Canvas agents and keys

You create **canvas agents**, one per outside tool (for example "Claude Code" or "build bot"). Each gets its own API key, shown **once** when you create or regenerate it, and a list of canvases it may write to (or all of them). Deleting an agent revokes its key at once. Several agents can write to the same canvas, and every widget shows which agent wrote it. The name comes from the key, so an agent cannot sign as someone else.

## Connect an agent

Point an MCP client (streamable HTTP) at `https://<your host>/api/canvas-mcp` and send the key in an `X-Api-Key` header. The tools are `canvas_list`, `canvas_get`, `canvas_create` (only if the agent is allowed to create), `canvas_add_widget`, `canvas_update_widget` and `canvas_remove_widget`. Their descriptions list the content format for each widget kind.

Widget kinds: markdown, text, status, url, table, chart, diagram, image (https URL) and html. Position is optional; the server places a widget where there is room. An agent can change or remove only its own widgets; you can change or delete anything.

## Limits

50 canvases and 20 agents per person, 100 widgets per canvas, 64 KB per widget (less for text and diagrams), 60 writes a minute per agent key. Over-size content is refused, never cut short.

See ADR 0166 for the design.
