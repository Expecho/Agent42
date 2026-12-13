# Canvas

A canvas is a board that **agents outside Agent 42** can put widgets on (charts, tables, status, notes, diagrams, metrics, links) while you look at it. It is separate from chat: the chat never shows it. This page covers what exists today: the keyed MCP endpoint, the owner API, the `/canvas/` page, html widgets and uploaded images, and the read-only share link.

## The `/canvas/` page

Open `/canvas/` (or the link an agent's tool result returns, `/canvas/?canvas=<id>`). Pick, create, rename or delete a canvas at the top. Widgets appear and change live as agents write; drag a widget by its header and pull its bottom-right corner to resize, and the layout is saved when you let go. Drag the empty background to pan; Ctrl + scroll or the `+` / `-` buttons zoom, and the percentage button fits the canvas to the window width. You can move or delete any widget, whoever wrote it. Every widget carries a badge with who wrote it (you, an agent or a chat); two agents with the same name get a short id suffix so they stay apart.

The **Agents** button opens the drawer: create a canvas agent, choose which canvases it may write to (or all) and whether it may create canvases, replace its key, or delete it. The key is shown **once** with a copy button and the MCP URL; close the drawer or press "I have saved it" and it is gone.

An **html** widget is a full page an agent writes. It runs in a sandboxed frame served by `/api/canvases/{id}/widgets/{widgetId}/frame` under the same policy as chat artifacts: scripts run, but with no network access (no fetch, no form posts), no cookies or storage, and no way to read or change the page around it. It can embed an https page (a video or map), which makes your browser load that page. An **image** widget is either an https URL (your browser loads it from its host without sending a referrer) or an uploaded file: PNG, JPEG, GIF or WebP up to 1 MB, checked by its bytes, served from `/api/canvases/{id}/widgets/{widgetId}/image`. SVG is refused as an image; use a diagram or an html widget for vector graphics. Uploaded images count toward the canvas's 4 MB total and are deleted with their widget. Agent text is never inserted as HTML, except markdown, which is sanitised first and shows no images.

## Widget history and undo

Every widget keeps its **last 10 versions** (the current one and the nine before it). The history button (the circular arrow) in a widget's header opens a **History** panel listing the earlier versions, newest first, with who wrote each (you, an agent or a chat), its size and time, a **Preview** of the text, and a **Restore** button. Restoring does not rewind anything: it writes the old content back as a **new revision by you** (the widget's badge becomes "you"), and the version it replaced stays in the list, so a restore can itself be undone. Because you then own the widget, the agent that wrote it can no longer change it; it can still add widgets of its own. An uploaded image's earlier versions are listed and restorable but have no preview.

History is yours alone: agents and chats cannot read or restore it, it is never part of a share link, and nothing about it appears in the MCP tools. Earlier versions count toward the canvas's 4 MB and your 100 MB total, so a canvas of large widgets keeps fewer than ten (the oldest go first when a write would not fit) and deleting a widget or canvas frees its history too. The routes behind the panel are `GET /api/canvases/{id}/widgets/{widgetId}/history`, `GET .../history/{rev}/content` (plain text, text widgets only) and `POST .../history/{rev}/restore`. The number 10 is a default chosen without production data. See ADR 0166 (amendment: history/undo).

## Sharing a canvas

The **Share** button opens a panel for the open canvas. **Create link** gives you an address anyone can open **without signing in**: they see the canvas read-only, and it refreshes itself every few seconds as agents write (or live, see below). Copy it from the panel. **New link** replaces the address (the old one stops working at once) and **Stop sharing** switches the link off. Deleting the canvas also ends its link. A link shows only that one canvas, never your other canvases or your agents, and it shows who wrote a widget by name only.

By default the link **leaves out html and image widgets**. An html widget is code an outside agent wrote and an image widget loads from an address an agent chose, so on a public link they could show a stranger a lookalike sign-in page or track them with an image. Tick **Include html and image widgets** only for people you trust; unticking it takes effect on the viewer's next refresh (a few seconds, or within about a second of the next write on a live link). Even when included, an html widget runs in the same sandboxed frame as for you. The viewer is the page `/shared/canvas.html`; if someone polls a link too fast, the server asks them to slow down.

