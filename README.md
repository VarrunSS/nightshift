# Nightshift

A self-hosted harness that takes a GitHub issue a human has labelled, has a coding agent work on
it unattended inside a locked-down container, and opens a **draft** pull request for a human to
review. It never merges and never force-pushes, and it treats issue text as untrusted input.

> **Status: v0, pre-1.0, slice 3: host mode runs one shift; the Gatekeeper, the queue and the Dispatcher are built but not yet run together for real.**
> `npx task run-local` runs Claude Code on your own login against a local repo and an issue file,
> rehearses the repo's pre-push hooks and writes a patch and a bundle. It is **not a sandbox** and
> has not yet been run against the real `claude` (see [Try it](#try-it-host-mode)). The
> Gatekeeper (`src/Nightshift.Gatekeeper/`) verifies a bundle (one branch, descends from the
> recorded base, commit count, protected paths, gitleaks) and opens a draft PR. It is tested against
> local bare repos with a fake scanner and a fake GitHub; it has **not** pushed to real GitHub or run
> the real gitleaks. The Postgres queue and the Dispatcher (readiness, safe clone, Gatekeeper
> hand-off) are built and tested end to end with a fake sandbox, but the Dispatcher cannot run as a
> process until the Docker workbench backend lands in slice 4. There is no webhook, poller or
> dashboard yet. [docs/design.md](docs/design.md) says what is built and what is still the plan.

See [docs/design.md](docs/design.md) for how it is meant to work and what is not built, and
[CONTEXT.md](CONTEXT.md) for the versions and the glossary.

## What it will do

(Slice 1 does the middle of this, locally: the agent and the rehearsal.)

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

## Try it: host mode

> **Host mode is not a sandbox.** The agent runs as you, on your own `claude` login, with
> permissions bypassed. It can read and change anything you can. Use it only on a repo and an issue
> you trust. A guard hook blocks the habit of skipping git hooks; it is not a security boundary.

You need `claude` installed and logged in with your subscription, and **no** `ANTHROPIC_API_KEY`,
`ANTHROPIC_BASE_URL` or other provider variable in the shell (Nightshift refuses to run if they are
set, so a run cannot bill another account). Run it from a plain terminal, not from inside another
Claude Code session.

1. The repo needs a committed [`.nightshift.yml`](CONTRIBUTING.md#nightshiftyml-the-repo-contract)
   with `setup` and `check` commands. It is read from the commit the shift starts at.
2. Write the issue as a Markdown file: the first line is `# Title`, the rest is the body.
3. Build once, then run:

```sh
npx task build
npx task run-local -- --repo ../some-repo --issue ./issue.md
# or: dotnet run --project src/Nightshift.Cli -- run-local --repo ../some-repo --issue ./issue.md
```

Options: `--number <n>` (the issue number to record, default 0), `--base <ref>` (default: the
repo's current `HEAD`; uncommitted changes are not included) and `--out <dir>`.

The agent works in a temporary clone on a branch `nightshift/<shift-id>`. Your repo is not
touched. The output lands in `docs/scratch/shifts/<shift-id>/` (gitignored):

| File | What |
|---|---|
| `result.json` | Always written: status (`changes`, `no_changes` or `failed`), reason, commits, the agent's summary, rehearsal attempts, rate-limit info |
| `transcript.jsonl` | The agent's output, with credentials redacted |
| `changes.patch` | `git format-patch` of the agent's commits (only if there are commits) |
| `shift.bundle` | A git bundle with the one branch (only if there are commits) |

Exit code 0 for `changes` and `no_changes`, 1 for `failed`, 2 for a usage or setup problem.
To read the work, run `git fetch <path>/shift.bundle nightshift/<shift-id>` in your repo, or apply
the patch with `git am`. How it works, and what has not been verified, is in
[docs/design.md](docs/design.md#what-runs-today-host-mode-slice-1).

## Tasks

| Task | What it does |
|---|---|
| `npx task` | List the tasks |
| `setup` | Install dependencies for the repo, `agent-host/` and `dashboard/`, restore .NET packages, install the git hooks, then run `doctor` |
| `doctor` | Check this machine's prerequisites; changes nothing |
| `build` | `dotnet build`, then build the agent host (`run-local` needs its `dist/`) and the dashboard |
| `run-local` | Run one shift in host mode: `npx task run-local -- --repo <path> --issue <file>`. Not a sandbox |
| `test` | `dotnet test`, then the agent host and dashboard tests |
| `test-short` | The same without the tests tagged `Category=Docker`; what the pre-push hook and CI run. The real-gitleaks test (`Category=Tool`) runs only if `gitleaks` is on PATH, and is skipped otherwise |
| `lint` | `dotnet format --verify-no-changes` and the agent host typecheck |

## Docs

- [docs/design.md](docs/design.md): what runs today, how it is meant to work, and what is not built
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

Directories marked *(planned)* do not exist yet. "Placeholder" means a project with no code yet.

```
nightshift/
├── src/
│   ├── Nightshift.Core/        # repo contract, platform config, credential references, shift types
│   ├── Nightshift.Queue/       # Postgres queue: migrations, capped claims, leases, events
│   ├── Nightshift.Sandbox/     # ISandbox, FakeSandbox, output archive reader (Docker backend: slice 4)
│   ├── Nightshift.Dispatcher/  # claims shifts, checks readiness, clones, hands off to the Gatekeeper
│   ├── Nightshift.Gatekeeper/  # verifies a bundle, pushes, opens the draft PR (built, slice 2)
│   ├── Nightshift.Api/         # webhook and the dashboard's REST and SSE (placeholder)
│   └── Nightshift.Cli/         # the `nightshift` command: `run-local` (host mode), `enqueue`
├── tests/Nightshift.Tests/     # xUnit: contract parser, CLI, the Gatekeeper
├── tests/Nightshift.Dispatch.Tests/ # xUnit: queue (real Postgres), config, readiness, Dispatcher
├── agent-host/                 # TypeScript: prompt, claude-code adapter, rehearsal, guard hook
├── dashboard/                  # Angular app (scaffold)
├── images/workbench/           # workbench Dockerfile (spike, slice 1b)
├── deploy/                     # compose stack (planned)
├── scripts/                    # doctor.sh, check-commit-msg.sh
├── nightshift.yml              # platform config: limits, credentials, workbenches (not parsed yet)
├── .nightshift.yml             # this repo's own repo contract (parsed by Nightshift.Core)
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
