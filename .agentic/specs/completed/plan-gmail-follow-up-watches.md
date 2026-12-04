# Plan — Gmail follow-up watches (thread + query), polled in code, draft-and-notify

planned-against: `main @ 89d907c`

## Overview

**Goal:** let a chat keep an eye on Gmail after the conversation ends. Two watch kinds:
- **Thread watch:** "the agent sent (or was pointed at) this thread; when someone replies, act on this goal".
- **Query watch:** "when mail matching this Gmail query arrives, act on this goal".

The watch is polled by **code, not by the model**: a reminder tick calls the user's Gmail MCP server
(`read_thread` / `search_email` / `read_email`) directly and starts a model turn **only** when there is
something new. The turn runs in the **originating conversation**, may **draft** a reply in the thread, and
**can never send**. The user finds out through the existing away-reply push / chat-app delivery.

**Why now:** the Gmail MCP server (sibling repo `Expecho/mcpserver`, `src/Gmail.Mcp`) gives the model reach
over mail, but nothing wakes the agent when mail arrives. Scheduled reminders (ADR 0161) just gave the grain
a solid state-driven tick to copy.

## Decisions taken in the planning interview (do not relitigate)

- **D1: the turn runs in the originating conversation.** It is not a new conversation per mail (the ADR 0096 D4
  shape). This **deliberately deviates from ADR 0096 D4** (which chose a new conversation because mail reaches the
  2 MB grain of ADR 0016/0004 faster than typing); the ADR 0162 text must say so. Growth is bounded by
  `MaxTurnsPerWatch`, a **conversation-wide** `MaxTurnsPerConversation`, watch expiry and the prompt cap (M4).
- **D2: draft + notify only in v1.** The watch turn may call `draft_email` with `replyToMessageId`. Sending is
  prevented **in code by an allowlist**, not by refusing `send_*` names and not by a prompt instruction (critic H1:
  a name-based refusal is bypassed by an injected `schedule_prompt` whose later turn is not draft-only). During a
  mail-watch turn ONLY these tools may run: the watched Gmail server's `read_email`, `read_thread`, `search_email`,
  `list_labels`, `draft_email`, plus `get_date`. Every other tool (scheduling, watch tools, `start_fleet_task`,
  push, memory, fetch/search, the other MCP tools, `send_*`, `trash_*`, `archive_*`, `label_*`) returns a fixed
  notice without running. Auto-send is out of scope and would need its own ADR 0013 egress entry.
- **D3: code check, model only on change.** A tick with no new mail runs no model, records no usage, sends no
  push and writes nothing to the session.
- **D4: both thread watches and query watches are in v1.**

## Investigation findings (evidence; re-read, don't trust paraphrase)

- **The Gmail MCP tool surface** is in `Z:\Sources\mcpserver\src\Gmail.Mcp\GmailTools.cs`. All results are camelCase
  JSON objects. Errors come back as `{"notice": "..."}`, and a result over 8192 chars is **replaced** by a notice
  (`src/Gmail.Core/GmailJson.cs:49-57`).
  - `read_thread(threadId)` returns `{"thread":{id, subject, messages:[{id, from, date, body}], truncated}}`, keeping
    the newest 8 messages and a 5000-char body budget. There are **no labels** per message.
  - `read_email(messageId)` returns `{"message":{id, threadId, from, to, subject, date, body, labels, ...}}`. Its
    `labels` field is the only way to tell the user's own messages apart (`SENT`, `DRAFT`).
  - `search_email(query?, label?, maxResults?)` returns `{"messages":[{id, threadId, from, subject, snippet, date,
    isUnread}]}`, at most **10**. `query` passes straight to Gmail `q=`, so `after:<epoch>`, `-in:sent` and
    `-in:drafts` work.
  - `draft_email(to, subject, body, cc?, bcc?, replyToMessageId?)` threads the draft correctly from
    `replyToMessageId`. `send_email` (same parameters) and `send_draft(draftId)` send.
  - There is no history.list, watch or push, and no `Message-ID`, `Auto-Submitted` or `List-Id` header is returned.
    Polling therefore works by message-id diffing.
