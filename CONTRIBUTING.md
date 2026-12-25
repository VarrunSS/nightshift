# Contributing to Nightshift

Start with the [README](README.md), the glossary in [CONTEXT.md](CONTEXT.md) and the
[design](docs/design.md). Conventions for agents and contributors are in [AGENTS.md](AGENTS.md).

## How we work

Everyone has other things to do, so we work async first.

- **Decisions go on an issue.** Write the options, their pros and cons, and your
  recommendation. Give people a day or two to reply with: I agree; I disagree, let's talk; or I
  have no opinion. Silence is not a reply.
- **Calls settle what async can't.** Keep them to the people who care about the decision, and
  post the outcome back on the issue so everyone else can catch up on their own time.
- **Keep moving.** Aim to move at least one thing forward each week, averaged over a month.
- **Write for humans.** Using AI to draft an issue or a PR description is fine. Read it and
  check it says what you mean before you post it.

## Picking up work

- Find an issue, or open one, and assign yourself so others know it is taken.
- Link dependencies ("Depends on #N") so two people don't collide.
- `nightshift:ready` means an issue is fully specified and Nightshift may pick it up. The other
  labels are in [triage labels](docs/agents/triage-labels.md). Only a human applies it.
- Research goes in `docs/research/`, and the settled outcome becomes an ADR in `docs/adr/`.
  Don't leave findings only in an issue.

## Building opinions

Nightshift is a set of opinions about running a coding agent unattended without trusting it. We
test them by building thin slices, and we never let `main` stop working while we do.

- **Adopt before you build.** If a tool already solves the problem, use it. The agent, the
  queue's database, the secret scanner and the task runner are all off the shelf.
- **Thin slices.** Make it work, then make it right, then make it fast. Each slice in the
  [plan](docs/superpowers/plans/2026-12-04-nightshift-v0.md) lands with its tests and docs.
- **Write the opinion down** with the good and the bad, so others can argue with it.
- **Keep it working.** `main` always builds and passes `npx task test-short`. The README says what
  Nightshift can do today, and the [roadmap](docs/roadmap/) says what might come. Never describe a
  planned feature as if it exists.

## Pull requests

### Linear history

**There are no merge commits and no squashing.** PRs are rebase-merged, so every commit in your
PR lands on `main`, in order. That means:

- Each commit builds and passes the checks on its own.
- Each commit message is written for `main`, not for your reviewer. "Fix review comments" and
  "WIP" commits are folded into the commits they fix before merging.
- Keep the history in the order a reader should follow it.

Merge with GitHub's "Rebase and merge" button or from the command line. The command line keeps
your commits and their signatures as they are; GitHub's button creates new, unsigned commits.

```sh
git fetch origin
git rebase origin/main        # only if main moved
git push origin <branch>:main
```

### A good PR

- **One thing.** A PR does what its title says and nothing else. If you spot something worth
  tidying, open a separate PR or an issue.
- **Small.** Easier to review, and easier to revert.
- **Tests come with the change.** A PR that changes behaviour includes the tests that prove it.
  Run `npx task test` before you push. Tests that need Docker carry `[Trait("Category", "Docker")]`
  and are skipped by `npx task test-short` and in CI.
