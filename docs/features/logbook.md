# Logbook

The logbook is where you look back at **what your agents did and what came out of it**. Open it from the [virtual office](virtual-office.md): the **Logbook** button at the top, or the section under the list of agents.

## What gets an entry

| Work | Entry |
|---|---|
| Fleet task | One per task, however it ended |
| Background run | One per run |
| Reminder | One per reminder per day, with a run count |
| Gmail watch | One per chat per day, with a run count |
| Agent run over the API, inbound email | One per agent per day, with a run count. It shows the latest run |

Ordinary chats, chats in Telegram, Slack and the like, incognito chats and `ask_agent` calls from outside get **no** entry.

An entry has a title, how the work ended, the first 1000 characters of the result, and links to the chat or task. No model is called to write it.

## Reading it

Entries are listed newest first, by day. Search looks in the title, the text, the project and the author; the filters narrow by kind of work, outcome and project. A line marks what is new since your last visit. Work that ran over the end of a month is listed with the month it began in. `/office/?view=logbook&log={id}` links to one entry.

## Keeping and deleting

- Entries stay for **a year** after the end of their month. An account nobody uses keeps them until the logbook is next read or written.
- **Delete** removes one entry and **Clear all** removes everything, both after a confirmation in the page.
- Deleting a chat or a fleet task yourself deletes its entries too. An agent's automatic retention cleanup keeps them.
- A very full month (about 1.5 MB) shortens its oldest entries, and after that takes no new ones. Nothing is dropped to make room.

## Privacy

Entries hold content, so they are stored with your other data and shown only to you. They never go into an office signal, a push message, a share link or a log line, and no agent or model can read them back.

## Limits

Writing an entry is best effort. If the storage fails, takes longer than five seconds, or the app crashes at exactly that moment, the work itself is not affected but its entry can be missing.

## For developers

- Decision and rationale: ADR 0185.
- `src/Agent42.Agents/Logbook/`: `LogbookWriter` (`ILogbookWriter`, never throws), `LogbookGrain` (the index), `LogbookMonthGrain` (one document per user and month), `AgentGrain.Logbook.cs` (reminders, mail, agent runs). `src/Agent42.Backend/Logbook/`: `LogbookReader` and the endpoints. The fleet and background services write from `FleetTaskService.Logbook.cs` and `BackgroundRunService.Logbook.cs`.
- Endpoints: `GET /api/logbook?before=&q=&kind=&outcome=&project=&limit=`, `GET` and `DELETE /api/logbook/{id}`, `POST /api/logbook/seen`, `DELETE /api/logbook`.
- Page: `src/Agent42.Backend/wwwroot/office/logbook.js`. DevHost adds demo entries with `Office__DemoFeed=true`.
