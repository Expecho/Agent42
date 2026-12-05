---
id: 0163
date: 2026-12-05
status: accepted
tags: [quality, ci, sonar]
supersedes: []
amends: []
extends: [0050, 0149]
amended_by: []
---

# SonarCloud analysis in CI, report-only first

## Context
SonarCloud analysed the repo with Automatic Analysis: no CI scanner, no coverage, no check on the PR. ADR 0050 says a gate must
name a measuring tool in this repo, and a Sonar quality gate was neither measured here nor known to be realistic once coverage is
imported for the first time.

## Decision
- **`.github/workflows/sonar.yml`** runs `dotnet sonarscanner` (pinned in `dotnet-tools.json`) around the real build and a test run
  that writes OpenCover coverage, on every PR and on pushes to `main`. Project `Expecho_Agent42`, organization `expecho`.
- **Report-only by default.** `continue-on-error` is on unless the repo variable `SONAR_ENFORCE` is `true`; then the scanner waits for the quality
  gate and a failing gate fails the job. Promoting it to a required check is a deliberate later step (a branch-protection setting plus an
  amendment here), not a side effect.
- **No `quality-gates.yaml` change.** A report-only job adds no gate (ADR 0050); the gates stay the build-time analyzer rules (ADR 0149)
  and `check-new-code-coverage.mjs`.
- **Skips instead of failing** without the `SONAR_TOKEN` secret, and for fork and Dependabot PRs, which get no secrets.
- **Exclusions move.** `.sonarcloud.properties` only applies to Automatic Analysis, so the `javascript:S6861` exclusion for `wwwroot/js` (ADR 0041) is
  repeated as `/d:` arguments in the workflow. The file stays until Automatic Analysis is switched off.

## Consequences
- The user must add the `SONAR_TOKEN` secret and switch Automatic Analysis off in SonarCloud, or the scan is rejected; until then the job skips.
- Each PR builds and tests a second time (the scanner needs its own instrumented build). Revisit by folding it into `build-test` if CI time hurts.
- JavaScript coverage is not imported; only the .NET tests report coverage.