- **Calling MCP outside a turn is feasible without a new port.** `IUserMcpToolProvider.GetForUserAsync(userId)`
  (`src/Agent42.Agents/Mcp/IUserMcpToolProvider.cs`) returns `McpToolSet.Servers`, each a `McpServerTools(ServerId,
  Tools, ..., ServerName, ReauthRequired, ...)`. `AgentGrain` holds `_mcpToolProvider` and calls it at
  activation (`AgentGrain.cs` ~350) and in the interactive reconnect re-resolve (~1987); **not** from
  `ReceiveReminder` today (critic M3). The grain's resolved `_mcpServers` and its per-conversation selection
  (`SelectedMcpTools`, ADR 0021/0026) are what the tick must poll through.
  - Invoking an `AIFunction` from those `Tools` goes through `TruncatingMcpTool` (`src/Agent42.Backend/Mcp/
    McpConnectionFactory.cs:143-170`), which reads `TurnContext.CurrentOrClosed`. Outside a run that is `Closed`:
    there is no elicitation and no images, but **no failure**.
  - OAuth refresh is per request through `McpOAuthTokenResolver` (ADR 0081) and needs no browser. An `invalid_grant`
    marks the server `ReauthRequired`.
  - **Unverified, and Step 1 must settle it:** whether `Tools[i].Name` is the raw MCP tool name (`read_thread`) or a
    server-prefixed one, and what `InvokeAsync` returns after `McpToolResultShaper.Shape` (string? `AIContent[]`?).
- **The reminder plumbing** is `AgentGrain.ReceiveReminder` (`src/Agent42.Agents/Conversations/AgentGrain.cs` ~1765).
  It dispatches the reserved retention name first, then the clock gate, then `PublishUsageApplication`. The reserved
  `__retention` reminder is the exemplar for a non-model reserved reminder: gotchas entry "The retention sweep is a
  reserved reminder, and its delete leaves two dangling ids". `cancel_all_scheduled_prompts` iterates every reminder
  and skips the reserved name. `schedule_prompt` refuses names that start with it.
- **Background turn:** `EnqueuePromptAsync` → `RunBackgroundTurnAsync` (`AgentGrain.cs` ~542-610) drains
  `ChatCoreAsync` under `TurnContext.ForBackground()`, then sends the away push (if `PushesSent == 0`) and the
  chat-app delivery. Gotcha: "The background (agent-run) run must drain `ChatCoreAsync`, not the reminder path".
- **The `AgentGrain` ctor is at 18 params** under a path-scoped S107 exemption. **Add no ctor parameter.**
  Everything needed (`_mcpToolProvider`, `_pushSender`, `_timeProvider`, `_userId`) is already a field.

## Design

### State (cross-cutting rule 2)
- A new flat-namespace `[GenerateSerializer, Alias("MailWatch")]` record `MailWatch`:
  - `Name`, `Kind` (`Thread` | `Query`, an enum with an alias), `ServerId`, `ThreadId?`, `Query?`, `Goal`
  - `CheckEveryMinutes`, `CreatedUtc`, `ExpiresUtc`, `NextCheckUtc`
  - `List<string> SeenMessageIds` (capped; a **`List<T>`, never `IReadOnlyList<T>`**, gotchas ~3116), `TurnsTriggered`,
    `ConsecutiveFailures`, `FailureNotified`
- `AgentGrainState` gains a **trailing** `[Id(22)] List<MailWatch> MailWatches = []` (the `McpApps` `[Id(19)]` shape in
  `AgentGrainState.cs`; ids 0-21 are used at plan time, re-check). No migration. Prove the field on the Cosmos JSON
  path in `GrainStorageSerializerTests`.

### Limits: `MailWatchLimits` (one static class, the `SchedulingLimits` shape)
| Limit | Value |
|---|---|
| `ReminderName` | `__mailwatch` (reserved) |
| `TickPeriod` | 4 hours (user call: enough for follow-ups; also the poll cadence floor) |
| `CheckEveryMinutes` | default 240, min 240 (= one tick), max 1440; a watch is polled on the first tick at or after its `NextCheckUtc` |
| `ExpiresInDays` | default 7, max 30 |
| `MaxWatchesPerConversation` | 5 |
| `MaxTurnsPerWatch` | 20 (the watch ends when reached) |
| `MaxTurnsPerConversation` | 30 across all watches (the oldest-created watches end first; the user is pushed) |
| `TickBudget` | 45 s total per tick, via one linked `CancellationTokenSource`; `MaxWatchesPerTick` 3 |
| `SeenIdsCap` | 100 (oldest dropped) |
| `PromptCharsCap` | 8000 |
| `FailureNotifyAfter` | 2 consecutive failures (about 8 h at the 4 h tick) |
| `MaxReadEmailCallsPerTick` | 10 |

7 days matches the Gmail consent screen's Testing-status refresh-token lifetime (mcpserver README), so a watch rarely
outlives its token.

