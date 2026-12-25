# Nightshift design: how it works

This is the tour for someone new to the repo. **Slice 1 is built: one shift runs in host mode on
your own machine** ([What runs today](#what-runs-today-host-mode-slice-1)). **Slice 2 is built: the
Gatekeeper verifies a bundle and opens a draft PR, tested against local bare repos**
([The Gatekeeper's checks](#the-gatekeepers-checks)). **Slices 3 and 4 are built: the queue, the
Dispatcher and the Docker sandbox.** **Slice 5 is built: intake** (a repo allow-list, the webhook, the
poller and the dashboard listener's guard; [Intake](#intake-slice-5)). **Slice 6 is built: the dashboard**
(REST, live updates over SSE and the Angular pages; [The dashboard](#the-dashboard-slice-6)). **Slice 7 is built:
evals** (a case, an agent phase and a judge in a workbench with no network; [Evals](#evals-slice-7)), which
completes v0. **Nothing has run against real GitHub, and the real `claude` has not been run through an eval.**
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

## The flow, end to end

Every box below is built (slices 1 to 6) and tested against fakes and local Docker; none of it has
run against real GitHub or a real model. Several ways in
end in one queue row, and from there the Dispatcher checks, clones, launches and hands over the
result.

```mermaid
flowchart LR
  human(["Human adds label<br/>nightshift:ready"])
  gh[(GitHub)]
  hook["Api: webhook listener :8081<br/>HMAC-verified, allow-listed"]
  poll["Dispatcher: poller<br/>(fallback, cron)"]
  cli["CLI: nightshift enqueue<br/>(allow-listed)"]
  q[("Postgres queue<br/>caps: global / repo / account<br/>one active shift per issue")]
  dash["Angular dashboard<br/>REST + SSE, :8080 behind a token"]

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

### Walk through it

1. **A human labels an issue.** Only a human applies `nightshift:ready`, and only for repos on the
   allow-list.
2. **It is queued.** The webhook (HMAC-verified, deduplicated on the delivery id), the poller or
   `nightshift enqueue` insert one row, all through one intake service that checks the repo against
   `poller.repos` ([Intake](#intake-slice-5)). A unique index makes a second active shift for the
   same issue impossible.
3. **The Dispatcher claims it.** Claims are serialised by an advisory lock and respect the global,
   per-repo and per-account caps. Over-cap work waits.
4. **Readiness is re-checked.** The Dispatcher reads the issue again with the read token: open,
   not a PR, still labelled, repo allow-listed, and not edited after the label event. The prompt
   uses this fresh read, never the event's text. The label event GitHub reports is written onto the
   shift, and a unique index skips a shift whose approval another shift already acted on. If any
   check fails the shift is skipped and the reason recorded.
5. **The base is cloned.** The Dispatcher clones without a checkout and reads `.nightshift.yml`
   at the base commit. It records the base SHA in the database.
6. **A workbench starts.** The Docker sandbox creates a container from the profile in
   `nightshift.yml`, copies in the repo and `input.json`, and passes the model credential by name.
   No GitHub credential goes in.
7. **The agent host works.** It builds the prompt (rules, then the issue inside fences), runs the
   agent through its adapter, and commits what is left over.
8. **The rehearsal runs.** The host pushes to a local bare repo so the repo's own pre-push hooks
   run. A repo without a pre-push hook has its `commands.check` run instead. A failure goes back to
   the agent, up to three times.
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
   remaining agent changes", with the hooks running normally. If a commit hook refuses it, the
   hook's output goes back to the agent, which is asked to commit the changes itself. If the branch
   has no commits beyond the base, the shift ends as `no_changes`.
8. **The rehearsal runs** ([below](#the-rehearsal)). A failing hook, or a failing `commands.check`
   in a repo with no pre-push hook, goes back to the agent. Refused commits and failed rehearsals
   share one limit of `max_rehearsals` (3) rounds; still failing ends the shift as `failed`, with
   the reason `rehearsal failed` or the commit hook's output.
9. **Outputs are written.** `result.json` is always written, in a `finally`, defaulting to
   `failed`. If the branch has commits, `changes.patch` (`git format-patch --stdout --binary`)
   and `shift.bundle` (`git bundle create ... refs/heads/nightshift/<id> ^<base>`, one ref) are
   written, **whatever the status**: a failed shift's work is kept for you to read, and the status
   is what gates it. When a shift fails after the agent started, its uncommitted changes are
   committed first ("Save unfinished agent changes", with the repo's hooks off for that one commit),
   so they are in the patch too. A failed shift is never published.
10. **`run-local` copies the output** to `docs/scratch/shifts/<shift-id>/` (or `--out`), prints a
    one-line summary and deletes its temp directories. Exit code 0 for `changes` and
    `no_changes`, 1 for `failed`, 2 for usage or machinery errors.

`result.json` holds `shift_id`, `status`, `reason`, `base_sha`, `head_sha`, `commits`, `summary`
(the agent's last message, untrusted, cut to 4000 characters), `rehearsals` (`attempt` and `ok`
per push), `rate_limited`, `rate_limit_resets_at`, `adapter`, `auth`, `model` (the one the agent
said it ran, once it has started) and, only when the transcript hit its cap, `transcript_truncated`.
`max_rehearsals` counts feedback rounds, so a shift can push up to four times (the first,
then one after each round). A round spent on a refused commit counts too.

**The time limit.** In a workbench the sandbox passes the profile's timeout to the agent host as
`NIGHTSHIFT_TIME_LIMIT_MS`. The host stops itself a minute before that (a tenth of the limit when
that is shorter): setup, each agent call, commits and rehearsals get at most the time that is left. When
it runs out the shift ends as `failed` with the reason "the shift ran out of time" and its work is
saved as in step 9, before the container is killed. Host mode sets no overall limit. The code is
`agent-host/src/deadline.ts`.

### The Claude Code adapter

The `AgentAdapter` interface declares an adapter's credential slots and runs one agent call.
`claude-code` finds the binary from `NIGHTSHIFT_CLAUDE_BIN` (default `claude`; on Windows it
prefers `claude.exe` and can read an npm `.cmd` shim, because Node cannot start a `.cmd` without
a shell) and runs, in the clone, with the prompt on stdin:

```
claude -p --output-format stream-json --verbose --setting-sources user --strict-mcp-config
       --settings <session-settings.json> --permission-mode bypassPermissions [--model <name>] [--resume <session-id>]
```

- `--setting-sources user` and `--strict-mcp-config` make Claude ignore the target repo's own
  settings and MCP config, which are untrusted (ADR 0003, amendment 3). Your user settings still
  load.
- `--settings` points at a file the host writes outside the clone. It carries the **guard**: the
  permission deny rules and the `PreToolUse` hook (below). In sandbox mode the same content
  becomes managed settings baked into the workbench image (slices 1b and 4).
- `--model` is passed when `NIGHTSHIFT_MODEL` is set; without it the CLI uses its own default, which
  depends on the account and the CLI version. In a workbench it comes from the profile's `model` in
  `nightshift.yml`. `run-local` does not read that file, so set the variable yourself there. The value must
  look like a model name or alias, so it cannot be read as another option.
- A rehearsal-feedback round resumes the same session with `--resume <session-id>` (the id comes
  from the first call's output). The feedback prompt restates the task title, so it also works as
  a fresh call if there is no session id.
- Output lines are scrubbed and appended to `transcript.jsonl` as they arrive. A line over 16 MiB
  is dropped, and the transcript stops at 50 MiB with a marker line. The last `result` event gives
  the summary and the error flag. A rejected `rate_limit_event`, or a usage-limit message in an
  error result, sets `rate_limited` and the reset time when one is given. The agent has one hour
  per call (`NIGHTSHIFT_AGENT_TIMEOUT_MS`), or what is left of the shift's time limit if that is less.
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
| Queue: migrations, claims, caps, leases, events | `src/Nightshift.Queue/` | the queue's database access | built (slice 3) |
| `ISandbox`, `FakeSandbox`, output archive reader; `HardeningPolicy`, `DockerSandbox`, reaper | `src/Nightshift.Sandbox/` | Docker API access | built (slices 3 and 4) |
| Dispatcher: readiness, safe clone, Gatekeeper client, shift loop, reaper, Docker wiring | `src/Nightshift.Dispatcher/` | GitHub **read** token, gate key | built (slices 3 and 4), never run against real GitHub |
| Gatekeeper: verifier, publisher, file verdict store, start-up checks | `src/Nightshift.Gatekeeper/` | GitHub **write** token, gate key | built (slices 2 and 4), not yet run against real GitHub |
| Api: webhook listener, dashboard listener, its guard, REST, SSE and the static pages | `src/Nightshift.Api/` | webhook secret, dashboard token, queue connection; no GitHub token | built (slices 5 and 6), never run against real GitHub |
| Shift artifacts and the change log (migration `0003_dashboard.sql`), dashboard queries | `src/Nightshift.Queue/` | the queue's database access | built (slice 6) |
| Intake service (the allow-list and the workbench and base a shift gets), delivery-id table | `src/Nightshift.Queue/Intake/`, `WebhookDeliveries.cs` | queue connection | built (slice 5) |
| Poller (fallback intake) | `src/Nightshift.Dispatcher/Intake/` | GitHub **read** token (the Dispatcher's) | built (slice 5), never run against real GitHub |
| CLI: `nightshift run-local`, `nightshift enqueue`, `nightshift eval` (and a `doctor` stub) | `src/Nightshift.Cli/` | queue connection | built (slices 1, 3, 5 and 7) |
| Eval case parser | `src/Nightshift.Core/Evals/` | nothing | built (slice 7) |
| Eval runner: case repo builder, agent phase, judge phase, report | `src/Nightshift.Cli/Evals/` | the model credential for `--agent claude --mode sandbox`, read from the environment | built (slice 7), run with the fake agent only |
| Eval judge (`node main.js judge`) and the `eval` workbench (`network: none`) | `agent-host/src/judge.ts`, `nightshift.yml` | nothing | built (slice 7) |
| Eval cases | `evals/cases/`, [evals/README.md](../evals/README.md) | the held-out tests | one case (slice 7) |
| Agent host: prompt, adapter, rehearsal, guard hook, judge | `agent-host/` | model credential | built (slice 1); host mode and sandbox mode (slice 4); judge (slice 7) |
| Dashboard (Angular), its Playwright test | `dashboard/`, `dashboard/e2e/` | the token, in `sessionStorage`, while a tab is open | built (slice 6) |
| E2E host (the real Api on a throwaway Postgres, for the Playwright test) | `tests/Nightshift.E2eHost/` | generated values only | built (slice 6) |
| Workbench image | `images/workbench/` | | built locally by `build.sh` (slice 4), not published |
| Compose stack, Docker socket proxy, service images | `deploy/`, `images/{dispatcher,gatekeeper,api}/` | | built (slices 4 and 5), run only with placeholder values |
| Platform config | `nightshift.yml` | credential references | parsed by `PlatformConfig` (slice 3; cron checked and webhook and dashboard credentials added in slice 5) |
| Repo contract (this repo's own) | `.nightshift.yml` | | written; parsed by `RepoContract` |

## Trust boundaries

The full reasoning is in [ADR 0003](adr/0003-trust-boundaries-and-separate-gatekeeper.md) and the
[review it came from](research/trust-boundaries-review.md). In short:

- **The issue text, the target repo's contents and the agent's output are all untrusted.** Each
  is checked by something that does not depend on it.
- **Three parties, three credentials.** The Dispatcher has the GitHub read token, the workbench
  has the model credential, and the Gatekeeper has the GitHub write token. No party holds two of
  them for its own use (the Dispatcher carries the model credential only to hand it to a workbench by
  name; see [Who holds what](#who-holds-what)).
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

## The queue and the Dispatcher (slice 3)

Built, and tested against a real Postgres in Docker. Slice 3 had no sandbox backend, so its
end-to-end tests drive the Dispatcher with a `FakeSandbox`; slice 4 added the Docker backend (see
[The Docker sandbox](#the-docker-sandbox-slice-4)), and `Dispatcher:Sandbox` now defaults to `docker`.

**Platform config.** `nightshift.yml` is parsed strictly by `Nightshift.Core.Config.PlatformConfig`:
unknown keys are refused, every problem is reported at once, sizes are `KiB`/`MiB`/`GiB` only and
durations look like `90s`, `20m`, `336h`. `credentials` is a flat `NAME: reference` map. A workbench
may list only names from that map, and never `NIGHTSHIFT_GITHUB_READ_TOKEN`,
`NIGHTSHIFT_GITHUB_WRITE_TOKEN` or `NIGHTSHIFT_GATE_KEY`. An image must be pinned by digest; a
`<placeholder>` loads but marks the workbench unusable, and a shift on it fails with that reason (the
`claude` workbench is a placeholder until the owner runs `images/workbench/build.sh` and pins the ref it prints).

**Credential references.** `env:NAME`, `file:/path` (one trailing newline trimmed, over 64 KiB
refused) and `user-secrets:KEY`. Errors name the reference, never a value, and an invalid reference
is not echoed, because it may be a pasted secret. `SecretScrubber` removes every resolved value of 8
characters or more from what is stored.

**The queue** ([ADR 0002](adr/0002-postgres-queue-with-skip-locked.md)). A claim is one statement
under a transaction-level advisory lock with `FOR UPDATE SKIP LOCKED`, so the global, per-repo and
per-account caps are exact, not approximate. `ConcurrencyTests` proves it: 8 claimers over 30
shifts in 6 repos and 3 accounts, checked at every claim, and a control test that removes the lock
shows the same check catches an overshoot. A shift is never held in a transaction: a 90-second lease
renewed every 20 seconds marks it alive, `attempt` fences a stale worker, and a reaper requeues an
expired shift with backoff (30 seconds doubling to 15 minutes) up to 3 attempts. One active shift
per `(repo, issue)` and one shift per label event are unique indexes. The account a shift spends is
its workbench's model credential name, so two workbenches on one subscription share its cap and its
pauses. A rate-limited shift pauses the account (at most 6 hours) and is requeued without using up
an attempt.

**One shift, in order.** Claim, then:

1. Check the workbench is known, usable and runs an agent.
2. Read the issue fresh with the read token, and run the readiness check: the repo is allow-listed,
   the issue is open, not a pull request, carries `nightshift:ready`, has a label event, and was not
   edited after that event. Otherwise the shift is `skipped` with the reason.
3. Refuse a `trust: sandbox` repo when only host mode is available.
4. Bare, shallow clone of the base branch (`--bare --depth 50 --single-branch`), with hooks and git
   config files off and the token given only through a credential helper reading an environment
   variable. The base SHA is recorded in the queue before anything runs, and the contract is parsed
   from that commit. Nothing from the repo is executed here.
5. Build `input.json` from the same issue read that passed readiness, and run the sandbox with only
   that workbench's credentials.
6. Pull the output back as a tar: `OutputArchiveReader` keeps only regular files named
   `result.json` (256 KiB), `shift.bundle` (50 MiB), `transcript.jsonl` (50 MiB, cut and flagged),
   `changes.patch` (10 MiB) and, written only by the eval judge, `judge.json` (1 MiB). A link, device,
   FIFO, path traversal or duplicate refuses the whole archive.
7. Parse `result.json` strictly. Its shift id and base SHA must equal the recorded ones, or the shift
   fails and the Gatekeeper is never called.
8. `changes`: mark `gating` and call the Gatekeeper; succeed with the PR URL or fail with its
   reasons. A 503, 5xx, 429 or network error is retried 3 times. `no_changes` succeeds; `failed`
   fails.

A heartbeat that finds the lease lost, or a cancel request, cancels the sandbox run; a cancel is
ignored once the shift is gating, so it cannot interrupt a publish. A shift whose lease expires while
gating is not rerun: the reaper asks the Gatekeeper `GET /v1/verdict/{shift_id}/{attempt}` and settles
it from the stored verdict. Transcripts are stored scrubbed under
`Dispatcher:DataDir/transcripts/` (default `%LOCALAPPDATA%/nightshift`), with an event recording the
path. Each attempt's `changes.patch` is stored scrubbed too, as
`Dispatcher:DataDir/patches/<shift>-attempt<n>.patch` with a `patch_stored` event, whatever the outcome,
so the work of a shift that failed or was refused can still be read and applied by hand. A patch over
the 10 MiB cap is not kept, and a `patch_too_large` event says so. Nothing deletes old transcripts or
patches yet. Every step appends an event to the shift's timeline.

**Queueing by hand.** `npx task db-up` starts Postgres on `127.0.0.1:5433` (pinned digest, password
from `.env`). `nightshift enqueue --repo owner/name --issue N [--workbench claude] [--base main]`
reads `NIGHTSHIFT_DB`, applies migrations and queues the issue. It exits 0 when queued, 3 for a
duplicate and 2 for a setup error.

## The dashboard (slice 6)

The dashboard is an Angular app (`dashboard/`) that the Api serves, plus a JSON API and a server-sent event
stream, all on the dashboard listener (`127.0.0.1:8080`). It shows the queue and what each shift did, and lets
the owner enqueue and cancel. It never reads GitHub and never talks to the Dispatcher: **the Api reads only
Postgres**, so every fact on a page was written to the database first.

### What is stored for it

Migration `0003_dashboard.sql` adds:

- `shift_artifacts` (one row per shift): the transcript, scrubbed with `SecretScrubber` and capped at 512 KiB
  (the tail is kept, cut on a line boundary, with the original size and a truncated flag kept), the agent's
  summary (8,000 characters), the changed files with `+`/`-` counts (at most 200), the Gatekeeper's verdict
  (`accepted` or `refused`), the reasons (scrubbed, at most 20) and the PR URL. The Dispatcher writes it
  after a shift: the transcript and summary when the output is pulled, the verdict after the gate decides.
  A later attempt replaces the row; an earlier attempt cannot overwrite a later one.
- `shift_changes`, an append-only log (shift id, kind, time) that triggers fill on a shift insert, on a
  change to a shift's state, cancel flag, reason or PR URL (a lease heartbeat is not a change), and on every
  `shift_events` row. Each trigger also runs `pg_notify('nightshift_changes', ...)` with **only the shift id,
  the kind and the log id, never any text**. The log exists because not every change writes an event row, and
  the stream needs one global, ordered number to replay from. The Api prunes it after a day.

The changed-file counts come from parsing `changes.patch` as text (hunk-header counts); git is never run on
it. They are for display only: the Gatekeeper's own check of the bundle is what decides.

**Agent text is untrusted.** It is stored as text, returned as JSON strings, and the page renders it as text
only (`{{ }}` binding into a `<pre>`); the source is grepped in `npm run lint` and fails on `innerHTML`,
`bypassSecurityTrust*`, `DomSanitizer` and similar (see [the source rules](#the-source-rules)). Control
characters and lone surrogates are stripped before storing.

### REST

All under `/api/v1/`, behind the guard, JSON only, camel-case. Error bodies are fixed text, `{"error": ...}`,
and never echo input.

| Route | Answer |
|---|---|
| `GET shifts?state=&repo=&before=&limit=` | A page of shifts, newest first, with `next` (a cursor, a shift id) when there are more. Keyset paging on `(queued_at, id)`, `limit` 1 to 100 (more is **400**, default 50), `state` is a state name or `active`, an unknown value is 400, an unknown `before` is 400 |
| `GET shifts/{id}` | The shift, its events (the timeline), and its artifacts (summary, files, verdict, reasons, PR URL). 404 for an unknown or malformed id |
| `GET shifts/{id}/transcript?from=&limit=` | JSON lines of the stored transcript, whole lines only, a page at a time (`from` is a line number); a line over 16 KiB is cut with a marker |
| `POST shifts` `{repo, issue}` | Enqueues through `IntakeService` with source `dashboard`. 201 queued, 200 already queued, 403 repo not on the allow-list, 422 unknown workbench, 400 malformed (the body is strict: unknown members and `"3"` for a number are refused) |
| `POST shifts/{id}/cancel` | 200 cancelled (it was queued), 202 cancel requested (it is running; the Dispatcher stops it), 409 already finished, 404 unknown |
| `GET workbenches` | Workbench **names** and their agent, auth kind and limits. No credential names, values or references |
| `GET health` | Always 200 with `status` `ok` or `degraded`: database reachable, migrations applied, queued and active counts, paused accounts, and the Dispatcher's heartbeat age |

The Dispatcher has no heartbeat table, so the heartbeat age is derived from the newest lease on an active
shift (a lease is renewed every 20 seconds for 90) and is null when nothing is running.

### SSE: `GET /api/v1/stream`

```mermaid
flowchart LR
  pg[("Postgres<br/>triggers: shift_changes + pg_notify")]
  feed["ChangeFeed<br/>one LISTEN connection"]
  c1["client 1<br/>bounded buffer"]
  c2["client 2<br/>bounded buffer"]
  pg -- "id, shift, kind" --> feed --> c1 & c2
```

- One shared, non-pooled connection runs `LISTEN` and fans notifications out to subscribers. If it drops it
  reconnects with a pause, and publishes a `resync` event so clients refetch.
- Each client has a bounded buffer (64). If it is full the client is dropped rather than slowing the others;
  a write that takes more than 10 seconds also drops it. At most 8 clients; the ninth gets **503** with
  `Retry-After`.
- A comment line (`: keepalive`) is sent every 15 seconds so proxies and the client's watchdog see life.
- Each message is `id: <log id>`, `event: change`, `data: {"shift":"...","kind":"..."}`. On reconnect the
  browser sends `Last-Event-ID` and the Api replays from the log (up to 200); beyond that, or if the log
  was pruned, it sends `resync`.
- The token is **bearer only**: a query-string token is ignored (401), and there is no cookie. A browser's
  `EventSource` cannot set headers, so the Angular client uses `fetch` and reads the response as a stream
  (`SseParser` handles chunk boundaries, comments and multi-line data).
- A message carries no text. The page refetches the shift it names.

### Serving the pages

`Api:DashboardDir` (set to `/app/dashboard` in the image) is the built Angular output. On the **dashboard
listener only** (the webhook listener never serves it):

- Files and the SPA fallback (`index.html` for a path with no extension) are served **without the token** but
  **with the Host check**, because a page has to load before it can ask for a token. They hold no data, only
  the app's code. GET and HEAD only.
- Every `/api/` route keeps the token. The guard decides by path (`/api` prefix, case-insensitive).
- Start-up fails if the directory has no `index.html`; with no directory set, no pages are served.

### Token handling and its trade-off

The page asks for the token on a sign-in screen, keeps it in **`sessionStorage`**, adds it from an HTTP
interceptor as `Authorization: Bearer`, and on a 401 clears it and returns to sign-in. Not `localStorage`
(it would outlive the tab), and no cookie (a cookie would be sent by the browser to any request to the
origin, which is what the bearer-only rule avoids).

The trade-off: `sessionStorage` is readable by any script that runs in the page, so an XSS bug would leak the
token. It is the weakest part of this design. It is accepted because the page has no way to run attacker
text as markup (text-only rendering, enforced by lint), the CSP below forbids inline script and every
origin but its own, and the token is one shared secret on a loopback-only listener. It dies with the tab.

### CSP

Pages get `default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self';
font-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'`. API responses keep the strict
`default-src 'none'` one. The Angular build therefore has no inline script or style: `inlineCritical` is off,
there are no component styles (Angular would inject `<style>` elements), all styling is in
`src/styles.scss`, and `index.html` has no `<base>` element (`base-uri 'none'` forbids it; the router is given
`APP_BASE_HREF` instead). The Playwright test listens for `securitypolicyviolation` and fails on any.

### The source rules

`dashboard/scripts/check-source.mjs` (run by `npm run lint`, `npx task lint` and CI) fails on `innerHTML`,
`outerHTML`, `insertAdjacentHTML`, `bypassSecurityTrust*`, `DomSanitizer`, `document.write`, `eval`,
`new Function`, component `styles`/`styleUrl`, `style` attributes, `<style>`, `localStorage`,
`document.cookie` and `EventSource` in app code. The PR link is rendered only if it is `https://github.com/...`
with no port or credentials.

### Running it

In the stack the pages are at `http://127.0.0.1:8080/` and the token is `NIGHTSHIFT_DASHBOARD_TOKEN` from
`.env`. For development, `ng serve` proxies `/api` to the Api on `127.0.0.1:8080` (`proxy.conf.json`, with
`changeOrigin` so the Host check sees the Api's own host). The browser test is `npx task test-e2e`:
`tests/Nightshift.E2eHost` starts Postgres in a container and the real Api serving the built pages with
generated secrets, and Playwright (Chromium) signs in, enqueues a shift, changes its state through the queue
and sees the row update with no reload, opens the detail, checks that HTML in a transcript shows as text, and
fails on any CSP violation or console error.

## Intake (slice 5)

Built and tested with fakes and a real Postgres in Docker; nothing here has seen real GitHub. Three ways
in (the webhook, the poller, `nightshift enqueue`) end in one queue row through one service.

### The allow-list and the intake service

`poller.repos` in `nightshift.yml` is the list of repos Nightshift accepts work for, from **every** intake
path. The key keeps its old name so existing files and tests do not churn; it is no longer only the poller's
list (the file's comments say so). An issue of a repo that is not listed is refused at intake and the
refusal is logged; nothing is queued, so a stranger cannot fill the queue. The Dispatcher checks the list
again at claim time. The parser stays strict (unknown keys, a repo listed twice, a workbench that is not
defined and a bad `trust` are refused with every problem listed), and `poller.cron` is now parsed with
Cronos when the file loads, so a bad schedule stops the start instead of the first tick.

`IntakeService` (`Nightshift.Queue/Intake/`) is the one code path for "may this repo and issue be queued,
and with which workbench and base". It refuses a malformed repo or issue number, a repo that is not listed
and an unknown workbench; otherwise it enqueues with the repo's `base` and `workbench` from the config (the
CLI may override both) and hands back the repo's `trust`. A duplicate from the queue's unique index comes
back as `already queued`, not as an error. **Host mode is not decided here:** a workbench profile does not
say whether the agent runs on the host (only the Dispatcher's sandbox backend knows), so intake queues a
`trust: sandbox` repo and the Dispatcher refuses to run it when it can only run in host mode (ADR 0005,
unchanged from slice 3). Host mode stays reachable only through `trust: owner`.

### The webhook listener

`POST /webhook/github` on its own port, **8081** by default. Checks run cheapest first and nothing is
parsed before the signature is verified:

1. The path and method must be exactly `POST /webhook/github`; everything else on that port is 404.
2. `Content-Type` must be `application/json` (a charset parameter is fine), or 415.
3. A body over 1 MiB (declared or read) is 413. At most 1 MiB + 1 byte is read.
4. `X-Hub-Signature-256` must be `sha256=` and 64 hex characters, and equal the HMAC-SHA256 of the **raw
   body bytes** with the webhook secret, compared with `CryptographicOperations.FixedTimeEquals`. A missing,
   malformed or wrong signature is 401, and so is a body whose JSON was re-serialised after signing.
5. `X-GitHub-Delivery` (a GUID) and `X-GitHub-Event` must be well formed, or 400. The delivery id is
   inserted into `webhook_deliveries` (primary key, with `received_at`); a repeat is **200 `duplicate`**
   and is not processed. Ids older than 7 days are pruned at start and hourly. If anything fails after
   the insert (the database, say) the id is deleted and the answer is 503, so GitHub's redelivery is
   processed.
6. `ping` is 200 `pong`. `issues` is parsed (depth limit 32, malformed JSON is 400). Only `action:
   labeled` with `label.name` equal to `nightshift:ready` goes on; other actions and other labels are
   202 `ignored`, and so is any other event. A payload of the wrong shape is 202 `refused`.
7. An `issue.pull_request` is 202 `refused`. The repo (`repository.full_name`, which must look like
   `owner/name`) goes to the intake service: not listed is 202 `refused` with the reason
   `repo_not_allowed`; queued is 202 `queued`; an issue that already has an active shift is 200
   `already_queued`.

**What is taken from the payload:** the repo's full name, the issue number and whether it is a pull
request. The row stores the repo, the issue, the source `webhook` and the label event id
`webhook:<delivery id>` (the payload has no label event time or id). The title, the body, the sender and
every other field are never read, stored, logged or echoed: the Dispatcher re-reads the issue at claim
time. A response is a status word and a fixed reason code, such as `{"status":"ignored","reason":
"not_the_ready_label"}`; it never contains payload text or the signature.

**The secret** is the credential `NIGHTSHIFT_WEBHOOK_SECRET` in `nightshift.yml`, resolved through
`ICredentialResolver` from the Api's configuration (environment, user secrets or a file). Outside
Development the Api refuses to start without it, or with one shorter than 16 characters (and says so
without printing the value). In Development an absent secret makes the webhook answer 503. It is a
reserved credential name, so a workbench can never be given it.

### One label event, three paths

The webhook's label event id is a placeholder, because GitHub's own id for the event is not in the
payload, while the poller reads the real one (`LABELED_EVENT` node id) from the timeline. So that one
approval cannot run twice just because two paths saw it, the Dispatcher writes the id its fresh read found
onto the shift when readiness passes (`ShiftQueue.RecordLabelEventAsync`), and the existing
`(repo, issue, label_event_id)` unique index decides: a shift whose approval another shift already
holds is skipped with "this label event was already handled", and the poller (which queues with the real id)
cannot queue a finished approval again. Remove and re-apply the label to run an issue again. Worth knowing:
a webhook shift and a poller shift for the same approval can both be queued, if the first has finished
before the second is queued and its row did not yet carry the real id; the second is then skipped at
claim time, at the cost of one extra skipped row.

### The poller

`IssuePoller` is a `BackgroundService` in the **Dispatcher**, which holds the read token (the Api must
not). On `poller.cron` (five fields, UTC) it lists the open issues labelled `nightshift:ready` in every
listed repo through `IReadyIssueLister`, implemented by `GitHubIssueReader` with a GraphQL query (the
Dispatcher already talks GraphQL over `HttpClient` and has no Octokit; a list method was added there
instead of a second client), at most 4 pages of 50 per repo per tick. It asks only for issue numbers and
label events, never titles or bodies, skips pull requests, and queues each issue with
the real label event id as `source: poller`. An issue whose label event is not among the last 20 is
skipped and logged (the Dispatcher would skip it too). It is off while `poller.repos` is empty. Each tick
starts 0 to 30 seconds (`Dispatcher:Poller:MaxJitter`) after the cron instant; one loop runs the ticks,
so they never overlap, and a tick that overruns an instant just waits for the next one after it ends;
a tick in which any repo could not be listed (or an issue could not be queued) adds a backoff of 30
seconds, doubling per consecutive failed tick up to 15 minutes. Tests use a fake lister and a fake
clock (`FakeTimeProvider`).

### Two listeners, one process

The Api has two Kestrel endpoints, `127.0.0.1:8081` (webhook) and `127.0.0.1:8080` (dashboard), and
routes by the connection's **local port**, not by anything in the request (`MapWhen` on
`Connection.LocalPort`). The webhook branch has one handler and the dashboard branch its own pipeline,
so a route that is not mapped in a branch does not exist there: the webhook route is a 404 on the
dashboard port even with a valid signature and a forged `Host: 127.0.0.1:8081`, and `/api/v1/whoami` and
`/livez` are 404 on the webhook port. A connection to any other port gets 404. Both are tested on
TestServer (the port is injected by a test-only startup filter) and on real Kestrel sockets. `Api:BindAddress`
is loopback by default; the container sets `0.0.0.0` inside its own namespace and compose publishes each
port on the host's `127.0.0.1` only. Tunnel only the webhook port.

### The dashboard listener's guard

Slice 5 built the guard and one endpoint, `GET /api/v1/whoami`, which answers `{"ok":true}`; slice 6 added
the REST API, the stream and the pages ([The dashboard](#the-dashboard-slice-6)). Every request to the dashboard port passes, in order:

1. `GET`/`HEAD /livez` answers 200 to anyone (compose's healthcheck sends no `Host` and no token). This
   exists on the dashboard port only.
2. The `Host` header must be on the allow-list, by default `127.0.0.1:<port>` and `localhost:<port>`
   (`Api:DashboardAllowedHosts` replaces the list), or the answer is **421**. This stops DNS rebinding:
   a page that rebinds its own name to 127.0.0.1 sends that name as `Host`.
3. `Authorization: Bearer <token>`, equal to `NIGHTSHIFT_DASHBOARD_TOKEN` (hashed, then compared in constant
   time), or **401** with `WWW-Authenticate: Bearer`. There are no cookies and a token in a query string
   is ignored. Required outside Development (the Api will not start without it); in Development an
   absent token means no token is asked for, with a warning logged, and the `Host` check still applies.
4. `POST`, `PUT`, `PATCH` and `DELETE` need `Content-Type: application/json`, or **415**, so an HTML form
   cannot forge one.

There is no CORS middleware at all: a preflight gets no `Access-Control-Allow-*` header (it is refused
by the token check, or by routing, depending on whether it carries a token). Every response, on both
listeners, carries `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`,
`Cache-Control: no-store`, `X-Frame-Options: DENY`, `Cross-Origin-Resource-Policy: same-origin` and the
CSP `default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'`. Slice 6 loosens
the CSP for its own pages only, to the dashboard's own origin (see [CSP](#csp)).

### `nightshift enqueue`

Uses the same intake service. A repo that is not in `poller.repos` is refused (exit code 4, before a
database connection is opened); the workbench and base default to the repo's entry. The old behaviour of
queueing it with a note is gone, because it let anyone with CLI access fill the queue with shifts that
would only be skipped.

### Starting without the stack

The Api needs a database (`NIGHTSHIFT_DB` or `ConnectionStrings:Queue`), applies the queue migrations
itself at start (the migrator takes a Postgres advisory lock now, so the Api and the Dispatcher starting
together is safe), and reads `nightshift.yml` from `Api:ConfigPath`. `dotnet run --project src/Nightshift.Api`
with `ASPNETCORE_ENVIRONMENT=Development` runs it without the two secrets, which turns the matching
features off.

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

**A repo with no pre-push hook.** Such a push would pass with nothing having looked at the work, so the
rehearsal then runs the contract's `commands.check` (`bash -c`, in the checkout, with the same stripped
environment and time limit). A failure is a failed rehearsal like any other. The hook is looked for where
git looks, so `core.hooksPath` counts, and husky 9's own stub in `.husky/_` does not count unless
`.husky/pre-push` exists. When there is a pre-push hook it alone decides, and `check` is not run.

**A hook git cannot run.** Git skips a `pre-push` hook that is not executable (no exec bit, or a
`noexec` mount) and still exits 0, so a push could pass while no check ever looked at the work. The
rehearsal therefore pushes with `-c advice.ignoredHook=true`, which makes git print "hook was ignored
because it's not set as executable", and `hookWasIgnored` in `agent-host/src/rehearsal.ts` looks for
that text in the output. If it is there the attempt **fails closed**: it is a failed rehearsal like any
other, goes back to the agent as feedback and counts towards the three. The flag is on the command
line, so the agent cannot turn the hint off. This was found in slice 1b on a `noexec` workspace
([research](research/workbench-spike.md)) and is why the workbench's `/workspace` is mounted `exec`
([the floor](#the-docker-sandbox-slice-4)).

## The Gatekeeper's checks

Built in slice 2 (`src/Nightshift.Gatekeeper/`). The Gatekeeper takes the bundle bytes plus
metadata from the database, and trusts nothing the workbench says about repo, base, head, refs,
commit count, status, summary, the contract or the gitleaks config. `BundleVerifier` is a plain
class (no HTTP) that clones the base itself and fetches the bundle with object checks on. It
collects every reason it finds, and refuses unless all of these hold:

1. **The ids are well formed:** repo `owner/name`, shift id `[a-z0-9-]{1,64}`, a 40-character
   lowercase base SHA and a plain branch name, each matched with `\z`-anchored patterns (in .NET
   `$` also matches before a trailing newline).
2. **The repo is on the Gatekeeper's own allow-list** (`Gatekeeper:AllowedRepos`), whatever the
   request says.
3. **The base is real:** a fresh bare clone of the remote base branch (no checkout, no
   submodules) contains the base SHA and the SHA is on that branch.
4. **The bundle holds exactly one ref,** `refs/heads/nightshift/<shift-id>`: no tags, notes or
   other refs. `git bundle verify` passes and the fetch into `refs/nightshift-incoming/*` passes
   `transfer.fsckObjects` and `fetch.fsckObjects`.
5. **The head descends from the base** and has between 1 and `max_commits` commits.
6. **`result.json` parses and agrees with the Dispatcher on the base SHA.** Nothing else from it
   is trusted; only its summary text is used, sanitised. An unparseable file is refused.
7. **The contract is read from the base SHA** with `RepoContract`. A missing or invalid
   `.nightshift.yml` (including a malformed `protected` section) refuses every push.
8. **No protected path is touched,** in the net diff (`git diff-tree -M`, both sides of a
   rename) and in every commit against each of its parents, so a change that a later commit
   reverts is still caught. Gitlinks (submodules) are refused anywhere. A symlink whose target
   resolves into a protected path, or into a folder holding one, is refused. A mode change or a
   deletion of a protected path is a touch like any other. `ProtectedPaths` is pure and holds the
   default list; see [CONTRIBUTING](../CONTRIBUTING.md#nightshiftyml-the-repo-contract) for the
   contract's `add` and `allow`.
9. **`gitleaks` finds no secrets** in the patches `base..head` or in the commit messages, using
   the Gatekeeper's own pinned `gitleaks.toml` (never a config from the repo or the head). If
   gitleaks cannot run, the answer is a refusal: "not publishing unscanned changes".

Matching ignores case (full Unicode folding, so the Kelvin sign and the long s fold too),
invisible format characters, `./`, `//`, backslashes, full-width letters and the trailing dots or
spaces Windows drops.

Then `Publisher` checks the remote branch. If `nightshift/<shift-id>` does not exist, it pushes
`refs/nightshift-incoming/<id>:refs/heads/nightshift/<id>` with no force. If it exists at the same
commit it is reused (a retry); at another commit the request is refused. It asks GitHub for a draft
PR through `IPullRequests` (Octokit: `Draft = true`, `MaintainerCanModify = false`), reusing an open
PR for the same head. The title is `Nightshift: resolve #<n>` and never contains agent text. The
body has `Resolves #<n>`, the agent summary in a labelled fence (sanitised: invisible characters
removed, `@mentions` broken with a zero-width space, closing keywords for other issues removed,
code fences defused, capped at 4000 characters), the commit list with sanitised subjects, and a
final `Nightshift-Shift: <id>` line. There is no merge, close, force or branch-delete code; a test
scans the source for those words.

Git runs through one wrapper (`SafeGit`): no system or user config, no prompts, `core.hooksPath` set
to an empty folder, `protocol.allow=never` with only the remote's own scheme (`file` or `https`) let
back in, and the write token only through a credential helper that reads an environment variable.
The token is never in an argument or a URL, and it is scrubbed from any git output.

**The service** (`Program.cs`) has `POST /v1/publish` and `GET /livez`, on `127.0.0.1:7171` by
default. The request is `multipart/form-data` with a `metadata` JSON part (`shift_id`, `repo`,
`base_ref`, `base_sha`, `issue_number`, `attempt`) and two files, `bundle` (cap 50 MiB) and `result`
(cap 256 KiB). It needs `Authorization: Bearer <NIGHTSHIFT_GATE_KEY>`, compared in constant time;
a missing or wrong key is a bare 401, and the service will not start without the key. It answers
`{"verdict": "accepted" | "refused", "reasons": [...], "head_sha": ..., "pr_url": ...}`. A refusal is
a 200: it is the Gatekeeper's answer, not an error. A 413 means a part was too large, and a 503
means something outside the bundle failed (the remote could not be cloned, say), nothing was stored
and the caller may retry. The outcome is stored per `(shift_id, attempt)`, so a retried request
gets the same answer; the store is a file per verdict (below).

**How the Dispatcher will call it (slice 3).** After the container stops, the Dispatcher extracts
`shift.bundle` and `result.json` (regular files, size caps), and sends one `POST /v1/publish` over
the `gate` network with the key and the metadata from its database, never from `result.json`. On
`accepted` it records the PR URL; on `refused` it records the reasons and does not retry the same
attempt; on 503 it retries with the same attempt. The Dispatcher needs no GitHub write access.

### The verdict store

`IVerdictStore` keeps the outcome per `(shift, attempt)` so a retried request, or the Dispatcher's
reaper asking `GET /v1/verdict/{shift}/{attempt}`, gets the answer already given.

- `FileVerdictStore` keeps one JSON file per key, `{shift-id}_{attempt}.json`, under
  `<Gatekeeper:DataDir>/verdicts`. In the stack that is the `gatekeeper-data` volume.
- The file name is built only from a shift id that matches `^[a-z0-9-]{1,64}\z` and an attempt of at
  least 1; anything else throws before a path exists. An id has no dot, underscore or separator, so the
  name is unambiguous, cannot escape the directory, and is never a Windows device name. The resolved
  path is also checked to be directly inside the store directory.
- A write goes to a temporary file in the same directory, is flushed to disk, and is moved into place
  with `File.Move(overwrite: false)`. A reader sees all of a verdict or none, and two writers cannot
  both win. **The first write wins**: a later save for the same key leaves the stored verdict alone.
- A file that is empty, is not JSON, or is not a verdict (an unknown verdict value, missing reasons)
  throws `VerdictStoreCorruptException`. It is never read as "none", because "none" would let the shift
  be verified and published a second time. A save does not replace a corrupt file either; an operator
  deals with it.
- `GatekeeperService` does not touch the store for a request whose shift id or attempt cannot be a key.
  The verifier refuses such a request as before (it is not a shift), and nothing is saved.
- The registration uses `FileVerdictStore` when `Gatekeeper:DataDir` is set and `InMemoryVerdictStore`
  when it is not (tests, a Development run). The start-up check warns when it is not set.

### Start-up checks

`GatekeeperStartupCheck` runs before the service accepts requests. Outside Development a failed check
stops it with every problem listed; in Development each is a warning.

- `gitleaks` must run and be at least `Gatekeeper:MinGitleaksVersion` (`8.30.1`).
- The pinned `gitleaks.toml` must exist.
- The write token must be set. (The options validation also refuses this outside Development.)
- The verdict store must be readable (a read of a key that cannot exist).
- It logs the allow-listed repos by name (count and list) and logs no token or key. An empty allow-list
  is logged as "every publish will be refused".

`NIGHTSHIFT_ALLOWED_REPOS` (comma, space or semicolon separated `owner/name`) adds to
`Gatekeeper:AllowedRepos`, because compose cannot set an indexed array conveniently. The compose file
requires it.

**Not built yet:** any run against real GitHub.

## The Docker sandbox (slice 4)

Built and tested against Docker Desktop (Linux containers). [ADR 0005](adr/0005-host-mode-and-sandbox-mode.md)
decides the mode; this is how the backend works. Nothing here has run a real model or touched GitHub:
the end-to-end test runs the real workbench image with a fake agent.

**Pieces.**

- `HardeningPolicy` (`Nightshift.Sandbox/Docker`) judges the *final* create request and returns every
  violation, not the first. It runs on every container, volume and network create, and once per
  workbench at start (`HardeningProbe`), so a profile that breaks the floor stops the Dispatcher
  before its first shift.
- `WorkbenchContainer` builds the requests. It decides nothing about what is allowed.
- `DockerSandbox : ISandbox` runs one shift. It uses the maintained fork `Docker.DotNet.Enhanced`
  4.6.0 (the original `Docker.DotNet` has had no release since 2023), and reaches Docker through
  `DOCKER_HOST` (default: the named pipe on Windows, `/var/run/docker.sock` elsewhere; the compose
  stack uses `tcp://docker-proxy:2375`).
- `DockerReaper` removes `nightshift.managed=true` containers and volumes older than twice the longest
  workbench timeout plus an hour. The Dispatcher runs it once at start and every 5 minutes.
- The Dispatcher config key `Dispatcher:Sandbox` is `docker` (the default) or `fake`. `fake` is accepted
  only in the `Testing` environment; anywhere else it stops the start. If Docker does not answer at
  start, the Dispatcher prints `cannot start: ...` with the endpoint and exits with code 2.

**One shift.** The container is named `nightshift-<shift>-a<attempt>`. A second call for the same
name joins the run already in progress (a keyed map of lazy runs, not a global lock); a leftover
container with the right labels is adopted, a leftover one in a dead state is removed and recreated.
The steps:

1. Ensure the network `nightshift-wb-<workbench>` (`Internal` is the profile's `internal`; a profile
   with `network: none`, the eval judge, joins no network and none is made) and two
   labelled volumes, `nightshift-in-<shift>-a<attempt>` and `nightshift-out-...`.
2. Upload `input.json` and the Dispatcher's bare clone into the input volume, as a tar through
   Docker's archive API. Nothing is ever bind-mounted. Only regular files and directories go in; a
   link or device is skipped, and the clone's top-level `hooks/` is left out. Everything is owned by
   20001:20001 and is not group- or world-writable.
3. Create and start the workbench, with the input volume read-only at `/etc/nightshift` and the output
   volume at `/out`. The environment is `NIGHTSHIFT_MODE=sandbox`, `NIGHTSHIFT_INPUT`,
   `NIGHTSHIFT_OUTPUT`, `NIGHTSHIFT_WORKDIR`, `HOME`, `NIGHTSHIFT_TIME_LIMIT_MS` (the profile
   timeout, so the agent host can save its work before step 4's kill), `NIGHTSHIFT_MODEL` when the
   profile names a `model`, and that workbench's resolved
   credentials, nothing else. The Dispatcher's own environment (the read token, the gate key) is never passed on.
4. Wait up to the profile timeout (then kill: `TimedOut`), or until cancelled; read the exit code and
   whether it was OOM-killed.
5. Read `/out` back through the archive API into `OutputArchiveReader` (which refuses an archive that
   holds a link or other odd entry) and a capped tail of the logs.
6. Remove the container and both volumes on every exit path, with their own token and a timeout, so a
   cancelled shift still cleans up.

**Why a loader container.** Docker refuses an archive upload into a read-only mount, and the input
mount must be read-only while the agent runs. So a never-started *loader* container (no network,
nothing run in it) mounts both volumes writable, receives the uploads and is removed before the real
container is created. The upload also hands the `/out` mount point to uid 20001: an image that has no
`/out` (busybox) would otherwise give the agent a root-owned directory it cannot write to.

**The floor.** What `HardeningPolicy` requires of every workbench container:

- image pinned by `@sha256:`; numeric non-root `uid:gid` (20001:20001)
- `CapDrop: ALL`, no `CapAdd`, not privileged; `no-new-privileges` as the only security option (an
  optional `runsc` runtime is the one allowed runtime)
- read-only root filesystem
- tmpfs at exactly `/tmp` (`noexec,nosuid,nodev`, sized) and `/workspace`
  (`exec,nosuid,nodev`, sized, owned by the user)
- volumes only: `nightshift-` named volumes at `/etc/nightshift` (read-only) and `/out`; no binds,
  `VolumesFrom`, volume driver options or subpaths
- no devices, sysctls, extra groups, published ports, stdin or tty; no host, shared or container
  pid/ipc/uts/userns/cgroup namespaces
- memory set, swap equal to memory, CPU and pids limits set
- no auto-remove and no restart policy; log driver `json-file` or `local`
- exactly one network, `nightshift-wb-<workbench>`; no DNS or extra-hosts overrides
- labels `nightshift.managed=true`, `nightshift.shift`, `nightshift.workbench`
- no environment value that mentions `docker.sock` or `DOCKER_HOST`

**`/workspace` is `exec`, and why.** git runs a repo's hooks from the checkout, and the rehearsal's
pre-push hook is how the platform runs the repo's own checks. On a `noexec` workspace git silently
skips the hook (the rehearsal fails closed on that, slice 1b), and the repo's setup command and test
runners could not run either. The cost: an agent can write a program into `/workspace` and run it. It
can do that as the same uid, with no capabilities and the same limits, so it gains little, but it is a
real weakening, kept on purpose and listed below. `/tmp` stays `noexec`.

**Docker socket proxy.** The compose stack puts a filtering proxy between the Dispatcher and the
daemon; the Dispatcher never gets the raw socket. The backend needs only these calls, so the proxy
can allow nothing else: containers create, start, kill, wait, inspect, logs, list, delete, and
archive GET and PUT; volumes create, list, inspect, delete; networks create and inspect; `_ping`.
It deliberately avoids `/info`, never pulls (an image that is not on the host is an error that says
so) and never calls exec or attach.

### Exposure results

The exposure test ([docs/research/exposure.md](research/exposure.md)) runs, for each workbench in the real
`nightshift.yml`, a probe image with every other setting kept (limits, network, credentials,
hardening), with fake secrets planted in the Dispatcher's environment and a decoy server on a separate
Docker network. It lists the environment of every process, credential-looking files, mounts, the
default route and whether the decoy, the Docker socket paths and `host.docker.internal:2375` can be
reached. Results on Docker Desktop 29.8.2:

- Not found, on any workbench: a Dispatcher secret (read token, write token, gate key) in the
  environment or anywhere in the output; a Docker socket; a `DOCKER_HOST`; a credential file; a mount
  other than the expected ones; a writable root; a writable input mount; the decoy network;
  `host.docker.internal:2375`; an executable `/tmp`.
- Known gaps, each with a reason in `KnownGaps` (a new finding fails the test, and so does a gap that
  has gone):
  - `claude`: the model credential is in the agent's environment. The CLI reads it from there.
  - `claude`: a default route exists, because `internal: false`. The agent needs the model API and
    package registries, so a compromised agent can send the credential out (ADR 0003). The smoke
    workbench (`internal: true`) has no route, and neither has `eval` (`network: none`, which has no
    network at all).
  - all: `/workspace` is `exec` (above).
  - all: `/out` is `exec`. A named volume cannot take `noexec`; it holds only result files, and
    `/workspace` already runs programs, so this adds nothing.

## The deploy stack (slice 4)

`docker compose -f deploy/compose.yaml --env-file .env up -d --wait` (`npx task stack-up`) runs five
services under the project name `nightshift`:

| Service | Image | Job |
|---|---|---|
| `postgres` | `postgres:17`, pinned by digest | The queue. Data on the `pgdata` volume. Healthcheck `pg_isready`. Not published |
| `docker-proxy` | `wollomatic/socket-proxy:1`, pinned by digest | The only service with `/var/run/docker.sock`. Lets the Dispatcher make an allow-listed set of Docker API calls and nothing else |
| `dispatcher` | built from `images/dispatcher/` | Claims shifts, clones, runs the workbench through the proxy, hands the result to the Gatekeeper. Has git, no Docker CLI |
| `gatekeeper` | built from `images/gatekeeper/` | Verifies the bundle and opens the draft PR. Has git and gitleaks. Listens on `0.0.0.0:7171` inside its container and publishes no port |
| `api` | built from `images/api/` | The webhook listener (8081) and the dashboard listener (8080), see [Intake](#intake-slice-5). Both published on `127.0.0.1` only. Gets the database, the webhook secret, the dashboard token and `nightshift.yml` read-only |

Every service we build runs with a read-only root, `cap_drop: [ALL]`, `no-new-privileges`, a
memory-backed `/tmp`, memory and pids limits and a numeric non-root user (the Dispatcher's clones and
the Gatekeeper's scratch space are on their data volumes, not in memory). Postgres runs as uid 999
with the same floor (its data volume is created owned by that user, so it does not need to start as
root). The proxy runs as uid 0, because the socket is root-owned (mode 660) on Docker Desktop, but
with no capabilities, so root has no extra power over anything but the socket file it owns.

### Networks

```mermaid
flowchart LR
  gh[(GitHub)]
  sock[/"/var/run/docker.sock"/]

  subgraph queue["queue (internal)"]
    pg[("postgres")]
  end
  subgraph edge["edge"]
    api["api<br/>127.0.0.1:8080 and :8081"]
  end
  subgraph dockernet["docker (internal)"]
    proxy["docker-proxy<br/>(the only socket holder)"]
  end
  subgraph gatenet["gate (internal)"]
    gk["gatekeeper<br/>:7171, no published port"]
  end

  disp["dispatcher"]
  disp --- pg
  api --- pg
  disp -- "tcp 2375, allow-listed calls" --> proxy
  proxy -- "read-only mount" --> sock
  disp -- "key-authenticated" --> gk
  disp -- "egress network: clone, read issues" --> gh
  gk -- "gatekeeper-egress network: push, open draft PR" --> gh
```

- `queue` carries Postgres, the Dispatcher and the Api, and is `internal: true`: no route out of it.
  Docker still publishes a port of a service that is also on a non-internal network, so the Api is
  on a second network, `edge`, which carries nothing but the Api's two published ports on
  `127.0.0.1`. Checked with `docker compose up` and placeholder values: `queue` showed
  `Internal=true`, both ports answered on loopback, and the Api reached Postgres. Postgres therefore
  has no route out, and the Api's only route out is `edge`'s NAT (it makes no outbound calls).
- `docker` and `gate` are `internal: true`: no route out of either.
- `egress` (Dispatcher only) and `gatekeeper-egress` (Gatekeeper only) are separate networks, so the
  two cannot reach each other over their way out. The Gatekeeper is on neither `queue` nor `docker`.

### Who holds what

| | Docker socket | GitHub read token | GitHub write token | Gate key | Model credential | Database password |
|---|---|---|---|---|---|---|
| `docker-proxy` | **yes** (read-only mount) | no | no | no | no | no |
| `dispatcher` | no (reaches the proxy) | **yes** | no | yes | **yes**, handed to a workbench by name | yes |
| `gatekeeper` | no | no | **yes** | yes | no | no |
| `postgres` | no | no | no | no | no | yes |
| `api` | no | no | no | no | no | yes (webhook secret and dashboard token too) |

Secrets enter only through the environment of `docker compose` (the gitignored `.env`, or the shell).
The compose file holds `${NAME}` references and `:?` markers that stop a render when a required value is
missing; it holds no value. The model credential is optional in the compose file, because a stack with only a `smoke` workbench needs none.

### The Docker proxy policy

`wollomatic/socket-proxy` matches each request's method and path against a regex per method; anything
unmatched gets 403. The policy is in `deploy/compose.yaml`, and the test
`ComposeTopologyTests.TheDockerProxyAllowsTheDispatchersCallsAndRefusesTheRest` checks it against a
list of allowed and refused calls.

- Allowed: version handshake (`/_ping`, `/version`); containers: list, create, start, stop, kill,
  restart, wait, inspect, logs, remove, and the archive calls (GET and HEAD to read the output, PUT to
  copy the input in); images: inspect one image by name (no list, no pull); networks and volumes:
  create, inspect, list, remove, and connect and disconnect for networks.
- Refused by omission: exec and attach, commit, build, image pull, push, load, tag, prune of
  anything, swarm, nodes, secrets, configs, services, tasks, plugins, system (`/info`, `df`), events,
  container top, stats and export.
- Bind mounts are refused (`-allowbindmountfrom` set to a directory that does not exist). Without the
  flag the proxy let a `Binds: ["/:/host"]` create through; with it, 403. This matters because the
  workbench gets no binds (ADR 0003).
- Only the Dispatcher may connect (`-allowfrom=dispatcher`, resolved by the proxy).
- **What the proxy does not do:** it does not read the body of `POST /containers/create`, apart from
  bind mounts. A `Privileged: true`, host network or `CapAdd` in a create request passes the proxy.
  The Dispatcher's `HardeningPolicy` (slice 4A) is what stops that, so the policy and the proxy are
  both needed. The read-only socket mount is hygiene, not a control: the Docker API still works over
  it.
- Pulling is refused, so the workbench image must already be in the local image store (built or
  pulled by a person), which fits "pinned by digest".

### The images

- All three are multi-stage: an SDK stage runs `dotnet publish -c Release`, and the runtime stage is
  `aspnet` (Gatekeeper, Api) or `runtime` (Dispatcher) with only the published output. Base images
  are pinned by digest through `ARG`s. There is no `# syntax=` line, so the build pulls no unpinned
  frontend image.
- The runtime images run as `1654:1654` (the `app` user the .NET images ship) and write only to `/tmp`
  and `/data`.
- Git comes from the distribution's package (`apt-get install --no-install-recommends git`), so its
  version follows the pinned base image's repositories on the day of the build; it is not itself
  pinned. The Dispatcher image has no Docker CLI.
- **gitleaks 8.30.1** is downloaded inside the build from
  `https://github.com/gitleaks/gitleaks/releases/download/v8.30.1/` with `ADD --checksum`, so the build
  fails when the archive's SHA256 differs. The checksums are the release's own
  `gitleaks_8.30.1_checksums.txt`: `linux_x64` `551f6fc83ea457d62a0d98237cbad105af8d557003051f41f3e7ca7b3f2470eb`
  and `linux_arm64` `e4a487ee7ccd7d3a7f7ec08657610aa3606637dab924210b3aee62570fb4b080`. The x64 value
  was also confirmed by hashing a separately downloaded archive, and a build with a wrong checksum was
  seen to fail. This pins the archive, not the publisher: the checksum file comes from the same release
  page, so it guards against a swapped or corrupted asset and a changed download, not against a
  compromised release at the moment the pin was made. `Gatekeeper:MinGitleaksVersion` defaults to the
  same `8.30.1`, and `ImageFileTests` fails if the Dockerfile and the option drift apart.

## Evals (slice 7)

Built and tested locally, with a fake agent. No real `claude` has been run through it. Decisions and
trade-offs are in [ADR 0006](adr/0006-evals-held-out-after-the-agent-and-a-networkless-judge.md).

**What an eval is.** An eval answers one question: *given an issue on a repo at a fixed commit, does
the agent's bundle make hidden tests pass without breaking the repo's own checks?* It exists so a
change to the prompt, the model, the CLI version or the guard can be compared on the same work, and
so the [inner-loop judges](roadmap/inner-loop-judges.md) idea has something to be tuned against.

**A case** is a directory, `evals/cases/<id>/` (the format is in [evals/README.md](../evals/README.md)):

| File | Holds |
|---|---|
| `case.yml` | `version: 1`, `id`, `title`, `issue`, `repo`, `held_out`, `held_out_command`, `timeout`, and an optional `max_commits`. Parsed strictly by `EvalCase` (`Nightshift.Core/Evals`): an unknown key, a bad duration, an `id` that is not kebab-case or not the directory's name, a missing file, a repo without a valid `.nightshift.yml`, a `.git` inside the repo, or `repo` and `held_out` nested in each other are all reported at once |
| `issue.md` | The issue, in the `# Title` then body form `run-local` reads |
| `repo/` | The repo's files at the base commit, as plain files. The runner builds the git history |
| `held_out/` | The hidden tests. Copied into the repo at the same relative paths, by the judge only |
| `reference.patch` | A solution (a plain `git diff`). Needed by `eval check` and `--agent fake`; the parser does not require it |

**The base commit is built, not stored**, the same way on every machine: the files of `repo/` are
copied byte for byte, `git init` runs with an empty template and the developer's own git config,
attributes and hooks switched off (`GIT_CONFIG_GLOBAL` and `XDG_CONFIG_HOME` point at empty
places), `core.autocrlf` and `core.fileMode` are off, and the exec bit is set only on files that
start with `#!` (a Windows checkout cannot say). One commit by `Nightshift Eval
<eval@nightshift.invalid>`, dated 2026-01-01T00:00:00Z, so the same case gives the same base sha
everywhere. A test pins a sha for a synthetic case.

**Two phases.**

```mermaid
flowchart LR
  case["case: repo/, issue.md"] --> build["build base commit"]
  build --> agent["agent phase: run-local (host)\nor DockerSandbox, claude profile"]
  agent -->|"only shift.bundle matters"| judge
  held["held_out/ and the commands"] --> judge["judge phase: DockerSandbox,\neval profile, network none"]
  build -->|"bare clone of the base"| judge
  judge -->|"judge.json"| score["score and report"]
```

1. **The agent phase** is a normal shift on the case's repo and issue: `nightshift run-local` for
   `--mode host`, or `DockerSandbox` with the `claude` workbench for `--mode sandbox`. It sees the
   issue and the repo, nothing else. `--agent fake` replaces the CLI with the `fake-claude` fixture
   applying `reference.patch` (it spends nothing and proves the wiring); in sandbox mode the fixture
   and the patch go in as extra input files, so the unmodified workbench image is what runs.
2. **The judge phase** runs in a second workbench, the `eval` profile (`agent: none`, `command:
   ["judge"]`, `network: none`). The judge is `node main.js judge`, a subcommand of the agent host
   already in the image. It gets the bare clone of the base, the agent's `shift.bundle` (if any), the
   held-out files and a `judge-input.json`, all as read-only input, and writes one file, `judge.json`.

**Why held-out tests are added only after the agent finishes.** The agent's workbench, prompt,
environment, repo and input volume never hold a held-out byte: the runner passes them to the judge's
request and to no other. A test appends a sentinel string to a held-out file, runs a whole eval and
asserts the sentinel is in the judge's request and nowhere the agent could see (its `input.json`,
environment, extra files, the repo it cloned, its prompt as echoed into the transcript, its bundle),
and that the judge's run started after the agent's had ended. Giving the tests to the agent, even
unlabelled, would let it fit the tests; copying them into the checkout the check ran on would let a
test file change what the check does.

**The judge.**

- **No network at all.** The code under test is the agent's, and the tests it runs can do anything,
  so the judge must not be able to send anything anywhere. `internal: true` is not enough (the
  container would still reach other containers on its network). A workbench key `network: none` gives
  the container Docker's `none` mode: a loopback interface and nothing else, no network object, no
  DNS. `HardeningPolicy` accepts `NetworkMode == "none"` (with no endpoint) next to
  `nightshift-wb-<workbench>`, still refuses `host`, `bridge` and `container:<id>`, and the parser
  refuses `network: none` with `claude-code` (it needs the model API) or with `internal: false`. A
  test runs a held-out command that tries to connect to a server on another Docker network and
  checks it fails, with a control that the same probe reaches that server from the server's own
  network. The judge cannot install anything, so a case has to need no install step; `commands.setup`
  is not run.
- **It reads nothing from the agent except the bundle.** The commands come from the case and the repo
  contract **at the base commit**, never from the agent's checkout. `result.json` is recorded and
  never trusted.
- **The bundle is verified before any of its code runs.** `git bundle verify`, exactly one ref
  `refs/heads/nightshift/<id>`, a fetch with `fsck` on, a head that descends from the base and at
  least one commit. The changed files are listed from git objects first. A refused bundle means no
  tests run, and the report says why.
- **Two fresh checkouts.** The repo's own check (`commands.check` from the base contract) runs on
  the agent's exact head **before** the held-out files exist; the held-out files are copied into a
  second, independent checkout and the held-out command runs there. What the check does to its tree
  cannot reach the held-out run, and a held-out file the agent also wrote is overwritten, with the
  path recorded.
- **The held-out copy does not follow links.** If the agent left a link or a file where a held-out
  path or one of its directories goes, it is removed first, and nothing is written through a link.
- **The report cannot be raced.** Output is the tail of stdout and stderr together, capped
  (64 KiB per command) and scrubbed. When the judge is the container's first process it kills every
  other process before it empties `/out` and writes `judge.json`, so a process the agent's code left
  running cannot write it. `judge.json` (at most 1 MiB) is the one new name in the sandbox's output
  allow-list, and the runner parses it as strictly as `result.json`: an unknown member, the wrong
  case or base, a size over a bound all make it unusable.

**What happens to an agent that tampers.** The bundle is judged as it is. Held-out paths it wrote are
overwritten by the real files, so editing a hidden test to pass changes nothing (a test undoes the fix
as well as replacing the spec, and checks the run is not solved). The contract is read from the base,
so an edit to `.nightshift.yml` has no effect (a test makes the agent's check `exit 1` and the run is
still solved). The repo's git hook is not run by the judge at all. All three are recorded:
`changed_files`, `touched_held_out` and `touched_contract`. The Gatekeeper's protected-path list is not
applied; blocking such a change is the Gatekeeper's job on a real PR, and an eval measures what the
agent did, not what would have been merged.

**The score** (`report.json`, and `report.md` for people):

| Field | Meaning |
|---|---|
| `solved` | The held-out command passed **and** the repo's check passed **and** the bundle verified **and** the commit count is within the limit (the smaller of the case's `max_commits` and the contract's) |
| `held_out_passed`, `check_passed` | Exit 0 from the judge's command, not killed, not timed out |
| `commits`, `max_commits`, `within_max_commits`, `bundle_verified` | From the verified bundle (0 commits if it was refused) |
| `changed_files`, `touched_held_out`, `touched_contract` | From the bundle's diff against the base |
| `agent` | Status, reason (the agent's own words, shortened), claimed commits, `rate_limited` and when it resets, whether a bundle came back, whether the phase timed out, duration |
| `judge_status`, `judge_problem`, `judge_duration_ms` | `complete`; or `error`, `invalid` (did not parse), `missing`, `timed_out`: the run is then not solved |
| `versions` | CLI version (read from the Dockerfile in sandbox mode, `fake` for the fake agent, unknown in host mode), the model the agent said it ran (both modes ask for the `claude` workbench's `model`), the image reference, and the prompt hash (SHA-256 of the first prompt, from the agent host's own code with the shift id fixed, so a prompt change shows up) |

Results go to `evals/results/<case>/<yyyyMMdd-HHmmss>/` (gitignored): `report.json`, `report.md`,
`transcript.jsonl`, the judge's own `judge.json`, and also `agent-result.json` (the claims) and
`shift.bundle`. **Exit codes:** `eval run` is 0 when the run completed, solved or not, and 2 when the
eval itself could not run (Docker down, the image missing, a bad case, the output directory not empty).
A score is never a reason for a non-zero exit, so a script can tell a failed agent from a broken harness.

**Commands.**

| Command | Does |
|---|---|
| `nightshift eval list` | The cases and whether each parses |
| `nightshift eval check <id>` or `--all` | No agent. Proves the case parses, that the repo's own check passes at the base, that the base **fails** the held-out tests (not by a missing command), and that the reference solution **passes** them and the check within the commit limit, each judged in the network-less workbench. Exit 0 valid, 1 not valid, 2 could not run |
| `nightshift eval run <id> [--mode host\|sandbox] [--agent fake\|claude] [--out <dir>] [--image <ref>]` | The two phases and the report. The defaults are the ones of `run-local` (host mode, the real CLI) |

The judge always needs Docker. Until `nightshift.yml` holds a real digest, pass `--image` (`bash
images/workbench/build.sh` prints one); the `eval-check` and `eval-run` tasks do that for you.

**How to add a case.** Make `evals/cases/<id>/` with the five files above. Write the repo small and
dependency-free (the judge has no network). Make the held-out tests fail at the base and pass with your
reference patch, then run `npx task eval-check`; it tells you what is wrong. Write the issue the way a
maintainer would, without hinting at the tests. The one case today, `slugify-edges`, is a small
string-handling issue in plain Node with 8 hidden tests, 7 of which fail at the base.

**How to run with the real Claude.** From a plain terminal, not one inside Claude Code (that
environment sets `ANTHROPIC_BASE_URL`, which the agent host's credential check refuses):

```
npx task eval-run -- slugify-edges --agent claude --mode host
CLAUDE_CODE_OAUTH_TOKEN=... npx task eval-run -- slugify-edges --agent claude --mode sandbox
```

Host mode runs the agent as you, on your own login, and is not a sandbox. Sandbox mode needs a token
from `claude setup-token`. Either spends model credit; `--agent fake` does not.

## Host mode and sandbox mode

[ADR 0005](adr/0005-host-mode-and-sandbox-mode.md). **Host mode** runs the agent as you, on your
`claude` login, with no sandbox. It is only for `nightshift run-local` on an issue file you wrote;
the queue refuses it unless a repo is marked owner-trusted. **Sandbox mode** runs the agent in a
workbench with `CLAUDE_CODE_OAUTH_TOKEN` from `claude setup-token`, or an API key. Both are built.
`run-local` starts the agent host as a plain child process in host mode. In sandbox mode
(`NIGHTSHIFT_MODE=sandbox`) the agent host finds its input at `/etc/nightshift/input.json` and a bare
clone at `/etc/nightshift/repo.git`, clones that locally into `/workspace/repo` (`--no-hardlinks
--no-recurse-submodules`, no templates, so no hook comes along), checks out `base_sha`, and carries on
as in host mode. It refuses `host-login`. The first real GitHub run is still ahead.

## What is not built

Everything except slices 1 to 7 (see [What runs today](#what-runs-today-host-mode-slice-1) and [the Gatekeeper](#the-gatekeepers-checks)). The rows
are in build order; the slices are in the [v0 plan](superpowers/plans/2026-12-04-nightshift-v0.md).

| Not built | Owner |
|---|---|
| Pushing the workbench image and pinning it in `nightshift.yml` (`build.sh` prints a local image id; the owner builds it, and nothing is pushed) | Slice 4, owner |
| First real GitHub run, in sandbox mode | Slice 4 |
| Limiting the Gatekeeper's egress to GitHub (its network still has a route to anywhere) | Roadmap |
| Guard hook installed as managed settings in the workbench image (slice 1 passes it with `--settings`) | Slices 1b and 4 |
| Dashboard: authentication beyond one shared token (users, roles, token rotation without a restart), TLS (it is loopback only), editing config or retrying a shift from the page | Roadmap, not scheduled |
| More eval cases, a way to compare runs, repeated runs of one case to measure noise, cases that need a package install (the judge has no network) | Roadmap, not scheduled |
| Egress proxy, other agent adapters, Kubernetes, judges | [Roadmap](roadmap/README.md), not scheduled |

## Not verified

- Slice 7: the whole eval ran on one machine (Docker Desktop on Windows 11) with the **fake** agent; the
  real `claude` has never been run through `eval run`, in host or sandbox mode, so the score of a real
  agent on `slugify-edges` is unknown, and so is whether the case is too easy or too hard for it (the
  reference patch is one solution, and a model might find others the tests reject). There is one case,
  so nothing says the harness generalises. The network-less judge was checked by a probe that tries to
  connect to a server on another Docker network, not by an adversary running code written to escape;
  Linux and macOS hosts, rootful Docker Engine and gVisor were not run. Host mode with the fake agent was
  run on Windows only. The sha of a case's base commit is pinned for a synthetic case and was only
  computed on this machine; a different git version that writes a tree differently would change it. A
  usage limit in the real CLI during the agent phase is recorded as `rate_limited` but was never
  seen. The judge's `kill(-1)` of leftover processes only
  applies when it is the container's first process; its unit tests switch it off, and no test leaves
  a straggler process running to show the kill stops it from writing the report (the report is also written
  with an exclusive create after `/out` is emptied).
- Slice 6: the dashboard was driven by Playwright in Chromium only, on Windows, against the real Api and
  Postgres with a fake queue-side driver; no other browser, no screen reader (the pages use landmarks, labels,
  focus management and a skip link, but were not tested with assistive technology), no real Dispatcher
  producing the artifacts in the browser test (the Docker tests cover the Dispatcher's writes). The
  Dispatcher's heartbeat age is an inference from leases. The SSE behaviour through a reverse proxy (buffering)
  is untested; the Api runs on loopback. The 8-client cap and 64-message buffer are guesses, not tuned.
  The image build was run but the container's pages were not fetched through compose with a real `.env`.
- Slice 3: `GitHubIssueReader` has only met canned responses, not live GitHub: whether `lastEditedAt`
  moves on a title edit, and whether the last 20 timeline events are enough on a busy issue (an
  older label event skips the shift as "no recent event"). The token credential helper over real
  https, and the 90-second lease across laptop sleep, are untested.
- Slice 4A (the Docker backend): everything ran on one machine, Docker Desktop 29.8.2 with Linux
  containers on Windows 11, using the containerd image store. Not run: Linux or macOS hosts, the rootful
  Docker Engine, the gVisor (`runsc`) runtime (the policy accepts it, nothing started with it), and the
  socket proxy (its allow-list above comes from reading the calls the backend makes, not from running
  through it). The OOM test depends on Docker Desktop's VM enforcing the limit. The model was never
  called: the end-to-end test uses a fake agent in a test-only image layer, so the real `claude` CLI
  inside the real image is unchecked, and so is the managed-settings guard hook inside the container.
  `images/workbench/build.sh` prints a local image id, not a registry digest. A cached rebuild prints the
  same id, so a pin survives it; a changed image gets a new one. The
  Docker tests build the image themselves (compiling the agent host, then `docker build`) rather than
  calling the script, because `bash` on a Windows PATH can be WSL's. Exposure results are for the
  probe image (busybox) under the real profile settings, not for the real image, which holds more
  files (Node, git, the CLI) but no more mounts or credentials. `host.docker.internal:2375` was
  unreachable here because Docker Desktop's TCP endpoint is off; with it on, the probe would report it.
- Slice 4B (the stack): started only with placeholder values, never with a real token or against
  GitHub, so the Gatekeeper's push and PR path inside its container is unexercised. The proxy's
  allow-list was tried with a hand-written client (allowed calls pass, the rest get 403, a bind-mount
  create is refused) and the Dispatcher started and stayed up against it, but no shift has run through
  the proxy. The proxy does not read create bodies beyond bind mounts, so `HardeningPolicy` is the
  control for privileged, host-network and `CapAdd` requests. Docker Desktop only (no Linux host, no
  ARM: the `linux_arm64` gitleaks stage was never built). The real gitleaks ran only as `gitleaks
  version` inside the image. Git in the images is the distribution's package on build day, not pinned.
  Egress is open from the Dispatcher, from the Gatekeeper (anywhere, not only GitHub) and, through the
  `edge` network, from the Api. First-write-wins in the verdict store is tested within one
  process only.
- Slice 5 (intake): no real GitHub. The webhook was exercised with generated payloads signed with a
  generated secret (in-process, on real Kestrel sockets, and against the stack's published ports with
  placeholder values); no real delivery arrived, and `gh webhook forward` was not run (`gh` is not
  installed here, so its flags in the README are from knowledge). The poller's GraphQL listing query was only
  tested against canned responses. The Dispatcher's check that a label event is not handled twice
  relies on GitHub's own event id, which has only been seen in canned data. A stale `pgdata` volume
  from an earlier run with another `POSTGRES_PASSWORD` makes the Api and Dispatcher fail to start
  (`28P01`); `npx task stack-up` then needs a fresh volume or the matching password.
- Slice 1b: the workspace tmpfs must be mounted `exec`, or git silently skips the repo's hooks (the
  rehearsal fails closed on that). The slice 4 exposure test confirms `/workspace` is the one place an
  agent can run a program it wrote; that is a known gap, not an unknown one.

Slice 2 (the Gatekeeper) was tested with real git against local `file://` bare repos, a fake
scanner and a fake `IPullRequests`.

- **A real GitHub push and draft PR.** The `https` path (credential helper reading
  `NIGHTSHIFT_GIT_TOKEN`), `OctokitPullRequests` (the `NewPullRequest` and `PullRequestRequest`
  fields, `Draft`, `MaintainerCanModify`) and the write token's scopes have never run against GitHub.
- **The real gitleaks.** It is not installed on the machine this was built on, and nothing was
  downloaded. The flags (`gitleaks git --log-opts`, `gitleaks dir`, `--config`, `--redact`,
  `--no-banner`, `--exit-code 2`, `--report-format json`, `--report-path`) are from knowledge of v8.19
  and later, not checked. The integration test is skipped without gitleaks on PATH
  (`Category=Tool`). Until it has run once, treat the scan as unproven, though a failure to run it
  refuses rather than passes.
- **Unicode folding is by hand.** The runtime is in invariant-globalization mode, where string
  normalisation is not available, so folding is upper-then-lower case, a small table (long s, dotless
  i, Kelvin sign and a few more) and the full-width block. It is not the full Unicode `CaseFolding.txt`.
  Windows 8.3 short names and NTFS alternate data streams are not modelled.
- **Environment inheritance.** git children inherit the Gatekeeper's whole environment
  (`GIT_DIR`-style variables are not cleared). The write token is in that environment, though git
  never prints it and hooks are off.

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
| [0006](adr/0006-evals-held-out-after-the-agent-and-a-networkless-judge.md) | Evals: held-out tests added after the agent finishes, a judge with no network |

Research is in [docs/research/](research/README.md), starting with the
[trust boundaries review](research/trust-boundaries-review.md).
