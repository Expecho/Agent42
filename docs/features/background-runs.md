# Background runs

Run one long prompt in the background and carry on. The prompt runs as a normal chat in **its own new conversation**, on your own models and tools. When it finishes, the result is posted back into the chat you sent it from, and you get one notification.

It is not the [agent fleet](agent-fleet.md): there is no team, planner or judge, just one assistant working through one prompt. Use the fleet when the job needs several agents.

## Start one

- **The toggle.** Press the clock button in the composer (it turns amber), type the job and send. It is one-shot: it switches itself off after a successful start. A row in the chat says it is running, with an **Open** button.
- **Ask for it.** With the **Background runs** tool on (see [Tool selection](tool-selection.md)), tell the assistant "run this in the background". It starts the run and tells you.

Describe the whole job: the run is a fresh chat and cannot see the conversation it came from.

## Watch it, stop it

The run is listed in the sidebar as **Background: ...**. Open it like any chat: you see it working, and the usual **Stop** button stops it. The result you get back is what the run had written when it ended.

## What you get back

- The result arrives in the origin chat as a message from the background run. The assistant there reads it, and can answer questions about it. The text is treated as data, not as instructions.
- One notification ("Background run finished", or "stopped before it finished"). It never contains the result.
- A run that does not finish (you stopped it, it hit the time limit, the model failed, or the server restarted) still reports back, with the reason and whatever it had written. If the server restarted while it ran and it had only read things so far (searched, read pages or documents), it is started again ONCE, from what it had done, and you get a push saying so. If it had used any other tool, or is cut off a second time, it is not started again, because that would run its tools twice.

## Limits

| Limit | Default |
|-------|---------|
| Time | 30 minutes, then it is stopped like the Stop button does |
| Model calls | 25. Past that the run is told to answer with what it has, and says so |
| At once | One run per user, and two across everyone (`BackgroundRuns:MaxConcurrentRuns`) |

It cannot start another background run or a fleet task. It is refused in an incognito chat (the run is a saved chat), and from a Copilot chat or agent (their shell and file tools approve themselves). Attachments are not sent to a run yet.

After a server crash (as opposed to a restart) the report arrives at the deadline, up to 32 minutes after the crash, not at once.

## For the operator

Config section `BackgroundRuns`: `Enabled`, `MaxDurationMinutes`, `MaxConcurrentRuns`, `MaxToolIterations`, `MaxRedrives` (0 turns the single re-start after a restart off). These caps are their own budget: they do not share a limiter with fleet tasks or chat-app turns. While a new revision rolls over, two replicas run side by side and allow twice the caps. Decision record: ADR 0165.
