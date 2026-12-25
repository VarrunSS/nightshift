# Nightshift

Nightshift is a self-hosted harness that runs a coding agent unattended: a human labels a GitHub
issue, the agent works on it in an isolated container, and Nightshift opens a draft pull request
for human review. It never merges. What it may grow into is in [docs/roadmap/](docs/roadmap/).

## Versions

Nightshift is pre-1.0: no version is a finished release.

**v0**:
Everything from the empty skeleton to the first working path from a labelled issue to a draft PR.
The slices are in the [v0 plan](docs/superpowers/plans/2026-12-04-nightshift-v0.md). Slice 0, the
skeleton with its docs and tooling, is done. Slice 1, an agent host that runs Claude in host mode
on a local clone (`nightshift run-local`), is built and is the first thing that does real work;
the real-CLI check is still the owner's to run. Slice 5, intake (the repo allow-list, the webhook,
the poller and the dashboard listener's guard), is built and tested against fakes. Slice 6, the dashboard (REST, the live stream and the Angular pages), is built too. Slice 7, evals, is built (against the fake agent only), which completes the v0 slices.

## Language

**Nightshift**:
The name of the whole system: the services, the agent host, the workbench image and the config.
Used in docs, commit messages and PR text (for example "Nightshift opened a draft PR").
_Avoid_: "the bot", "the agent" for the system

**Agent**:
The coding agent program that does the work: Claude Code first, off the shelf. Its built-in tools
(shell, file edits) come with it. Nightshift runs it one-shot, once per shift, and does not
build it.
_Avoid_: "bot", "worker", "harness"

**Model**:
The LLM the agent calls. Chosen with the agent through its adapter and credentials, not by
Nightshift's code.
_Avoid_: "agent" for the model

**Harness**:
Everything around the agent that makes it likely to succeed. It has two halves: context and
loops. Nightshift builds and runs the harness; it does not build the agent.
_Avoid_: "harness" for the agent itself (for example "Claude Code is the harness")

**Context**:
The half of the harness that primes the agent: the prompt rules, the repo's own docs and the
issue text. Advisory: the agent can read it and still ignore it.

**Loop**:
The half of the harness that enforces: a check wired so that failing it goes back to the agent.
An **inner loop** answers while the agent can still fix the work (the rehearsal's pre-push hooks,
up to three attempts). An **outer loop** answers after the work has shipped, so it can only change
the next piece of work. There is no outer loop yet.
_Avoid_: "loop" for an agent repeating itself; say it is going in circles

**Control gate**:
An inner-loop check the work must pass before it moves on. Today that means the target repo's
own hooks, run by the rehearsal, and the Gatekeeper's checks before a PR opens.

**Shift**:
One run: one issue, one agent, one workbench, then it exits. A shift is a row in the queue and
ends as a draft PR, a failure or a recorded skip.
_Avoid_: "job", "run" (a rehearsal run and a CI run are different things)

**Workbench**:
A named profile for the sandbox a shift runs in: image, user, limits, network and the credential
names it may receive. It comes only from `nightshift.yml`; nothing an issue or an agent writes
can change one.
_Avoid_: "container" (a workbench is the profile; the container is one instance of it)

**Dispatcher**:
The trusted .NET worker. It claims shifts from the queue, re-checks that the issue is still ready,
clones the base with the read token, starts the workbench, and afterwards pulls the output from
the stopped container and hands it to the Gatekeeper. Holds the GitHub read token, never the write
token.
_Avoid_: "worker", "runner"

**Agent host**:
The TypeScript process that runs inside the workbench. It builds the fenced prompt, drives the
agent adapter, commits the result and runs the rehearsal. It holds the model credential and no
GitHub credential.
_Avoid_: "runner", "agent" (the agent host starts the agent; it is not the agent)

**Agent adapter**:
The plug-in for one agent CLI, behind the `AgentAdapter` interface. It declares the credential
slots and auth modes its CLI accepts. `claude-code` is the first.
_Avoid_: "driver", "plugin"

