---
id: 0162
date: 2026-12-03
status: accepted
tags: [scheduling, reminders, mcp, gmail, tools, security, egress, no-migration]
supersedes: []
amends: []
extends: [0013, 0021, 0024, 0081, 0096, 0106, 0161]
amended_by: [0175]
---

# Gmail follow-up watches: polled in code, one draft-only turn in the originating chat

## Context
The user's Gmail MCP server (sibling repo `Expecho/mcpserver`) gives the model reach over mail, but nothing wakes the agent when mail
arrives. The server has no history, watch or push endpoint and returns no `Message-ID`, `Auto-Submitted` or `List-Id` header, so the
only way to notice news is to diff message ids. ADR 0161 just gave the grain a state-driven reminder tick to copy.

## Decision
- **Two watch kinds** (`MailWatch`, trailing `[Id(22)] List<MailWatch> MailWatches` on `AgentGrainState`): a *thread* watch
  (`watch_email_thread`) and a *query* watch (`watch_email`), plus `list_email_watches` and `cancel_email_watch`. They ride the existing
  `scheduling` key (no new key) and are offered only when a Gmail-shaped MCP server (`read_thread` + `search_email`) is selected for the chat.
- **Polled by code, not the model (D3).** A reserved `__mailwatch` reminder (4 h period, 1 min first due) calls the server's tools directly
  (`MailWatchPoller`, pure) and starts a model turn only when there is news. No news: no model, no usage, no push, no session write.
  At creation one baseline call marks every returned id as seen.
- **The turn runs in the originating conversation (D1)** through `RunBackgroundTurnAsync` with `TurnContext.ForMailWatch()`
  (`DraftOnly`, not `UserAuthored`). Watches are persisted before the turn (at-most-once: a crash loses a notification, never repeats it). **Amended by ADR 0175:** the prompt of the turn about to run is persisted with them (`PendingMailTurn`), and a turn cut off by a restart is re-run once by the janitor, with a note to look for an existing draft first (the turn is draft-only, so the worst case is a second draft); cut off twice, it is dropped with a push.
- **Draft and notify only (D2), enforced as an allowlist in code.** In a mail-watch turn only the watched server's `read_email`,
  `read_thread`, `search_email`, `list_labels`, `draft_email` and `get_date` run. `DraftOnlyTool` wraps every function outermost and returns a
  fixed notice otherwise; `DraftOnlyChatClient` strips every other tool (hosted and provider-added ones included) and the hosted-search flag from
  the request, and drops any function call in the reply whose tool was not offered (a context provider's tool such as `load_skill` sits unwrapped
  in the function-invoking client's list). The memory provider neither recalls nor retains, and the synthetic prompt does not feed the fetch allowlist (`UserAuthored=false`).
- **Both kinds in v1 (D4).**
- **Limits** (`MailWatchLimits`): check every 240-1440 min, expire in 7 days (max 30), 5 watches per chat, 20 turns per watch, 30 turns per
  chat (the oldest-created watch ends first, with a push), 45 s and 3 watches per tick, 100 seen ids, an 8000-char prompt, one failure push after
  2 consecutive failures. 7 days matches the Gmail consent screen's Testing-status refresh-token lifetime.

## Alternatives considered
- **A new conversation per mail (ADR 0096 D4).** Chosen there because mail reaches the 2 MB grain (ADR 0016/0004) faster than typing. Rejected
  here: a follow-up needs the context of what the agent sent. **This deliberately deviates from 0096 D4**; growth is bounded by the per-watch and
  per-chat turn caps, expiry and the prompt cap.
- **Gmail push (`users.watch` + Pub/Sub).** The MCP server exposes none, and it would need a GCP project, a public endpoint and its own token lifetime.
- **Refusing `send_*` tool names.** Bypassed by anything the list forgot, e.g. an injected `schedule_prompt` whose later turn is not draft-only.
  An allowlist closes scheduling, watch tools, fleet, push, memory, fetch/search and every other MCP tool.
- **A separate tool key.** It would land OFF for everyone who ever pressed Save (rule 11, ADR 0021).
- **A `server` argument for several mail servers.** Dropped: two servers with the same tool names cannot be enabled in one chat (the framework
  rejects duplicate tool names), so there is at most one.

## Consequences
- **Inbound vector.** Third-party mail now enters a turn automatically (composing as in ADR 0096). It is fenced as untrusted data in the prompt,
  and the allowlist above is the real control.
- **Egress (ADR 0013 note).** The reply text still goes through the away-reply push and, when the chat has an origin or home chat,
  `DeliverAwayReplyAsync` to the user's own chat-app bot (ADR 0111, opt-in per connection), so mail summaries can reach that platform.
- **Consent.** Everyone with Scheduling on gets the watch tools wherever a Gmail-shaped server is selected.
- The synthetic prompt is persisted as a user-role message, indexed for chat search and shown in the UI; a UI label is a follow-up.
- Retention (`SweepRetentionAsync`) can purge a quiet watched chat, ending its watches; `ExpiresInDays` does not override it.
- News latency is up to about 4 h (Orleans never replays a missed tick). Tools are recomputed only on activation or reconnect, so a server
  deselected mid-activation ends its watch at the next tick (with a push).
- Limits of the source: 10 query results per poll (a full all-new page says "more may exist"), `read_thread` keeps only the newest 8 messages, and
  with no `Auto-Submitted` header an autoresponder can burn a watch's turn cap.
- `schedule_prompt` now refuses every name starting with `__` (it refused only the retention sweep name, ADR 0140).
- A Copilot chat refuses watches and its tick skips: its built-in shell and file tools cannot be restricted to drafting.
- Spec: `.agentic/specs/completed/plan-gmail-follow-up-watches.md`.