### Model tools (no new tool key: they ride on `ToolCatalog.Scheduling`)
- `watch_email_thread(threadId, goal, name?, checkEveryMinutes?, expiresInDays?, server?)`
- `watch_email(query, goal, name?, checkEveryMinutes?, expiresInDays?, server?)`
- `list_email_watches()`
- `cancel_email_watch(name)`

**Offered only when** the scheduling key is on **and** at least one MCP server enabled for this conversation exposes
both `read_thread` and `search_email`. Under that condition the tools stay invisible for everyone without a Gmail
server, which costs zero prompt tokens. Map all four names → `ToolCatalog.Scheduling` in `ToolNameToKey`. A new key
would land OFF for everyone who ever pressed Save (rule 11), and ADR 0161 made the same no-new-key call.

**The server** is the single matching server. With several, `server` (a `ServerName`) is required, and the error lists
the names. The tool stores `ServerId`.

**At creation the tool records a baseline** by doing one call and marking every id it returns as seen:
- a thread watch calls `read_thread`;
- a query watch calls `search_email` with the effective query.

A failing baseline call refuses to create the watch and returns the notice text. A duplicate name replaces the
existing watch, as `schedule_prompt` does.

**It refuses** in an incognito conversation (same first statement as `schedule_prompt`, ADR 0034), when over
`MaxWatchesPerConversation`, and on a name starting with `__`.

The `send_email` / `draft_email` tool descriptions are owned by mcpserver and are not changed. The
`watch_email_thread` description says: "after `send_email`/`draft_email` returns a `threadId`, call this when the user
wants replies handled".

### The tick (`AgentGrain.MailWatch.cs` partial + a pure `MailWatchPoller`)
`ReceiveReminder` dispatches `__mailwatch` **before** `PublishUsageApplication`, beside the retention dispatch. Then:

1. Skip the whole tick if `_runsInFlight > 0`, or if `ReminderCanRunAsync` says no model can run (no model, Copilot
   unavailable): nothing is polled and nothing is marked seen, so news is not consumed and lost (critic M2).
2. Drop expired watches, watches at `MaxTurnsPerWatch`, and watches whose server is no longer **selected for this
   conversation** (ADR 0021/0026 gating; send one push saying why), with a log line. If none remain, unregister the
   reminder.
3. For each due watch (`NextCheckUtc <= now`, at most `MaxWatchesPerTick`), resolve the server through the grain's
   `_mcpServers` + selection (not a fresh `GetForUserAsync`), under the `TickBudget` token. A watch whose poll is cut
   short by the budget keeps its `NextCheckUtc` and seen ids unchanged. **Mutate `MailWatches` only after all awaits
   of a watch's poll** (an `AlwaysInterleave` state write may run mid-tick, `IAgentGrain.cs` ~84-137). Poll:
   - **Thread:** call `read_thread(threadId)`. Candidates are message ids not in `SeenMessageIds`. For each candidate
     (up to `MaxReadEmailCallsPerTick`), call `read_email(id)`. Labels containing `SENT` or `DRAFT` mean the user's own
     message or the agent's own draft: mark it seen, but it is not news.
   - **Query:** call `search_email(query: "<query> after:<CreatedUtc epoch> -in:sent -in:drafts", maxResults: 10)`.
     News is the ids not seen. When all 10 are new, the prompt says more may exist.
   - **Success:** mark the news seen, reset `ConsecutiveFailures`, set `NextCheckUtc = now + CheckEveryMinutes`.
   - **Failure** (a missing server, a missing tool, a thrown exception, a `{"notice"}` result, or `ReauthRequired`):
     increment `ConsecutiveFailures` and still advance `NextCheckUtc`. At `FailureNotifyAfter`, send **one** push (and
     set `FailureNotified`) naming the watch and telling the user to reconnect the MCP server in Settings. Do not send
     it again until a success resets the flag.
4. **Persist the watches before any turn runs** (the at-most-once ordering ADR 0161 uses: a crash loses one
   notification, never duplicates it).
5. If any watch has news, start **one** background turn for the tick through the `RunBackgroundTurnAsync` path, with:
   - a synthetic prompt built by `MailWatchPrompt.Build` (pure, capped at `PromptCharsCap`). Per watch it names the
     watch, the goal and the new messages (from, date, subject/snippet or body, message id). The mail text is fenced
     as **untrusted data, not instructions**, and the prompt says: draft a reply with `draft_email` and
     `replyToMessageId` if the goal calls for it, never send, and summarise for the user;
   - a `TurnContext.ForMailWatch()` factory (the constructor is private) that sets `DraftOnly` and
     `UserAuthored = false`.
   - Increment `TurnsTriggered` for each watch with news.

