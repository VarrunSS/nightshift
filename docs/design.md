# Nightshift design: how it works

This is the tour for someone new to the repo. **Slice 1 is built: one shift runs in host mode on
your own machine** ([What runs today](#what-runs-today-host-mode-slice-1)). **The rest of the flow
below (queue, Dispatcher, sandbox, Gatekeeper, intake, dashboard) is the plan, not behaviour.**
The design was written down first so it could be reviewed before code existed. Anything not built
is in [What is not built](#what-is-not-built), with the slice that owns it. For direction see the
[roadmap](roadmap/README.md); for the reasons behind a choice, the [ADRs](#adrs-and-research).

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

Every box below is planned except the three inside the workbench (the agent host, the adapter
and the rehearsal), which slice 1 built and runs in host mode, without a container. Several ways
in end in one queue row, and from there the Dispatcher checks, clones, launches and hands over the
result.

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

## What runs today: host mode (slice 1)

`npx task run-local -- --repo <path> --issue <file>` (or `dotnet run --project src/Nightshift.Cli
-- run-local ...`) runs one **shift** on your own machine, with your own `claude` login. **Host
mode is not a sandbox:** the agent runs as you, with permissions bypassed, so use it only on a repo
and an issue you trust. It needs no GitHub, no Docker and no queue.

```mermaid
flowchart LR
  cli["run-local (C#)<br/>checks, clone, input.json"]
  subgraph host["Agent host (TS), a child process of run-local"]
    cred{"credential<br/>check"}
    setup["commands.setup<br/>(installs the repo's hooks)"]
    adapter["claude-code adapter<br/>claude -p, guard hook"]
    reh{"rehearsal:<br/>pre-push hooks"}
  end
  out["docs/scratch/shifts/&lt;id&gt;/<br/>result.json, transcript.jsonl,<br/>changes.patch, shift.bundle"]

  cli -- "input.json, NIGHTSHIFT_* env" --> cred
  cred -- "ok" --> setup --> adapter --> reh
  reh -- "fail: feedback, max 3 rounds" --> adapter
  reh -- "pass or no changes" --> out
  cred -- "refused" --> out
```

1. **`run-local` checks, then clones.** It refuses unless `--repo` is a git work tree and
   `--issue` is a Markdown file whose first line is `# Title` (the rest is the body). It
   resolves the base (`--base`, default the repo's `HEAD`) to a SHA and reads `.nightshift.yml`
   from that commit with `git show` (never from the working tree). A missing or invalid contract
   refuses the shift and lists every problem. It needs `agent-host/dist/main.js` and tells you to
   run `npx task build` if it is missing; it never builds implicitly.
2. **It prints the host-mode warning**, then clones into a temp directory with
   `--no-local --no-checkout --no-recurse-submodules`, the system git config off and prompts off.
   The clone does not switch the repo's hooks off, because the rehearsal must run them. It checks
   out the base SHA there. In sandbox mode this checkout moves into the workbench
   ([ADR 0003](adr/0003-trust-boundaries-and-separate-gatekeeper.md)); host mode does it on the
   host because you own the repo.
3. **It starts the agent host** (`node agent-host/dist/main.js`) with `NIGHTSHIFT_INPUT`,
   `NIGHTSHIFT_OUTPUT`, `NIGHTSHIFT_WORKDIR`, `NIGHTSHIFT_MODE=host` and your environment, and
   streams its stderr to the console.
4. **The host validates, then refuses on bad credentials, before anything else.** `input.json`
   is checked strictly (unknown keys rejected). Then the [credential check](#credentials) runs.
5. **It branches and sets up.** It creates `nightshift/<shift-id>` at the base SHA, sets the local
   git identity `Nightshift <nightshift@localhost>` (override with `NIGHTSHIFT_GIT_NAME` and
   `NIGHTSHIFT_GIT_EMAIL`) and turns commit signing off in that clone. It runs `commands.setup`
   once (`bash -c`, 10 minute limit, credentials stripped from its environment), which is what
   installs the repo's git hooks.
6. **The agent runs.** The adapter starts `claude` once with the prompt on stdin (see
   [the adapter](#the-claude-code-adapter)) and streams its output to `transcript.jsonl`.
7. **Leftovers are committed.** Anything the agent left uncommitted becomes a commit, "Apply
   remaining agent changes", with the hooks running normally. If the branch has no commits beyond
   the base, the shift ends as `no_changes`.
8. **The rehearsal runs** ([below](#the-rehearsal)). A failing hook goes back to the agent, at
   most `max_rehearsals` (3) times; still failing ends the shift as `failed`, reason
   `rehearsal failed`.
9. **Outputs are written.** `result.json` is always written, in a `finally`, defaulting to
   `failed`. If the branch has commits, `changes.patch` (`git format-patch --stdout --binary`)
   and `shift.bundle` (`git bundle create ... refs/heads/nightshift/<id> ^<base>`, one ref) are
   written, **whatever the status**: a failed shift's work is kept for you to read, and the status
   is what gates it.
10. **`run-local` copies the output** to `docs/scratch/shifts/<shift-id>/` (or `--out`), prints a
    one-line summary and deletes its temp directories. Exit code 0 for `changes` and
    `no_changes`, 1 for `failed`, 2 for usage or machinery errors.

`result.json` holds `shift_id`, `status`, `reason`, `base_sha`, `head_sha`, `commits`, `summary`
(the agent's last message, untrusted, cut to 4000 characters), `rehearsals` (`attempt` and `ok`
per push), `rate_limited`, `rate_limit_resets_at`, `adapter`, `auth` and, only when the transcript hit
its cap, `transcript_truncated`. `max_rehearsals` counts feedback rounds, so a shift can push up to
four times (the first, then one after each round).

### The Claude Code adapter

The `AgentAdapter` interface declares an adapter's credential slots and runs one agent call.
`claude-code` finds the binary from `NIGHTSHIFT_CLAUDE_BIN` (default `claude`; on Windows it
prefers `claude.exe` and can read an npm `.cmd` shim, because Node cannot start a `.cmd` without
a shell) and runs, in the clone, with the prompt on stdin:

```
claude -p --output-format stream-json --verbose --setting-sources user --strict-mcp-config
       --settings <session-settings.json> --permission-mode bypassPermissions [--resume <session-id>]
```

- `--setting-sources user` and `--strict-mcp-config` make Claude ignore the target repo's own
  settings and MCP config, which are untrusted (ADR 0003, amendment 3). Your user settings still
  load.
- `--settings` points at a file the host writes outside the clone. It carries the **guard**: the
  permission deny rules and the `PreToolUse` hook (below). In sandbox mode the same content
  becomes managed settings baked into the workbench image (slices 1b and 4).
- A rehearsal-feedback round resumes the same session with `--resume <session-id>` (the id comes
  from the first call's output). The feedback prompt restates the task title, so it also works as
  a fresh call if there is no session id.
- Output lines are scrubbed and appended to `transcript.jsonl` as they arrive. A line over 16 MiB
  is dropped, and the transcript stops at 50 MiB with a marker line. The last `result` event gives
  the summary and the error flag. A rejected `rate_limit_event`, or a usage-limit message in an
  error result, sets `rate_limited` and the reset time when one is given. The agent has one hour
  per call (`NIGHTSHIFT_AGENT_TIMEOUT_MS`).
- Tests and the seam: `NIGHTSHIFT_CLAUDE_BIN` can be `node` and `NIGHTSHIFT_CLAUDE_ARGS_PREFIX` a
  fake script, which is how the tests run without the real CLI.

### The prompt

Fixed rules first (smallest change, follow the repo's conventions and read its `AGENTS.md` and
`CLAUDE.md`, commit locally, never push or authenticate, do not skip hooks, do not edit CI
config or `.nightshift.yml`, change nothing and explain if it cannot be solved, issue text is
third-party data), then the repo's commands as sorted hints, then the issue inside
`<issue-title>` and `<issue-body>` fences. `neutralise()` rewrites any closing tag for those
fences, and for `<check-output>`, in the text before it goes in. It is case-insensitive and
tolerates ASCII and Unicode whitespace, invisible format characters and the full-width solidus.
The rehearsal feedback is fenced the same way.

### The guard hook

`agent-host/src/guard/guard-hook.ts` (built to `dist/guard/guard-hook.js`) is a `PreToolUse` hook
for Claude's `Bash` tool. It tokenises the command (quotes, escapes, heredocs, `$(...)`,
`sh -c`, `bash -c` and `eval` strings) and exits 2 with a reason for: `git commit` with
`--no-verify` or any abbreviation of it or `-n` (alone or in a combined flag such as `-anm`);
`git push --no-verify` (`git push -n` is a dry run and is allowed); `-c core.hooksPath` and
`git config core.hooksPath`; `HUSKY=0`, `SKIP=`, `LEFTHOOK=0`, `LEFTHOOK_EXCLUDE`,
`PRE_COMMIT_ALLOW_NO_CONFIG` and any `GIT_CONFIG_*`; `git commit-tree`, `update-ref`,
`fast-import` and `replace`; and writes to `.git/hooks`, `.git/config`, `.claude/settings*`,
`.mcp.json` and `.nightshift.yml`. Words inside a quoted message do not trigger it. It fails closed
on input it cannot parse. The session settings add deny rules for the same git flags and for
`Edit`/`Write` on the same policy files, because the hook only sees `Bash`.

**It is a guard against habit and prompt injection, not a boundary.** It reads command text, so a
script file or an obfuscated variable gets past it, and it does not see other tools. The checks
that do not depend on what the agent typed are the rehearsal's own hooks and, later, the
Gatekeeper.

## Pieces and where they live

| Piece | Where | Holds | State |
|---|---|---|---|
| Repo contract parser, `ShiftInput`/`ShiftResult`, issue file, shift id, git runner | `src/Nightshift.Core/` | nothing | built (slice 1) |
| Queue: migrations, claims, caps | `src/Nightshift.Queue/` | the queue's database access | placeholder |
| `ISandbox`, host and Docker backends | `src/Nightshift.Sandbox/` | Docker API access | placeholder |
| Dispatcher | `src/Nightshift.Dispatcher/` | GitHub **read** token, gate key | placeholder |
| Gatekeeper | `src/Nightshift.Gatekeeper/` | GitHub **write** token, gate key | placeholder |
| Api: webhook, REST, SSE | `src/Nightshift.Api/` | webhook secret | placeholder |
| CLI: `nightshift run-local` (and a `doctor` stub) | `src/Nightshift.Cli/` | nothing | `run-local` built (slice 1); `enqueue` not built |
| Agent host: prompt, adapter, rehearsal, guard hook | `agent-host/` | model credential | built (slice 1), host mode only |
| Dashboard | `dashboard/` | nothing | Angular scaffold |
| Workbench image | `images/workbench/` | | planned |
| Compose stack | `deploy/` | | planned |
| Platform config | `nightshift.yml` | credential references | written, not parsed |
| Repo contract (this repo's own) | `.nightshift.yml` | | written; parsed by `RepoContract` |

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

**Built in slice 1** (`agent-host/src/credentials.ts`, run before anything else touches the
repo). The adapter declares the policy; the check reads names and presence only, and a message
never contains a value. For `claude-code`:

- Always refused, if non-empty: `ANTHROPIC_BASE_URL`, `ANTHROPIC_AUTH_TOKEN`,
  `CLAUDE_CODE_USE_BEDROCK`, `CLAUDE_CODE_USE_VERTEX`, `CLAUDE_CODE_USE_FOUNDRY`,
  `ANTHROPIC_BEDROCK_BASE_URL`, `ANTHROPIC_VERTEX_BASE_URL`.
- `host-login`: refuses `ANTHROPIC_API_KEY`. `subscription`: refuses `ANTHROPIC_API_KEY` and
  requires `CLAUDE_CODE_OAUTH_TOKEN`. `api-key`: requires `ANTHROPIC_API_KEY` and refuses
  `CLAUDE_CODE_OAUTH_TOKEN`.
- `run-local` always uses `host-login`. Running it from inside another Claude Code session
  (whose environment can carry `ANTHROPIC_BASE_URL`) is refused for that reason. Run it from a
  plain terminal.

Credential values never reach the places an agent or a repo can read them. Everything the host runs
itself (git, the repo's setup command, the hooks) gets an environment without the adapter's slots
and without any variable whose name matches `TOKEN`, `SECRET`, `KEY` or `PASSWORD`. Any such value of
8 or more characters is replaced with `[redacted:<NAME>]` in the transcript, in the rehearsal
feedback and in `result.json`. The agent itself does get your environment, because in host mode it
needs your login.

## The queue

Postgres is the queue ([ADR 0002](adr/0002-postgres-queue-with-skip-locked.md)). A claim takes a
transaction-level advisory lock, then picks one row with `FOR UPDATE SKIP LOCKED` while checking
the caps in the same statement. A shift's length is never held in a transaction: a 90-second lease
renewed by a 20-second heartbeat marks it alive, and `attempt` fences a stale worker. A unique
partial index allows one active shift per `(repo, issue)`. When the subscription hits a rate
limit, the account is paused until the reset time, within a bound.

## The rehearsal

*Built in slice 1; details of how it runs are in [What runs today](#what-runs-today-host-mode-slice-1).*

The agent never pushes. When it finishes, the agent host pushes to a throwaway local bare repo, so
the target repo's own `pre-push` hook (lint, tests) runs exactly as it would for a person. A
failure is fed back to the agent as text, up to three times. The rehearsal runs with credentials
stripped, `GIT_ALLOW_PROTOCOL=file`, `GIT_TERMINAL_PROMPT=0`, `-c credential.helper=`, and a ten
minute timeout that kills the whole process tree (`taskkill /T /F` on Windows, the process group on
POSIX). It pushes `HEAD` to a bare repo in the system temp directory, outside the clone, and keeps
only the last 64 KiB of output; the last 8000 characters go back to the agent, scrubbed, inside a
`<check-output>` fence. A **guard hook** blocks `--no-verify`, `core.hooksPath`, `HUSKY=0`, `SKIP=`
and edits to its own policy files. In sandbox mode it is installed through Claude Code's managed
settings; in host mode (slice 1) it is passed with `--settings`, with repo settings ignored. It is a
guard, not a boundary: the real check is the Gatekeeper's, which does not run the repo's hooks at
all.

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
(slice 1) is host mode and is built; the first real GitHub run is sandbox mode (slice 4). Today
`run-local` starts the agent host as a plain child process. `ISandbox` and `HostSandbox` do not
exist yet; they arrive with the Dispatcher (slice 3).

## What is not built

Everything except slice 1 (see [What runs today](#what-runs-today-host-mode-slice-1)). The rows
are in build order; the slices are in the [v0 plan](superpowers/plans/2026-12-04-nightshift-v0.md).

| Not built | Owner |
|---|---|
| Workbench spike: does the Claude CLI run in a locked-down container on Docker Desktop for Windows | Slice 1b |
| Gatekeeper: bundle verification, protected-path matcher, gitleaks, push, draft PR | Slice 2 |
| Queue: migrations, claims, caps, dedupe | Slice 3 |
| Dispatcher: readiness, clone without checkout, pulling output | Slice 3 (with a fake sandbox) |
| `nightshift enqueue` | Slice 3 |
| `HardeningPolicy`, `DockerSandbox`, workbench image, reaper | Slice 4 |
| Exposure test (what a shift can see and reach) | Slice 4 |
| First real GitHub run, in sandbox mode | Slice 4 |
| Credential reference resolution (`env:`, `file:`, `user-secrets:`). The fail-closed check itself is built. | Slice 4 |
| Guard hook installed as managed settings in the workbench image (slice 1 passes it with `--settings`) | Slices 1b and 4 |
| Webhook intake with HMAC, poller fallback, the Api listener split | Slice 5 |
| Dashboard authentication | Slice 5 |
| Dashboard pages, REST and SSE | Slice 6 |
| Evals with held-out tests | Slice 7 |
| `nightshift.yml` loader | Slice 3 |
| Egress proxy, other agent adapters, Kubernetes, judges | [Roadmap](roadmap/README.md), not scheduled |

## Not verified

Slice 1 was tested with a fake `claude` script and real git, not with the real CLI. The owner runs
the one real end-to-end check ([README](../README.md#try-it-host-mode)).

- **A real Claude run.** Nothing here has driven the real `claude`. The flags above were checked
  against `claude --help` (CLI 2.1.333) for existence only. Not checked: that `-p` reads the prompt
  from stdin; that `--permission-mode bypassPermissions` still applies the deny rules and the
  `PreToolUse` hook; that a `--settings` file's hook loads together with `--setting-sources user`;
  that `--resume <session-id>` continues the session; and the exact shape of the stream-json
  `result` and `rate_limit_event` events the adapter parses (written from memory of the
  format, so a mismatch shows up as a missing summary or an undetected rate limit).
- **Tree-kill on Windows under a real hung hook.** The test kills a Node child and its
  grandchild on timeout (`taskkill /T /F`) and checks the grandchild is gone. The rehearsal test
  with a `sleep` hook checks the timeout and the failure, not that `sleep` itself died. The POSIX
  process-group path has not been run at all (this was built on Windows).
- **The guard hook is text matching.** It is tested against a table of bypasses and benign
  commands, not against an adversary. It does not cover tools other than `Bash`; `PowerShell`, if
  enabled in the CLI, is not matched.
- **Setup that changes tracked files.** If `commands.setup` modifies the working tree, the leftover
  commit attributes those changes to the agent. The host logs a warning; it does not undo them.
- **`bash` on Windows.** `commands.setup` runs under Git for Windows' `bash`. The `cmd /c` fallback
  exists but has not been run.
- **Linux and macOS.** Not run.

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
