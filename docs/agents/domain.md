# Domain docs

How agents and engineering skills should read this repo's domain documentation before they work
on the code.

## Before exploring, read these

- **`CONTEXT.md`** at the repo root: the versions and the glossary.
- **`docs/adr/`**: read the ADRs that touch the area you are about to change. ADR 0003 (trust
  boundaries) applies to almost everything.
- **`docs/design.md`**: how the pieces fit, and which of them are built. Check its **What is not
  built** table before assuming something exists.

If one of these does not exist yet, carry on without it. Don't flag its absence.

## File structure

This is a single-context repo:

```
/
├── CONTEXT.md
├── docs/
│   ├── design.md
│   ├── adr/
│   │   ├── 0001-csharp-typescript-angular.md
│   │   └── 0003-trust-boundaries-and-separate-gatekeeper.md
│   └── roadmap/
└── src/
```

## Use the glossary's vocabulary

When your output names a domain concept (an issue title, a refactor proposal, a test name, a
commit message), use the term as `CONTEXT.md` defines it. Don't drift to a synonym the glossary
says to avoid: a *shift*, not a "job"; the *Gatekeeper*, not "the
pusher".

If the concept you need is not in the glossary, either you are inventing language the project
does not use (reconsider) or there is a real gap. Add the term to `CONTEXT.md` in the same change
and say so.

## Flag ADR conflicts

If your output contradicts an existing ADR, say so instead of quietly overriding it:

> _Contradicts ADR 0003 (the Gatekeeper is the only holder of the write token), but worth
> reopening because..._

An ADR is changed by a new ADR or a dated amendment in its Status section, never by editing it
silently.

## Never describe the plan as the product

The v0 slices are built, but some pieces are still planned and none has run against real GitHub yet.
Don't write docs, comments or PR text that say a planned piece exists. Check `docs/design.md`, "What
is not built" and "Not verified".
