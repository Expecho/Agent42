# Agent42

> Personal AI chat agent ("Agent 42"): Orleans-hosted conversations wrapping Microsoft
> Agent Framework agents on Azure OpenAI, with a static web UI, deployed to Azure Container Apps.

**Stack:** .NET 11 · Orleans 10.4 (grains; Cosmos or Postgres persistence + reminders, `Storage:Provider`) · Microsoft Agent
Framework 1.28 · ASP.NET Core minimal APIs · Aspire 17.0 (local orchestration) · vanilla-JS
frontend in `wwwroot/` · Bicep + GitHub Actions → Azure Container Apps

## Commands

| Task | Command |
|------|---------|
| Install | `dotnet restore Agent42.slnx` |
| Run dev (offline) | `dotnet run --project tools/Agent42.DevHost` — canned LLM, in-memory grains; UI at http://localhost:61326 |
| Run full stack | `dotnet run --project src/Agent42.AppHost` — Aspire + Cosmos emulator (needs Docker and Aspire CLI 17+) |
| Self-host (no Azure) | `docker compose up -d` after `cp .env.example .env` (pulls the published images, ADR 0130; `-f compose.yaml -f compose.build.yaml up -d --build` builds from source) — Postgres + a volume, UI at http://localhost:8080, no auth (ADR 0127) |
| Docker + Azure storage + Entra sign-in | `docker compose -f compose.azure.yaml up -d` after filling the `compose.azure.yaml only` block of `.env` (`Auth:Mode=entra`, the app does the OIDC sign-in, ADR 0145; see `docs/setup/docker-entra.md`; the one-time Entra + role setup is `infra/docker-entra-setup.sh`, run by the user, never the agent) |
| Test | `dotnet test Agent42.slnx` |
| Lint | `dotnet format Agent42.slnx --verify-no-changes` |
| Type check | `dotnet build Agent42.slnx` |
| Code shape | `node .agentic/scripts/code-shape.mjs` — method length (lines of code), params, class size per `src/`, `tools/`, `tests/`; `--json <file>` writes machine-readable output (baseline: `.agentic/code-shape-baseline.json`). A report, not a gate |
| Android app (test, lint, build) | `./gradlew test lint assembleDebug` in `tools/Agent42.Android` — needs JDK 21 + Android SDK (`ANDROID_HOME`); CI runs it in `.github/workflows/android.yml` |
| E2E browser smoke (DevHost) | `npm ci && npx playwright install chromium && E2E_PROJECT=devhost npx playwright test devhost canvas apps office` in `tests/e2e` — starts DevHost itself; CI job `e2e-devhost`. Self-host layer: `.github/workflows/e2e-selfhost.yml` (see `docs/features/self-hosting.md`) |
| Post-deploy smoke | `bash infra/smoke-test.sh <base-url> [--no-auth-wall]` — curl only; run by the `smoke` job in `.github/workflows/deploy.yml` after `deploy` (ADR 0151) |

## Hard rules

1. **Never commit or push to a protected branch.** The list lives in ONE place —
   `branches.protected` in `.agentic/quality-gates.yaml` — and is enforced from there
   by the agent hook (`.claude/hooks/protect-main.mjs`) and the human hook (`lefthook.yml`).
   Always a branch (`feature/*`, `fix/*`, `hotfix/*`) + MR.
2. **Code is the source of truth.** Docs in this repo are pointers and rationale, never
   authority on structure. On conflict, trust code and fix the doc in the same MR.
3. **Quality gates** live in `.agentic/quality-gates.yaml` — read them, never hardcode
   thresholds. Tests are written alongside implementation, never deferred.
   **Every gate there must name a measuring tool in this repo (ADR 0050)** — a threshold
   nothing measures cannot fail, so it is not a gate. Adding one without tooling fails
   `QualityGateTests`. Never estimate an "Actual" value to fill a gate table; report
   SKIPPED and fix the gate.
4. **Dependency versions are resolved, never recalled.** When adding a package, never
   write a version number from memory — let the tooling resolve the latest stable
   (`dotnet add package X`, `npm install X@latest`) and pin it where the repo pins
   versions (e.g. `Directory.Packages.props` under Central Package Management).
