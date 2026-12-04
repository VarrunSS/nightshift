# ADR 0004: Plug agents in through adapters, and resolve credentials by reference at deploy time

## Status

Accepted (2026-12-04). Builds on the fail-closed checks in
[ADR 0003](0003-trust-boundaries-and-separate-gatekeeper.md), amendment 3. Modes are in
[ADR 0005](0005-host-mode-and-sandbox-mode.md).

## Context

The owner has a Claude subscription and no API key, so Claude Code with a subscription token is
the first agent. Other people have other keys, and the best agent CLI will change. If Claude's
names and variables are written through the code, a swap becomes a rewrite, and a mistake can
silently bill the wrong account.

## Decision

- **An `AgentAdapter` interface,** one implementation per agent CLI. `claude-code` is the first.
  An adapter builds the command line, parses the CLI's output into a transcript and an exit
  reason, and declares its **credential slots and auth modes**. For example `claude-code` accepts
  `subscription` (`CLAUDE_CODE_OAUTH_TOKEN`) or `api-key` (`ANTHROPIC_API_KEY`). A later `codex`
  adapter could accept `OPENAI_API_KEY`, and an `opencode` adapter a gateway URL and key.
- **A workbench profile** in `nightshift.yml` names an adapter, an auth mode and the credential
  **names** to pass (`credentials: [...]`). Names only, never values.
- **Deployment maps each name to a reference,** resolved when the stack starts and passed only to
  the child process that needs it. Forms: `env:NAME` (the process environment), `file:/path` (a
  mounted secret), `user-secrets:KEY` (.NET user-secrets, development only) and, later, a vault.
- **Fail closed on mismatch.** The agent host refuses to start if the variables it sees do not
  match the profile's auth mode. A `subscription` profile refuses to run while `ANTHROPIC_API_KEY`
  is set, so a run cannot silently bill another account. It also refuses base-URL and
  alternate-provider variables (such as `ANTHROPIC_BASE_URL`), which could redirect the token.
- **The GitHub tokens use the same mechanism.** The read token belongs to the Dispatcher and the
  write token to the Gatekeeper. Neither is ever passed to a workbench.
- **No credential value is ever logged,** put in an error message or rendered in config output.
  Only references and names are printed.

## Consequences

- Changing the key, the provider or the agent is an edit to `nightshift.yml`, not a code change,
  once the adapter exists.
- Each new adapter must say what it needs, so the fail-closed check can be written from its
  declaration instead of by hand.
- The adapter interface is designed with one implementation. It may need to change when the
  second agent shows what it left out.
- A `subscription` token is a long-lived secret in the process environment of an untrusted
  workbench. That is the accepted gap in ADR 0003.

## Not verified

- Whether the interface fits a second agent. Only `claude-code` is planned for v0.
- How `claude -p` behaves when both `CLAUDE_CODE_OAUTH_TOKEN` and an existing login are present.
- How a `file:` reference is handed to a container without a bind mount.
- Whether Anthropic's terms allow running a subscription token in unattended automation like this.
  Check them before relying on sandbox mode.
