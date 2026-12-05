# Stop 4: The trust model

About 15 minutes. First stop of the harness deep dive.

## What it is

- Nightshift runs a program that reads text an outsider may have written (an issue), edits code an
  outsider may have written (the target repo) and holds a model credential, on a machine that can reach
  Docker and GitHub. A label from a human is the only gate on the work starting. If one part is fooled,
  the damage should stop there (`docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#context`).
- **Three parties, three credentials.** The Dispatcher has the GitHub read token, the workbench has the
  model credential, and the Gatekeeper has the GitHub write token. Nothing any of them is sent is trusted
  without a check made by someone else
  (`docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#decision`, `docs/design.md#trust-boundaries`).
- **Untrusted:** the issue text, the target repo's contents and the agent's output. Each is checked by
  something that does not depend on it (`docs/design.md#trust-boundaries`).
- **The Gatekeeper is a separate service.** A compromised Dispatcher cannot push, and a compromised
  workbench cannot reach either (`docs/design.md#trust-boundaries`).
- **Pull, don't push.** The workbench has no route to the Gatekeeper. The Dispatcher reads the output
  from the stopped container and sends it over a key-authenticated network
  (`docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#amendments-from-the-review`).
- **Fresh read.** The prompt is built from the issue as the Dispatcher read it at claim time, never from
  the webhook's text, and an issue edited after the label event is skipped
  (`docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#amendments-from-the-review`).
- **An accepted gap:** the workbench has open egress and holds the model token, so a compromised agent can
  leak it. The mitigations are to trust only owner-approved issues, rotate the token, and add an egress proxy
  later (`docs/design.md#trust-boundaries`, `docs/roadmap/egress-control.md#egress-control`).

## Look at this

Docs first:

- `docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#threat-table`: each attacker, what controls
  them, and the gap the review found.
- `docs/design.md#who-holds-what`: the table of which service holds the Docker socket and each secret.
- `docs/adr/0004-pluggable-agent-adapters-and-credential-references.md#decision`: config holds credential
  names and references, never values.
- `docs/research/trust-boundaries-review.md`: the review the ADR's ten amendments came from
  (`docs/research/README.md#index`).

Then where it lives in code: `deploy/compose.yaml` (which service gets which secret and network),
`tests/Nightshift.Tests/Deploy/ComposeTopologyTests.cs` (the topology test behind `npx task stack-check`;
`README.md#tasks`), `src/Nightshift.Sandbox/Docker/HardeningPolicy.cs` and `nightshift.yml` (the workbench
profiles).

## Why it matters

The costs of the design are stated in the ADR: more moving parts than one worker, in return for a
compromise of the Dispatcher or the workbench not being able to push, and a compromise of the Gatekeeper
not being able to reach a model credential or run agent code
(`docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#consequences`). The guard hook and the
rehearsal are a convenience, not a boundary, and the Gatekeeper does not rely on them
(`docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#consequences`). When you change a service,
ask which of the three parties holds what afterwards.

## Try it

None: this stop is reading. Open the threat table and pick the row for a compromised agent. Find, in
`docs/design.md#who-holds-what`, which secrets that agent could reach, and in
`docs/roadmap/egress-control.md#egress-control` what would close the gap that remains.

## Check yourself

- Why is the Gatekeeper a separate service? `Q-TRUST-001`
- Who holds which credential? `Q-TRUST-002`
- Which three things are untrusted? `Q-TRUST-003`
- What gap is accepted, and what lessens it? `Q-TRUST-004`
- Why does the workbench have no route to the Gatekeeper? `Q-TRUST-006`

## End with

Next, how work gets into the queue. Say `next` or run `/project-tour 5`.