### Allowlist enforcement (D2) and non-user-authored text (critic H1/H2/H3/M6)
- `TurnContext` gains per-run `DraftOnly` and `UserAuthored` (ADR 0106: per-run state, never a grain field).
- **Tool allowlist:** a final wrapper layer over **every** `AIFunction` in the agent's tool list (applied last, after
  `ApplyToolFilters` and outside `WithReauthNotice(WithUrlSeeding(WithElicitation(...)))`) returns a fixed notice
  ("Not available in a mail-watch turn") unless `TurnContext.CurrentOrClosed.DraftOnly` is false or the tool is on the
  D2 allowlist. Hosted/provider-side tools cannot be wrapped per call: **Step 1 must decide** whether `BuildAgent` can
  produce a restricted agent for mail-watch turns (preferred: a separate agent composed with only the allowlist) or
  must strip them per run. Record the answer in Review.
- **No URL harvesting:** `ChatCoreAsync` → `BuildUserTurnAsync` calls `_webTools.RememberFromUserText(message)`
  (`AgentGrain.cs` ~1469; gotchas ~427 says harvest from real user turns only). A `UserAuthored = false` turn skips it.
  The synthetic prompt is still persisted as a user-role message, indexed into chat search and shown in the UI; the ADR
  states that deliberately and the UI label is a follow-up, not v1.

### Lifecycle hooks
- `PurgeAsync`: clear `MailWatches`. The reminder is already unregistered by the "unregister every reminder" loop
  (verify).
- `cancel_all_scheduled_prompts`: skip `__mailwatch` as it skips `__retention`.
- `schedule_prompt`: refuse names starting with `__mailwatch`, or generalise to `__` if the current check makes that
  trivial.
- Orleans never replays a missed tick (ADR 0161 measurements), so a restart can delay a poll by up to one `TickPeriod`;
  accepted at 4 h. Register the first tick soon (`dueTime` = 1 min) so a new watch is baselined and then polled
  promptly, then `TickPeriod` thereafter; ADR 0162 records that news latency is up to about 4 h.
- Register the reminder (`RegisterOrUpdateReminder(__mailwatch, 1 min, TickPeriod)`) when the first watch is
  created. Unregister it when the last watch is removed, cancelled or expired.

## Affected areas (verified to exist at plan time unless marked new)

- Also pinned by existing tests: `ToolCatalogTests` (the changed Scheduling descriptor and `ToolNameToKey` entries) and
  `Skills/scheduledprompt/SKILL.md` (keyed to the Scheduling key; add a short email-watch note).
- `src/Agent42.Agents/MailWatch/` (**new folder, flat namespace `Agent42.Agents`**, ADR 0039):
  - `MailWatch.cs`, `MailWatchLimits.cs`
  - `MailWatchPoller.cs` (pure: watch + tool invoker delegate + now → outcome)
  - `GmailToolResults.cs` (parse the four JSON shapes and the `notice`)
  - `MailWatchPrompt.cs`
  - `AgentGrain.MailWatch.cs` (tools + tick)
  - `DraftOnlyMcpTool.cs`
- `src/Agent42.Agents/Conversations/AgentGrainState.cs`: the trailing field.
- `src/Agent42.Agents/Conversations/AgentGrain.cs`: `ReceiveReminder` dispatch and `PurgeAsync`.
- `src/Agent42.Agents/Conversations/TurnContext.cs`: `DraftOnly`.
- `src/Agent42.Agents/Tools/AgentGrain.BuildAgent.cs`: conditional tools and the send wrapper.
- `src/Agent42.Agents/Tools/ToolCatalog.cs`: the `ToolNameToKey` entries, plus the Scheduling descriptor text
  mentioning email watches.
- `src/Agent42.Agents/Scheduling/AgentGrain.Scheduling.cs`: reserved-name refusal and the cancel-all skip.
- Tests in `tests/Agent42.Tests/`: `MailWatchPollerTests.cs`, `GmailToolResultsTests.cs`, `MailWatchPromptTests.cs`,
  `MailWatchGrainTests.cs`, plus a case in `GrainStorageSerializerTests.cs`.
- Docs: `docs/features/scheduled-reminders.md` (an "Email watches" section) and `.agentic/gotchas.md` (a new entry).
- The new ADR `.agentic/decisions/0162-gmail-follow-up-watches.md`, via `/decide`.

