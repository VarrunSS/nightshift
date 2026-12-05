---
description: Check the docs against the code (not the deployed stack) and report drift
argument-hint: [optional area, such as gatekeeper or tour]
---

# /check-docs-drift

**What this checks:** the docs against the code in this repo. It does **not** check the deployed stack, a
running container or any real GitHub state: that is a different question, and nothing here has been run
against real GitHub (`docs/design.md#not-verified`).

You only look and report. You change nothing until the user chooses.

The argument is: $ARGUMENTS (an optional area to focus on; check everything if it is empty).

## Checks

Sources are `docs/` and the root docs (`README.md`, `CONTRIBUTING.md`, `AGENTS.md`, `CONTEXT.md`). Never
`docs/scratch/`. `docs/superpowers/plans/` is history: skip it.

1. **Cited paths exist.** Every repo path in backticks or a link in the docs.
2. **Task names are real.** Every `npx task <name>` is a non-internal task in `Taskfile.yml`.
3. **The ADR index matches the ADR files.** The table in `docs/design.md#adrs-and-research` and the list in
   `README.md#docs` against `docs/adr/*.md`.
4. **Every `path#anchor` resolves,** by GitHub's slug rules: lowercase, punctuation and backticks dropped, spaces
   to hyphens, `-1` for a repeated heading.
5. **The "built" rows match the code.** For each row of `docs/design.md#pieces-and-where-they-live` marked built,
   its path exists and holds code. Check `docs/design.md#what-is-not-built` the other way: nothing listed there
   should exist already.
6. **Cited commit SHAs exist.** For each short SHA in `docs/project-tour/`, `git show --stat <sha>` finds it and its
   subject still matches the one the stop quotes. A shallow clone cannot do this, which is why `TourTests` does not.
7. **No FAQ entry's source changed after the FAQ did.** Get the FAQ's last commit with
   `git log -1 --format=%H -- docs/project-tour/faq.md`. For each `path` in an entry's Sources, list commits to
   it since then with `git log --oneline <sha>..HEAD -- <path>`. Each hit is an entry to re-read. Retired entries
   are skipped.
8. **Claims against code, spot check.** Pick the entries and stops that cite a section of `docs/design.md`, read the
   section and the code it names, and note any number, name or behaviour that no longer matches (for example a
   timeout, a port, a header name or a list of checks).

`TourTests` (`tests/Nightshift.Tests/TourTests.cs`) already fails on checks 1, 2 and 4 for the tour, the three
command files, the README, CONTRIBUTING and AGENTS. This command goes wider and covers what a shallow CI checkout
cannot.

## Report

List the findings grouped by check, each with the file, the line or section, what disagrees and what the fix
would be. If there are none, say "no drift found" and list which checks you ran and which you could not.

Then ask with AskUserQuestion, per finding or group: **fix now**, **open an issue** (the GitHub repo is not
created yet, so write the issue text for the user to file later: `docs/agents/issue-tracker.md#issue-tracker-github`),
or **ignore with a reason**. For a fix, show the exact edit and wait for approval before making it. A fix to an FAQ
answer changes text that is meant to stay identical, so say so first.

## Rules

- Never fill a gap from general knowledge: a claim is wrong only if a doc or the code shows it.
- Do not touch `.claude/` without the user's explicit say-so.
- Run no command other than read-only `git`, and reads of files.
