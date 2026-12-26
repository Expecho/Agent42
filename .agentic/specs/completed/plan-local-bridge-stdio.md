planned-against: main @ dbee09c

# Plan: stdio MCP servers through the local bridge

## Overview

Agent42 only speaks HTTP to MCP servers. Many servers are stdio-only (`command` + `args`). Let the local bridge
start such a server on the user's machine and relay to it, so it works for hosted and Docker installs with no
server-side process execution.

```
Agent42.LocalBridge --server <agent42-url> --stdio -- <command> [args...]
```

## Decisions (user)

- Stdio goes in the **helper**, not in the Agent42 server/container. Server-side stdio was rejected for now: anyone
  able to add an MCP server could run commands in the app's container.

## Design decisions (made while planning; confirm at approval)

- `--stdio` is a flag followed by `--`; every token after `--` is the command and its arguments, verbatim (a token
  such as `--yolo` there belongs to the server, not the helper). `--stdio` and `--upstream` together is an error;
  so is `--stdio` with no `--` or nothing after it, and `--` without `--stdio`.
- **One child process per bridge channel**, matching today's "one upstream session per channel" (ADR 0076).
  Rejected: one shared process, which needs JSON-RPC id remapping and multiplexed `initialize`. Consequence: a
  stateful server (a browser driver, say) can run more than once. The backend holds more than one channel.
- **The helper starts the process itself** (`Process`, `ArgumentList`) and speaks MCP over its pipes with the
  SDK's `StreamClientTransport`. It does **not** use `StdioClientTransport`: on Windows that wraps every command
  in `cmd.exe /c` with partial escaping (breaks a path with spaces plus a quoted argument; expands `%VAR%`).
  On Windows the helper resolves the command through `PATH`/`PATHEXT`. A `.exe` is started directly. A
  `.cmd`/`.bat` (`npx`) needs `cmd.exe /d /s /c` with every token quoted; an argument containing `"` or `%`
  is then refused at launch with a message.
- **Startup check:** in stdio mode the helper starts the server once before dialing, does a full MCP handshake
  and `tools/list`, logs the count and stops it. Timeout 5 minutes (a first `npx`/`uvx` download). Failure exits
  with code 2.
- **Known limit:** each channel still starts its own process inside the backend's 10 s connect budget
  (`UserMcpToolProvider`, `McpConnectionTester`). The startup check only warms the download cache. A server that
  takes longer than that to boot is skipped; the docs say to install it rather than run it through `npx`, and
  that a server ignoring the SDK's `server/discover` probe loses 5 s of the budget (ADR 0076 Verification).
- The child inherits the environment (servers take their API keys that way) **minus `AGENT42_BRIDGE_KEY`**.
- ADR: an amendment block in 0076, not a new ADR (the shape used for `a` and `--yolo`).

## Context & constraints

- `IUpstream` (`tools/Agent42.LocalBridge/UpstreamChannel.cs`) is the seam: `ConnectAsync` returns an
  `ITransport`. The channel relay, the confirmation gate and the backend are transport-agnostic.
- `ModelContextProtocol` 2.4.1 is already referenced. Its `StreamClientTransport` takes the child's stdin and
  stdout streams. Process lifetime is ours: close stdin, wait up to 5 s, then `Kill(entireProcessTree: true)`.
  Kill the tree even if the direct process (`cmd.exe`) already exited, as far as the OS allows. **Unverified:**
  that an `npx` server's grandchild `node` process is gone afterwards; step 1 checks it on Windows.
- Server stderr is printed on the same console as the confirmation prompt. Every line goes through
  `ConfirmationGate.Sanitize`, is cut at 200 characters (a padded line must not wrap into something that looks
  like a `Tool:` line) and carries a `[server]` prefix. The error path too: never print an exception message
  from the server's launch or handshake unsanitized (log the type name, as `UpstreamChannel.RunAsync` does).
  Never log the server's arguments (they may hold tokens); log the executable name only.
- `BridgeClient.DispatchAsync` awaits a channel's disposal inside the socket receive loop. With a child process
  that can take `ShutdownTimeout`, stalling every channel and the keep-alive; `ServeAsync` disposes channels one
  by one (up to 16).
- When the **helper** closes a channel (`UpstreamChannel.CloseTowardBackendAsync`), nothing comes back from the
  backend, so the channel stays in the dictionary and its process would live until the socket drops.
- The gate's texts say "browser action"; with any stdio server that is wrong.
- Merging a change under `tools/Agent42.LocalBridge/**` to `main` auto-releases the next **patch** version
  (`.github/workflows/release-local-bridge.yml`). That is accepted; no tag is pushed.
- Gotchas "The bridge confirmation gate…" and "The bridge key is accepted from the `X-Api-Key` header only…" apply.
- `LocalBridgeReleaseTests.ReleaseNotes_DocumentEverySwitch` fails unless every switch in `BridgeOptions.Usage`
  is in the workflow's release notes.

## Affected areas

- `tools/Agent42.LocalBridge/`: `BridgeOptions.cs`, `UpstreamChannel.cs`, `BridgeClient.cs`, `Program.cs`,
  `ConfirmationGate.cs`; new `StdioUpstream.cs`
- New `tests/Agent42.StdioStub/` (tiny console stdio MCP server), `Agent42.slnx`, `tests/Agent42.Tests/Agent42.Tests.csproj`
- `tests/Agent42.Tests/LocalBridgeHelperTests.cs`; `LocalBridgeKestrelTests.cs` and `LocalBridgeLiveTests.cs`
  construct `BridgeOptions` positionally and may need the new shape
- `.github/workflows/release-local-bridge.yml` (release notes only)
- `docs/features/remote-mcp-servers.md`, `.agentic/decisions/0076-…md`, `.agentic/gotchas.md`

