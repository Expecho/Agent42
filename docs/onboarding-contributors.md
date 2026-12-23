# Agent42: onboarding for agents and new contributors

Personal AI chat agent: Orleans-hosted conversations wrapping Microsoft Agent Framework agents on Azure OpenAI, with a static
web UI, deployed to Azure Container Apps. Stack: .NET 11, Orleans 10.4, Agent Framework 1.28, ASP.NET Core minimal APIs,
Aspire 17, vanilla-JS frontend (no build step), Bicep + GitHub Actions.

## First 10 minutes

1. `dotnet restore Agent42.slnx`
2. Run offline (canned LLM, in-memory grains): `dotnet run --project tools/Agent42.DevHost` → http://localhost:61326
3. Test: `dotnet test Agent42.slnx` (3 `LiveCopilotTests` fail without the Copilot SDK; a few telemetry/fork tests are flaky and pass on rerun)
4. Lint: `dotnet format Agent42.slnx --verify-no-changes`
5. Browser smoke: in `tests/e2e`, `npm ci && npx playwright install chromium && E2E_PROJECT=devhost npx playwright test devhost`

Other ways to run: full stack with `dotnet run --project src/Agent42.AppHost` (Docker + Aspire CLI 17+); self-host with
`docker compose up -d` after `cp .env.example .env` (see `docs/features/self-hosting.md`).

## Hard rules

- Never commit to a protected branch (list: `branches.protected` in `.agentic/quality-gates.yaml`). Use `feature/*`, `fix/*`, `hotfix/*` + PR.
- Code is the source of truth; fix docs in the same PR when they disagree.
- Quality gates live in `.agentic/quality-gates.yaml`. Never hardcode thresholds; report measured values only.
- Never write a package version from memory; let `dotnet add package` resolve it and pin in `Directory.Packages.props`.
- Azure RBAC changes are never run by an agent: prepare the command and hand it to the user.

## Where knowledge lives

| What | Where |
|------|-------|
| Decisions and rationale | `.agentic/decisions/` (ADRs): grep before proposing architecture changes |
| Non-obvious traps and canonical code shapes | `.agentic/gotchas.md`: read the entries for your area first |
| Multi-session plans | `.agentic/specs/` (finished ones in `completed/`) |
| Feature docs | `docs/features/` |
| Everything else (cross-cutting rules, feature map, prerequisites) | `CLAUDE.md` |

## Workflow

Non-trivial change: `/plan`, then `/execute-plan` in a fresh session (the spec is the handoff). Small urgent fix: minimal diff,
regression test, `fix/*` branch. After a change: `/decide` for decisions, `/gotcha` for traps, `/sync-docs` for stale docs.

## Traps that bite first

- Types in Agents/Backend stay in the flat root namespace (Cosmos `$type` uses the full CLR name).
- New persisted fields are trailing `[Id(n)]` with a default; prove them on the Cosmos JSON path.
- Any change under `wwwroot/js/` bumps `CACHE` in `sw.js`.
- Know what is per replica (in-process registries, rate limiters, the `/logs` buffer): CLAUDE.md rule 12 lists it; `maxReplicas` defaults to 1 (ADR 0181).
- The repo is CRLF: don't use `sed -i` on tracked files, and keep golden files' line endings as they are.
- Anything that sends conversation content to a third party is an egress decision and needs an ADR.
