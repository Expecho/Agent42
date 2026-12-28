# Virtual office

`/office/` is a **read-only live view of your agents at work**, drawn as a 3D office you can turn, pan and zoom. Open it from the sidebar footer (the isometric-box button, next to Canvas); the back arrow returns to the chat.

## What you see

- **Your stored agents** and **canvas agents** each have a desk. A tool call sends the avatar to a station: web search and page reading to the **library**, documents and past chats to the **files**, image generation to the **studio**, canvas tools to the **whiteboard**, tools from outside servers (MCP) to the **outside line**, everything else stays at the desk.
- **A fleet task** opens a team room; each team the planner starts gets a room of its own, agents sit in their room (six seats, then a "+N" badge), the judge walks to the room's review table, and a question the fleet asks puts an avatar at **your desk** with a "?" bubble. When the task finishes the rooms dim and go.
- **A canvas agent** that writes walks to the whiteboard; one that asks you a question waits at your desk with a "?" until you answer or decline.
- **A canvas agent's sub-actors** (a session with sub-agents, or several terminals on one key, each naming itself with an `actor`) get their own avatar named "Agent / actor". They appear on their first write, leave after ten idle minutes (the page drops them after eleven), or at once when the agent calls `canvas_retire_actor`. At most eight are drawn per key; a ninth still writes normally but has no avatar until a slot frees. Deleting the key's agent removes them.
- **Your Claude Code sessions** (with the [presence plugin](https://github.com/Expecho/Agent42/blob/main/tools/claude-code-plugin/README.md)) each get an avatar with a headset under the canvas agent whose key they use, named after the project folder: working at a station, thinking, **waiting** when it needs your permission or an answer, finished, failed. Subagents are a "+N" on the avatar, not avatars of their own. At most sixteen sessions per key. A silent session settles (thinking after 10 minutes, working after 30) and leaves after 30 idle minutes; one waiting leaves after two hours. An approved prompt shows "waiting" until the tool finishes, and an interrupt is only seen at your next message.
- **A background run** is its own avatar that walks out the door and comes back (with an alert if it failed).
- A failed turn shows an alert bubble ("!") for ten minutes or until the next turn. Nothing for a while: the avatar settles, and now and then wanders to the coffee machine (not with reduced motion).
- **Speech balloons** (client-side flavour only): a working avatar now and then says what it is up to, picked from fixed phrases per station (library, whiteboard, ...); an idle one muses (coffee, a joke), and two idle avatars in the lounge answer each other. The phrases live in `office.js`; no agent content ever reaches a balloon.
- **Life in the office** (all client-side except one station): clicking an avatar opens a card (state, doing, last heard, busy turns since the page opened, an Open link); a busy agent's desk glows (1, 3, 6 turns); an agent holds a prop at its station; a fleet agent finishing throws confetti, a finished turn sparkles, a failure shakes; the light follows the viewer's clock (`?tod=day|dusk|night` forces it); an office cat wanders and naps in the lounge; the coffee machine now and then breaks; December gets a tree and October pumpkins (`?season=` forces one). `ask_agent` now sends the caller to a **meeting table** (the one server change: `OfficeStations.Meeting`, mapped from the tool name only).

Click an avatar to open what it is doing: that conversation for chat and background avatars (one that has not run yet opens the app), `/fleet/?task=...` for fleet work, `/canvas/?c=...&w=...` for canvas.

**Under it, the timeline** keeps the last **7 days** (at most 1000 entries), newest first and grouped by day: who **started**, is **waiting**, **finished** or **failed**, with an Open link. A canvas agent only appears when it asks a question, and an avatar that goes silent leaves no "finished". **Clear** removes it all, after a confirmation in the page. It is written in batches, so a new entry can take half a minute to show.

**The sidebar lists who is in** (in the drawer on a phone): the ones waiting for you first, then failures, working, away, done and idle, with how long they have been so (not for idle ones) and an Open link. Sub-actors sit under their key's agent. A click opens the agent's card, and in the 3D view turns the camera to it.

The 3D view needs **WebGL**. Without it, if it fails to load, or if the browser drops the graphics context, the page shows the List view and says why.

**List** switches to a table of the same data (agent, kind, state, doing, link), the default on a small screen and what a screen reader gets; a live region announces only "waiting" and "failed" changes. With `prefers-reduced-motion` avatars jump instead of walking, nothing moves on its own, and a frame is drawn only when something changes. Nothing is drawn while the tab is hidden or the List view is shown.

## What it never shows

Only names, tool names, event types and fixed words travel to the page. Never a prompt, a reply, a tool's arguments or result, a task's text, a fleet question, an error message or a canvas widget's content. Incognito chats and agent evals do not appear. A plain chat in the app has no avatar. The timeline stores the same names, fixed words, tool names and links (a Claude Code session's name is its project folder), for your eyes only.

## Limits (v1)

- The avatars are **live state in the server's memory**: after a restart the office starts empty and fills as things happen (the timeline is stored and stays). An open canvas question only reappears when its agent next writes.
- The timeline is best effort: with more than one replica an entry can be missed or doubled, a crash loses the last unwritten seconds, and what a run reports while the server is shutting down (such as "failed" for an interrupted turn) can be lost. A fleet task's own end is listed as "Fleet task".
- Work with no stored agent shows on the avatar of the channel it came through (Telegram, Slack, Discord, Signal, Reminders, Mail, API), which leaves ten minutes after it settles. A stored agent's work shows on its own avatar. A plain chat in the app, and the turn that reports a fleet task or background run back into its chat, show nothing. Inbound email counts as API.
- One viewer cap: four open office tabs per user.

## For developers

- **Presence route** (ADR 0184): `POST /api/canvas-mcp/presence` with a canvas key in `X-Api-Key`, body at most 2 KB: `event` (`session_start`, `session_end`, `prompt`, `tool_start`, `tool_end`, `waiting`, `subagent_start`, `subagent_stop`, `turn_end`, `turn_failed`, `compact`), `session` (8 to 64 letters, digits, dashes), and optionally `client`, `tool`, `subagent`, `repo`, `wait` (`permission`, `input`), `at` (unix ms). 204, 400, 401 or 429 (600 tool and subagent events, 120 others, per key per minute). Nothing else in the body is read. Any client can use it; only Claude Code has a plugin.
- Decision and rationale: ADR 0173, ADR 0183 for the three.js renderer, ADR 0184 for sessions. Backend in `src/Agent42.Backend/Office/` (`OfficePresenceHub`, `OfficeRoster`, `OfficeFleetMapper`, `OfficeChatMapper`, `OfficeStationMap`, `AgentApi.Office.cs`); frontend in `src/Agent42.Backend/wwwroot/office/`: `office.js` (stream and state), `roster.js` and `scene-proxy.js` are classic scripts; `office-scene.js` is a module that loads `scene/` (`layout.js` floor plan and pathfinding, `renderer.js`, `furniture.js`, `characters.js`, `labels.js`).
- three.js is vendored (`wwwroot/office/vendor/`). To upgrade or export another class: edit `tools/office-vendor/` (`package.json` pin, `entry.js`), run `npm ci && npm run build` there, point the imports in `scene/` at the new file name and commit the output.
- Producers report through an optional `IOfficeActivity`; hosts call `AddOffice()` after `AddCanvasService()`.
- Offline demo: `Office__DemoFeed=true dotnet run --project tools/Agent42.DevHost` plays a scripted loop for `local-dev` (`Office__DemoStepMs` sets the pace); the Playwright `office.spec.mjs` runs against it.
- Endpoints: `GET /api/office/snapshot`, `GET /api/office/stream` (SSE: `snapshot`, `signal`, `ping`, `resnapshot`), `GET` and `DELETE /api/office/timeline`. `OfficeTimelineRecorder` writes every 15 s (`Office:TimelineFlushMs`) to `IOfficeTimelineGrain`.
