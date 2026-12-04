# Design roadmap

Where Nightshift might go after v0: direction that is not settled enough for an
[ADR](../adr/) and is not cut into issues yet. None of it is built.

- **ADRs** record decisions. **Issues** hold work. **This roadmap** holds the direction in
  between.
- When a theme turns into an issue or an ADR, link it from the theme and trim what it now covers.
- When grooming or designing, check the relevant theme. If a change goes against it, say so.

Status: **Idea** (talked about) · **Shaping** (someone is exploring) · **Backlog** (has an issue) ·
**Decided** (has an ADR)

## Terms

"Harness" gets used for several things. In this roadmap it means one thing:

| Term | Means | In Nightshift |
|---|---|---|
| **Agent** | The coding agent program that does the work. Off the shelf. | Claude Code first, behind an adapter |
| **Model** | The LLM the agent calls. Chosen with the agent and its credentials. | Whatever the adapter's auth mode reaches |
| **Harness** | Everything around the agent that makes it likely to succeed: context and loops. | Nightshift builds and runs it |
| **Context** | What primes the agent. Advisory: the agent can read it and still ignore it. | The fenced prompt, the repo's docs |
| **Loop** | A check wired so that failing it goes back to the agent. Enforcing. | The rehearsal's pre-push hooks |
| **Inner loop** | Answers while the agent can still fix the work. | The rehearsal, up to three attempts |
| **Outer loop** | Answers after the work has shipped, so it can only change the next piece of work. | Nothing yet |

## Themes

| Theme | Status | Related |
|---|---|---|
| [Egress control](egress-control.md) | Idea | ADR 0003 (the accepted egress gap) |
| [More agents](more-agents.md) | Idea | ADR 0004 |
| [Kubernetes](kubernetes.md) | Idea | ADR 0005 |
| [Inner-loop judges](inner-loop-judges.md) | Idea | the rehearsal in [design](../design.md#the-rehearsal) |
