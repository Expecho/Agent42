---
id: 0185
date: 2026-12-28
status: accepted
tags: [ui, office, canvas, mcp, persistence, privacy, egress, no-migration]
supersedes: [0184] # partial: the stored 7-day timeline
amends: [0039, 0040, 0168] # a Logbook folder in both projects, Agents/Office is gone; frame-ancestors 'self' also covers /office
extends: [0013, 0166, 0173]
---

# Agent logbook: one stored entry per piece of delegated work

## Context
There was no place to look back at what agents did and what came out of it. Reports were pasted on the canvas by hand, where they expire or get
replaced, and agents inside Agent42 left nothing there. The office timeline (ADR 0184) kept state changes for 7 days, by rule without content.

## Decision
A **logbook**, its own record beside the canvas and the office: one entry per piece of delegated work, kept about a year, shown in the office page.
It replaces the timeline.

- **Sources**: fleet tasks, background runs, reminders, Gmail watches, agent-run and inbound email write themselves. Outside agents write through
  `log_work` on the canvas key. Ordinary chats, chat-app conversations and `ask_agent` calls get no entry.
- **Content**: an entry holds a title and the first 1000 characters of the result, with no model call. It stays in the user's own storage and is shown to
  the owner only: never on an office signal, a push, a share link or a log line, and never fed to a model, unless the owner pins the entry (below).
- **A chat logs only on request**: the selectable tool key `logbook` offers the same `log_work`, at most 3 entries a turn, not in incognito, Copilot,
  `ask_agent`, eval or fleet runs. A user's own MCP tool called `log_work` replaces it. Like `canvas` it stays available in unattended turns, so an
  untrusted email could prompt an entry; only the owner sees it, and links are limited to https and this site.
- **`log_work` is write-only.** No tool reads the logbook, so one agent's text cannot steer another, short of the owner pinning it to a canvas
  that other agent may read.
- **Automatic writes are upserts on a key made from the source**, so a settle that runs twice leaves one entry. Repeating sources merge into one entry per
  local day with a run count: per conversation, and per agent for agent-run and email, which start a new conversation on every call.
- **Storage**: one grain per user and month plus an index grain, on the existing provider. A month has a budget of 1.5 MB; over it the oldest
  summaries are cut, then writes are refused. An entry is never dropped silently to make room.
- **An entry can be pinned to one of the user's own canvases**: a markdown widget written as the owner, a copy that later changes don't follow. It then
  is as visible as that canvas, so the page warns before pinning to one with a share link; agents with access to that canvas can read it too, as an
  owner-written widget. The canvas renders it as markdown, sanitized like any other widget: links in the text become clickable there, also ones the
  logbook's own link list would refuse. This is the only way entry text leaves the logbook.
- **Deleting a chat or fleet task by hand deletes its entries.** The automatic retention sweep keeps them.
- **A session that ends without `log_work`** leaves a bare entry with the repo folder name, when it was substantial. A resumed session is new work with
  an entry of its own.

## Alternatives considered
- **Merge the canvas and the office**: a board of what is current and a record of what is finished have opposite needs for expiry and replacement.
- **Canvas widgets as the store**: 100 per board, expiry, and content that is replaced.
- **Extend the timeline**: being free of content is what makes it safe to stream; the logbook is content.
- **One Blob per entry**: searching a year would be thousands of reads.
- **Retry a failed write** (keep the in-flight marker, or a queue): fleet markers count against the global task limit, so a kept one blocks other users,
  and a queue is too much for a convenience record.

## Consequences
- A failed or timed-out write (5 s), or a crash between a background run's final state and its entry, loses that entry.
- An idle account keeps expired months until its logbook is next read or written.
- The repo folder name of an unlogged session is now kept about a year instead of 7 days, to the owner only.
- A month boundary groups by when the work started, so a task that crosses it is listed with the month it began in, below everything of the
  new month, also when it only just finished.
- A session that never sends `session_end`, or that spans a server restart, leaves no bare entry.
- A self-hoster may keep one unread `office-timeline` document per user. The timeline never reached production.