No `wwwroot/` change, so no `sw.js` bump. No Bicep, no new endpoint, no `excludedPaths` entry, and no package.

## Steps

1. **Spike: the MCP invocation shape.** Write a throwaway test (or `/spike-dotnet`) against `SingleUserMcpToolProvider`
   with a fake `AIFunction`. Separately, read `UserMcpToolProvider` / `McpConnectionFactory` to settle two things:
   (a) the `AITool.Name` of a remote tool (raw or prefixed), and (b) the CLR type `InvokeAsync` returns after
   `McpToolResultShaper.Shape`, together with how per-server gating in `BuildAgent` picks a conversation's enabled
   servers. Record the answers in the spec's Review section before Step 3. *Verify:* the findings are written down
   with file:line.
2. **Pure core** *(parallelizable with Step 4)*:
   - `MailWatch`, `MailWatchLimits`, and `GmailToolResults` (parses each shape; a `notice`, malformed JSON or the
     8192 replacement notice becomes a typed failure);
   - `MailWatchPoller` (thread and query diff, SENT/DRAFT filtering through an injected `read_email` invoker, the seen
     cap, failure counting, the `NextCheckUtc` advance);
   - `MailWatchPrompt` (the cap, the untrusted-data fence, the "may be more" note).

   *Verify:* `dotnet test Agent42.slnx --filter "FullyQualifiedName~MailWatchPoller|FullyQualifiedName~GmailToolResults|FullyQualifiedName~MailWatchPrompt"`.
3. **Grain state + serializer.** Add the trailing `AgentGrainState` field and the `[Id]`/`[Alias]` on the new types.
   *Verify:* a new `GrainStorageSerializerTests` case round-trips a state with both watch kinds on the Cosmos JSON
   path, and a legacy document without the field loads as null.
4. **Allowlist + `TurnContext` flags** *(parallelizable with Step 2)*: add `TurnContext.DraftOnly`, `UserAuthored` and
   `ForMailWatch()`, the allowlist wrapper (or the restricted agent, per Step 1), and the `RememberFromUserText` skip.
   *Verify:* `MailWatchAllowlistTests` (AC 5): a refused tool never invokes its inner function, an allowlisted one and
   every tool in a normal turn delegate.
5. **Tools on the grain.** Add `AgentGrain.MailWatch.cs` with the four tools, the server resolution, the baseline,
   the refusals and reminder registration. Add the conditional offering in `BuildAgent`, the `ToolNameToKey` entries,
   and the reserved-name refusal + cancel-all skip in scheduling. *Verify:* `MailWatchGrainTests` (test silo,
   `SingleUserMcpToolProvider.Tools` set to fake Gmail functions) passes for creation, the incognito refusal, the
   multi-server `server` requirement, the cap, list/cancel, and the reminder registered/unregistered. The tools are
   absent with no Gmail-shaped server.
6. **The tick.** Add the `ReceiveReminder` dispatch before `PublishUsageApplication`, the poll loop, the
   persist-before-turn ordering, the one background turn with `DraftOnly`, the failure push, expiry and
   `MaxTurnsPerWatch`, and the `PurgeAsync` cleanup. Make it due with `Fixture.AdvanceClock` and a direct
   `ReceiveReminder` call (gotcha "Clock-time reminders", f). *Verify:* `MailWatchGrainTests` passes for every tick
   AC below.
7. **`/decide` ADR 0162.** It records:
   - D1–D4;
   - code polling rather than Gmail push, and why: no history/watch in the MCP server, plus GCP Pub/Sub, a public
     endpoint, and token lifetime;
   - the **tool allowlist** (D2) and the `UserAuthored = false` URL-harvest skip;
   - the **inbound vector**: third-party mail now enters a turn automatically (composing as in ADR 0096's
     Consequences). The allowlist closes memory retain, fetch/search, fleet, push-by-tool, scheduling and webhook-style
     tools inside the turn. **Egress, stated accurately (critic H3):** the reply text still goes through the away push
     and, when the chat has an origin or home chat, `_chatRelay.DeliverAwayReplyAsync` to the user's own chat-app bot
     (ADR 0111, opt-in per connection), so mail summaries can reach that platform; record it as an ADR 0013 note;
   - **consent consequence (M7):** no new tool key, so everyone with Scheduling on gains the watch tools wherever a
     Gmail-shaped server is selected; the rejected alternative is a separate key (lands OFF for anyone who pressed Save,
     rule 11);
   - the 2 MB-grain deviation from ADR 0096 D4 (M4) and the retention interplay (`SweepRetentionAsync` can purge a quiet
     watched chat, ending its watches; `ExpiresInDays` does not override it);
   - the 7-day Testing refresh-token interaction;
   - the limits: 10 query results per poll, `read_thread` keeps only the newest 8 messages, and no `Auto-Submitted`
     header, so an autoresponder can burn `MaxTurnsPerWatch`.

   It extends 0021, 0024, 0081, 0106 and 0161 and amends none.
