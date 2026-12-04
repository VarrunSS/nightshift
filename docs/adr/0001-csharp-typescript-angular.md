# ADR 0001: Use C#/.NET for the services, TypeScript for the agent host and Angular for the dashboard

## Status

Accepted (2026-12-04). Shaped the layout in the
[v0 plan](../superpowers/plans/2026-12-04-nightshift-v0.md).

## Context

Nightshift has three kinds of code. Long-running trusted services (Dispatcher, Gatekeeper, Api)
that talk to Postgres, GitHub and the Docker API. A short-lived process inside the workbench that
drives an agent CLI and git. A browser dashboard. The owner works in C#, TypeScript and Angular, so
those are the languages the project can be reviewed and maintained in.

## Decision

- **Services in C# on .NET 10 (LTS).** Dispatcher, Gatekeeper, Api and CLI are .NET projects in one
  solution (`Nightshift.slnx`). .NET has maintained clients for what they need: Npgsql for
  Postgres, Octokit for GitHub, Docker.DotNet for the Docker API, and hosted services and minimal
  APIs for the processes themselves.
- **The agent host in TypeScript on Node.** It runs inside the workbench, next to agent CLIs that
  are themselves Node programs, and the guard hook has to be JavaScript for Claude Code to run
  it. A workbench image with Node and no .NET runtime is smaller, and there is less in it for a
  compromised agent to use.
- **The dashboard in Angular 22,** standalone components, signals, plain SCSS. No UI library at
  first.
- **Shared contracts are written down, not generated.** `input.json` and `result.json` are small.
  Each side has its own types and tests against the same sample files, so nothing couples the two
  build systems.
- **Strict by default.** C# builds with nullable references on, warnings as errors and the
  latest-recommended analyzers (`Directory.Build.props`). The agent host uses `strict`,
  `noUncheckedIndexedAccess` and `exactOptionalPropertyTypes`.
- **One task runner.** `Taskfile.yml` is the entry point for all three, so a contributor does
  not need to know which toolchain a command belongs to.

## Consequences

- Two toolchains in CI and on every machine (.NET 10 SDK and Node 24), checked by
  `scripts/doctor.sh`.
- The `input.json` and `result.json` formats are a contract between C# and TypeScript with no
  compiler to catch drift. The sample-file tests are the guard.
- The Gatekeeper, the component that matters most, is in the same language as the Dispatcher, so
  both can share the repo contract parser in `Nightshift.Core`.
- Anyone who prefers another stack would have to rewrite the services, not configure them.

## Not verified

- That Docker.DotNet works against Docker Desktop for Windows' named pipe with the hardening
  options the Docker sandbox needs. Slice 4 tests it.
- That Angular 22 with vitest runs the dashboard tests unchanged in CI.
