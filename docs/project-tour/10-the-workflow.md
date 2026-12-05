# Stop 10: The workflow

About 15 minutes.

## What it is

- **Thin slices.** Nightshift is built as a set of opinions tested by thin slices, and `main` never stops
  working: make it work, then make it right, then make it fast. Each slice lands with its tests and docs
  (`CONTRIBUTING.md#building-opinions`).
- **The v0 plan is history.** It is the dated plan the slices came from, so use it to see what was
  intended, not what the code does (`docs/superpowers/plans/2026-12-04-nightshift-v0.md#build-order`).
- **One entry point.** `Taskfile.yml` is the single entry point for setup, doctor, lint, test and build, and a
  new task gets an entry there (`CONTRIBUTING.md#developer-experience`). The task list is in `README.md#tasks`.
- **Git hooks run the CI safety net locally** (`lefthook.yml`). `setup` installs them, including the commit
  message check (`CONTRIBUTING.md#setup`). `test-short` is what the pre-push hook and CI run
  (`README.md#tasks`).
- **Pull requests.** One thing, small, with its tests and docs, a description that says what, why and how it
  was tested, and opened as a draft for early feedback (`CONTRIBUTING.md#a-good-pr`).
- **Linear history.** No merge commits and no squashing; each commit builds and passes on its own
  (`CONTRIBUTING.md#linear-history`).
- **Commit messages** use the imperative mood and a verb for the kind of change, and the body says what and
  why (`CONTRIBUTING.md#commit-messages`).
- **Docs stay true by a table and two commands.** The table maps each code area to the docs it must update in
  the same commit. `/update-docs` suggests which docs a recent change should update, and
  `/check-docs-drift` checks the docs against the code (`CONTRIBUTING.md#keeping-the-docs-true`).

## Look at this

- `CONTRIBUTING.md#keeping-the-docs-true`: the code-area to docs table.
- `.claude/commands/update-docs.md` and `.claude/commands/check-docs-drift.md`: the two commands.
- `Taskfile.yml` and `lefthook.yml`: the entry point and the hooks.
- `tests/Nightshift.Tests/TourTests.cs`: the guard that keeps this tour's references valid
  (`docs/project-tour/README.md#keeping-the-tour-true`).
- `docs/superpowers/plans/2026-12-04-nightshift-v0.md#build-order`: the order the slices were built in
  (history only).

## Why it matters

Docs that are a separate task fall behind. Putting them in the same commit as the change, with a table that
says which ones, and a test that fails on a broken reference, is how a tour like this one stays correct.
The test's limit is stated plainly: it catches broken references, not an answer that went stale while its
anchor still resolves, which is what `/check-docs-drift` is for (`docs/project-tour/README.md#keeping-the-tour-true`).

## Try it

```sh
npx task lint
```

No Docker needed. It runs `dotnet format --verify-no-changes` and the agent host and dashboard checks
(`README.md#tasks`). Then, in a Claude Code session in this repo, run `/check-docs-drift` and read what it
reports. It only reports; it asks before changing anything.

## Check yourself

- What does a commit message need? `Q-WORK-001`
- Why is the history linear? `Q-WORK-002`
- What runs before I push? `Q-WORK-003`
- Which docs do I update with a change? `Q-DOCS-003`

## End with

The last stop is your turn. Say `next` or run `/project-tour 11`.
