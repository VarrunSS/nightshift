# Nightshift

A self-hosted harness that takes a GitHub issue a human has labelled, has a coding agent work on
it unattended inside a locked-down container, and opens a **draft** pull request for a human to
review. It never merges and never force-pushes, and it treats issue text as untrusted input.

> **Status: v0 slices complete (0 to 7), pre-1.0: every piece from issue to draft PR, including intake (webhook, poller, repo allow-list), the dashboard (REST, live SSE updates, Angular pages) and evals (a held-out-test judge in a network-less workbench), is built and tested locally with fakes; none has run against real GitHub or the real `claude` yet.**
> `npx task run-local` runs Claude Code on your own login against a local repo and an issue file,
> rehearses the repo's pre-push hooks and writes a patch and a bundle. It is **not a sandbox** and
> has not yet been run against the real `claude` (see [Try it](#try-it-host-mode)). The
> Gatekeeper (`src/Nightshift.Gatekeeper/`) verifies a bundle (one branch, descends from the
> recorded base, commit count, protected paths, gitleaks) and opens a draft PR. It is tested against
> local bare repos with a fake scanner and a fake GitHub; it has **not** pushed to real GitHub or run
> the real gitleaks outside a container. Its verdicts are kept in files, and the stack ([Run the stack](#run-the-stack))
> builds it with a pinned gitleaks. The Postgres queue and the Dispatcher (readiness, safe clone, Gatekeeper
> hand-off) are built and tested end to end. The Docker sandbox runs each shift in a locked-down
> workbench container (checked by a hardening policy and an exposure test), tested on Docker Desktop
> with a fake agent. Intake is built: the Api's webhook listener (HMAC-verified, on its own port), the
> Dispatcher's poller and `nightshift enqueue` all queue only repos listed in `poller.repos`, through one service, and the
> Api's dashboard listener has its guard (Host check, bearer token, JSON-only writes, no CORS) and serves the dashboard (see [Open the dashboard](#open-the-dashboard)).
> Evals are built: `nightshift eval run <case>` has an agent work on an issue, then judges its bundle with
> hidden tests in a workbench with no network ([Run an eval](#run-an-eval)); one case exists and only the fake
> agent has been through it.
> [docs/design.md](docs/design.md) says what is built and what is still the plan.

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

- [.NET 10 SDK](https://dot.net) (`global.json` pins the 10.0 SDK, any feature band, so a newer major SDK on the machine is not used)
- [Node](https://nodejs.org) 24 or later, with npm
- [git](https://git-scm.com)
- Optional: Docker Desktop (for the Docker-backed tests, the stack and the workbench),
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

On Windows, use Git Bash, or call `npx.cmd task <name>` from PowerShell. The tasks run their shell
scripts with Git's own bash, so WSL's `bash` on the PATH does not get in the way.

New here? With Claude Code, run `/project-tour` in this repo for a guided tour. Without it, read
[docs/project-tour](docs/project-tour/README.md).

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
repo's current `HEAD`; uncommitted changes are not included) and `--out <dir>`. Set `NIGHTSHIFT_MODEL`
to choose the model (a full name, or an alias like `opus`); without it `claude` uses your default.

The agent works in a temporary clone on a branch `nightshift/<shift-id>`. Your repo is not
touched. The output lands in `docs/scratch/shifts/<shift-id>/` (gitignored):

| File | What |
|---|---|
| `result.json` | Always written: status (`changes`, `no_changes` or `failed`), reason, commits, the agent's summary, rehearsal attempts, rate-limit info, the model |
| `transcript.jsonl` | The agent's output, with credentials redacted |
| `changes.patch` | `git format-patch` of the agent's commits (only if there are commits) |
| `shift.bundle` | A git bundle with the one branch (only if there are commits) |

Exit code 0 for `changes` and `no_changes`, 1 for `failed`, 2 for a usage or setup problem.
To read the work, run `git fetch <path>/shift.bundle nightshift/<shift-id>` in your repo, or apply
the patch with `git am`. How it works, and what has not been verified, is in
[docs/design.md](docs/design.md#what-runs-today-host-mode-slice-1).

## Run an eval

An eval gives an agent an issue on a repo at a fixed commit, then judges what it produced with tests it never
saw. The judge runs in Docker with no network, so Docker must be running. The one case is `slugify-edges`.

```sh
npx task eval-check                                    # every case is sound: the base fails the hidden tests, the reference solution passes them
npx task eval-run -- slugify-edges --agent fake        # the whole path with no model and no credit (add --mode sandbox to run the agent in a workbench too)
```

To run the real Claude, use a plain terminal (not one inside Claude Code) and your own login. Host mode is not
a sandbox, and either way it spends model credit:

```sh
npx task eval-run -- slugify-edges --agent claude --mode host
CLAUDE_CODE_OAUTH_TOKEN=... npx task eval-run -- slugify-edges --agent claude --mode sandbox
```

The report (`report.md`, `report.json`, the transcript and the judge's own `judge.json`) lands in
`evals/results/<case>/<time>/`. The exit code is 0 when the run completed, solved or not. How to write a case
is in [evals/README.md](evals/README.md); how it works is in [docs/design.md](docs/design.md#evals-slice-7).

## Run the stack

`deploy/compose.yaml` runs the platform as containers: Postgres (the queue), a Docker socket proxy,
the Dispatcher, the Gatekeeper and the Api. It needs Docker Desktop (or any Docker with the compose
plugin). **Nothing here has run against real GitHub, and the Dispatcher cannot run yet**, so read
[what is real](#what-is-real-and-what-is-a-placeholder) before expecting a pull request.

1. Copy `.env.example` to `.env` and fill it in. `.env` is gitignored and is the only place the
   stack's secrets live: Postgres password, the gate key, a GitHub **read** token (Dispatcher), a
   GitHub **write** token (Gatekeeper), the repos the Gatekeeper may publish to, a **webhook secret**
   and a **dashboard token** (Api; at least 16 characters each, never the same value). Use two
   separate fine-grained tokens limited to those repos. The model credential
   (`CLAUDE_CODE_OAUTH_TOKEN`) is needed only by a workbench that runs Claude; the `smoke` one needs none.
2. Build the three images, then start the stack:

```sh
npx task stack-build   # gatekeeper, dispatcher and api images, tagged nightshift-<name>:local
npx task stack-up      # docker compose -f deploy/compose.yaml --env-file .env up -d --wait
npx task stack-check   # the topology test: who has the socket, networks, ports, hardening
npx task stack-down    # stop and remove containers and networks; the data volumes stay
```

The Api has two listeners, both published on the host's loopback only: the dashboard on
`127.0.0.1:8080` (`/livez` and the dashboard's static pages are open; every `/api/` route needs
`Authorization: Bearer <NIGHTSHIFT_DASHBOARD_TOKEN>`; all of it needs a `Host` of `127.0.0.1:8080` or `localhost:8080`) and the webhook on `127.0.0.1:8081`
(`POST /webhook/github` and nothing else). Nothing else is published. The Gatekeeper and the
Dispatcher find each other as `gatekeeper:7171` on an internal network.

Which repos Nightshift accepts work for is the `poller.repos` list in `nightshift.yml` (empty
by default, so nothing is accepted yet): add each repo there with its `base`, `workbench` and `trust`.
The webhook, the poller and `nightshift enqueue` all check that list.

### Open the dashboard

With the stack up, open <http://127.0.0.1:8080/> and sign in with the **dashboard token**: the value of
`NIGHTSHIFT_DASHBOARD_TOKEN` in your `.env` (you generated it; Nightshift never shows it). The page keeps it in
`sessionStorage`, so it lasts until the tab closes, and any script running in the page could read it: that is
the trade-off for a bearer-only token with no cookie (see [design.md](docs/design.md#the-dashboard-slice-6)).
It shows the shifts live (filter by state and repo), each shift's timeline, verdict, changed files and
transcript (always as plain text), an enqueue form for allow-listed repos, cancel with a confirmation, the
workbenches (names only) and the system health.

**Developing the dashboard:** run the Api (`npx task stack-up`, or `dotnet run --project src/Nightshift.Api`
with the environment it needs), then `cd dashboard && npm start`. `ng serve` serves on `http://localhost:4200`
and proxies `/api` to `http://127.0.0.1:8080` (`dashboard/proxy.conf.json`, with `changeOrigin`, so the Api's
Host check passes). Sign in with the same token.

**The browser test:** `npx task install-e2e-browser` once (downloads Chromium), then `npx task test-e2e`. It
needs Docker (it starts a throwaway Postgres and the real Api with generated secrets) and is not part of
`npx task test` or CI.

### Receive webhooks

GitHub must reach the webhook listener, which is bound to your loopback. Never expose the dashboard
port. Two ways to get deliveries to `127.0.0.1:8081`:

- **While developing, forward them with the `gh` CLI** (the `gh webhook forward` extension, run on
  your machine, from where `gh` is signed in). `<secret>` is the value of `NIGHTSHIFT_WEBHOOK_SECRET`:

  ```sh
  gh webhook forward --repo=<owner/name> --events=issues       --url=http://127.0.0.1:8081/webhook/github --secret=<secret>
  ```

  **Unverified:** `gh` is not installed on the machine this was written on, so the extension's flag names
  (`--repo`, `--events`, `--url`, `--secret`) are from the brief for this slice and not checked against
  `gh webhook forward --help`. Check them before relying on this. No webhook was created and the command
  was never run.
- **For a long-running install,** put a tunnel or reverse proxy in front of `127.0.0.1:8081` only, and add
  a repository webhook for the `issues` event with content type `application/json` and the same secret.
  Any other event, and any action other than `labeled` with the `nightshift:ready` label, is accepted and
  ignored. GitHub marks a 4xx as a failed delivery; a refused repo or a pull request answers 202.

The poller is the fallback if a delivery is missed: it runs on the `poller.cron` schedule in the Dispatcher
and needs the read token.

### What is real and what is a placeholder

| Part | State |
|---|---|
| Postgres 17, pinned by digest, healthchecked, data on the `pgdata` volume | Real. Runs with a read-only root and no capabilities |
| Docker socket proxy (`wollomatic/socket-proxy`, pinned by digest) | Real, and the only service with `/var/run/docker.sock`. Allows the container, network and volume calls the Dispatcher needs and image inspect; refuses exec, attach, build, image pull, bind mounts, swarm, secrets, services, plugins, system and events. Tried by hand against Docker Desktop |
| Gatekeeper image and service | Real: starts, passes its start-up checks (gitleaks at the pinned version, the write token, the config), keeps verdicts on the `gatekeeper-data` volume. Never run against real GitHub with a real token |
| Dispatcher image | Real: starts, checks it can reach Docker through the proxy and probes each workbench profile against the hardening policy. No shift has run through the stack yet |
| Api image and service | Real: starts, applies the migrations, serves the webhook (HMAC, size and type limits, delivery dedupe, intake) and the dashboard (pages, REST and the live stream). Tried with placeholder secrets and fakes only; never with a real webhook from GitHub |
| The workbench image and its profile in `nightshift.yml` | Built locally with `images/workbench/build.sh`, which prints the reference to pin; `nightshift.yml` still names a placeholder image until you do |

The stack hardens what it runs (read-only root, all capabilities dropped, `no-new-privileges`,
memory and process limits), but it does not make an untrusted agent safe on its own. Open egress
for the workbench and the Dispatcher is a known gap
([ADR 0003](docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md),
[roadmap](docs/roadmap/egress-control.md)).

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
| `stack-build` | Build the Gatekeeper, Dispatcher and Api images (`nightshift-<name>:local`). Needs Docker, no secrets |
| `stack-up` | Start the stack from `deploy/compose.yaml`, with secrets from `.env` ([Run the stack](#run-the-stack)) |
| `stack-down` | Stop and remove the stack's containers and networks; the data volumes are kept |
| `eval-check` | Check that every eval case is sound, with no agent (needs Docker; builds the workbench image) |
| `eval-run` | Run an eval case: `npx task eval-run -- <case-id> --agent fake`. Prints how to run the real Claude |
| `stack-check` | The compose topology test and the Dockerfile checks (`Category=Docker`; needs `docker compose`, not a running daemon) |

## Docs

- [docs/project-tour/](docs/project-tour/README.md): a guided tour in eleven stops, with an [FAQ](docs/project-tour/faq.md); `/project-tour` runs it in Claude Code
- [docs/design.md](docs/design.md): what runs today, how it is meant to work, and what is not built
- [evals/README.md](evals/README.md): how to write and run an eval case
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
│   ├── Nightshift.Core/        # repo contract, platform config, credential references, shift types, eval case parser
│   ├── Nightshift.Queue/       # Postgres queue: migrations, capped claims, leases, events; intake service, webhook delivery ids
│   ├── Nightshift.Sandbox/     # ISandbox, DockerSandbox, HardeningPolicy, reaper, FakeSandbox
│   ├── Nightshift.Dispatcher/  # claims shifts, checks readiness, clones, hands off to the Gatekeeper; the poller
│   ├── Nightshift.Gatekeeper/  # verifies a bundle, pushes, opens the draft PR, keeps verdicts
│   ├── Nightshift.Api/         # webhook listener, dashboard listener and its guard (dashboard pages, REST and SSE)
│   └── Nightshift.Cli/         # the `nightshift` command: `run-local` (host mode), `enqueue`, `eval` (list, check, run)
├── tests/Nightshift.Tests/     # xUnit: contract parser, CLI, the Gatekeeper
├── tests/Nightshift.Dispatch.Tests/ # xUnit: queue (real Postgres), Dispatcher, poller, Api (webhook, listeners, guard), Docker sandbox, exposure
├── agent-host/                 # TypeScript: prompt, claude-code adapter, rehearsal, guard hook, the eval judge
├── evals/                      # eval cases (issue, repo, hidden tests, reference patch); results are gitignored
├── dashboard/                  # Angular app (sign-in, live shift list, detail, enqueue, workbenches, health) and its Playwright test in e2e/
├── images/workbench/           # workbench image and build.sh (agent host, Claude Code, managed settings)
├── images/gatekeeper/          # Gatekeeper image: git, and gitleaks pinned with a checked SHA256
├── images/dispatcher/          # Dispatcher image: git, no Docker CLI
├── images/api/                 # Api image
├── deploy/compose.yaml         # the stack: Postgres, Docker proxy, Dispatcher, Gatekeeper, Api
├── scripts/                    # doctor.sh, check-commit-msg.sh
├── nightshift.yml              # platform config: limits, credentials, workbenches (parsed by PlatformConfig)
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