5. **Azure RBAC changes are never executed by the agent.** Prepare the exact
   `az role assignment` / `az rest` command and hand it to the user to run.

## Where knowledge lives

| What | Where | When to use |
|------|-------|-------------|
| Decisions + rationale | `.agentic/decisions/` (ADRs) | Before proposing any architectural change, grep here for prior art and supersessions |
| Non-obvious constraints | `.agentic/gotchas.md` | Read the entries for your area before changing it |
| Canonical code shapes | Exemplar paths listed in `.agentic/gotchas.md` | Copy the exemplar's shape for new code; never invent structure |
| Multi-session plans | `.agentic/specs/` | Active plans; move to `specs/completed/` when done |

## Working agreement (the loop)

**Choosing a workflow:** nontrivial change → `/plan`, then `/execute-plan` (per-step
test gating) — each in a fresh session (`/clear`); the spec in `.agentic/specs/` is
the complete handoff between them. Small urgent fixes go direct — minimal diff,
regression test mandatory, always a `fix/*` or `hotfix/*` branch. Run `/audit-docs`
periodically and after large refactors.

**Before a change:** read `gotchas.md` entries for the touched area → open the relevant
exemplar file → validate assumptions with search, not memory.

**After a change:** made a decision with alternatives? → `/decide`. Hit a trap the code
can't express? → `/gotcha`. Diff invalidates a doc claim? → fix it in the same MR
(`/sync-docs`). Then run test + lint before reporting completion.

**Parallel subagents:** for read-only fan-out (verifying claims, locating shapes,
mining history) dispatch `scout` subagents (`.claude/agents/scout.md` — cheap model
tier, evidence-or-unverified discipline) and keep judgment in the main session.
Dispatching two or more write-capable subagents concurrently requires worktree
isolation (`isolation: "worktree"`) — or run them sequentially. Parallel writers
in one checkout corrupt each other's edits. For plan steps, dispatch
`step-implementer` subagents (`.claude/agents/step-implementer.md`) — they carry
the per-step discipline; plain subagents don't.

**Convention enforcement:** conventions here are enforced by tooling
(`dotnet format` whitespace/IDE analyzers — checked in CI; lefthook pre-push +
`.claude/hooks/protect-main.mjs` for branch protection; **`SonarAnalyzer.CSharp` for
cognitive complexity (S3776), method length (S138) and parameter count (S107), and exactly those three** — ADR 0050/0149). If you find yourself about
to document a mechanical rule, add a lint rule instead.

## Repo-specific notes

This section only points to where things are and lists the rules that apply everywhere. Detail belongs in the
ADR (the *why*) and in `.agentic/gotchas.md` (the *trap*). Before touching a feature, read its ADRs
from the map below, plus any ADR that amends them (grep for the number). Don't add feature write-ups here.

### Project facts

- Personal/experimental project (Peter Bons). There's exactly one external consumer surface: the
  `Hindsight.AgentFramework.Net` package from https://github.com/Expecho/Hindsight.AgentFramework.Net
  (ADR 0056). Its public API and issue tracker are owned. Everything inside Agent42 is private and can
  change freely.
- Deploy: push to `main` → `.github/workflows/deploy.yml` (`preflight` → shared infra → build/push → Bicep).
  Tenant-specific values (registry, environment, resource group, domain, client id) are **repo variables**, not code
  (ADR 0128). The variables are documented in `docs/features/azure-deployment.md` (prod's values live only in the repo's Actions variables), which also covers deploying to another
  tenant with `infra/bootstrap.sh`. Prod runs behind Entra ID Easy Auth at chat.agent42.nl. Read gotchas before
  touching IAM/infra.
- The AI Foundry account `Agent42` is in a *different* RG (`agent42`) and is dormant (ADR 0017/0019); the deploy no
  longer grants anything on it.
- **No operator model of any kind** (ADR 0019 + 0030): chat, embedding, image and speech models are all
  per-user providers (ADR 0018). A user with none gets an empty picker and a gated composer.
- Frontend is vanilla JS: native ES modules in `src/Agent42.Backend/wwwroot/js/` with no build step,
  and `main.js` is the composition root (ADR 0041).
