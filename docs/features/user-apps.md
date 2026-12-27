# Apps

An app is a small .NET program that a chat writes for you and you approve. It does a fixed job without a model each time: fetch something, calculate something, check something. Once approved it is a tool (`app_<name>`) and can run on a schedule.

> **Apps are not sandboxed.** They run inside the Agent 42 server, so app code can reach other users' data. Approval protects you against mistakes and against instructions hidden in text a model read. It is **not** a security boundary. Read the code before you approve it.

## Make one

1. In a normal chat (not incognito), with the **App builder** tool on (see [Tool selection](tool-selection.md)), ask for it: what it reads, what it prints, which services it calls and which secrets it needs.
2. The build runs in the background for a few minutes. A GitHub Copilot session writes the app and its tests; the server then runs the tests itself. It needs a model that works with Copilot agents, and Copilot's built-in tools switched on.
3. You get a notification. Open **Settings > Apps**: read the code, the tests, the test output, the secrets it asks for and the packages it uses, then **Approve** or **Reject**.
4. Tick the app under **Tools** in the chat (or in a custom agent). An app is never on by default.

Any change to an app is a new draft that you approve again. The old version keeps running until you do.

## Secrets

Set values under **Settings > Apps > Secrets**. They are stored encrypted, shown to nobody afterwards, and shared by your apps: each app receives only the names it lists. Output is scrubbed of the values, which catches accidents, not a hostile app.

## Schedules

Ask a chat to run a ticked app on a schedule ("run `rates` every weekday at 8"). The timing rules are those of [scheduled prompts](scheduled-reminders.md), and you cancel it the same way.

- No model runs when the app fires. An app that prints nothing stays silent.
- Output is answered by a model **with no tools**, and you get a notification. A later turn in that chat does have tools and sees that output, marked as data.
- A failure is reported once, until the app succeeds again.
- A run that is lost to a server restart is not repeated.
- Unticking the app in that chat stops the runs. If the chat stays busy for ten minutes, a report is dropped.
- Copilot chats can call apps but cannot schedule them.

## Where apps work

Chats, Copilot chats, agent fleet tasks, custom agents (API, inbound email, chat apps, agent MCP). Outside a normal web chat an app can only be called, never written or scheduled, and only if the agent or task selection lists it by name. Evals and mail-watch turns never get apps.

## Limits

10 apps per user, 32 KB of code, 10 secret names per app, 60 seconds per run, 120 seconds per build, 8 KB of output, one build or run at a time per server replica. Packages must be pinned (`#:package Name@1.2.3`).

## For operators

- Off switch: `Apps:Enabled=false` (Bicep `appsEnabled`, `APPS_ENABLED` in the compose files). Nothing is registered and schedules are skipped.
- The image carries the .NET SDK, so it is much larger, and the backend defaults to 0.5 CPU / 1 GiB.
- Building needs access to nuget.org. The build cache is in memory, so the first run after a restart rebuilds (about 20 s).
- A self-hosted server with no sign-in (`compose.yaml`) lets anyone who can reach it write, approve and run code.

## Known limits

- An app can read and change other users' data, approve drafts and change secrets. So can a Copilot chat with a shell.
- A process an app detaches can live until the container restarts.
- Deleting an app does not untick its name. A later app with the same name is ticked wherever the old one was, once you approve it.
- At 1 GiB a build under load can run out of memory.
