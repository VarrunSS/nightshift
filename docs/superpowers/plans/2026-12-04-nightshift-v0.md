# Plan: Nightshift, an unattended issue-to-draft-PR agent harness (C#, TypeScript, Angular)

## Context

You studied an existing open-source harness and want the **harness** idea, not the code. Nightshift is a new, original project built on the same principles:

- a labelled issue goes through a queue and a readiness check;
- an agent works on it in an isolated sandbox;
- a push rehearsal runs the repo's own hooks;
- an independent gatekeeper verifies the work and opens a **draft** PR.

Nightshift never merges, never force-pushes, and treats issue text as untrusted. It does not copy the reference project. The names, the structure, the language (C#/.NET 10 LTS, TypeScript, Angular) and several design choices differ:

- a separate gatekeeper service;
- a Postgres queue it owns;
- webhook intake built from day one;
- pluggable agents;
- a threat model document.

**Credentials are swappable at deploy time, not tied to Claude.** Each piece declares the credentials it needs *by role*, and the deployment decides where each one comes from:

- An **agent adapter** declares its credential slots and auth modes. For example, `claude-code` accepts `subscription` (env `CLAUDE_CODE_OAUTH_TOKEN`) or `api-key` (env `ANTHROPIC_API_KEY`). A later `codex` adapter could accept `OPENAI_API_KEY`, and an `opencode` adapter could talk to any provider through a gateway URL and key.
- A **workbench profile** in `nightshift.yml` names an adapter, an auth mode and the env names it passes in (`credentials: [...]`). These are names only, never values.
- **Deployment** maps each name to a reference, resolved when the stack starts and passed only to the child process. The reference forms are `env:` (your shell), `file:` (a mounted secret), `user-secrets:` (dev) and, later, a vault. Changing the key, the provider or the agent is a config change, not a code change.
- **Fail closed on mismatch.** The agent host refuses to start if the variables it sees don't match the profile's declared auth mode. For example, a profile in `subscription` mode refuses to run while `ANTHROPIC_API_KEY` is set, so a run can never silently bill a different account.
- The GitHub read token (Dispatcher) and write token (Gatekeeper) use the same reference mechanism. Neither is ever passed to a workbench.

**Default setup for you (no API key, Claude subscription only):**

- **Host mode:** uses your existing `claude` login. There is no sandbox, so use it only on trusted repos.
- **Sandbox mode:** uses `subscription` auth. You generate a token with `claude setup-token` and reference it as `env:CLAUDE_CODE_OAUTH_TOKEN`. It is never committed and never handled by me.

**Location:** `D:\Varun\Code\nightshift` (its own project, outside `Learning repos`), with a fresh `git init`. Nothing is published to GitHub without your go-ahead.

## Vocabulary

None of these names come from the reference project.

| Term | Meaning |
|---|---|
| **Shift** | One run: one issue, one agent, one sandbox, then it exits |
| **Workbench** | A named sandbox profile: image, user, limits, network, allowed env names. Comes only from config |
| **Dispatcher** | The trusted .NET worker. It claims shifts from the queue, re-checks readiness, clones with the read token and starts the workbench |
| **Agent host** | TypeScript process inside the workbench. It builds the prompt, drives the agent adapter, commits and runs the rehearsal |
| **Agent adapter** | Plug-in per agent CLI (`ClaudeCodeAdapter` first) behind an `AgentAdapter` interface |
| **Rehearsal** | Push to a local bare repo so the target repo's own pre-push hooks run, with failures fed back to the agent (max 3) |
| **Gatekeeper** | A **separate** .NET service, the only holder of the write token. It verifies the bundle, pushes `nightshift/<shift-id>` and opens a draft PR |
| **Repo contract** | `.nightshift.yml` in the target repo, read from the base commit: `setup`, `check`, `protected`, `max_commits` |

## Architecture

This mermaid version also goes into `docs/design.md`. Solid lines are built in early slices; dashed lines are later work.

```mermaid
flowchart LR
  human(["Human adds label<br/>nightshift:ready"])
  gh[(GitHub)]
  hook["Api: webhook<br/>HMAC-verified"]
  poll["Poller<br/>(fallback, cron)"]
  cli["CLI: nightshift enqueue"]
  q[("Postgres queue<br/>caps: global / repo / account<br/>one active shift per issue")]
  dash["Angular dashboard<br/>REST + SSE"]

  human --> gh
  gh -- "issues.labeled" --> hook
  poll -- "list ready issues" --> gh
  hook --> q
  poll --> q
  cli --> q
  dash <--> api["Api: REST + SSE"]
  api <--> q

  subgraph trusted["Trusted: Dispatcher (GitHub read token)"]
    claim["claim with SKIP LOCKED"]
    ready{"still open, labelled,<br/>allow-listed?"}
    clone["clone base +<br/>read .nightshift.yml"]
  end

  q --> claim --> ready
  ready -- "no" --> skipped["shift skipped,<br/>reason recorded"]
  ready -- "yes" --> clone

  subgraph wb["Untrusted: Workbench (model credential only)"]
    host["Agent host (TS)<br/>fenced prompt"]
    adapter["Agent adapter<br/>claude-code / codex / ..."]
    reh{"Rehearsal:<br/>repo's own pre-push hooks"}
  end

  clone -- "tar + input.json<br/>no GitHub creds" --> host
  host --> adapter --> reh
  reh -- "fail: feedback, max 3" --> adapter
  reh -- "pass: shift.bundle + result.json" --> gk

  subgraph gate["Gatekeeper service (GitHub write token)"]
    gk["verify: one branch, base, commit count,<br/>protected paths, gitleaks"]
  end

  gk -- "push nightshift/&lt;id&gt; (no force)<br/>open DRAFT PR" --> gh
  gh -- "human review + CI" --> merged(["Human merges"])

  classDef untrusted fill:#fdecea,stroke:#c0392b
  classDef trustedc fill:#eaf4ea,stroke:#2e7d32
  class host,adapter,reh untrusted
  class claim,ready,clone,gk trustedc
```

The same flow as an ASCII sketch:

```
GitHub ──webhook (HMAC-verified)──►  Api ──► Postgres queue ◄── Poller (fallback)
                                     ▲          │  claim with SKIP LOCKED + caps
Angular dashboard ◄─ SSE / REST ─────┘          ▼
                                       Dispatcher (read token)
                                       readiness re-check → clone → ISandbox
                                                 │ tar + input.json (no GitHub creds)
                                       ┌─────────▼───────── Workbench (model token only) ─┐
                                       │ agent host (TS): fenced prompt → adapter → commit │
                                       │ rehearsal → feedback loop → shift.bundle + result │
                                       └─────────┬────────────────────────────────────────┘
                                                 ▼ bundle over internal network
                                       Gatekeeper (write token): verify → push → draft PR
```

### Key design points

**Queue** (`Nightshift.Queue`): Npgsql with plain SQL and DbUp migrations.
- A shift is claimed with `SELECT … FOR UPDATE SKIP LOCKED`, which also checks the global, per-repo and per-account caps in the same statement.
- A unique partial index on `(repo, issue) WHERE state IN ('queued','running')` guarantees one active shift per issue.
- Work over a cap waits; nothing is dropped.
- When the subscription hits its rate limit, the account is paused until the reset time.

**Readiness:** at claim time the Dispatcher re-reads the issue through Octokit and checks that:
- the repo is on the allow-list;
- the issue is open and is not a PR;
- it still has the `nightshift:ready` label.

The prompt uses the title and body from this fresh read, never the text in the event. If any check fails, the shift is skipped and the reason is recorded.

**Sandbox** (`ISandbox` with two backends):
- `HostSandbox` runs a local process. It is for host mode.
- `DockerSandbox` uses Docker.DotNet. A `HardeningPolicy` validates the *final* create request and reports every violation, not just the first. It requires:
  - an image pinned by digest and a non-root uid;
  - all capabilities dropped and `no-new-privileges`;
  - a read-only root filesystem with tmpfs workspaces;
  - memory, CPU, pids and time limits;
  - no Docker socket, no binds and no published ports.

  Containers carry labels so a reaper can find leftovers, and they are removed on every exit path.

**Agent host** (`agent-host/`, Node and TypeScript):
- Prompt rules plus the issue text inside fences, with any closing tags in that text neutralised, including Unicode lookalikes.
- The adapter runs `claude -p` with stream-json output and saves the transcript.
- The **guard hook**, written in TypeScript and compiled to JS, is installed with Claude Code managed settings. It blocks `--no-verify`, `core.hooksPath`, `HUSKY=0`, `SKIP=` and edits to its own policy files.
- It commits any leftover changes, then runs the rehearsal with credentials stripped and `GIT_ALLOW_PROTOCOL=file`, killing the whole process tree on timeout.

**Gatekeeper** (a separate service on an internal-only network, unlike the reference project, where the pusher runs inside the worker). It checks that:
- the bundle holds exactly one branch;
- that branch descends from the base commit the **Dispatcher** reported, not the one the agent claims;
- it has between 1 and `max_commits` commits;
- no protected path is touched, in the net diff or in any single commit. Matching ignores case and catches renames and symlinks;
- `gitleaks` finds no secrets. If gitleaks cannot run, nothing is published.

It then pushes without force, creates the branch only if it is new, and opens a draft PR with `maintainer_can_modify=false`. The PR body contains `Resolves #N`, the agent summary marked as untrusted, and a `Nightshift-Shift: <id>` line.

**Dashboard** (`dashboard/`, Angular standalone components, signals, plain SCSS):
- shift list with live status over SSE;
- shift detail with a timeline, a transcript viewer, the diff and the gatekeeper verdict;
- an enqueue form and a cancel button;
- the workbench profiles, read-only;
- health.

The API binds to `127.0.0.1` only; authentication comes later.

## Repo layout

```
nightshift/
  src/Nightshift.Core/        domain types, AgentResult, RepoContract parser
  src/Nightshift.Queue/       SQL migrations, claim/caps/dedupe
  src/Nightshift.Sandbox/     ISandbox, HostSandbox, DockerSandbox, HardeningPolicy, reaper
  src/Nightshift.Dispatcher/  BackgroundService: claim → readiness → clone → launch → hand off
  src/Nightshift.Gatekeeper/  minimal API service: verify bundle → push → draft PR
  src/Nightshift.Api/         webhook (HMAC), REST + SSE for the dashboard
  src/Nightshift.Cli/         `nightshift doctor | enqueue | run-local`
  agent-host/                 TS: main, prompt, adapters/claude, rehearsal, guard hook
  dashboard/                  Angular app
  images/workbench/Dockerfile multi-stage, digest-pinned, uid 20001
  tests/                      xUnit unit + Testcontainers integration; vitest; Playwright
  deploy/compose.yaml         Postgres, Api, Dispatcher, Gatekeeper, docker socket proxy
  nightshift.yml              workbench profiles, caps, poller repos, credential references
  .nightshift.yml             dogfood repo contract
  Taskfile.yml, lefthook.yml, .editorconfig, .gitignore, .env.example, .github/workflows/ci.yml
  README.md, CONTEXT.md, CONTRIBUTING.md, AGENTS.md, CLAUDE.md
  docs/                       (below)
```

### Docs and agent-instruction files: same pattern as the reference project

The structure and the role of each file match the reference project exactly. Only the content and the file names inside are Nightshift's own.

| Reference | Nightshift | Pattern kept |
|---|---|---|
| `README.md` | `README.md` | What it does today, a version/status note, getting started, the `task` commands, a docs index, the repo structure |
| `CONTEXT.md` | `CONTEXT.md` | Versions, then a **Language** glossary: each term in bold, its meaning, and an `_Avoid_:` line |
| `CONTRIBUTING.md` | `CONTRIBUTING.md` | How we work, picking up work, building opinions, PR rules (linear history, one thing, tests and docs in the same PR), the repo contract file, signed commits, commit message rules |
| `AGENTS.md` | `AGENTS.md` | Sections: Agent skills (issue tracker, triage labels, domain docs, design roadmap) and Conventions (scratch dir, tests, research flow, secrets, external repos) |
| *(none; the reference project keeps Claude rules in a personal `~/.claude/CLAUDE.md`)* | `CLAUDE.md` | One line, `@AGENTS.md`, so anyone who opens Claude Code in the repo gets the conventions loaded. AGENTS.md stays the single, agent-neutral source. The agent-host prompt also tells the agent to read AGENTS.md, as the reference runner prompt does |
| `docs/design.md` | `docs/design.md` | "How it works today": the mermaid flow, a numbered walk through it, a pieces/paths table, each mechanism with its why, a **What is not built** table, an ADR index |
| `docs/adr/NNNN-kebab-title.md` | `docs/adr/0001-…` onward | `# ADR NNNN: <decision as a sentence>` with Status (dated, amendments, links), Context, Decision, Consequences, Not verified |
| `docs/agents/domain.md`, `issue-tracker.md`, `triage-labels.md` | same three files | How agents read CONTEXT.md and ADRs, the `gh` issue conventions, the label mapping (`ready-for-agent` maps to `nightshift:ready`) |
| `docs/research/` (+ `v2/`, `notes/`) | `docs/research/` (+ `notes/`) | Findings and spikes. The settled outcome becomes an ADR |
| `docs/roadmap/README.md` + theme files | same | Statuses Idea / Shaping / Backlog / Decided, a terms table, a themes table, one file per theme |
| `docs/superpowers/plans/` | same | Dated implementation plans (this plan is saved there as the first one) |
| `docs/scratch/` (gitignored) | same | Temporary working files |

`docs/design.md` covers the architecture, so there is no separate `architecture.md`. The threat model becomes ADR 0003 and a design.md section.

**First ADRs:**

| ADR | Decides |
|---|---|
| 0001 | C#/.NET + TypeScript + Angular |
| 0002 | Postgres queue with SKIP LOCKED |
| 0003 | Trust boundaries, and the Gatekeeper as a separate service |
| 0004 | Pluggable agent adapters and deploy-time credential references |
| 0005 | Host mode vs sandbox mode |

## Build order

Each slice is a thin, working, committed step, with tests and docs in the same commit.

0. **Skeleton:** solution, Angular scaffold, `agent-host` package, Taskfile (`setup`, `doctor`, `test`, `lint`, `run`), lefthook (format, tests, commit message check), CI, the root docs (README, CONTEXT, CONTRIBUTING, AGENTS, CLAUDE), and the full `docs/` tree with design.md, ADRs 0001-0005, `docs/agents/*`, the roadmap README and this plan.
1. **Agent host in host mode:** `nightshift run-local --repo <path> --issue <file>` runs Claude on your login in a local clone. It produces the commits, the rehearsal loop, the transcript, `result.json` and the bundle. **This is the first working path, and it needs no API key.**
2. **Gatekeeper:** bundle verification, the protected-path matcher and gitleaks, tested against local bare repos with a table of attack cases. Then the push and the draft PR through Octokit.
3. **Queue and Dispatcher:** migrations, claiming with caps, dedupe, readiness, the enqueue CLI. End to end in host mode against a sandbox GitHub repo you choose.
4. **Workbench sandbox:** Docker image, `DockerSandbox`, `HardeningPolicy` with a mutation table test, and an exposure test. The exposure test probes what a shift can see and reach, and keeps a short, explicit known-gaps list.
5. **Intake:** a webhook endpoint with HMAC verification (forwarded locally with `gh webhook forward`), plus the poller fallback.
6. **Dashboard:** REST and SSE endpoints, then the Angular pages.
7. **Evals:** one case with held-out tests run in a network-less workbench.

**Who builds it** (following your CLAUDE.md routing):
- `opus-architect` reviews this design and the threat model before slice 0.
- A `sonnet-builder` agent implements each slice in turn, because each depends on the one before.
- `haiku-runner` does mechanical scaffolding.
- I review every slice before moving on.

## Verification

- Every slice: `task lint` and `task test` (`dotnet test`, `npm test` in `agent-host` and `dashboard`) pass. Docker and Testcontainers tests run with Docker Desktop running.
- **Slice 1:** a real `run-local` on a small throwaway repo with a trivial issue file produces a bundle. You run it, because it uses your Claude login.
- **Slice 2:** the gatekeeper refuses each attack case (an edit to `.github/workflows`, two branches, a forged base, a planted fake token, a symlink into a protected path) and accepts a clean bundle.
- **Slices 3-5:** a labelled issue on a sandbox repo becomes one draft PR. A duplicate label produces no second shift, and removing the label before the claim skips the shift.
- **Credentials:** unit tests check four things:
  - a profile's credential names resolve from `env:` and `file:` references;
  - a mismatched auth mode is refused, for example a `subscription` profile with `ANTHROPIC_API_KEY` set;
  - no credential value ever appears in logs, errors or rendered config;
  - swapping the adapter or key in `nightshift.yml` needs no code change.
- **Docs:** the `docs/` tree and root files match the reference pattern table above, and every ADR has the five sections.
- **Slice 6:** a Playwright test confirms the shift list updates live.
- **Before anything external:** I ask first before creating the GitHub repo, configuring webhooks or pushing anything.

## Amendments after the trust-boundaries review (2026-12-04)

From [the review](../../research/trust-boundaries-review.md); settled in ADR 0002 and ADR 0003.

1. **Pull, don't push, the bundle.** The workbench has no route to the Gatekeeper. The Dispatcher
   extracts the output from the stopped container (regular files, size caps) and sends it to the
   Gatekeeper over a key-authenticated `gate` network with metadata from the database.
2. **CI secrets.** Onboarding and `nightshift doctor` require read-only default workflow
   permissions and secret-bearing `pull_request` jobs gated on `draft == false`.
3. **Repo-level agent config is ignored.** Project settings and MCP config are excluded; the
   fail-closed check also refuses base-URL and alternate-provider variables.
4. **Edit after label** skips the shift; enqueues dedupe on the label event.
5. **Host mode is `run-local` only** unless a repo is marked owner-trusted.
6. **The Dispatcher clones without a checkout** and only parses the contract.
7. **Two Api listeners:** webhook (may be tunnelled) and dashboard (loopback, Host check, token).
8. **Write token:** fine-grained, allow-listed repos, contents and pull requests only.
9. **Hostile output handling:** fsck the bundle, scrub transcripts, sanitise PR text.
10. **Queue:** advisory-lock-serialised claims, lease plus heartbeat, `gating` in the
    one-active index, bounded account pauses.

**Revised build order:** 0 skeleton · 1 agent host in host mode · 1b workbench spike (Claude CLI
in a locked-down container on Docker Desktop for Windows) · 2 Gatekeeper against local bare repos ·
3 queue and Dispatcher with a fake sandbox · 4 Docker workbench, then the first real GitHub run in
sandbox mode · 5 intake with the listener split and dashboard auth · 6 dashboard · 7 evals.