- Both projects use feature folders with a **flat namespace** (ADR 0039/0040). See the cross-cutting rules below.

### Manual prerequisites (GitHub Actions secrets and config)

| Input | Missing means |
|-------|---------------|
| Repo variables `AZURE_RESOURCE_GROUP` + `AUTH_CLIENT_ID` (and, for prod, the rest of the table in `docs/features/azure-deployment.md`) | The deploy fails `preflight`, by design: an absent variable expands to an empty string, and empty means "off" (ADR 0128) |
| `SEARXNG_SECRET` | **App down.** The sidecar crash-loops, and ACA gates revision health on every container (ADR 0011) |
| `GOOGLE_MAPS_API_KEY` | Location returns coordinates without an address (ADR 0012) |
| `TAVILY_API_KEY` / `FIRECRAWL_API_KEY` | Operator **fallback** keys: a user's own key (Settings > Web search, ADR 0157) wins per provider. With neither, search stays on the SearXNG sidecar alone and no hosted call is made. Setting one sends search queries to that vendor (ADR 0155) |
| `HINDSIGHT_API_KEY` | No long-term memory, zero calls are made, and the picker shows no memory row (ADR 0131). This is the operator's egress switch (ADR 0056/0057) |
| `VAPID_PRIVATE_KEY` | Web Push is hidden (ADR 0028) |
| `MAILGUN_SIGNING_KEY` + MX for the in.agent42.nl subdomain → Mailgun + a Route forwarding to `/api/email-in` | `/api/email-in` answers 503 and no inbound email is accepted. The app boots (ADR 0096) |
| `GH_OAUTH_CLIENT_SECRET` + `GitHub:OAuth:ClientId` (committed) + OAuth App callback `https://chat.agent42.nl/api/providers/github/callback` | "Sign in with GitHub" is hidden and `/api/providers/github/start` answers 503. The app boots (ADR 0108) |
| `APPLICATIONINSIGHTS_CONNECTION_STRING` | No App Insights export. The app boots and sends telemetry to OTLP only (ADR 0077) |
| `ANDROID_KEYSTORE_BASE64` + `ANDROID_KEYSTORE_PASSWORD` + `ANDROID_KEY_ALIAS` + `ANDROID_KEY_PASSWORD` | The Android app's release job fails and no APK is published. PR checks still run. The key must never change, or installed apps can't update |
| `signalEnabled` (Bicep param, default `false`) | Signal isn't offered and no signal-cli runs. Turn it on only after the plan's Azure Files measurement (Step 24) and confirming the Copilot-shell risk in ADR 0111's phase 3 amendment |
| `Access:Owners` (Entra object ids; ships empty, set from the `ACCESS_OWNERS` repo variable) | An empty list makes nobody an owner, so `/dashboard`, `/logs`, `/api/diagnostics` and `/api/config-health` answer 404 to everyone. **Never list `local-dev`** (ADR 0062/0121) |
| MCP OAuth redirect URI `https://chat.agent42.nl/api/mcp/oauth/callback` | Must be registered in each provider's app registration (ADR 0025) |

### Cross-cutting rules (each has a gotchas entry)

1. **Agents/Backend types stay in the flat root namespace.** Cosmos grain storage writes `$type` with the
   full CLR name, so a folder-shaped namespace makes every stored document unreadable (ADR 0039).
   IDE0130 is disabled on purpose. `[Alias]` protects only the binary path.
2. **New persisted fields are trailing `[Id(n)]` with a default, and need no migration.** Prove them on the Cosmos
   JSON path (`GrainStorageSerializerTests`), not only the binary one. Never write a collection expression
   into `IReadOnlyList<T>` grain state.
3. **Every MR that touches `wwwroot/js/` bumps `CACHE` in `sw.js`.** `SHELL` is all-or-nothing, and a module
   unreachable from `main.js` is invisible to every source-text guard (ADR 0041). The SW never caches `/api`.
4. **Easy Auth `excludedPaths`** in `infra/modules/container-app.bicep` matches **exactly** unless the entry
   ends in `/*` (ADR 0042), which `EasyAuthExclusionTests` pins. An excluded endpoint is public: it
   self-enforces, fails closed, and takes the userId from a directory grain, **never** `GetUserId()`.
   `UseForwardedHeaders` must stay the first middleware.
