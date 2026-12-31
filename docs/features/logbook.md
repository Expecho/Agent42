# Logbook

The logbook is where you look back at **what your agents did and what came out of it**. Open it from the [virtual office](virtual-office.md): the filing cabinets (their sign counts what is new), the **Logbook** button at the top, or the section under the list of agents.

## What gets an entry

| Work | Entry |
|---|---|
| Fleet task | One per task, however it ended |
| Background run | One per run |
| Reminder | One per reminder per day, with a run count |
| Gmail watch | One per chat per day, with a run count |
| Agent run over the API, inbound email | One per agent per day, with a run count. It shows the latest run |
| Work of an outside agent | One each time it calls `log_work` |
| A chat, when you ask it to log something | One per request |
| A Claude Code session that logged nothing | A bare entry, if it was more than a quick look |

Ordinary chats, chats in Telegram, Slack and the like, incognito chats and `ask_agent` calls from outside get **no** entry.

An entry has a title, how the work ended, the first 1000 characters of the result, and links to the chat or task. No model is called to write it.

## Outside agents

An agent with a [canvas key](canvas.md) can call **`log_work`** when it finishes something, with a title, an outcome (done, partly done or failed), a summary and links. The author is the key's agent. It can correct entries it logged itself, and it can never read the logbook.

With the [Claude Code plugin](https://github.com/Expecho/Agent42/blob/main/tools/claude-code-plugin/README.md), a session that ends **without** logging anything leaves a bare entry named after the project folder, with the outcome "Not reported". That happens when it ran at least 10 tools, or at least one tool in 5 minutes or more. A session that is killed, or that was running while the server restarted, leaves none. A resumed session counts as new work and can leave an entry of its own.

## From a chat

Tick **Logbook** in the chat's tools picker and ask, for example, "log this decision". It is on if you never saved a tool selection, and off until you tick it if you did. At most three entries per reply; not in incognito chats, GitHub Copilot chats or the agent fleet. Deleting the chat deletes the entry.

## Reading it

Entries are listed newest first, by day. Search looks in the title, the text, the project and the author; the filters narrow by kind of work, outcome and project. A line marks what is new since your last visit. Work that ran over the end of a month is listed with the month it began in. `/office/?view=logbook&log={id}` links to one entry.

## Pinning to a canvas

Open an entry and choose **Pin to canvas** to put a copy on one of your own [canvases](canvas.md), as a markdown widget with the outcome, the summary and a link back. It is a copy: a later change to the entry does not follow, and deleting the entry leaves the widget. If the canvas has a share link you get a warning first, because anyone with the link can then read the text.

## Keeping and deleting

- Entries stay for **a year** after the end of their month. An account nobody uses keeps them until the logbook is next read or written.
- **Delete** removes one entry and **Clear all** removes everything, both after a confirmation in the page.
- Deleting a chat or a fleet task yourself deletes its entries too. An agent's automatic retention cleanup keeps them.
- A very full month (about 1.5 MB) shortens its oldest entries, and after that takes no new ones. Nothing is dropped to make room.

## Privacy

Entries hold content, so they are stored with your other data and shown only to you. They never go into an office signal, a push message, a share link or a log line, and no agent or model can read them back. The one exception is an entry you pin yourself: that copy is as visible as the canvas you put it on, also to agents that may read that canvas.

## Limits

Writing an entry is best effort. If the storage fails, takes longer than five seconds, or the app crashes at exactly that moment, the work itself is not affected but its entry can be missing.

## For developers

- Decision and rationale: ADR 0185.
- `src/Agent42.Agents/Logbook/`: `LogbookWriter` (`ILogbookWriter`, never throws), `LogbookGrain` (the index), `LogbookMonthGrain` (one document per user and month), `AgentGrain.Logbook.cs` (reminders, mail, agent runs), `LogbookReport` (the rules of `log_work`), `LogbookTools` (the chat tool), `LogbookSessionGrain` (client sessions, in memory). `src/Agent42.Backend/Logbook/`: `LogbookReader`, `LogbookMcpTools` and the endpoints. The fleet and background services write from `FleetTaskService.Logbook.cs` and `BackgroundRunService.Logbook.cs`.
- Endpoints: `GET /api/logbook?before=&q=&kind=&outcome=&project=&limit=`, `GET` and `DELETE /api/logbook/{id}`, `POST /api/logbook/seen`, `POST /api/logbook/{id}/pin` (`{ "canvasId": "..." }`), `DELETE /api/logbook`.
- Page: `src/Agent42.Backend/wwwroot/office/logbook.js`. DevHost adds demo entries with `Office__DemoFeed=true`.