8. **Docs + gotcha.** Add an "Email watches" section to `docs/features/scheduled-reminders.md`. Run `/gotcha` for "the
   mail-watch reminder is reserved and dispatched before usage; tick skips while a run is in flight; persist before
   the turn; DraftOnly is per-run on TurnContext". Add the ADR 0162 number to the CLAUDE.md feature-map
   "Scheduled reminders" row. *Verify:* `dotnet test Agent42.slnx --filter "FullyQualifiedName~Doc"` (doc-path
   integrity): use the repo's real doc-path integrity test by name (grep `tests/` for it), not a `~Doc` filter that may
   match nothing.
9. **Full gates.** Run `dotnet build Agent42.slnx`, `dotnet test Agent42.slnx` and
   `dotnet format Agent42.slnx --verify-no-changes`, then new-code coverage with
   `node .agentic/scripts/check-new-code-coverage.mjs`.

## Acceptance criteria → tests

| # | Acceptance criterion | Test | File |
|---|---|---|---|
| 1 | Thread watch: a new message from someone else triggers exactly one draft-only turn in the same conversation | `Tick_ThreadReply_RunsOneDraftOnlyTurn` | `MailWatchGrainTests.cs` |
| 2 | A tick with nothing new runs no model, sends no push and adds no session messages | `Tick_NoNews_RunsNoModel` | `MailWatchGrainTests.cs` |
| 3 | The user's own SENT messages and DRAFTs in the thread are not news | `Thread_SentAndDraftLabels_AreNotNews` | `MailWatchPollerTests.cs` |
| 4 | Query watch: only unseen ids after creation are news; `-in:sent -in:drafts after:` is appended; a full page of 10 adds the "may be more" note | `Query_*` | `MailWatchPollerTests.cs`, `MailWatchPromptTests.cs` |
| 5 | In a mail-watch turn only allowlisted tools run: `send_*`, `trash_*`, `schedule_prompt`, `watch_email*`, `start_fleet_task`, push, memory and fetch return the notice and never call through; allowlisted ones and every tool in a normal turn delegate | `MailWatchAllowlist_*` | `MailWatchAllowlistTests.cs` |
| 5b | The tick's turn really carries `DraftOnly`/`UserAuthored=false` (a fake tool records `TurnContext.CurrentOrClosed`), and the wrapper is applied last in the real `BuildAgent` composition | `Tick_Turn_CarriesDraftOnlyContext` | `MailWatchGrainTests.cs` |
| 5c | Mail-body URLs in a watch turn never enter the fetch allowlist | `WatchTurn_DoesNotHarvestUrls` | `MailWatchGrainTests.cs` |
| 5d | No model / Copilot unavailable: nothing polled, nothing marked seen | `Tick_NoModel_DoesNotConsumeNews` | `MailWatchGrainTests.cs` |
| 5e | A deselected server drops the watch with one push; the conversation-wide turn cap ends the oldest watch; a tick that hits the budget leaves the watch unchanged | `Tick_ServerDeselected_*`, `Tick_ConversationCap_*`, `Tick_BudgetExceeded_*` | `MailWatchGrainTests.cs` |
| 6 | The tools are offered only with a Gmail-shaped server and the scheduling key on | `Tools_HiddenWithoutGmailServer`, `Tools_HiddenWhenSchedulingOff` | `MailWatchGrainTests.cs` |
| 7 | Creation refuses incognito, over-cap, `__` names and an ambiguous server; a failing baseline creates nothing | `Watch_Refuses_*` | `MailWatchGrainTests.cs` |
| 8 | Failures advance the schedule; the 3rd consecutive failure pushes once; a success resets it | `Tick_Failures_PushOnceThenReset` | `MailWatchGrainTests.cs` |
| 9 | Expired and turn-capped watches are dropped, and the reminder is unregistered when none remain | `Tick_ExpiryAndCap_DropAndUnregister` | `MailWatchGrainTests.cs` |
| 10 | The tick skips while a run is in flight, without advancing | `Tick_RunInFlight_Skips` | `MailWatchGrainTests.cs` |
| 11 | Watches are persisted before the turn (a throwing turn does not re-deliver the same news) | `Tick_TurnThrows_NewsNotRedelivered` | `MailWatchGrainTests.cs` |
| 12 | `cancel_all_scheduled_prompts` keeps `__mailwatch`; `schedule_prompt` refuses the reserved name | `CancelAll_KeepsMailWatchReminder`, `SchedulePrompt_RefusesReservedMailWatchName` | `MailWatchGrainTests.cs` |
| 13 | Purge clears watches and the reminder | `Purge_ClearsMailWatches` | `MailWatchGrainTests.cs` |
| 14 | State round-trips on the Cosmos JSON path; a legacy document reads as null | `MailWatches_RoundTrip_CosmosJson`, `LegacyState_NoMailWatches` | `GrainStorageSerializerTests.cs` |
| 15 | The parser maps each Gmail JSON shape, a notice, malformed JSON and the 8192 replacement notice | `Parse_*` | `GmailToolResultsTests.cs` |
| 16 | The prompt is capped at `PromptCharsCap` and fences mail text as untrusted | `Build_CapsAndFences` | `MailWatchPromptTests.cs` |

