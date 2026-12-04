# More agents

**Status:** Idea (after v0) · **Related:** [ADR 0004](../adr/0004-pluggable-agent-adapters-and-credential-references.md)

- **Why:** the owner has only a Claude subscription today, but the agent CLI most worth running
  will change, and other people have other keys. The adapter interface and credential references
  exist so a swap is a config change.
- **Direction:** a second adapter (candidates: Codex, OpenCode) written to see whether the
  `AgentAdapter` interface fits or left something out. An adapter declares its credential slots
  and auth modes, so the fail-closed check comes from its declaration.
- **Open questions:** how each CLI reports completion, a transcript and token usage; whether each
  honours a managed-settings guard hook, or needs its own; which model credentials a gateway
  adapter could share.
- **Not before:** the first working path in slice 1, since one adapter cannot show what the
  interface is missing.