- **Docs come with the change.** Update the docs in the same PR. They are not a separate task.
  [Keeping the docs true](#keeping-the-docs-true) says which docs a change touches.
- **The description says what, why and how you tested it,** and links the issue (`Closes #N`).
- **Open it as a draft** when you want early feedback.

### Keeping the docs true

Each code area has docs that must change in the same commit. Paths are relative to the repo root.

| If you change... | Update... |
|---|---|
| `src/Nightshift.Gatekeeper/` | [the Gatekeeper's checks](docs/design.md#the-gatekeepers-checks), [the verdict store](docs/design.md#the-verdict-store) or [start-up checks](docs/design.md#start-up-checks); [ADR 0003](docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md) if a trust boundary moves; [the repo contract](#nightshiftyml-the-repo-contract) if the protected defaults or the contract change |
| `src/Nightshift.Queue/`, `src/Nightshift.Dispatcher/` | [the queue and the Dispatcher](docs/design.md#the-queue-and-the-dispatcher-slice-3); [ADR 0002](docs/adr/0002-postgres-queue-with-skip-locked.md) if claims, leases or caps change |
| `src/Nightshift.Api/` (webhook, guard) | [Intake](docs/design.md#intake-slice-5); the amendments in [ADR 0003](docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md) if a listener or guard rule moves |
| `src/Nightshift.Api/Dashboard/`, `dashboard/` | [the dashboard](docs/design.md#the-dashboard-slice-6) |
| `src/Nightshift.Sandbox/`, `images/workbench/`, a workbench in `nightshift.yml` | [the Docker sandbox](docs/design.md#the-docker-sandbox-slice-4); [exposure](docs/research/exposure.md#findings) if the results change; [ADR 0005](docs/adr/0005-host-mode-and-sandbox-mode.md) if a mode changes |
| `agent-host/` | [what runs today](docs/design.md#what-runs-today-host-mode-slice-1), [the rehearsal](docs/design.md#the-rehearsal) or [credentials](docs/design.md#credentials); [ADR 0004](docs/adr/0004-pluggable-agent-adapters-and-credential-references.md) if an adapter or credential rule changes |
| `deploy/`, `images/dispatcher/`, `images/gatekeeper/`, `images/api/` | [the deploy stack](docs/design.md#the-deploy-stack-slice-4) and the README's [Run the stack](README.md#run-the-stack) |
| `evals/`, `src/Nightshift.Cli/Evals/` | [ADR 0006](docs/adr/0006-evals-held-out-after-the-agent-and-a-networkless-judge.md), [evals/README.md](evals/README.md) and [Evals](docs/design.md#evals-slice-7) |
| `Taskfile.yml`, `src/Nightshift.Cli/` | the README's [Tasks](README.md#tasks) and [Getting started](README.md#getting-started) |
| A new or changed term | [CONTEXT.md](CONTEXT.md#language) |
| Something newly built | [Pieces and where they live](docs/design.md#pieces-and-where-they-live) and [What is not built](docs/design.md#what-is-not-built), and the README's status |
| A changed doc section | the FAQ entries and tour stops that cite it: search `docs/project-tour/` for the section's `path#anchor` |

Two Claude Code commands help. `/update-docs` reads your recent commits and suggests which docs to
update, and edits only after you approve. `/check-docs-drift` checks the docs against the code and
reports what disagrees. `TourTests` fails on a broken path, anchor, task name or FAQ id in the
[project tour](docs/project-tour/README.md).

### Merging

- Every change goes through a pull request, not straight to `main`.
- Humans may merge their own PRs. Tag a reviewer when you want one.
- Nightshift's own PRs are always drafts and need a human's approval before they merge. It will
  not merge anything itself ([ADR 0003](docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md)).

### Secrets

Never commit secrets, tokens or keys. Run gitleaks before you push; it is a `doctor` warning
today and a CI check is planned. Where secrets do live is in [AGENTS.md](AGENTS.md#secrets).

## Developer experience

We follow these developer experience non-negotiables:

1. A short README that says what the code does and how to get started.
2. A single entry point for every task: one command to set up a workstation, one to check it,
   and one each to lint, test and build. Ours is `Taskfile.yml`, run as `npx task setup`,
   `npx task doctor`, `npx task lint`, `npx task test` and `npx task build`. New tasks get an
   entry there.
3. Fast feedback: linting and tests quick enough to run on every commit.
4. Git hooks that run the CI safety net locally (`lefthook.yml`).
5. Everything runs locally, without the internet where possible.

## Setup

Install the [.NET 10 SDK](https://dot.net), Node 24 and git, then run:

```sh
npm ci
npx task setup
```

`setup` installs the dependencies, the git hooks (including the commit message check) and runs
`npx task doctor`, which names anything that is missing. `scripts/doctor.sh` is a list of
`check_*` functions: when a change adds a prerequisite, add a check for it there.

### `.nightshift.yml`, the repo contract

A repo that Nightshift works on describes itself in `.nightshift.yml` at its root. Nightshift
reads it from the **base commit**, never from the agent's branch, so the agent cannot change the
rules it is judged by. This repo has one too, as a working example.

```yaml
version: 1
commands:
  setup: npx task setup        # required: installs dependencies and the git hooks
  check: npx task test-short   # required: the fast check
protected:                     # optional
  add: [Taskfile.yml, scripts/]   # more paths the agent may not change
  allow: [.editorconfig]          # default-protected paths this repo lets the agent change
max_commits: 5                 # optional: most commits the agent may make
```

- `version` must be `1`. `commands.setup` and `commands.check` are required. Other
  `commands.*` keys (`lint`, `build` and so on) are free-form hints that go into the prompt.
  Every command is a string. `max_commits` is 1 to 50 and defaults to 20. Unknown keys, a file
  over 64 KiB and any other violation are refused, and every problem is reported at once. A missing
  or malformed file makes Nightshift refuse the shift and say why.
- The repo's own git hooks are the gate: `setup` installs them, and the rehearsal runs the
  pre-push hook. `check` is a fast loop the agent may run between commits. It becomes the gate only
  when the repo has no pre-push hook: the rehearsal then runs `check` instead, so make it a command
  that fails when the work is not good enough.
- `protected` extends a default list of paths the agent may not change: CI config, lint and
  format config, hook directories, agent and secret-scanner config (`.claude/`, `.mcp.json`,
  `.gitleaks.toml`), `.gitmodules`, `.gitattributes`, CODEOWNERS and `.nightshift.yml`. The full
  list is `ProtectedPaths.Defaults` in `src/Nightshift.Gatekeeper/ProtectedPaths.cs`. The Gatekeeper rejects a bundle that touches one, in the net diff or in any
  single commit. An `add` entry without a slash matches that name at any depth; one with a slash is
  anchored at the repo root. `allow` entries are anchored at the root. Matching ignores case, and
  `add` wins over `allow`.
- Tests are not protected by default. Add the ones that judge your code.

`RepoContract` in `Nightshift.Core` parses it, and `nightshift run-local` reads it from the base
commit with `git show`. The Gatekeeper enforces the `protected` lists, reading them from the base
commit, never from the agent's branch, so a change on the branch cannot widen what the agent may
touch. A malformed `protected` section makes the Gatekeeper refuse every bundle until it is fixed.

## Signed commits

We recommend signing your commits, but `main` does not require it. Signed commits show as
Verified on GitHub and tell a reader who wrote them. Nothing blocks an unsigned commit, and
GitHub's rebase button creates unsigned ones anyway.

With an SSH key:

```sh
git config --global commit.gpgsign true
git config --global gpg.format ssh
git config --global user.signingkey ~/.ssh/id_ed25519.pub
```

With a GPG key:

```sh
git config --global commit.gpgsign true
git config --global user.signingkey <key id>   # gpg --list-secret-keys --keyid-format=long
```

Then add the key to GitHub under Settings > SSH and GPG keys. An SSH key must be added as a
**signing key**, separately from its use for authentication. Make sure `user.email` is a verified
email on your GitHub account, then check `git log --show-signature -1` after your next commit.

To sign commits you already made, from your branch:

```sh
git fetch origin
git rebase --exec 'git commit --amend --no-edit -S' origin/main
git push --force-with-lease
```

That re-signs every commit in the range as you. Do not do it to commits by other people.

## Commit messages

We follow [How to Write a Git Commit Message](https://cbea.ms/git-commit/), with one change:
don't wrap the body by hand; let tools wrap it for display. The commit-msg hook runs
`scripts/check-commit-msg.sh`, which checks the mechanical rules: a capitalised subject, no full
stop, 72 characters at most, and a blank line before the body. Generated subjects (`Merge`,
`Revert`, `fixup!`, `squash!`, `amend!`) are not checked.

**Subject**

- Use the imperative mood. It should complete "If applied, this commit will ...".
- Start with the verb for the kind of change: `Add`, `Fix`, `Update`, `Remove`, `Refactor`,
  `Rename`, `Move`, `Docs`, `Test` or `Config`.
- Capitalise it and leave off the full stop.
- Aim for 50 characters, 72 at most.
- End with the issue number (`#N`) when there is one. Skip it for trivial chores.

**Body**

- Separate it from the subject with a blank line.
- Explain what changed and why. The diff already shows how. Mention trade-offs and anything
  you ruled out.
- Use a `Closes #N` footer when the commit finishes the issue.

**Scope**

- One logical change per commit, so any one can be reverted cleanly.

```text
Fix claims overshooting the per-repo cap #31

Two dispatchers could each see one running shift and both claim another. Take a transaction-level advisory lock around the claim and claim one row per statement.
```
