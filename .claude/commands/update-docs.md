---
description: Suggest which docs a recent change should update, then edit them after you approve
argument-hint: [number of recent commits, default 5]
---

# /update-docs

You are helping the user bring the docs up to date after a change. Look first, suggest, and edit nothing
until the user approves.

The argument is: $ARGUMENTS (a number of recent commits; use 5 if it is empty).

## Steps

1. Look at what changed, from the user's own terminal state:

   ```sh
   git status --short
   git log --oneline -n <N>
   git diff --name-only HEAD~<N>
   ```

   Include uncommitted files from `git status`. If there are fewer than N commits, use as many as exist.

2. Map the changed paths to docs with the table in `CONTRIBUTING.md#keeping-the-docs-true`. Read that section
   fresh; do not work from memory. A path the table does not name needs no doc, unless it adds a term, a built
   piece or a decision.

3. For each doc the table names, read the cited section and say whether the change makes it wrong or incomplete.
   Do not propose an edit to a section the change does not touch.

4. Check the project tour. For every `path#anchor` of a section you would change, search `docs/project-tour/`
   for it. List each FAQ entry and stop that cites it, because their text may now be out of date.

5. Present the findings with AskUserQuestion: what changed, which docs and tour files you suggest updating and
   why, and let the user choose which to update.

6. For each chosen doc, show the exact edit, wait for approval, then make it. Keep the doc's existing style.
   If an edit changes an FAQ answer, say so: an FAQ answer's text is meant to stay identical, so changing it is
   a deliberate act. Never reuse a retired id.

7. Finish by reminding the user to commit the doc changes in the same commit as the code
   (`CONTRIBUTING.md#a-good-pr`) and to run `npx task test-short`, which includes `TourTests`.

## Rules

- Sources are `docs/` and the root docs. Never `docs/scratch/`. `docs/superpowers/plans/` is history and is not
  updated to match the code.
- Never describe a planned feature as built (`docs/agents/domain.md#never-describe-the-plan-as-the-product`).
- Do not touch `.claude/`: it is on the Gatekeeper's protected list, so routine docs updates must never need it.
- Run no command other than the read-only `git` ones above.
