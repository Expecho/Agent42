# Agent42 presence for Claude Code

Shows each Claude Code session as its own avatar in your Agent42 virtual office (`/office/`): working, thinking, waiting for your
permission, finished. Subagents are a count on the avatar. Needs Node 18 or later on your PATH.

## Set up

1. In Agent42, open `/canvas/` and create a canvas agent. Copy its key. Sessions show under this agent, so one agent per machine or
   person keeps them apart. Give it no canvas access if you only want presence.
2. In Claude Code:

   ```
   /plugin marketplace add Expecho/Agent42
   /plugin install agent42-presence@agent42-plugins
   ```

3. Enter your Agent42 URL and the key when asked. The key is stored as a secret.

## What is sent

One small request per hook, to `<your url>/api/canvas-mcp/presence`: the event (for example `tool_start`), the session id, the tool's
**name**, a subagent's id, what it is waiting for (permission or input), the time, and the project **folder name** (up to 24
characters; turn it off with the `send_repo` setting).

Never sent: prompts, tool input or output, file paths, the transcript, or any message. A session started in your home folder sends no
folder name (it would be your account name).

Your office shows the session while it lives. When it ends without having called `log_work`, and it was more than a quick look, your logbook keeps
one entry for about a year: the folder name, when it ran and how long. With `send_repo` off the entry has no folder name. You can delete it on
`/office/`.

To get a useful entry instead, connect the canvas MCP server too and tell Claude Code (for example in your `CLAUDE.md`) to call `log_work` once when a
piece of work ends.

Claude Code has no hook for some things, so the avatar can lag:

- After you approve a permission prompt it keeps showing "waiting" until that tool finishes.
- After you interrupt with Esc, or refuse a prompt, it can stay "waiting" or "working" until your next message.

The hooks run in the background, print nothing, and do nothing if Agent42 is unreachable.

## Test

```
node --test scripts/*.test.mjs
```
