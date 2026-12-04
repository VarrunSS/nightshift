# Research

Findings, reviews and spikes that informed a decision. What goes here is the reasoning: what was
asked, what was found, what is still not verified. The settled outcome does not live here, it
becomes an [ADR](../adr/).

## Flow

1. A question needs an answer before a decision can be made. Open an issue.
2. Commit the findings as `docs/research/<topic>.md`. Rough notes go in `docs/research/notes/`.
   Say what you checked and what you did not.
3. Write the outcome as an ADR in `docs/adr/` and link the research from its Status section.
4. Close the issue. Findings that live only in an issue body are lost.

Temporary working files belong in `docs/scratch/` (gitignored), not here.

## Index

- [trust-boundaries-review.md](trust-boundaries-review.md): a review of the first design before
  any code. Its outcomes are in [ADR 0003](../adr/0003-trust-boundaries-and-separate-gatekeeper.md)
  and [ADR 0002](../adr/0002-postgres-queue-with-skip-locked.md).
- [exposure.md](exposure.md): what a shift can see and reach from inside a workbench, measured by the
  exposure test, and the gaps that are known and accepted. Outcomes are in
  [ADR 0003](../adr/0003-trust-boundaries-and-separate-gatekeeper.md) (amended in slice 4A).