No backend, `wwwroot`, Bicep or persisted-state change.

## Steps

1. **Stub server + `StdioUpstream`.** Add the stub project: tools `echo` (read-only), `env` (value of a named
   variable plus the PID) and `write` (**not** read-only; writes a marker file); an ESC sequence on stderr at
   start. Add `StdioUpstream : IUpstream` (resolve, start, stream transport, stderr relay, bridge key removed,
   tree kill on dispose). Tests include a command path and an argument with spaces, and on Windows a `.cmd` shim.
   Verify: `dotnet test Agent42.slnx --filter LocalBridge` **on Windows** (CI is Linux, so the `.cmd` path is
   only proven locally). Run once by hand with a real `npx` server and confirm no `node` process remains.
2. **Options and wiring.** Parse `--stdio -- …`; make the upstream either a URL or a command; update `Usage`;
   `Program.cs` picks the implementation and runs the startup check; `BridgeClient` logs the executable name
   instead of the URL. Add every new switch to the release notes in the same step (the release test requires it).
   Verify: parser tests, `LocalBridge*` tests.
3. **Channel teardown.** Dispose a channel the helper closes itself, not only on a backend `close`. Dispose
   without blocking the receive loop, and dispose the rest in parallel on disconnect; `RunAsync` still awaits all of them before returning, so no child outlives the helper
   on Ctrl+C. Test with a fake upstream whose disposal is held open.
4. **Neutral wording** in the gate texts and the console prompt header ("tool call", not "browser action").
   Tests reference the constants; search for literal copies. The Chrome extension's `lib/gate.js` keeps its
   "browser action" wording on purpose (it only drives a browser).
5. **Docs** (parallel with 3 and 4): feature doc section (`--stdio` example, one process per session, gate still
   applies, `readOnlyHint` is the server's own claim), 0076 amendment, gotcha (stderr sanitizing + key stripping).
6. **End to end by hand:** DevHost + helper with `--stdio`, Test button reports the tool count; stop the helper
   and confirm no server process is left. PowerShell must pass `--` through to the executable.

## Acceptance criteria → tests

All in `tests/Agent42.Tests/LocalBridgeHelperTests.cs`.

| AC | Test |
|----|------|
| `--stdio -- cmd a b` parses; switches after `--` stay with the server | `Options_Stdio_TakesTheRestVerbatim` |
| `--stdio` + `--upstream`, missing `--`, empty command, stray `--` are errors | `Options_Stdio_RejectsBadCombinations` |
| A `tools/call` reaches a stdio server and the answer returns | `Stdio_RoundTrip` |
| The gate applies to stdio calls (denied call never reaches the server) | `Stdio_DeniedCall_NeverReachesTheServer` |
| The child does not see `AGENT42_BRIDGE_KEY`, does see other variables | `Stdio_StripsBridgeKey_InheritsTheRest` |
| A backend close, a helper-side failure or helper exit ends the process | `Stdio_ProcessEndsWithTheChannel` |
| Paths and arguments with spaces arrive unchanged (incl. through a `.cmd` on Windows) | `Stdio_PassesArgumentsVerbatim` |
| `"` or `%` in an argument to a `.cmd` is refused | `Stdio_RefusesUnsafeBatchArguments` |
| A working server passes the startup check and its arguments are not logged | `Stdio_StartupCheck_LogsCountNotArguments` |
| Server stderr cannot write escape codes or long lines, on the error path either | `Stdio_SanitizesServerStderr` |
| A command that cannot start fails the startup check, exit code 2 | `Stdio_StartupCheck_FailsOnBadCommand` |
| A slow teardown does not block other channels | `Client_SlowDispose_DoesNotStallOtherChannels` |

## Quality gates (`.agentic/quality-gates.yaml`)

| Gate | Threshold |
|------|-----------|
| coverage_new_code_pct_min | 80 (`node .agentic/scripts/check-new-code-coverage.mjs`; `tools/` is not counted) |
| cognitive_complexity_max | 15 |
| method_lines_max | 80 |
| method_params_max | 11 |
| e2e_failing_tests_max | 0 |
| vulnerable_packages | 0 |

Plus `dotnet build`, `dotnet test Agent42.slnx`, `dotnet format Agent42.slnx --verify-no-changes`.

## Out of scope

- Stdio servers started by the Agent42 server or container.
- A config file or several servers per helper (one key, one server, one helper, as today).
- Sharing one process across channels.
- The UI's command hint and the Chrome extension.
- Prompt-free handling beyond the existing `--auto-approve` / `--yolo`.

## Review

Critic (2026-12-26): "not ready" on the first draft, 7 findings. All accepted and folded in above; none rejected.
The main change: the helper starts the process itself instead of using `StdioClientTransport`.

## Divergence from the plan

- Server stderr also has white-space runs collapsed and is broken into 60-character prefixed pieces: a 200-character
  line alone still wraps on an 80-column console.
- A `.cmd` argument's trailing backslashes are doubled, so the program behind the shim does not read `\"`.
- `UpstreamChannel` gained `ClosedItself`; `BridgeClient` keeps its channels in a nested `ChannelSet`.
- Tests beyond the AC table: `Stdio_ProcessEndsWithAFailedChannel_EvenWhenItIgnoresStdin`,
  `Stdio_KillsTheTreeBehindABatchShim` (Windows), `Stdio_StartupCheck_CancelledReturnsQuietly` (Ctrl+C during the
  check crashed the helper in the first implementation).
- The stub also has an `args` tool and a `--linger` mode.
- The `--yolo` warning and usage text mention acting on this computer, not only the browser.
- Hand checks done on Windows: a real `npx` server left no `node` or `cmd` process after the startup check; through
  DevHost, Test reported 15 tools and no server process was left after it or after killing the helper.
