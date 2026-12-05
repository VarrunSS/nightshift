# Stop 9: A real commit

About 15 minutes. This is the one stop where the tour may run a command itself, and only read-only
`git show` and `git log`.

## What it is

Three stories from this repo's own history, small to large. Commits are cited by subject and short SHA. Read
them with `git show` as you go.

**1. A small fix with its test: `20ed6cf` "Fix id patterns accepting a trailing newline".**

- The bug: in .NET a pattern ending in `$` also matches before a final `"\n"`, so `ShiftId.IsValid("abc\n")`
  accepted an id with a trailing newline (`docs/design.md#the-gatekeepers-checks`).
- The fix is one token per pattern, `$` to `\z`, in `src/Nightshift.Core/ShiftId.cs`,
  `src/Nightshift.Core/RepoContract.cs` and `src/Nightshift.Cli/RunLocalCommand.cs`.
- The test is in the same commit: `tests/Nightshift.Tests/AnchorTests.cs`, a theory that checks an id with a
  trailing `"\n"` or `"\r\n"` is refused. It covers `ShiftId`; the other patterns got the same one-token change.
- The commit also fixed a doc: `CONTRIBUTING.md` now says the Gatekeeper enforces the protected lists and where
  the default list lives (`CONTRIBUTING.md#nightshiftyml-the-repo-contract`). Tests and docs travel with the
  change (`CONTRIBUTING.md#a-good-pr`).

**2. A diagnosis story, config only: `dd5e341` "Fix the stack's .env leaking into every task".**

- The symptom: a Gatekeeper start-up test failed whenever a `.env` existed and passed when the tests ran
  without the Taskfile.
- The cause: `Taskfile.yml` loaded `.env` for every task, so `npx task test` ran with the stack's values in its
  environment. A placeholder `NIGHTSHIFT_ALLOWED_REPOS` added a repo to the Gatekeeper's allow-list in the test
  (`docs/design.md#start-up-checks`).
- The fix: load `.env` only in `db-up`. The stack tasks already pass it to `docker compose` with `--env-file`
  (`README.md#run-the-stack`).
- **It changed only `Taskfile.yml`, so there is no new test.** The commit message carries the reasoning
  instead, which is why `CONTRIBUTING.md#commit-messages` asks for the what and the why, not the how.

**3. One slice split across two commits: `98e6ece` and `c2ff422`.**

- Slice 4 had two halves. `98e6ece` "Add the Docker workbench sandbox and exposure test" is the backend, 4A:
  `DockerSandbox`, `HardeningPolicy`, the reaper, the agent host's sandbox mode, a conformance suite and the
  exposure test. `c2ff422` "Add the deploy stack and a durable Gatekeeper verdict store" is 4B: the compose stack,
  the three service images, the verdict store, the start-up checks and `ComposeTopologyTests`
  (`docs/design.md#not-verified` names them as slices 4A and 4B).
- Each commit carries its own tests and docs: `98e6ece` brought `docs/research/exposure.md` and ADR
  amendments, and `c2ff422` extended `docs/design.md` and the README.
- The repo's rule is that each commit builds and passes the checks on its own, and that its message is written
  for `main` (`CONTRIBUTING.md#linear-history`).

## Look at this

- `CONTRIBUTING.md#commit-messages`: the subject starts with a verb for the kind of change (`Fix`, `Add`),
  is imperative, and has no full stop. Check the three subjects above against it.
- `CONTRIBUTING.md#linear-history`: why the history reads in order, and why each commit stands alone.
- `tests/Nightshift.Tests/AnchorTests.cs`: the test from the first story.

## Why it matters

Small, ordered commits make a change easy to review and easy to revert, and the message is the record of why.
The second story shows a cause that only appeared under a particular environment, found by comparing a run
with the Taskfile and a run without it.

## Try it

```sh
git show 20ed6cf --stat
git show 20ed6cf -- tests/Nightshift.Tests/AnchorTests.cs
git show dd5e341
git log --oneline 98e6ece~1..c2ff422
git show 98e6ece --stat
git show c2ff422 --stat
```

All read-only. For the first command, check that a source file, a test and a doc all appear in the list.

## Check yourself

- Why do the id patterns end in `\z`? `Q-GATE-003`
- What is the commit message rule? `Q-WORK-001`
- Why is the history linear? `Q-WORK-002`

## End with

Next, the whole workflow. Say `next` or run `/project-tour 10`.
