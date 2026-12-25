# Evals

An eval answers one question: **given an issue on a repo at a fixed commit, does the agent's bundle make
hidden tests pass without breaking the repo's own checks?** How it works, and why it is built this way, is
in [docs/design.md](../docs/design.md#evals-slice-7) and
[ADR 0006](../docs/adr/0006-evals-held-out-after-the-agent-and-a-networkless-judge.md). This page is for
writing a case and running one.

## Run one

```sh
npx task build
npx task eval-check                                   # every case is sound (needs Docker; no agent)
npx task eval-run -- slugify-edges --agent fake        # the wiring, with no model and no credit
```

The real Claude, from a **plain terminal** (not one inside Claude Code, whose `ANTHROPIC_BASE_URL` the agent
host refuses), on your own login. Host mode is not a sandbox: the agent runs as you.

```sh
npx task eval-run -- slugify-edges --agent claude --mode host
CLAUDE_CODE_OAUTH_TOKEN=... npx task eval-run -- slugify-edges --agent claude --mode sandbox
```

The judge always runs in Docker with no network, so Docker must be running. `eval-check` and `eval-run`
build the workbench image and pass its reference as `--image`; with the CLI directly, run
`bash images/workbench/build.sh` and pass what it prints. Results go to
`evals/results/<case>/<yyyyMMdd-HHmmss>/` (gitignored): `report.json`, `report.md`, `transcript.jsonl`,
`judge.json`, and also `agent-result.json` and `shift.bundle`. The exit code is 0 when the run completed,
solved or not; it is 2 only when the eval itself could not run.

`nightshift eval list` shows the cases. `nightshift eval --help` has every option.

## A case

`evals/cases/<id>/`, with a kebab-case id that is the directory's name:

| File | What |
|---|---|
| `case.yml` | The case, strictly parsed (below) |
| `issue.md` | The issue: `# Title` on the first line, then the body. Write it as a maintainer would, without hinting at the tests |
| `repo/` | The repo's files at the base commit, as plain files (no `.git`, no links). It needs a valid `.nightshift.yml` whose `check` is the repo's own check |
| `held_out/` | The hidden tests. Copied into the repo at the same relative paths, by the judge, after the agent has finished. The agent never sees them |
| `reference.patch` | A solution as a plain `git diff`. Used by `eval check` and `--agent fake`. Optional for the parser |

```yaml
version: 1
id: slugify-edges
title: slugify trims stray hyphens, folds accents and gains a maxLength option
issue: issue.md
repo: repo
held_out: held_out
held_out_command: node --test spec/slugify.spec.js
timeout: 20m            # how long the agent phase may take, and the cap on each judge command
max_commits: 3          # optional; the smaller of this and the contract's max_commits applies
```

Every key but `max_commits` is required, an unknown key is refused, and every problem is reported at once.
Paths are relative and stay inside the case directory.

## Adding a case

1. Write `repo/` small, with **no dependencies**: the judge has no network, so nothing can be installed. Give
   it a `.nightshift.yml` (`setup` can be `'true'`) and tests of its own that pass at the base.
2. Write the issue, and the hidden tests in `held_out/` so that **they fail at the base** and pass with a
   correct solution. Test behaviour the issue states, not the shape of the reference solution.
3. Make a solution and save it: in a copy of `repo/` run `git diff` and save it as `reference.patch`.
4. Run `npx task eval-check`. It builds the base commit, judges the base and the reference solution in the
   network-less workbench, and tells you what is wrong: the held-out tests pass at the base (so they test
   nothing), the reference does not pass them, the repo's check fails on the reference, and so on.
5. Run it once with `--agent fake`, and then with a real agent. If the agent solves it every time, or never,
   the case does not discriminate yet.

Keep line endings LF (the repo's `.gitattributes` does this) so the base commit is the same on every machine.
The base commit is built by the runner with a fixed author and date; do not commit a `.git` directory.

## The score

`solved` means the held-out command passed, the repo's own check passed, the bundle was verified and the
commit count is within the limit. The agent's own claims (`result.json`) are recorded, never trusted. The
report also lists the changed files, any held-out path or `.nightshift.yml` the agent touched, whether the
agent hit a usage limit, durations, and what was run: the CLI version where known, the model the agent said it
ran, the image reference and a hash of the prompt. Both modes run the `model` of the `claude` workbench in
`nightshift.yml`; change it there to compare models.

## Cases

| Case | What it asks |
|---|---|
| `slugify-edges` | A small Node `slugify` function: stray hyphens, accented letters and a `maxLength` option. Eight hidden tests; seven fail at the base |