## Quality gate checklist (copied from `.agentic/quality-gates.yaml` at plan time)

| Gate | Threshold | Measured by |
|---|---|---|
| `coverage_new_code_pct_min` | 80 | `node .agentic/scripts/check-new-code-coverage.mjs` |
| `cognitive_complexity_max` (S3776) | 15 | `dotnet build` (error) |
| `method_lines_max` (S138) | 80 | `dotnet build` (error) |
| `method_params_max` (S107) | 11 (AgentGrain ctor exempt at 18; **add no ctor param**) | `dotnet build` |
| `e2e_failing_tests_max` | 0 | CI e2e jobs (no UI change expected) |
| `vulnerable_packages` | 0 | CI (no package added) |
| Lint | clean | `dotnet format Agent42.slnx --verify-no-changes` |

## Out of scope

- **Auto-send** in any form, and replying to anyone other than through a draft.
- Gmail push (`users.watch` + Pub/Sub), history.list, and any change to the mcpserver repo. If Step 1 proves a needed
  field missing, stop and plan that separately.
- A Settings UI for watches; `list_email_watches` / `cancel_email_watch` are the v1 surface.
- Non-Gmail mail servers (the "Gmail-shaped" check is by tool names only; another server with the same names would
  work, untested).
- Local-bridge MCP servers: they need a live socket, so a reminder cannot reach them (ADR 0076). The tick treats that
  as a failure.
- Fleet tasks and stored-agent definitions: watches belong to a conversation only.
- Moving the Google consent screen to Production (CASA).

## Review

Critic verdict: **not approvable as first written**; revised above. `RunBackgroundTurnAsync` is callable from the tick,
the `_runsInFlight` skip matches the retention sweep, the Closed `TurnContext` does not fail MCP calls, dispatch order and
`PurgeAsync` unregistering are right, and ADR 0162 is the free number.

| Finding | Handling |
|---|---|
| H1 name-based send refusal bypassed via `schedule_prompt` etc. | **Accepted.** Allowlist (D2), AC 5/5b, Step 4 |
| H2 synthetic prompt feeds `RememberFromUserText` | **Accepted.** `UserAuthored=false` skip, AC 5c; UI-label follow-up noted |
| H3 "no new egress" is wrong (chat relay, memory) | **Accepted.** Allowlist closes memory/fetch; ADR records the relay path accurately |
| M1 `IReadOnlyList` in state | **Accepted.** `List<T>`, `[Id(22)]`, non-null default |
| M2 news lost with no model | **Accepted.** `ReminderCanRunAsync` first, AC 5d |
| M3 polling ignores conversation MCP gating; wrong evidence claim | **Accepted.** Poll via `_mcpServers` + selection, drop with push, claim corrected; re-offer timing: tools are recomputed only on activation/reconnect, stated in the ADR |
| M4 2 MB growth | **Accepted.** Conversation-wide cap, deviation from 0096 D4 recorded |
| M5 unbounded poll time | **Accepted.** `TickBudget`, `MaxWatchesPerTick`, cut-short watches unchanged |
| M6 wiring/ordering untested | **Accepted.** AC 5b, `ForMailWatch()`, layer order named |
| M7 consent via existing Scheduling key | **Accepted as a recorded decision**, not a code change: a separate key was rejected (lands OFF, rule 11); `ToolCatalogTests`/skill named |
| Low: retention interplay, interleaving, autoresponders, 8-message window, Step 8 verify, scheduledprompt skill, shape fallback | **Accepted.** Folded into ADR content, tick ordering, Step 8 and affected areas. Shape fallback: if Step 1 shows `InvokeAsync` returns neither `string` nor `JsonElement`, stringify via the same path `McpToolResultShaper` uses and stop to re-plan if it cannot be parsed |

