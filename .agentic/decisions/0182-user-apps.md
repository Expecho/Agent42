---
id: 0182
date: 2026-12-27
status: accepted
tags: [apps, code-execution, security, scheduling, tools, egress, infra]
supersedes: []
extends: [0021, 0085, 0097, 0161]
amends: [0070]
---

# User apps: agent-written .NET programs as tools and scheduled jobs

## Context
A recurring job (fetch, compute, check) redone by a model each time costs tokens and drifts. The owner wants an agent to write it once as a .NET file-based app that the user approves and that then runs without a model.

## Decision
- **Where it runs:** a child process inside the app container. No sandbox. The risk that app code reaches other users' data is **accepted** by the owner. Hardening that exists: the host process is non-dumpable (`prctl`), a startup hook makes the app process non-dumpable too and delivers secrets on stdin, the child gets a cleared environment, output is capped and secret values are masked.
- **Approval is advisory, never a boundary** (as ADR 0121 is for the owner tier). A Copilot shell or an approved app can approve drafts and overwrite secrets; a no-auth self-host has no protection. Never write "only approved code can run" as a security claim.
- **The builder executes unapproved code.** It is a default-mode Copilot session with fake secret values, a minimal environment, no user tools, MCP or memory, in a workspace that is deleted. The host re-runs the tests before storing a draft. The built-in-tools kill switch disables it.
- **Explicit-only selection:** an app is offered only for an `app:{name}` key that a selection lists. `null == all` (ADR 0021) never implies an app, so no existing agent or chat gains one. The `app_builder` key is an ordinary key, so a `null` selection does gain the authoring tools, which refuse outside a browser turn. A deleted app's name stays in selections, so a later app of that name is ticked there again once approved. Unticking an app also stops its scheduled runs in that chat.
- **Authoring is allow-listed:** `build_app` and `schedule_app` work only in an interactive, non-ephemeral turn. Every other door is call-only. ADR 0070 is amended: an `ask_agent` call can run the apps its agent lists.
- **Schedules:** the tick consumes the occurrence, then hands the run to the host (at most once; lost on a restart). Output goes to a report turn on a bare model client with no tools, providers or memory, and that turn can't be edited or regenerated. No scheduling from Copilot chats.
- **Kill switch:** `Apps:Enabled` (default on) registers nothing when off.

## Egress (ADR 0013)
An approved app sends whatever its code sends, to wherever its code says, with the user's secrets. A build resolves packages from nuget.org and sends the specification to the user's own model provider. A report turn sends the app's output to the user's own model provider.

## Per replica
The build cache, the one-at-a-time run gate and the "one build at a time" guard are in memory, per replica.

## Alternatives rejected
- A sandbox or separate container: more infrastructure than a personal project wants now. This is the change to make if strangers are ever invited.
- Running on the user's machine through the local bridge: apps must run on a schedule with no machine awake.
- A tool-capable report turn: app output is untrusted text, and an unwatched turn with tools is the injection path ADR 0162 closes.

## Consequences
The image carries the .NET SDK and the backend default is 0.5 CPU / 1 GiB. See `docs/features/user-apps.md` and `.agentic/specs/completed/plan-user-apps.md`.
