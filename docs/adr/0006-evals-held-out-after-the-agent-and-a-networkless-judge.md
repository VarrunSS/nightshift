# ADR 0006: Evals add the held-out tests after the agent finishes, and judge in a workbench with no network

## Status

Accepted (2026-12-04, slice 7). Builds on [ADR 0003](0003-trust-boundaries-and-separate-gatekeeper.md)
(the hardening floor and what runs where) and [ADR 0005](0005-host-mode-and-sandbox-mode.md) (the two
ways the agent phase runs).

## Context

An eval needs a score that an agent cannot raise by anything it does besides solving the issue. The
agent writes code, and so does the test run that judges it: the repo's own check and the hidden tests
execute the agent's work. Four things can go wrong. The agent could see the hidden tests (and fit
them). It could change them, or the contract and hooks that decide what is run. Its code could do
harm while the tests run, for example send something out, or leave a process behind that rewrites the
report. And the score could simply be what the agent says it did.

## Decision

1. **The held-out files enter the judge's request and no other.** The agent's workbench, prompt,
   environment, repo and input volume never hold one. They are copied into a fresh checkout by the
   judge, after the agent phase has ended. A test plants a sentinel string in a held-out file and
   checks every place the agent could see.
2. **The judge is a separate workbench, `eval`, with `network: none`.** `agent: none`, so no credential
   is passed. `network: none` is a new key of a workbench profile: Docker's `none` mode, a loopback
   interface and nothing else. `HardeningPolicy` accepts that one mode in place of
   `nightshift-wb-<workbench>` (with no endpoint) and keeps refusing `host`, `bridge` and
   `container:<id>`. The parser refuses it for `claude-code` and with `internal: false`.
3. **The score comes from what the judge measured**, never from `result.json`. The judge reads nothing
   from the agent but `shift.bundle`; the commands come from the case and from `.nightshift.yml` at the
   **base** commit. It verifies the bundle before any of its code runs, runs the repo's check on the
   agent's head in one checkout, then copies the held-out files into a second fresh checkout and runs
   the held-out command there.
4. **`judge.json` is allowed as an output file** (1 MiB) next to the four that exist. The runner parses
   it strictly and checks it against what it sent.
5. **Tampering is judged, not blocked.** A held-out path the agent wrote is overwritten, the contract
   edit has no effect, the hook is not run; `changed_files`, `touched_held_out` and `touched_contract`
   are recorded. The Gatekeeper's protected-path rules are not applied by an eval.
6. **The judge is a subcommand of the agent host** (`node main.js judge`), so the workbench image does
   not change, and the fake agent in sandbox mode is delivered as extra input files, so the image that
   is tested is the image that ships.

## Alternatives considered

- **`internal: true` for the judge.** Rejected: the container would still reach every other container
  on its network (the exposure test shows that is the model for `smoke`), and an eval's code is the
  agent's.
- **The held-out tests in the repo, hidden by the prompt.** Rejected: "the agent does not read it" is
  not a guarantee, and a file in the clone is in the agent's world.
- **Run the held-out tests in the agent's workbench after it finishes.** Rejected: that workbench has the
  model credential and a route out, and the agent's processes may still be alive in it.
- **Run the judge on the host.** Rejected: it would run the agent's code, and a held-out test, as the user.
- **A separate project for the judge** (.NET or a new image). Rejected as more moving parts for the same
  result; the agent host already has git, node and the output conventions, and the judge is about 450
  lines.
- **Install dependencies in the judge** (`commands.setup`). Not possible without a network. A case has to
  be dependency-free, which is a real limit on what can be evaluated (see Consequences).
- **Apply the Gatekeeper's protected paths in the eval.** Rejected: an eval measures what the agent did;
  whether it would have been allowed to merge is the Gatekeeper's question, tested there.

## Consequences

- A case cannot need a package install. That keeps the judge strong and the first case simple, and it
  rules out evaluating most real repos until a network-less way to supply dependencies (a prebuilt layer
  or a vendored cache) is designed. Not built.
- `network: none` is a general profile key. Anything else that runs untrusted code and needs no network can
  use it. The exposure test runs it like every other workbench.
- The sandbox's output allow-list grew by one name. `OutputArchiveReader` still refuses links, devices
  and traversal; any workbench may write `judge.json`, but only the eval runner reads it, and it is
  treated as untrusted.
- `SandboxRequest` gained optional `ExtraInputFiles` (regular files into the read-only input volume,
  paths validated). The Dispatcher never sets it.
- A held-out-aware agent is not defended against beyond the isolation above: a model that has seen the
  public case somewhere (a benchmark leaked into training data) is not detected.

## Not verified

The network-less judge was checked with one probe, not an adversary. The real `claude` has not been
through an eval. Only one case exists.