5. **A tool's return value is persisted into the 2 MB session** (ADR 0004). Truncate it. A continuous
   agent chat is one unbounded grain (ADR 0016/0068/0140).
6. **Per-run state is a `TurnContext`, never a grain field (ADR 0106).** Pass it on the grain side, and read
   `TurnContext.CurrentOrClosed` in tools and providers; a missing context fails closed. Two runs can be in flight
   on one activation, so a field would be shared by both. A handle that names a running turn (`_turnCts`) is
   published by identity.
7. **Registrations (ADR 0105):** a registration identical in every host goes in `AddAgent42Silo()` (grain side) or
   `AddAgent42Api()` (endpoint side); one that varies is a port each host (Backend, DevHost, test silos) registers
   before calling them. `AddAgent42Silo()` fails startup on a missing **direct** grain constructor dependency, but
   not on a transitive one. For endpoint dependencies, prefer optional `IServiceProvider.GetService` resolution (the
   `/api/speech` pattern). A new `AgentApi.*` partial that `MapAgentApi` never calls silently deletes its
   endpoints; `AgentApiReachabilityTests` catches it.
8. **A named `HttpClient` inherits `AddServiceDefaults`' retry pipeline.** Opt out explicitly, and give a
   proxy its own client.
9. **S3776 complexity (15), S138 method length (80 lines of code) and S107 parameters (11, ratcheting down)
   are build errors** (ADR 0050/0051/0149). Split a feature's registration into its own folder, as
   `HindsightRegistration` does. Don't game the metric.
10. **Never reference the community `OrleansDashboard` package.** It crashes the silo on Orleans 10.x (ADR 0062).
11. **A new selectable tool key lands OFF for anyone who ever pressed Save** (`null == all`, ADR 0021).
    Wildcards (`mcp`, `skills`) must be expanded before the picker sees them. The rule the model reads is the
    **tool description**, not a `SKILL.md`.
