# Stop 1: Welcome and setup

About 10 minutes.

## What it is

- Nightshift is a self-hosted harness. A human labels a GitHub issue, a coding agent works on it
  unattended in a locked-down container, and Nightshift opens a **draft** pull request for a human to
  review. It never merges, never force-pushes, and treats issue text as untrusted
  (`docs/design.md#what-nightshift-is`).
- The path in one line: a human adds `nightshift:ready`; intake queues the issue; the Dispatcher
  re-checks it and clones the base; a workbench runs the agent and the repo's own pre-push hooks; the
  Gatekeeper verifies the result and opens the draft PR (`docs/design.md#walk-through-it`).
- It is pre-1.0. Slices 0 to 7 of v0 are built, which completes v0 (`CONTEXT.md#versions`). Every piece
  from issue to draft PR is built and tested locally with fakes, but **nothing has run against real
  GitHub, and the real `claude` has not been run through an eval**
  (`docs/design.md#nightshift-design-how-it-works`).
- What is built and what is still a plan is listed in one place, `docs/design.md#what-is-not-built`.

## Look at this

Docs first:

- `README.md#requirements`: .NET 10 SDK, Node 24 or later, git; Docker Desktop is optional.
- `README.md#getting-started`: the commands that run through Task.
- `docs/design.md#the-flow-end-to-end`: the diagram, with trusted and untrusted parts coloured.
- `CONTEXT.md#language`: the glossary. A **shift** is one run: one issue, one agent, one workbench.

Then in code, where the pieces live (`docs/design.md#pieces-and-where-they-live`): `src/` holds the
services, `agent-host/` the TypeScript that runs inside the workbench, `dashboard/` the Angular app,
`evals/` the eval cases, `deploy/` the compose stack.

## Why it matters

The repo's rule is that the README says what Nightshift can do today and never describes a planned
feature as if it exists (`CONTRIBUTING.md#building-opinions`). Everything in this tour follows it:
when a stop says something runs, it has been built and tested; when it has only run against fakes, it says
so.

## Try it

In your own terminal, at the repo root. Nothing here needs Docker.

```sh
npm ci              # install the pinned repo tools (task, lefthook)
npx task setup      # install every dependency and the git hooks, then run doctor
npx task doctor     # check this machine can build and test; names what is missing
npx task test-short # the tests that do not need Docker
```

`npx task setup` already runs `doctor`; run `doctor` again after fixing anything it names
(`README.md#getting-started`). `test-short` is what the pre-push hook and CI run (`README.md#tasks`).

On Windows, use Git Bash, or call `npx.cmd task <name>` from PowerShell (`README.md#requirements`).

**Do not run these yet.** Each one has a cost, and a later stop says when to run it:

- `npx task run-local`: it runs Claude Code as you, on your own login, with permissions bypassed, and
  spends model credit. Run it from a plain terminal, not from inside another Claude Code session
  (`README.md#try-it-host-mode`).
- `npx task eval-run -- ... --agent claude`: the same, through an eval (`evals/README.md#run-one`).
- `npx task stack-up`: it starts the compose stack and needs a filled-in `.env` (`README.md#run-the-stack`).
- `npx task test`: every test, Docker-backed ones included (`README.md#tasks`).
- `npx task install-e2e-browser`: it downloads Chromium (`README.md#run-the-stack`).

## Check yourself

- What is built, and what has not been run against anything real? `Q-START-002`
- Do I need Docker to start? `Q-START-004`
- In one paragraph, what is Nightshift? `Q-START-001`

## End with

Ready for Stop 2? Say `next` or run `/project-tour 2`.
