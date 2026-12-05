# Stop 11: Try it yourself

About 20 minutes.

## What it is

- Nightshift's direction beyond v0 is in `docs/roadmap/`: egress control, more agents, Kubernetes and
  inner-loop judges. Each theme has a status, and all four are **Idea** today
  (`docs/roadmap/README.md#themes`). None is built.
- A good first piece of work that needs no model is an eval case: a small, dependency-free repo, an issue, hidden
  tests that fail at the base, and a reference patch. `npx task eval-check` tells you what is wrong
  (`evals/README.md#adding-a-case`).
- Findings go in `docs/research/`, and the settled outcome becomes an ADR (`AGENTS.md#research-flow`).
- **The GitHub repo for Nightshift has not been created yet,** so there is nowhere to open an issue today. Opening
  issues comes later (`AGENTS.md#external-repos`, `docs/agents/issue-tracker.md#issue-tracker-github`).

## Look at this

- `docs/roadmap/README.md#themes` and the theme you find most interesting, for example
  `docs/roadmap/inner-loop-judges.md`.
- `evals/README.md#a-case` and `evals/cases/slugify-edges/`: what a case looks like.
- `docs/design.md#what-is-not-built`: the work that is already known.

## Why it matters

The eval harness is the part of Nightshift that lets you tell whether a change made the agent better or worse,
and it has one case. A second case that an agent solves sometimes and not always is more useful than a
second feature (`evals/README.md#adding-a-case`).

## Try it

```sh
npx task eval-run -- slugify-edges --agent fake
```

**Needs Docker Desktop running;** the first run builds the workbench image. The fake agent applies the case's
reference patch, so it uses no model and no credit, and it proves the whole path: the agent phase, then the
judge in a workbench with no network. The report lands in `evals/results/slugify-edges/<time>/` and the exit
code is 0 when the run completed, solved or not (`README.md#run-an-eval`).

Then pick one of:

- Read a roadmap theme and write down, in your own words, what would have to be true before it starts.
- Sketch a second eval case against `evals/README.md#adding-a-case`.
- Ask this session a question the FAQ does not answer and, if the answer was useful, propose the FAQ entry.

Do not run `--agent claude` yet: it runs as you, spends credit and has never been run
(`docs/design.md#not-verified`).

## Check yourself

- How do I run an eval with no model? `Q-EVAL-003`
- What is built, and what is not? `Q-START-002`

## End with

Tour complete. What next?

- Ask a question about anything you saw.
- `/project-tour` to revisit a stop.
- `/check-docs-drift` to see whether the docs still match the code.
- Pick a roadmap theme or an eval case and start.
