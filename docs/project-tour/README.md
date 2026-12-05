# Project tour

A guided walk through Nightshift for someone new to the repo: what it is, why it is built the way it
is, how to run its checks, and where to start contributing. It has eleven stops of about 10 to 20
minutes each. Stops 4 to 8 are the **harness deep dive**: the trust model, the intake and queue, the
workbench and agent, the Gatekeeper, and the dashboard and evals.

## Who it is for

- Someone about to contribute, who wants the shape of the system before reading 1,300 lines of
  [docs/design.md](../design.md).
- Someone reviewing Nightshift's trust model, who wants each claim next to the doc section and the
  code that back it.
- Someone who wants to know what runs today and what is only planned (stop 1 and
  [what is not built](../design.md#what-is-not-built)).

## How to take it

**With Claude Code,** from the repo root:

```sh
claude
/project-tour
```

`/project-tour` shows the stops. `/project-tour 7` opens stop 7. In a stop, say `next`, `back` or
`menu`. You can ask a question at any point; see [the same-answer promise](#the-same-answer-promise).

**Without Claude Code,** read the stops below in order. Each one says what to look at, why it
matters, and what to run in your own terminal. The tour itself never runs a command for you.

**On Windows,** use Git Bash, or call `npx.cmd task <name>` from PowerShell.

## The stops

| Stop | Title | Time | You will learn |
|---|---|---|---|
| 1 | [Welcome and setup](01-welcome-and-setup.md) | 10 min | What Nightshift is, what runs today, and how to check your machine |
| 2 | [Onboard with AI](02-onboard-with-ai.md) | 10 min | How to ask questions and get answers from the docs |
| 3 | [The docs and AGENTS.md](03-the-docs-and-agents-md.md) | 15 min | Which doc holds what, and how research becomes a decision |
| 4 | [The trust model](04-the-trust-model.md) | 15 min | Three parties, three credentials, and nothing trusted without a check |
| 5 | [How work arrives](05-how-work-arrives.md) | 15 min | Intake, the allow-list and the Postgres queue |
| 6 | [The workbench and the agent](06-the-workbench-and-the-agent.md) | 20 min | The sandbox, the agent host and the rehearsal |
| 7 | [The Gatekeeper and the draft PR](07-the-gatekeeper-and-the-draft-pr.md) | 15 min | What is checked before a draft PR opens |
| 8 | [Dashboard and evals](08-dashboard-and-evals.md) | 15 min | The live dashboard and the held-out-test judge |
| 9 | [A real commit](09-a-real-commit.md) | 15 min | A small fix, a diagnosis, and a slice split across commits |
| 10 | [The workflow](10-the-workflow.md) | 15 min | Thin slices, the checks, and keeping docs true |
| 11 | [Try it yourself](11-try-it.md) | 20 min | Run an eval with no model, and pick something to do |

Also in this folder: [index.md](index.md), a map from question topics to doc sections, and
[faq.md](faq.md), the canonical answers.

## The same-answer promise

FAQ answers are word-for-word identical. Other answers come from the same docs but may be worded
differently; ask for an FAQ entry to make one canonical.

In practice:

- If your question matches an entry in [faq.md](faq.md), the tour quotes the text between that entry's
  answer markers and gives its id (for example `Q-TRUST-001`). Two people asking the same thing, in
  different words, get the same text.
- If no entry matches, the tour answers from the doc sections that [index.md](index.md) points to,
  cites them, and labels the answer **not canonical**. It then offers a ready-to-paste FAQ entry.
- If the docs do not cover the question, the tour says so, names the part of the code it concerns and
  suggests a docs issue. It does not fill the gap from the code or from general knowledge.
- If a doc and the code disagree, the tour reports docs drift and points at `/check-docs-drift`.

## Where the content comes from

Every claim in a stop, in [index.md](index.md) and in an FAQ answer cites a section of a doc that exists:

- `docs/` and the root docs (`README.md`, `CONTRIBUTING.md`, `AGENTS.md`, `CONTEXT.md`) are sources.
- `docs/scratch/` is never a source: it is gitignored working files and logs.
- `docs/superpowers/plans/` is history. It says what was planned, not what the code does now.
- Where a stop needed a fact the docs lacked, the fact was added to the right doc first (usually
  [docs/design.md](../design.md)) and the stop cites that.

## Keeping the tour true

- `TourTests` (`tests/Nightshift.Tests/TourTests.cs`, category Unit, so it runs in `npx task test-short`,
  in CI and in the pre-push hook) fails on a missing path, an anchor that does not resolve, an
  `npx task` name that is not a task, a malformed or duplicate FAQ id, a stop missing a section, and a
  bare shortened command name. Its known limit: it catches broken references, not an answer that went
  stale while its anchor still resolves.
- `/check-docs-drift` checks the docs against the code, including that cited commits exist and that no
  FAQ entry's source changed after the FAQ did.
- `/update-docs` suggests which docs a change should update, including the FAQ entries and stops that
  cite a changed section. [CONTRIBUTING](../../CONTRIBUTING.md#keeping-the-docs-true) has the table.