**Live updates on the share link (operator switch, off by default).** The viewer normally polls every few seconds. If the operator sets `Canvas__ShareLive__Enabled=true` (config key `Canvas:ShareLive:Enabled`), the viewer opens a server-sent-events stream instead and shows a new widget as soon as an agent writes it; it drops back to polling by itself if the stream does not work, so turning it on cannot break a link. The flag ships off because it is not yet known whether the production ingress passes an event stream on a public path: test it first with `curl -sN -H "Accept: text/event-stream" -D - "https://<host>/api/share/canvas/<token>/events"`, which should print `200`, `content-type: text/event-stream` and a `snapshot` event at once, then a keep-alive line about every 15 seconds. With the flag off that address answers 404, like any unknown link. Each link allows 3 open streams (100 in all), a stream is renewed every 10 minutes, and stopping or replacing a link, deleting the canvas or changing the html and image switch ends open streams: nothing further is sent after about a second, and a quiet stream notices within 5 seconds. A live viewer that stops hearing the server's heartbeat for 40 seconds falls back to polling by itself. See ADR 0166 (amendment: live share viewer).

## Pushing from a chat

You can ask a chat to put something on your canvas: tick **Canvas** in the chat's tools picker, then say what you want, for example "put a status card with the build result on my canvas" or "add this table to my canvas". The chat writes a widget as itself (its badge shows "chat") and replies with a link; opening it takes you to the canvas with that widget scrolled into view and highlighted. If the widget has been deleted since, you see a short notice and the canvas still opens. A chat can also list your canvases and update **its own** widgets later, but never edits widgets you or an agent wrote.

From a chat, **html and image widgets are not pushed**: a chat may have read web pages or email, and code or an image it chose should not land on your canvas. Markdown, text, status, link, table, chart, diagram and metric are fine. One reply can write at most 10 widgets or updates.

Like every tool, **Canvas** follows the tools picker's two halves of "never chosen": if you never saved a tool selection, it is on; if you ever pressed Save, it is off until you tick it. It is not offered in incognito chats, in GitHub Copilot chats or to fleet agents. See ADR 0166 (amendment: chat tools).

## Canvas agents and keys

You create **canvas agents**, one per outside tool (for example "Claude Code" or "build bot"). Each gets its own API key, shown **once** when you create or regenerate it, and a list of canvases it may write to (or all of them). Deleting an agent revokes its key at once. Several agents can write to the same canvas, and every widget shows which agent wrote it. The name comes from the key, so an agent cannot sign as someone else.

## Connect an agent

Point an MCP client (streamable HTTP) at `https://<your host>/api/canvas-mcp` and send the key in an `X-Api-Key` header. The tools are `canvas_list`, `canvas_get`, `canvas_create` (only if the agent is allowed to create), `canvas_add_widget`, `canvas_update_widget` and `canvas_remove_widget`. Their descriptions list the content format for each widget kind.

Widget kinds: markdown, text, status, url, table, chart, diagram, metric, image (an https URL, or a base64 upload in `imageBase64` instead of `content`) and html. A **metric** is one headline number: `{"label":"Tests failing","value":3,"unit":"tests","delta":-2,"good":"down","trend":[9,7,5,3]}` (`label` and `value` required; `value` and `delta` are a number or a string such as `"1.2 GB"`; `good` says which direction is good and colours a numeric `delta`; `trend` is up to 60 numbers drawn as a sparkline). It is pure data, shown on a share link even with the html and image switch off. Position is optional; the server places a widget where there is room. An agent can change or remove only its own widgets; you can change or delete anything.

## Limits

50 canvases and 20 agents per person, 100 widgets per canvas, 64 KB per widget (less for text and diagrams; a metric allows a 100-character label, a 40-character value or delta, a 16-character unit and 60 trend points), 60 writes a minute per agent key. Over-size content is refused, never cut short.

Across all of your canvases the content, earlier versions included, may total 100 MB, and your agents and chats together may make 600 writes an hour (your own edits are never rate limited). Past either limit a write is refused with a message saying what to delete or when to retry; deleting a widget or canvas frees space. The Canvas page shows your usage in the top bar (`GET /api/canvas-usage`). These two numbers are defaults chosen without production data and may change once there are measurements.

## Auto-delete of idle canvases

Each canvas has an **Auto-delete** choice in the top bar of `/canvas/`: **Never** (the default, nothing is ever deleted), or after **30, 90 or 365 idle days**. Idle means no write of any kind (a widget added, changed or moved, a rename) for that long. When you pick a preset the page shows a warning: the canvas **and all of its widgets are deleted**, and there is no undo. A canvas with a **share link** is never deleted while the link exists. A canvas written before this feature existed has no recorded last write and is left alone until its next write. The sweep runs a few times a day (a reminder per user, only while some canvas has a preset) and deletes exactly as the Delete button does, so its blobs, share link and storage quota go too. `PUT /api/canvases/{id}/retention` with `{"days": 90}` sets it; `GET /api/canvases` shows `retentionDays`. The windows are defaults chosen without production data. See ADR 0166 (amendment: retention).

See ADR 0166 for the design.
