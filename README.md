# Nightshift

A self-hosted harness that takes a GitHub issue a human has labelled, has a coding agent work on
it unattended inside a locked-down container, and opens a **draft** pull request for a human to
review. It never merges and never force-pushes, and it treats issue text as untrusted input.

> **Status: v0, pre-1.0, slice 0: skeleton only. Nothing runs end to end yet.** This repo has
> the solution layout, the tooling, CI and the design docs. There is no queue, no Dispatcher
> logic, no Gatekeeper, no workbench and no agent host yet. Everything described in
> [docs/design.md](docs/design.md) as the flow is the plan, not the behaviour. The first working
> path is slice 1, an agent host that runs Claude on your own login in a local clone.

See [docs/design.md](docs/design.md) for how it is meant to work and what is not built, and
[CONTEXT.md](CONTEXT.md) for the versions and the glossary.

## What it will do

A human adds the label `nightshift:ready` to an issue. Nightshift queues it, re-checks that the
issue is still open and still labelled, runs an off-the-shelf coding agent (Claude Code first)
in a Docker container with no GitHub credentials, and feeds the target repo's own pre-push
hooks back to the agent when they fail. A separate service, the only holder of the GitHub write
token, then checks the result and opens a draft PR. The reasons for each step are in
[docs/design.md](docs/design.md) and the [ADRs](docs/adr/).

## Requirements

- [.NET 10 SDK](https://dot.net)
- [Node](https://nodejs.org) 24 or later, with npm
- [git](https://git-scm.com)
- Optional: Docker Desktop (for the Docker-backed tests and the workbench, neither built yet),
  [gh](https://cli.github.com) and [gitleaks](https://github.com/gitleaks/gitleaks)

`bash scripts/doctor.sh` checks all of these and says how to fix what is missing. Git Bash is
enough on Windows.

## Getting started

Commands run through [Task](https://taskfile.dev), pinned in the root `package.json`, so there
is nothing to install globally:

```sh
npm ci              # install the pinned repo tools (task, lefthook)
npx task setup      # install every dependency and the git hooks, then run doctor
npx task doctor     # check this machine can build and test; names what is missing
npx task test       # all tests (Docker-backed ones included, once there are any)
npx task lint       # dotnet format check and the agent host typecheck
npx task build      # build the solution, the agent host and the dashboard
```

There is no `run` task yet, because there is nothing to run.

## Tasks

| Task | What it does |
|---|---|
| `npx task` | List the tasks |
| `setup` | Install dependencies for the repo, `agent-host/` and `dashboard/`, restore .NET packages, install the git hooks, then run `doctor` |
| `doctor` | Check this machine's prerequisites; changes nothing |
| `build` | `dotnet build`, then build the agent host and the dashboard |
| `test` | `dotnet test`, then the agent host and dashboard tests |
| `test-short` | The same without the tests tagged `Category=Docker`; what the pre-push hook and CI run |
| `lint` | `dotnet format --verify-no-changes` and the agent host typecheck |

## Docs

- [docs/design.md](docs/design.md): how Nightshift is meant to work, and what is not built
- [CONTEXT.md](CONTEXT.md): versions and the domain glossary
- [docs/adr/](docs/adr/): architecture decisions (0003 is the trust model)
- [docs/roadmap/](docs/roadmap/): where it may go next, not yet decided
- [docs/research/](docs/research/): findings and reviews, such as the
  [trust boundaries review](docs/research/trust-boundaries-review.md)
- [docs/superpowers/plans/](docs/superpowers/plans/): dated implementation plans, starting with the
  [v0 plan](docs/superpowers/plans/2026-12-04-nightshift-v0.md)
- [CONTRIBUTING.md](CONTRIBUTING.md): how we work, PRs and commit messages
- [AGENTS.md](AGENTS.md): conventions for agents and contributors

## Repo structure

Directories marked *(planned)* do not exist yet.

```
nightshift/
├── src/
│   ├── Nightshift.Core/        # domain types, the repo contract parser (placeholder)
│   ├── Nightshift.Queue/       # Postgres queue: migrations, claims (placeholder)
│   ├── Nightshift.Sandbox/     # ISandbox, host and Docker backends (placeholder)
│   ├── Nightshift.Dispatcher/  # claims shifts, checks readiness, starts workbenches (placeholder)
│   ├── Nightshift.Gatekeeper/  # verifies a bundle, opens the draft PR (placeholder)
│   ├── Nightshift.Api/         # webhook and the dashboard's REST and SSE (placeholder)
│   └── Nightshift.Cli/         # the `nightshift` command (placeholder)
├── tests/Nightshift.Tests/     # xUnit; no tests yet
├── agent-host/                 # TypeScript: runs inside a workbench (one test so far)
├── dashboard/                  # Angular app (scaffold)
├── images/workbench/           # workbench Dockerfile (planned)
├── deploy/                     # compose stack (planned)
├── scripts/                    # doctor.sh, check-commit-msg.sh
├── nightshift.yml              # platform config: limits, credentials, workbenches (not parsed yet)
├── .nightshift.yml             # this repo's own repo contract
├── Taskfile.yml, lefthook.yml  # the task entry point and git hooks
├── .github/workflows/ci.yml
└── docs/
    ├── design.md
    ├── adr/
    ├── agents/                 # how agents read the issue tracker, labels and domain docs
    ├── research/
    ├── roadmap/
    └── superpowers/plans/
```