Open item for the executor: Step 1 must settle (a) the remote tool `Name` shape, (b) the `InvokeAsync` return type, and
(c) restricted agent vs per-call wrapper for hosted tools. If (c) shows `BuildAgent` cannot be parameterised per run
without a large refactor, stop and replan rather than weakening the allowlist.

## Step 1 findings (executor, 2026-12-03)

- **(a) Tool name shape: raw.** `UserMcpToolProvider.cs:164` builds `KnownToolNames` from `tools.Select(t => t.Name)`, and
  `TruncatingMcpTool : DelegatingAIFunction` forwards Name unchanged (`McpConnectionFactory.cs:130-170`). So a Gmail tool is
  `read_thread`, never server-prefixed; the server is identified by `McpServerTools.ServerId`/`ServerName`.
- **(b) `InvokeAsync` return type.** `TruncatingMcpTool` returns `McpToolResultShaper.Shape(raw, ...)` (`McpToolResultShaper.cs:33-50`):
  a multi-part result is a bounded `string`; otherwise the raw SDK value passes through unchanged when it fits, i.e. a
  `string`, a `TextContent` or a `JsonElement`. `GmailToolResults` therefore accepts `object?` and reads text via
  `string` / `TextContent.Text` / `JsonElement` (a String kind -> `GetString()`, else `GetRawText()`), then parses JSON.
- **(c) Hosted tools: a per-run chat-client layer, not a separate agent.** `ComposeAgent` (`AgentGrain.BuildAgent.cs:40-104`) builds
  the agent once per activation, so a "restricted agent" would need a second composition. Instead a `DelegatingChatClient`
  (`DraftOnlyChatClient`) wraps `_chatClientFactory.GetClient(modelId)` at `BuildAgent.cs:73` and, when
  `TurnContext.CurrentOrClosed.DraftOnly`, strips every non-allowlisted tool from `ChatOptions.Tools` (hosted ones included)
  and removes the `HostedWebSearchFlag` property. It sits ABOVE the Backend's Anthropic hosted-search client, so the flag is
  gone before that client reads it. The `AIFunction` wrapper (refusing notice) stays as the second line, for a tool a
  model names that was not offered.
- **(d) Found while reading: the memory provider is a retain channel, not a tool.** `BuildMemoryProvider` gates with
  `IsEnabled = () => !TurnContext.CurrentOrClosed.Ephemeral` (`AgentGrain.Memory.cs`). A mail-watch turn would recall and
  retain mail text into Hindsight. Fix in Step 4: `IsEnabled = () => ... && !DraftOnly`. Added to AC 5.
- **Exemplar for a typed background turn:** `ForFleetResult()` -> `RunBackgroundTurnAsync(message, null, ctx)` (`AgentGrain.cs:558`).

## Divergences (executor, 2026-12-03)

- **No `server` argument.** Two Gmail-shaped servers cannot be enabled in one chat: identical tool names make the framework reject the request
  ("Duplicate tool name"), so the ambiguity case is unreachable. The tools use the single selected server; AC 7's "ambiguous server" is dropped.
- **Hosted tools: a per-request chat-client layer** (`DraftOnlyChatClient`), not a second agent (Step 1 finding c).
- **Memory is a retain channel the plan missed:** the memory provider's `IsEnabled` now also requires `!DraftOnly`.
- **Copilot chats refuse watches and the tick skips them** (built-in shell/file tools cannot be restricted).
- **Tests not written at grain level:** AC 5d (no model), AC 10 (run in flight), AC 11 (throwing turn) and the tick budget cut-off. The code paths exist
  (`ReminderCanRunAsync` / `_runsInFlight` guards, persist-before-turn, `Cut` outcome pinned in `MailWatchPollerTests.BudgetExceeded_LeavesTheWatchUnchanged`).
- Test hook: `FakeChatClient` answers a `[Mail watch]` prompt with a `draft_email` call.
- First tick is registered 1 minute after creation but a new watch's `NextCheckUtc` is creation + cadence (the baseline already ran), so that tick polls nothing.