**Rehearsal**:
A push to a local bare repo inside the workbench, so the target repo's own pre-push hooks run.
In a repo with no pre-push hook, the contract's `check` command runs instead.
A failure goes back to the agent as feedback, up to three times. Nothing leaves the workbench.
_Avoid_: "dry run", "CI" (the rehearsal runs the repo's hooks, not its CI)

**Gatekeeper**:
A separate .NET service and the only holder of the GitHub write token. It verifies the bundle
and its metadata itself, pushes a new `nightshift/<shift-id>` branch without force and opens a
draft PR. It is not reachable from a workbench.
_Avoid_: "pusher", "publisher"

**Repo contract**:
`.nightshift.yml` in the target repo, read from the base commit: how to set the repo up, how to
check it, which paths the agent may not change and how many commits it may make. Not the same as
`nightshift.yml`, the platform's own config.
_Avoid_: "config" without saying which file

**Guard hook**:
A Claude Code `PreToolUse` hook for the `Bash` tool, plus permission deny rules, that blocks
commands which skip the repo's git hooks (`--no-verify`, `core.hooksPath`, `HUSKY=0`) or edit the
files that police the agent. A guard against habit and prompt injection, not a security boundary.
_Avoid_: "sandbox", "firewall"

**Credential check**:
The fail-closed test the agent host runs before anything else: the variables it sees must match the
adapter's declaration for the shift's auth mode, and base-URL and alternate-provider variables are
always refused. It reads names, never values.
_Avoid_: "auth check" (it does not authenticate anything)

**Credential reference**:
A pointer to a secret, not the secret: `env:NAME`, `file:/path` or `user-secrets:KEY`. Config
holds references; the deployment resolves them when the stack starts and passes the value only to
the process that needs it.
_Avoid_: "secret" for a reference; a reference is safe to commit

**Host mode**:
Running the agent as your own user on your own machine, with your own `claude` login, with no
sandbox. It exists for `nightshift run-local` on an issue file you wrote, and only for repos you
trust.
_Avoid_: "local mode" (sandbox mode runs locally too)

**Sandbox mode**:
Running the agent in a workbench container with the hardening floor, using a token you generated
with `claude setup-token`. The only mode the queue uses by default.

**Allow-list**:
The repos listed under `poller.repos` in `nightshift.yml`, the only repos Nightshift accepts work
for. The webhook, the poller and `nightshift enqueue` all check it before queueing, and the
Dispatcher checks it again at claim time. The key keeps the poller's name for historical reasons.
_Avoid_: "whitelist"

**Intake**:
The ways an issue gets into the queue: the webhook, the poller and `nightshift enqueue`. All three go
through one intake service, which applies the allow-list and picks the repo's workbench and base.
Intake queues only identifiers (repo, issue number, a label event or delivery id), never the
issue's text.

**Webhook listener** and **dashboard listener**:
The Api's two endpoints, on separate ports (8081 and 8080) and separate pipelines. The webhook
listener serves only `POST /webhook/github`, verified by HMAC, and is the only one that may be
tunnelled to the internet. The dashboard listener serves the dashboard behind a `Host` check and a
per-install bearer token (its static pages need no token, only the `Host` check).

**Dashboard**:
The Angular app the Api serves on the dashboard listener, with the REST API and the SSE stream behind it. It reads only Postgres. Agent text it shows (transcripts, summaries) is untrusted and rendered as text only.

**Shift artifacts**:
What the Dispatcher stores about a finished shift for the dashboard: the scrubbed, capped transcript, the summary, the changed files with counts, the verdict and its reasons, and the PR URL.

**Change log**:
The `shift_changes` table that triggers fill on each shift change. Postgres `NOTIFY` carries only a shift id and a kind from it; the dashboard stream replays from it with `Last-Event-ID`.

**Poller**:
The fallback intake, a cron-driven loop in the Dispatcher that queues open `nightshift:ready` issues
of the allow-listed repos, to catch webhook deliveries that were missed.

**Eval**:
A test of the agent itself: an issue on a repo at a fixed commit, an agent run on it, and a score for what it
produced, measured by tests the agent never saw. `nightshift eval run`. It runs in two phases, the agent's and the
judge's. Not the same as a repo's own checks, which the rehearsal runs for a shift.
_Avoid_: "benchmark" (one case is not one)

**Case**:
One eval's inputs, in `evals/cases/<id>/`: `case.yml`, the issue, the repo's files at the base commit, the held-out
tests and a reference patch. The base commit is built from the files, the same way every time.

**Held-out tests**:
The hidden tests of a case. They are copied into a checkout by the judge after the agent has finished, so the agent's
workbench, prompt and repo never hold them. If the agent writes one of their paths, the judge's copy replaces it.
_Avoid_: "hidden tests" in code and config (the key is `held_out`)

**Judge**:
The workbench (`eval`, `network: none`, no agent, no credential) that verifies the agent's bundle, runs the repo's own check and
then the held-out command, and writes `judge.json`. The score is computed from that file, never from what the agent
claims. Not the same as the roadmap's [inner-loop judges](docs/roadmap/inner-loop-judges.md), which would check a shift's
work while it runs.

**Platform**:
The long-lived part of an install: the queue and its database, the Api, the Dispatcher and the
Gatekeeper. It runs for as long as the install does; workbenches come and go.
_Avoid_: "the stack" when only the platform is meant
