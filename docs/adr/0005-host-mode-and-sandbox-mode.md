# ADR 0005: Offer host mode for the owner's own trusted work and sandbox mode for everything else

## Status

Accepted (2026-12-04). Narrowed by [ADR 0003](0003-trust-boundaries-and-separate-gatekeeper.md),
amendment 5. Amended (slice 1): host mode is built as `run-local` starting the agent host as a plain
child process, not as a `HostSandbox` behind `ISandbox`. Amended (slice 4A): sandbox mode is built as
`DockerSandbox`, and the agent host has a sandbox mode of its own (below). Credentials are in
[ADR 0004](0004-pluggable-agent-adapters-and-credential-references.md).

## Context

The owner has only a Claude subscription. Claude Code can use the login already on the machine, or
a token from `claude setup-token`. Getting the agent host, the rehearsal and the bundle working
does not need a container, and building the sandbox first would delay the first real feedback for
weeks. Host mode also removes the sandbox's value: the agent runs as the user, with everything
the user can reach.

## Decision

- **Host mode** runs the agent as the current user with the user's own `claude` login. It is
  implemented as `HostSandbox` behind the `ISandbox` interface, and used by
  `nightshift run-local --repo <path> --issue <file>`. It is for an **owner-written issue file**
  on a repo the owner trusts. It is the first working path (slice 1) and needs no API key.
- **Sandbox mode** runs the agent in a Docker workbench with the hardening floor, using
  `CLAUDE_CODE_OAUTH_TOKEN` from `claude setup-token`, referenced as
  `env:CLAUDE_CODE_OAUTH_TOKEN`. It is the only mode the queue uses by default.
- **The queue refuses host mode** unless a repo is explicitly marked owner-trusted, so an issue
  from anyone else can never reach an agent running as the user (ADR 0003, amendment 5).
- **The agent host is the same in both modes.** Only where it runs and which credential it holds
  differ, so most of the system is tested in host mode before the sandbox exists.
- **The token is never committed and never handled by an agent.** The owner generates it and
  supplies a reference.

## Amended (2026-12-04, slice 4A)

- **`NIGHTSHIFT_MODE=sandbox`** is a mode of the agent host. It reads `/etc/nightshift/input.json` and a
  bare clone at `/etc/nightshift/repo.git`, clones that locally into `/workspace/repo` (`--no-hardlinks
  --no-recurse-submodules`, empty template), checks out `base_sha`, and then proceeds as in host mode.
  It refuses `auth: host-login`: the login of a person is never in a workbench. Host mode is unchanged.
- The Dispatcher's clone is shallow (depth 50), and git refuses to push from a shallow repo into a
  fresh bare repo, so the rehearsal's sink sets `receive.shallowUpdate=true`. This fixed a real failure
  seen in the first end-to-end run; it applies in both modes.
- `Dispatcher:Sandbox` is `docker` (the default) or `fake`. `fake` is refused outside the `Testing`
  environment, so a real install cannot run without a sandbox.
- The image reference printed by `images/workbench/build.sh` is a *local* image id
  (`nightshift-workbench@sha256:<id>`). It passes the digest rule and cannot be moved under a running
  install, but it is not a registry digest, and nothing is pushed.

## Consequences

- The first working path arrives early and uses what the owner already has.
- Two backends to keep behaving the same. The `ISandbox` tests run against both where they can.
- Host mode must be documented as unsafe for untrusted repos wherever it is mentioned. The README
  and `docs/design.md` do so.
- Host mode shows the agent's behaviour on a real repo but proves nothing about the sandbox. The
  exposure test (slice 4) covers that separately.

## Not verified

- That `claude -p` on a local login behaves like it does with a `setup-token` token.
- That the Claude CLI runs under a read-only root with a tmpfs `HOME`, a non-root uid and managed
  settings on Docker Desktop for Windows. Slice 1b exists to find out.
- That a `setup-token` token can run unattended without a rate limit that stalls the queue.
