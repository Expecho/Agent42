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

Never sent: prompts, tool input or output, file paths, the transcript, or any message. Agent42 keeps a 7-day timeline of state
changes, which includes the folder name.

The hooks run in the background, print nothing, and do nothing if Agent42 is unreachable.

## Test

```
node --test scripts/*.test.mjs
```
