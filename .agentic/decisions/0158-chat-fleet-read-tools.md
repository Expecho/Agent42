---
id: 0158
date: 2026-11-28
status: accepted
tags: [fleet, tools, chat, copilot, untrusted-input, pagination]
supersedes: []
amends: [0115]
extends: [0102, 0115, 0122]
amended_by: []
---

# Chats can list a fleet task's history and read its events and files

## Context
A chat has two fleet tools under the `fleet` key (ADR 0115): `start_fleet_task` and `get_fleet_task`, which returns the status
and the result cut to 12,000 characters. The chat could not look at what the team wrote or did, and could not find a task id
the user had not pasted. The analyzer (ADR 0122/0123) already has user-scoped, capped, data-framed readers on the
`IFleetLauncher` port, but only on the `/fleet/` panel's kind.

## Decision
1. **Three read-only tools, same key.** `list_fleet_task_history`, `read_fleet_task_events` and `read_fleet_task_files` join
   `start_fleet_task` and `get_fleet_task` under the `fleet` key. No new selectable key, so rule 11's "lands OFF" trap does not
   apply anew: a user with `fleet` ON (or a null selection) gets them. The names differ from the analyzer's because a tool name
   maps to one key. Rejected: a separate `fleet_read` key (reading without starting has little use in a chat, the consent is the
   same, and it adds a picker row).
2. **Reuse the port.** Events and files call the analyzer's `ReadEventsAsync` / `ReadWorkspaceAsync`. The one new member is
   `IFleetLauncher.SearchAsync(userId, conversationId, search, status, limit)`: it filters the user's tasks by request or result
   text and status, and each row carries the finished time, agent count, whether THIS conversation started the task, and a
   200-character result preview. The user id is the grain's, never an argument. Any of the user's tasks can be read, not only
   ones this chat started (as `get_fleet_task` already does).
3. **The model resolves an unclear id itself.** The history tool's description says to call it whenever the id is missing or
   ambiguous, never to guess, and to ask the user only if several rows fit. Every other read tool's description points at it.
   Rejected: read tools that take a free-text task description (fuzzy matching inside each read hides which task was read).
4. **Chat-side caps.** Events default to 20 per page and at most 40 (the analyzer's are 40 and 100); history 10 and 25.
5. **Pagination fix (also fixes the analyzer).** `FleetAnalysis.Page` computed its "More: afterSeq=" pointer before
   `WrapAsData` cut the body at 12,000 characters, so a full page lost its tail and the pointer skipped those events. The page
   now stops adding events once the body would pass the cap, and the pointer names the last event actually included.
6. **Not offered to Copilot chats.** The three names are in `IsExcludedFromCopilot` (ADR 0122 decision 5): what they read is
   attacker-influenceable (workspace files are agent-written, often from web content) and a Copilot chat runs a shell unasked
   (ADR 0107). `start_fleet_task` and `get_fleet_task` stay: they take no fleet-written text beyond the result `get` already
   returned. `ask_agent` already strips the whole `fleet` key.
7. **Consent text.** The `fleet` descriptor and `get_fleet_task`'s description now say the chat can also list tasks and read their
   files and logs.

## Residual: untrusted input (accepted by the user, 2026-11-28)
An unattended chat (email-in, agent-run, chat-app group; ADR 0096/0022/0111) with `fleet` ON already sees fleet text. The
escalation is the **chain**: the same toolset holds `start_fleet_task`, auto-approved with Copilot shell and MCP writes
(ADR 0115 decision 2), so web text an agent wrote into a workspace file can now steer an unattended chat into starting an
auto-approved task. It is bounded by the one-start-per-turn limit, the fleet-result loop guard, the incognito refusal and the kill
switch. **Rejected alternative:** refuse the file and event reads in unattended turn kinds (ADR 0122 decision 1 rejected origin
tasks for the analyzer for the same reason). No new egress destination (rule 13).

## Consequences
- `FakeFleetLauncher` and `DisabledFleetLauncher` implement `SearchAsync`; every test silo already registers the fake (rule 7).
- `ToolSchemas.golden.txt` is regenerated: the `get_fleet_task` description changed and three tools were added.

## Amendment: a fourth read tool, the task's canvas (2026-12-22)

8. **`read_fleet_task_canvas`** joins the three under the `fleet` key (no picker row, rule 11 as in decision 1). The shared canvas
   (ADR 0102) is stored OUTSIDE the workspace prefix (gotchas: the fleet canvas), so `read_fleet_task_files` can never show the
   reports, diagrams and pages the team put there for the user to watch. The tool takes `taskId` and an optional `page`: no
   `page` lists each page (name, kind, title, latest version), a `page` returns that page's latest version as source text.
   - **Reads the store, not `FleetCanvas`.** `IFleetStore.GetCanvasManifestAsync` / `GetCanvasVersionAsync` keyed by the task's
     `WorkspaceId`; a finished task has no live `FleetCanvas`. Order as ADR 0102 decision 8: validate the name
     (`FleetCanvasPage.IsValidName`, untrimmed), resolve it against the manifest, then read the blob. A listed page with no
     versions or a missing blob reads as text, never an exception.
   - **The workspace's canvas, not a per-task snapshot.** A follow-up or a Recover task shares the workspace and so the canvas
     (`docs/features/agent-fleet.md`); the description says so. Another user's task id reads as not found (the owner check of
     `ReadWorkspaceAsync`).
   - **Untrusted, framed.** Page content, titles and names are agent-written, often from web content: all go through
     `FleetToolLimits.WrapAsData` (cut to 12,000 characters, closing tags neutralized). An html page is returned as source, never
     rendered. The residual above covers it unchanged.
   - **Latest version only** (older versions stay in the fleet UI) and **not offered to Copilot chats**: the name is in
     `ChatReadToolNames`, which `IsExcludedFromCopilot` already uses (decision 6).
   - The `fleet` consent text now says "files, canvas pages and logs". Rejected: a `canvas` argument on the files tool (two
     stores behind one path argument, and a path can't name a page); reading the canvas from the analyzer family (ADR 0122 is a
     separate decision).
   - Consequences: `FakeFleetLauncher` and `DisabledFleetLauncher` implement `ReadCanvasAsync`; `ToolSchemas.golden.txt` gains one tool.
