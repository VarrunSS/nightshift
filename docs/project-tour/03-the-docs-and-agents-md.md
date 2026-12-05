# Stop 3: The docs and AGENTS.md

About 15 minutes.

## What it is

- `CONTEXT.md` holds the versions and the glossary. Its terms are the vocabulary of the whole repo
  (`CONTEXT.md#language`).
- `docs/design.md` says how the pieces fit and which are built. Agents are told to check its **What is not
  built** table before assuming something exists (`docs/agents/domain.md#before-exploring-read-these`).
- `docs/adr/` holds decisions, one per file. ADR 0003, the trust model, applies to almost everything
  (`docs/agents/domain.md#before-exploring-read-these`).
- Research becomes a decision in a fixed order: commit the findings to `docs/research/<topic>.md`, capture
  the settled outcome as an ADR, then close the issue. Findings are never left only in an issue body
  (`AGENTS.md#research-flow`, `docs/research/README.md#flow`).
- `docs/roadmap/` holds direction that is not settled enough for an ADR and is not cut into issues yet. A
  theme has a status: Idea, Shaping, Backlog or Decided (`docs/roadmap/README.md#design-roadmap`).
- `AGENTS.md` holds the conventions for agents and contributors: the issue tracker, the labels, the
  scratch directory, image digests, tests, research flow and secrets. `CLAUDE.md` contains only
  `@AGENTS.md`, so Claude Code reads the same conventions as everyone else
  (`AGENTS.md#claudemd`).
- The docs rule for contributors: update the docs in the same PR as the change
  (`CONTRIBUTING.md#a-good-pr`). Which docs a given change touches is in a table
  (`CONTRIBUTING.md#keeping-the-docs-true`).

## Look at this

- `CONTEXT.md`, `AGENTS.md` and `CLAUDE.md`, all at the repo root.
- `docs/adr/0004-pluggable-agent-adapters-and-credential-references.md`: it has the five sections an ADR
  here has, Status, Context, Decision, Consequences and Not verified.
- `docs/roadmap/README.md#themes`: the four themes and their status.
- `docs/research/README.md#index`: the research notes and which ADR each fed.

## Why it matters

The docs are the source of truth for this tour and for agents working on the repo, so they have to stay
true. Three habits hold that up: a **Not verified** section in every ADR and in `docs/design.md`; the
rule never to describe a plan as the product (`docs/agents/domain.md#never-describe-the-plan-as-the-product`);
and changing docs in the same commit as the code (`CONTRIBUTING.md#keeping-the-docs-true`).

## Try it

Open `docs/adr/0004-pluggable-agent-adapters-and-credential-references.md` in your editor and find its
five section headings. Then open `docs/adr/0006-evals-held-out-after-the-agent-and-a-networkless-judge.md`
and find the one section it adds. No commands to run.

## Check yourself

- Where do I look for a term, a decision, a finding and an idea? `Q-DOCS-002`
- Which docs do I update when I change code? `Q-DOCS-003`
- Which doc do I read for a topic? `Q-DOCS-001`

## End with

Next is the trust model, the first stop of the harness deep dive. Say `next` or run `/project-tour 4`.
