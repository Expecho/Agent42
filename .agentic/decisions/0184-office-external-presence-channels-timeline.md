---
id: 0184
date: 2026-12-28
status: accepted
tags: [ui, office, presence, canvas, egress, privacy, persistence, no-migration]
supersedes: [0173] # partial: "no persistence", "plain chats get no avatar", chat avatars link to "/"
extends: [0013, 0166, 0183]
amended_by: [0185] # partial supersession: the stored timeline is replaced by the logbook
---

# Office: presence reported by AI clients, channel avatars, conversation links, a stored 7-day timeline

## Context
The office saw an outside agent only when its model chose to write a canvas widget. Gateway, reminder and agent-run work had no avatar, chat
avatars linked to `/`, and nothing was kept, so "what happened while I was away" had no answer.

## Decision
- **A presence-only route `POST /api/canvas-mcp/presence`**, authenticated by the existing canvas key and gate (the prefix is already public and
  self-enforcing, so no infra change). Its body is a closed, client-neutral set: event, session id, client, tool name, subagent id, repo folder
  name, wait kind, client time. Per-client mapping lives in the client. It has its own per-key limiter, never the canvas write budgets.
- **A `session` avatar per client session** under its key's `canvas:{agentId}`, at most 16 per key. Subagents are a count on it. Late events are
  dropped by client time, waiting belongs to the subagent (or main loop) that asked, and a silent session expires in the hub and in the page.
- **A Claude Code plugin** (`tools/claude-code-plugin/`) reports through command hooks that pick the allowed fields. `http` hooks are rejected
  because they post the whole event.
- **Channel avatars** for work with no stored agent (chat apps, reminders, mail watch, agent-run); a stored agent's work shows on its own avatar.
- **Conversation links**: a chat avatar's ref is `/?c={id}`, opened only when the id is in the user's own list.
- **A stored timeline**, per user, 7 days, of state transitions only (started, waiting, finished, failed).

## Egress and content (ADR 0013)
Nothing leaves the user's machine beyond the closed set above: never a prompt, tool input or output, path, transcript or message. The repo
folder name is new metadata, sent by default (a plugin setting turns it off), shown to the owner only and listed in the timeline for 7 days (an older entry leaves storage when the timeline is next
read or written, so an unused account keeps it).
The tool name was already the office's label rule (ADR 0173).

## Alternatives considered
- A new public route with its own key kind: a second credential and `excludedPaths` entries for the same "outside agent" the canvas key names.
- Presence as an MCP tool: it depends on the model calling it, which is the problem being fixed.
- An avatar per subagent: floods the floor; a count answers "is it fanning out".
- Keeping the timeline in the hub only: empty after every deploy, which is when the history is wanted.

## Consequences
- Rule 12 gains session state, the presence limiter and the timeline buffer, all per replica; a timeline entry can be missed or doubled with more
  than one replica.
- A session that goes silent leaves no `finished` entry. A parallel tool of the same origin finishing can clear a waiting state early.
- Only Claude Code has a mapping; other clients need their own.
- Claude Code sends nothing when a permission prompt is approved, and runs no `Stop` hook on an interrupt, so a session can show
  `waiting` for the length of the approved tool, or until the next prompt or the expiry.