12. **Know what is per replica** (the pin is lifted since ADR 0181: `maxReplicas` is a parameter, default 1, at most 10, and membership is a real Cosmos/Postgres table since ADR 0174; this state is still per replica, routed across replicas, or single-replica by design: in-process registries, the `/logs` ring buffer, the local-bridge
    socket registry (per replica, reached and revoked across replicas through the mailbox, ADR 0180), the Copilot SessionFs write gate, the local file stores and Postgres advisory-lock gateway lease (ADR 0127), the agent fleet's running-task registry (reachable from another replica through the replica mailbox, ADR 0176: stop, answer and follow route to the owner and a delete is refused while another replica runs the task, the caps count the other replicas, and a per-user claim grain keeps one dream per user), the background runs' registry, per-user/global counters and duration watchdog (ADR 0165), the canvas question waiters (`CanvasQuestionWaiters`, ADR 0168: only an accelerator, every wake and a 2 s backstop re-read the grain and re-check access, so a second replica is covered without messaging), the canvas event hub (a change is broadcast to the other replicas' hubs since ADR 0178, like the office hub's signals), write limiter, per-user hourly write budget, share-poll limiter, per-canvas write locks, the per-user "sweep running" set and the share-live stream gate and subscriptions (ADR 0166; the per-user byte quota counter is durable on purpose, in the index grain), the per-user "eval running" gate (`AgentEvalRunner`, ADR 0172: held until every drain finishes; also a cluster lease since ADR 0177, like the Mailgun replay guard, the plain-name email cap, the MCP OAuth refresh gate and the background-run caps), the virtual office's presence hub (`OfficePresenceHub`, ADR 0173: derived, empty after a restart; its signals are broadcast to the other replicas, ADR 0178; client session state and the presence limiter are per replica, ADR 0184), the `log_work` limiter (ADR 0185), the Copilot chat workspaces
    share mounted into that one replica, the chat gateway's sessions, inbound dedupe and per-chat queues (only the lease holder runs them; a save, delete or delivery on another replica is broadcast to it and the holder reconciles with the directory, ADR 0179), the signal-cli
    child process and its store, and the user apps' build cache, one-at-a-time run gate and build slot (ADR 0182)). `infra/main.bicep` pins min = 1 and defaults max to 1 (ADR 0181); Copilot chat workspaces and Signal stay single-replica and Signal refuses to start above 1. A revision rollover still overlaps two replicas
    briefly; the chat gateway covers that with a Blob lease (ADR 0111), and anything else that holds an outbound
    connection or a single-writer store needs the same (the signal-cli daemon runs only while the lease is held).
    Resumable chat turns (ADR 0153) add in-process state (`TurnFeed`, `ChatTurnRegistry`) but are correct across replicas through the
    store (`StoreReader`); only incognito turns, kept in memory, are same-replica only.
13. **Egress is a design property.** Anything that sends conversation content to a third party is an ADR 0013
    extension and must be recorded as such in its ADR. Don't write "following ADR 0008" for an always-on,
    ungated provider: 0008 rejected that shape. Chat-app replies (ADR 0111) are one: opt-in per connection, and stored
    by the chat platform under the user's own bot.
14. **The owner tier is advisory, never isolation (ADR 0121).** `IOwnerPolicy` (`Access:Owners`, shipped empty and set from the `ACCESS_OWNERS` repo variable, post-alias id,
    fails closed) gates `/dashboard`, `/logs`, `/api/diagnostics` and `/api/config-health` through `OwnerGate`, and decides whose
    span content `NonOwnerContentRedactor` keeps. Any signed-in user can run the Copilot shell, which can forge the principal
    header, so never write "only owners can" as a security claim. Usage is scoped by the object id, never the email.
### Feature map (area → ADRs)

| Area | ADRs |
|------|------|
| Core: grain per conversation, auth, persona snapshot, blob attachments, profile | 0001, 0002, 0003, 0004, 0005 |
| Telemetry, `/logs` console, usage dashboard + estimated cost (checked-in price table), Orleans dashboard, App Insights export | 0009, 0010, 0031, 0054, 0062, 0077, 0104, 0110 |
| Identity alias (second Entra account, an **authorization grant**); Easy Auth session lifetime, login hint, sign out; **invite-only sign-in (assignment required + B2B guests, no `allowedPrincipals`) + the advisory owner tier** (`Access:Owners`, `OwnerGate`, own-data-only usage, non-owner telemetry redaction); **native Entra sign-in as an opt-in alternative to Easy Auth** (`Auth:Mode=entra`: OIDC in the Backend, header stamper + gate as the trust boundary, `/.auth/*`, public list pinned to the Bicep) | 0074, 0090, 0121, 0145 |
| Model providers: multi-provider, Foundry key, per-user overlay, no baseline, Responses API, hosted tools, Anthropic (Claude) kind + compatibility shim, prompt-prefix caching (stable prefix, Azure cache key, cached tokens), Claude hosted web search (swapped in below the function layer on interactive turns, per-identity fallback), GitHub Copilot kind (Sign in with GitHub, copilot-agents-only models), Auto model (a per-user Decision-1 router kind, sticky per-turn routing, reserved `auto` value; picture requests route to an image model as a one-off turn; Auto can be the default model) | 0013, 0014, 0015, 0017, 0018, 0019, 0033, 0103, 0104, 0108, 0137, 0138, 0139, 0156 |
| Image generation, speech (STT/TTS/voice loop), server-side transcription model (chat voice notes), reasoning output (+ summary fallback, visible empty replies) | 0006, 0020, 0037, 0038, 0071, 0113, 0136 |
| Document RAG, per-user embeddings, web documents into RAG, sequential `read_document` (re-ingest replaces), fleet workspace documents | 0007, 0008, 0030, 0066, 0098, 0101 |
| Web search (SearXNG sidecar, engines, proxied UI; optional Tavily/Firecrawl/Exa fallback chain, operator keys as the fallback, SearXNG never benched; **per-user order, keys and Claude hosted switch**, a Settings > Web search tab, resolved per call, per-run `TurnContext` switch); page reading via the keyed vendors (`read_web_page`, no in-container fetch, 0125 amended by 0160); **per-user opt-out of the exact-URL fetch allowlist** (default off, host pre-check stays, browser and gateway turns and fleet only) | 0011, 0059, 0060, 0125, 0155, 0156, 0157, 0159, 0160, 0164, 0170 |
| Location (a client tool since 0093) | 0012, 0093 |
| Selectable tools: three layers, skills, uploaded skills (one install path, `UserSkillInstaller`; the dream may propose edits, 0146; the two shipped skills follow their tool key, no picker row), memory | 0021, 0048, 0049, 0057, 0126, 0146 |
| Long-term memory (Hindsight; **no delete path**; picker row hidden without a key) | 0056, 0057, 0131 |
| MCP client: config, OAuth (per-request refresh + in-turn reconnect + auto re-send), per-server/per-tool selection, test, URL seeding, local bridge, Chrome extension bridge client + MCP image results, elicitation (form + URL), MCP Apps (sandboxed `ui://` views, per-server switch, CSP-declared egress) | 0024, 0025, 0026, 0058, 0064, 0067, 0069, 0076, 0081, 0087, 0095, 0109, 0133, 0180 |
| MCP server (agents exposed via `/api/agent-mcp`) | 0070 |
| Stored agents: history mode, API key + `/api/agent-run`, retention (per-agent preset + idle sweep, 0140), outbound webhook (signed, SSRF-guarded egress), inbound email address (Mailgun, untrusted-in; opt-in readable name, 0141), per-agent evals (deterministic trajectory + answer checks on an ephemeral throwaway chat, tools narrowed at bind time, MCP off by default, cases on the registry state with a per-user byte cap, results not stored) | 0016, 0022, 0068, 0094, 0096, 0140, 0141, 0172 |
| Research agent: seeded built-in `Kind`, todo/loop/judge, history fold, live checklist | 0082 |
| Copilot agent kind: GitHub Copilot SDK loop, BYOK, Agent42 tools as custom tools, native skills, SessionFs in Blob, history mirror, phase-1 trust boundary (set aside for fleet Copilot agents by 0097); built-in shell/file/URL tools in chats, auto-approved, kill switch, Azure Files workspaces (0107); on the user's own GitHub Copilot plan via a per-session token (0108) | 0085, 0097, 0107, 0108 |
| Agent fleet (recursive agent teams, `/fleet/`): in-process runner (not a grain), Blob store + SSE replay, judge/fix/new team, Copilot agents with built-in tools, per-task tool override, attached files + workspace-scoped document search, shared canvas (versioned pages, live pane), started from a chat (`start_fleet_task`, auto-approved, result as a background turn; the chat can also list task history and read events and files, not on Copilot chats), live graph view, team todo list (checklist in Details + graph badge), optional clarify interview before planning, optional per-task self-review loop on the result-writing agent, read-only public share link (request, result, canvas, workspace files), analyzer panel on `/fleet/` (a fixed-tool `fleet-analyzer` agent kind: diagnose a task, its events, files and own spans; stop or re-run it, without a new team), nightly opt-in "dream" that learns lessons about team design and applies them to every planner (hourly reminder, a per-user lessons Blob, Lessons view), per-user Advanced settings (26 overridable `Fleet:*` limits, resolved once per task), follow-up threads in the task list (grouped under the first task, latest activity first), dream-proposed targeted prompt edits the user approves or dismisses (allowlisted prompts, re-applied to the current text), dream-proposed skill edits and new skills on the same approve-or-dismiss terms (uploaded skills only, 3 workspaces of evidence, installed through `UserSkillInstaller`), the user's skills, memory recall (never retain), past chats, push (opens the task) and `generate_image` (into the workspace) as fleet-owned per-task tools, on Copilot agents too with MCP, Recover an interrupted task (a new task on its workspace, the approved team rebuilt from the log, no planner call), owner-routed stop/answer/follow through a per-replica mailbox grain + store-counted caps + a cluster-wide dream claim (0176) | 0097, 0099, 0101, 0102, 0115, 0116, 0117, 0118, 0119, 0120, 0122, 0123, 0124, 0135, 0142, 0143, 0144, 0146, 0152, 0154, 0158, 0176 |
| Calendar: now an external MCP server (0053 superseded) | 0063 |
| Scheduled reminders: clock-time `at` + calendar recurrence (once/daily/weekdays/weekly/monthly), a per-user `UserProfile.TimeZone` frozen into each reminder, state-driven tick on `NextDueUtc` with a 60-minute heartbeat, 120-minute late grace, zone-aware `get_date`; **Gmail follow-up watches** (a reserved `__mailwatch` tick polls the Gmail MCP server in code, one draft-only turn in the originating chat, tool allowlist; a turn cut off by a restart is re-run once, ADR 0175) | 0161, 0162, 0175 |
| Push: away replies, model-invoked, user-initiated test push | 0028, 0075, 0100 |
| User apps: agent-written .NET file-based apps, approved by the user, as `app_{name}` tools and scheduled jobs; unsandboxed in the app container (approval is advisory), explicit-only selection, authoring only in a browser turn, tool-less report turn, `Apps:Enabled` | 0182 |
| Single-agent background runs: `run_in_background` tool (key `background`) and a composer toggle detach ONE prompt to run as an ordinary chat turn in its own linked chat (pumped by `ChatTurnRunner` through a completion seam, a third `TurnContext` flavour that publishes the stop handle), result framed back into the origin chat as an untrusted background turn plus one constant-text push; limits (30 min, a tool-call cap, one per user, 2 global, independent of fleet/gateway budgets), interrupted on a restart and re-driven ONCE from a live replica when its turn log shows read-only tools alone (ADR 0175), else ended Interrupted, with a `__bgrun` reminder backstop reading the durable turn state, per-user run index grain | 0165, 0175 |
| Chat apps: one in-process gateway, each user's own bots (Telegram, Slack, Discord now; Signal built but dormant until `signalEnabled`; WhatsApp planned), outbound connections, owner pairing, Blob lease, files and images, voice notes, groups, delivery to the origin or home chat; Signal as a dedicated number in a lease-gated signal-cli child process on Azure Files | 0111, 0113, 0179 |
| Conversations: incognito, share links, follow-ups, pins, groups, chat search, stream recovery, resumable turns (rejoin after a dead socket, F5 or on another device; a turn whose owner died is settled Interrupted by an in-flight janitor and can be continued with **Continue**, a new turn seeded from its stored prompt and log, 0175), stop generation, owner export (Markdown/JSON/ZIP, paged export-all), edit/regenerate last turn, fork, past chats as a model tool (search + read, ranked) | 0034, 0035, 0036, 0045, 0046, 0047, 0061, 0073, 0078, 0091, 0092, 0112, 0134, 0153, 0175 |
| PWA and UI: share target, offline cache, composer, topbar, long press, prefs rail, tool-call folding, rich inline rendering (mermaid/code/math/charts), collapsible sidebar, ten colour palettes (a second axis beside light/dark, one shared `src/Agent42.Backend/wwwroot/shared/themes.css`) | 0023, 0032, 0043, 0044, 0052, 0065, 0072, 0080, 0083, 0086, 0129, 0169 (account menu: avatar top left with Settings + Sign out, sidebar footer links to Canvas) |
| Config health tab | 0029 |
| Artifacts / canvas: model-created versioned pages, SVG, docs and code in a sandboxed pane; CSP sandbox header; session compaction | 0083, 0084 |
| Client tools and shared state: browser-run tools (confirm, artifact pane, browser context, location) paused on the stream, per-run broker, shared JSON state with snapshots; why not AG-UI | 0089, 0088, 0093 |
| Android companion app (`tools/Agent42.Android`): WebView sign-in + Easy Auth cookie, NDJSON contract golden file, full-duplex voice on the call audio path (amends 0079 for the app only), sideloaded signed APK | 0114 |
| Self-hosting: `Storage:Provider` = `azure` (default, prod) or `local` (Postgres + a filesystem volume, `compose.yaml`, no Azure account); ADO.NET grain storage with the same `$type` JSON, pgvector (no ANN index), file stores, attachment reference URLs inlined as bytes per request, no auth, no migration | 0127 |
| Deployment: tenant-portable IaC, create-or-reuse shared infra, repo variables, `preflight`, `infra/bootstrap.sh`; published multi-arch images on GHCR (compose pulls them, `az acr import` for Azure) | 0128, 0130 |
| Canvas: user-owned boards that EXTERNAL agents write to over a keyed MCP endpoint (`/api/canvas-mcp`, `sk_canvas_` keys with a per-agent canvas access list on their own directory grain, author from the key, one MCP server narrowed per path by name set, public-path pair in Bicep + `PublicPaths`), metadata in a grain + content in Blob `canvas` (unique key per write), `CanvasService` the only writer, in-process SSE hub, owner API `/api/canvases`, `/api/canvas-agents`, html frame (artifact CSP) and uploaded images, opt-in idle-canvas retention (per-canvas preset, default off, `__canvassweep` reminder on the index grain), opt-in per-widget expiry (`expireAfterHours`, sliding, default never, enforced by the same sweep reminder; `canvas_set_widget_expiry`), optional widget tags, created/updated times, a tag filter and a read-only Group by tag view (`canvas_set_widget_tags`, the owner's edit wins, a widget is filed under its first tag), read-only share link (`/api/share/canvas/{token}`, polled viewer with an opt-in live SSE route behind `Canvas:ShareLive:Enabled`, default off, `src/Agent42.Backend/wwwroot/shared/canvas.html`, html and images hidden unless the owner opts in), selectable chat tool key `canvas` (`canvas_list`/`canvas_push`/`canvas_update`, author `chat:{conversationId}` Kind Chat, no html/image from chat, per-turn cap, link `/canvas/?c=&w=`, excluded from Copilot chats, fleet and `ask_agent`) | 0166, 0167 (selectable kind `map`: Google Static Maps drawn on the server with the user's own key, `/api/maps-key` write-only store, not chat-pushable, never cached), 0168 (kind `question`: the owner answers an outside agent on `/canvas/` through `POST .../answer` bound to the widget rev, answer in the grain, never on a share link, `frame-ancestors 'self'` on `/canvas/`; part 2: `canvas_get_answer` with a bounded wait, author-only, answer framed as data), sub-actors in 0166 (an optional display-only `actor` label under one key, an argument on add/update/append plus an `X-Canvas-Actor` header and `canvas_retire_actor`, never a principal because the author id stays the key's agent) |
| Virtual office: `/office/` read-only live view of stored, fleet and canvas agents, server-mapped presence signals, no content in labels, derived in-process state; a canvas key's sub-actors get their own hub-only `canvas-actor` avatars under it (capped at 8, idle purge, a client-side drop because `Purge` sends no signal) | 0173, 0183 (three.js renderer, vendored by `tools/office-vendor`, List view without WebGL, sidebar roster), 0184 (presence route on the canvas key, `session` avatars with a subagent count, the Claude Code plugin in `tools/claude-code-plugin/`, `channel` avatars through `IRunPresence` for runs no chat pump carries, `/?c=` conversation links; its 7-day timeline was replaced by the logbook, 0185) |
| Logbook: one stored entry per piece of delegated work (fleet, background runs, reminders, Gmail watches, agent-run and email; not chats, not `ask_agent`) plus `log_work` for outside agents (canvas key, write-only) and chats (selectable key `logbook`) and a bare entry for an unlogged client session (`LogbookSessionGrain`, in memory), keyed upserts through a never-throwing `ILogbookWriter`, a grain per user and month, a year of retention, `/api/logbook`, the third view of `/office/` (also behind the filing cabinets), an entry can be pinned to an own canvas as a copy; holds content, so never on an office signal | 0185 |
| Layout and quality: feature folders, ES modules, gates, complexity, test clusters, shared silo registration + reachability test, AgentGrain services + per-run TurnContext, three e2e smoke layers | 0039, 0040, 0041, 0050, 0051, 0055, 0105, 0106, 0149, 0151, 0163 |
| Cluster membership: Cosmos or Postgres membership table, pinned `ServiceId` (a data key), `SiloName` = replica id, advertised silo endpoint, an `Active`-stage barrier that writes in-flight work down as Interrupted on shutdown, 60 s grace; an in-flight index of blob markers + a singleton janitor settle work whose owner died (0175: owner/heartbeat on fleet tasks, compare-and-set interrupt, Continue, one auto re-drive of read-only background runs and `__mailwatch` turns); plan `.agentic/specs/completed/plan-multi-node-resilience.md` | 0174, 0176, 0177, 0178, 0179, 0180, 0181 |
