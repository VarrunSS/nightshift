# Nightshift design: how it works

This is the tour for someone new to the repo. **Slice 0 is a skeleton: nothing described as a
flow below runs yet.** The repo has the solution layout, the tooling and the docs, and the design
here is the plan the next slices build, written down first so it can be reviewed before code
exists. Anything not built is in [What is not built](#what-is-not-built), with the slice that owns
it. For direction see the [roadmap](roadmap/README.md); for the reasons behind a choice, the
[ADRs](#adrs-and-research).

## What Nightshift is

Nightshift is a self-hosted harness that takes a GitHub issue a human has labelled
`nightshift:ready`, has a coding agent work on it in an isolated container, and opens a **draft**
pull request for a human to review. It never merges and never force-pushes, and it treats the
issue's text as untrusted input
([ADR 0003](adr/0003-trust-boundaries-and-separate-gatekeeper.md)).

The agent is an off-the-shelf CLI, Claude Code first, behind a pluggable
[agent adapter](adr/0004-pluggable-agent-adapters-and-credential-references.md). The owner has a
Claude subscription and no API key, so the first working path uses their own `claude` login
([ADR 0005](adr/0005-host-mode-and-sandbox-mode.md)).

## The flow, end to end (planned)

Every box below is planned. None of it is built yet. Several ways in end in one queue row, and
from there the Dispatcher checks, clones, launches and hands over the result.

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
    claim["claim with advisory lock<br/>+ SKIP LOCKED"]
    ready{"still open, labelled,<br/>allow-listed, not edited<br/>after the label?"}
    clone["clone base, no checkout,<br/>read .nightshift.yml"]
    pull["pull output from the stopped<br/>container: regular files, size caps"]
  end

  q --> claim --> ready
  ready -- "no" --> skipped["shift skipped,<br/>reason recorded"]
  ready -- "yes" --> clone

  subgraph wb["Untrusted: Workbench (model credential only)"]
    host["Agent host (TS)<br/>fenced prompt"]
    adapter["Agent adapter<br/>claude-code / codex / ..."]
    reh{"Rehearsal:<br/>repo's own pre-push hooks"}
    out["shift.bundle + result.json<br/>left in the container"]
  end

  clone -- "tar + input.json<br/>no GitHub creds" --> host
  host --> adapter --> reh
  reh -- "fail: feedback, max 3" --> adapter
  reh -- "pass" --> out
  out -. "container stops;<br/>no route to the Gatekeeper" .-> pull

  subgraph gate["Gatekeeper service (GitHub write token)"]
    gk["verify: one branch, base, commit count,<br/>protected paths, gitleaks"]
  end

  pull -- "bundle + metadata from the database<br/>over the key-authenticated gate network" --> gk

  gk -- "push nightshift/&lt;id&gt; (no force)<br/>open DRAFT PR" --> gh
  gh -- "human review + CI" --> merged(["Human merges"])

  classDef untrusted fill:#fdecea,stroke:#c0392b
  classDef trustedc fill:#eaf4ea,stroke:#2e7d32
  class host,adapter,reh,out untrusted
  class claim,ready,clone,pull,gk trustedc
```

The workbench has no arrow to the Gatekeeper on purpose. The Dispatcher fetches the output after
the container has stopped, so untrusted code never has a route to the holder of the write token.

### Walk through it (planned)

1. **A human labels an issue.** Only a human applies `nightshift:ready`, and only for repos on the
   allow-list.
2. **It is queued.** The webhook (HMAC-verified, deduplicated on the delivery and the label
   event), the poller or `nightshift enqueue` insert one row. A unique index makes a second
   active shift for the same issue impossible.
3. **The Dispatcher claims it.** Claims are serialised by an advisory lock and respect the global,
   per-repo and per-account caps. Over-cap work waits.
4. **Readiness is re-checked.** The Dispatcher reads the issue again with the read token: open,
   not a PR, still labelled, repo allow-listed, and not edited after the label event. The prompt
   uses this fresh read, never the event's text. If any check fails the shift is skipped and the
   reason recorded.
5. **The base is cloned.** The Dispatcher clones without a checkout and reads `.nightshift.yml`
   at the base commit. It records the base SHA in the database.
6. **A workbench starts.** The Docker sandbox creates a container from the profile in
   `nightshift.yml`, copies in the repo and `input.json`, and passes the model credential by name.
   No GitHub credential goes in.
7. **The agent host works.** It builds the prompt (rules, then the issue inside fences), runs the
   agent through its adapter, and commits what is left over.
8. **The rehearsal runs.** The host pushes to a local bare repo so the repo's own pre-push hooks
   run. A failure goes back to the agent, up to three times.
9. **The container stops.** `shift.bundle` and `result.json` stay in it.
10. **The Dispatcher pulls the output.** It reads the tar from the stopped container as a stream
    (regular files only, named paths only, size caps) and removes the container.
11. **The Gatekeeper verifies.** It trusts nothing the workbench said. See
    [the Gatekeeper's checks](#the-gatekeepers-checks).
12. **A draft PR opens.** A human reviews it and merges. Nightshift never does.

## Pieces and where they live

| Piece | Where | Holds | State |
|---|---|---|---|
| Domain types, repo contract parser | `src/Nightshift.Core/` | nothing | placeholder |
| Queue: migrations, claims, caps | `src/Nightshift.Queue/` | the queue's database access | placeholder |
| `ISandbox`, host and Docker backends | `src/Nightshift.Sandbox/` | Docker API access | placeholder |
| Dispatcher | `src/Nightshift.Dispatcher/` | GitHub **read** token, gate key | placeholder |
| Gatekeeper | `src/Nightshift.Gatekeeper/` | GitHub **write** token, gate key | placeholder |
| Api: webhook, REST, SSE | `src/Nightshift.Api/` | webhook secret | placeholder |
| CLI: `nightshift ...` | `src/Nightshift.Cli/` | nothing | placeholder |
| Agent host and adapters | `agent-host/` | model credential (in the workbench) | one test |
| Dashboard | `dashboard/` | nothing | Angular scaffold |
| Workbench image | `images/workbench/` | | planned |
| Compose stack | `deploy/` | | planned |
| Platform config | `nightshift.yml` | credential references | written, not parsed |
| Repo contract (this repo's own) | `.nightshift.yml` | | written, not parsed |

## Trust boundaries

The full reasoning is in [ADR 0003](adr/0003-trust-boundaries-and-separate-gatekeeper.md) and the
[review it came from](research/trust-boundaries-review.md). In short:

- **The issue text, the target repo's contents and the agent's output are all untrusted.** Each
  is checked by something that does not depend on it.
- **Three parties, three credentials.** The Dispatcher has the GitHub read token, the workbench
  has the model credential, and the Gatekeeper has the GitHub write token. No party holds two.
- **The workbench is the only place agent code runs,** under a hardening floor (non-root, no
  capabilities, read-only root, limits, image pinned by digest, no Docker socket).
- **The Gatekeeper is a separate service.** A compromised Dispatcher cannot push, and a
  compromised workbench cannot reach either.
- **Accepted gap:** the workbench has open egress and holds the model token, so a compromised
  agent can leak it. Mitigations: trust only owner-approved issues, rotate the token, add an
  egress proxy later ([roadmap](roadmap/egress-control.md)).

## Credentials

A credential is declared by role and resolved at deploy time
([ADR 0004](adr/0004-pluggable-agent-adapters-and-credential-references.md)). An agent adapter
lists the credential slots and auth modes its CLI accepts. A workbench profile names an adapter,
an auth mode and the credential **names** to pass. `nightshift.yml` maps each name to a
reference (`env:`, `file:`, `user-secrets:`), resolved when the stack starts and passed only to the
child process that needs it. Changing the key, provider or agent is a config change.

The agent host fails closed: if the environment does not match the profile's auth mode (for
example `ANTHROPIC_API_KEY` set under `subscription`), or sets a base-URL or alternate-provider
variable, it refuses to start. The GitHub read and write tokens use the same references and are
never passed to a workbench.

## The queue

Postgres is the queue ([ADR 0002](adr/0002-postgres-queue-with-skip-locked.md)). A claim takes a
transaction-level advisory lock, then picks one row with `FOR UPDATE SKIP LOCKED` while checking
the caps in the same statement. A shift's length is never held in a transaction: a 90-second lease
renewed by a 20-second heartbeat marks it alive, and `attempt` fences a stale worker. A unique
partial index allows one active shift per `(repo, issue)`. When the subscription hits a rate
limit, the account is paused until the reset time, within a bound.

## The rehearsal

The agent never pushes. When it finishes, the agent host pushes to a throwaway local bare repo, so
the target repo's own `pre-push` hook (lint, tests) runs exactly as it would for a person. A
failure is fed back to the agent as text, up to three times. The rehearsal runs with credentials
stripped, `GIT_ALLOW_PROTOCOL=file`, and a timeout that kills the whole process tree. A **guard
hook**, installed through Claude Code's managed settings, blocks `--no-verify`, `core.hooksPath`,
`HUSKY=0`, `SKIP=` and edits to its own policy files. It is a guard, not a boundary: the real
check is the Gatekeeper's, which does not run the repo's hooks at all.

## The Gatekeeper's checks

The Gatekeeper takes the bundle bytes plus metadata from the database, and trusts nothing the
workbench says about repo, base, head, refs, commit count, status, summary, the contract or the
gitleaks config. It clones the base itself and fetches the bundle with object checks on. It
requires that:

- the bundle holds exactly one branch;
- the branch descends from the base commit the **Dispatcher** recorded;
- it has between 1 and `max_commits` commits (the contract is read at the base SHA);
- no protected path changed, in the net diff or in any single commit; matching ignores case and
  catches renames and symlinks;
- `gitleaks`, with its own pinned config, finds no secrets. If it cannot run, nothing is
  published.

It then pushes `nightshift/<shift-id>` without force, only if the branch is new, and opens a
draft PR with `maintainer_can_modify=false`. The body has `Resolves #N`, the agent's summary marked
as untrusted and sanitised (no `@mentions`, no closing keywords, length-capped), and a
`Nightshift-Shift: <id>` line. Git runs with hooks off.

## Host mode and sandbox mode

[ADR 0005](adr/0005-host-mode-and-sandbox-mode.md). **Host mode** runs the agent as you, on your
`claude` login, with no sandbox. It is only for `nightshift run-local` on an issue file you wrote;
the queue refuses it unless a repo is marked owner-trusted. **Sandbox mode** runs the agent in a
workbench with `CLAUDE_CODE_OAUTH_TOKEN` from `claude setup-token`. The first working path
(slice 1) is host mode; the first real GitHub run is sandbox mode (slice 4).

## What is not built

Everything. The rows are in build order; the slices are in the
[v0 plan](superpowers/plans/2026-12-04-nightshift-v0.md).

| Not built | Owner |
|---|---|
| Agent host: prompt, Claude adapter, commit, rehearsal, guard hook, `result.json`, bundle | Slice 1 |
| `nightshift run-local` (host mode) | Slice 1 |
| Workbench spike: does the Claude CLI run in a locked-down container on Docker Desktop for Windows | Slice 1b |
| Gatekeeper: bundle verification, protected-path matcher, gitleaks, push, draft PR | Slice 2 |
| Repo contract parser | Slice 2 |
| Queue: migrations, claims, caps, dedupe | Slice 3 |
| Dispatcher: readiness, clone without checkout, pulling output | Slice 3 (with a fake sandbox) |
| `nightshift enqueue` | Slice 3 |
| `HardeningPolicy`, `DockerSandbox`, workbench image, reaper | Slice 4 |
| Exposure test (what a shift can see and reach) | Slice 4 |
| First real GitHub run, in sandbox mode | Slice 4 |
| Credential reference resolution and the fail-closed check | Slices 1 and 4 |
| Webhook intake with HMAC, poller fallback, the Api listener split | Slice 5 |
| Dashboard authentication | Slice 5 |
| Dashboard pages, REST and SSE | Slice 6 |
| Evals with held-out tests | Slice 7 |
| `nightshift.yml` loader | Slice 3 |
| Egress proxy, other agent adapters, Kubernetes, judges | [Roadmap](roadmap/README.md), not scheduled |

## ADRs and research

| ADR | Decides |
|---|---|
| [0001](adr/0001-csharp-typescript-angular.md) | C#/.NET, TypeScript and Angular |
| [0002](adr/0002-postgres-queue-with-skip-locked.md) | A Postgres queue with `SKIP LOCKED` and an advisory lock |
| [0003](adr/0003-trust-boundaries-and-separate-gatekeeper.md) | Trust boundaries, and the Gatekeeper as a separate service |
| [0004](adr/0004-pluggable-agent-adapters-and-credential-references.md) | Pluggable agent adapters and deploy-time credential references |
| [0005](adr/0005-host-mode-and-sandbox-mode.md) | Host mode and sandbox mode |

Research is in [docs/research/](research/README.md), starting with the
[trust boundaries review](research/trust-boundaries-review.md).
