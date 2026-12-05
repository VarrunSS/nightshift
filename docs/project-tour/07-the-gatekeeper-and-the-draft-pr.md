# Stop 7: The Gatekeeper and the draft PR

About 15 minutes. Harness deep dive.

## What it is

- **The Gatekeeper** is a separate .NET service and the only holder of the GitHub write token. It is not
  reachable from a workbench (`CONTEXT.md#language`).
- **It trusts nothing the workbench said** about repo, base, head, refs, commit count, status, summary, the
  contract or the gitleaks config. It takes the bundle bytes plus metadata from the database
  (`docs/design.md#the-gatekeepers-checks`).
- **`BundleVerifier` refuses unless every check holds:** well-formed ids, the repo on the Gatekeeper's own
  allow-list, a real base, a bundle with exactly one ref that passes `fsck`, a head that descends from the base
  with a commit count in range, a `result.json` that agrees on the base SHA, the contract read from the base
  SHA, no protected path touched, and no secrets found by gitleaks. It collects every reason it finds
  (`docs/design.md#the-gatekeepers-checks`).
- **The id patterns end in `\z`.** In .NET `$` also matches before a trailing newline
  (`docs/design.md#the-gatekeepers-checks`). Stop 9 shows the commit that fixed this.
- **Then `Publisher`** pushes `nightshift/<shift-id>` with no force, reuses the branch at the same commit on a
  retry, and asks for a draft PR through Octokit with `Draft = true` and `MaintainerCanModify = false`
  (`docs/design.md#the-gatekeepers-checks`).
- **PR text is sanitised.** The title is `Nightshift: resolve #<n>` and never contains agent text. The body's
  agent summary is cleaned: `@mentions` broken, closing keywords for other issues removed, code fences defused
  (`docs/design.md#the-gatekeepers-checks`).
- **There is no merge, close, force or branch-delete code,** and a test scans the source for those words
  (`docs/design.md#the-gatekeepers-checks`).
- **Verdicts are kept per shift attempt,** so a retry gets the answer already given. The first write wins, and a
  corrupt file is an error, never "none" (`docs/design.md#the-verdict-store`).
- **Start-up checks** stop the service outside Development if gitleaks is missing or too old, the config is
  missing, the write token is unset or the store is unreadable (`docs/design.md#start-up-checks`).

## Look at this

Docs first: `docs/design.md#the-gatekeepers-checks`, `docs/design.md#the-verdict-store`,
`docs/design.md#start-up-checks` and `CONTRIBUTING.md#nightshiftyml-the-repo-contract` (the repo contract's
`protected` lists).

Then in code:

- `src/Nightshift.Gatekeeper/BundleVerifier.cs`: the checks.
- `src/Nightshift.Gatekeeper/ProtectedPaths.cs`: the default protected list.
- `src/Nightshift.Gatekeeper/Publishing/OctokitPullRequests.cs`: where `Draft` and `MaintainerCanModify` are set.
- `src/Nightshift.Gatekeeper/FileVerdictStore.cs` and `src/Nightshift.Gatekeeper/StartupChecks.cs`.
- `tests/Nightshift.Tests/Gatekeeper/NoMergeOrForceTests.cs`: the scan for merge and force code.

## Why it matters

This is the last gate before a human sees agent work, and it runs on a clone it made itself, with git hooks
off. It does not run the repo's hooks at all, which is why the rehearsal's hooks and the guard are
conveniences and this is the real check (`docs/design.md#the-rehearsal`). It has still **never pushed to real
GitHub or run the real gitleaks outside a container**: it is tested against local bare repos, a fake scanner
and a fake GitHub (`docs/design.md#not-verified`).

## Try it

```sh
dotnet test tests/Nightshift.Tests --filter "FullyQualifiedName~Nightshift.Tests.Gatekeeper"
```

No Docker needed. The real-gitleaks test (`Category=Tool`) runs only if `gitleaks` is on your PATH and is
skipped otherwise (`README.md#tasks`). Open `tests/Nightshift.Tests/Gatekeeper/AttackTableTests.cs` to see the
attacks the verifier is tried against.

## Check yourself

- What does the Gatekeeper check? `Q-GATE-001`
- Why draft PRs only, and never merge or force-push? `Q-TRUST-005`
- Why do the id patterns end in `\z`? `Q-GATE-003`
- What does the draft PR contain? `Q-GATE-002`

## End with

Next, how you watch it and how it is measured. Say `next` or run `/project-tour 8`.
