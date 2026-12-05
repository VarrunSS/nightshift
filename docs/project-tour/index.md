# Tour index: where an answer lives

The tour uses this page to route a question to the doc sections that answer it. If a question matches
an entry in [faq.md](faq.md), the tour answers from the FAQ. If not, it answers only from the sections
named here, cites them, and says the answer is **not canonical** (see
[the same-answer promise](README.md#the-same-answer-promise)).

## Sources, and what is not one

- Sources are `docs/` and the root docs: [README](../../README.md), [CONTRIBUTING](../../CONTRIBUTING.md),
  [AGENTS](../../AGENTS.md) and [CONTEXT](../../CONTEXT.md).
- `docs/scratch/` is never a source (gitignored logs and working files).
- `docs/superpowers/plans/` is history: use it to say what was planned, never what the code does.

## I want to...

| I want to... | Read | Read when... |
|---|---|---|
| Know what Nightshift is | `docs/design.md#what-nightshift-is`, `README.md#nightshift` | You are new |
| Follow one issue from label to draft PR | `docs/design.md#walk-through-it`, `docs/design.md#the-flow-end-to-end` | You want the whole path in order |
| Know what is built and what is not | `docs/design.md#what-is-not-built`, `docs/design.md#pieces-and-where-they-live`, `CONTEXT.md#versions` | Before assuming a feature exists |
| Look up a term | `CONTEXT.md#language` | A word is unfamiliar |
| Set up my machine | `README.md#requirements`, `README.md#getting-started`, `CONTRIBUTING.md#setup` | First day |
| Find a task or command | `README.md#tasks`, `CONTRIBUTING.md#developer-experience` | You need the right `npx task` name |
| Understand the trust model | `docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#decision`, `docs/design.md#trust-boundaries` | A change touches who holds what |
| See who holds which credential | `docs/design.md#who-holds-what`, `docs/adr/0004-pluggable-agent-adapters-and-credential-references.md#decision` | You add a service or a token |
| See the threats and the accepted gap | `docs/adr/0003-trust-boundaries-and-separate-gatekeeper.md#threat-table`, `docs/roadmap/egress-control.md#egress-control` | You review security |
| Understand how work gets queued | `docs/design.md#intake-slice-5`, `docs/design.md#the-webhook-listener` | You touch intake |
| Understand the queue and its locks | `docs/adr/0002-postgres-queue-with-skip-locked.md#decision`, `docs/design.md#the-queue-and-the-dispatcher-slice-3` | You touch claims or leases |
| Understand the workbench | `docs/design.md#the-docker-sandbox-slice-4`, `docs/research/exposure.md#findings` | You touch the hardening floor |
| Understand the agent host | `docs/design.md#what-runs-today-host-mode-slice-1`, `docs/design.md#the-prompt`, `docs/design.md#the-guard-hook` | You touch the prompt or the adapter |
| Understand the rehearsal | `docs/design.md#the-rehearsal`, `CONTEXT.md#language` | You touch pre-push handling |
| Understand host mode vs sandbox mode | `docs/design.md#host-mode-and-sandbox-mode`, `docs/adr/0005-host-mode-and-sandbox-mode.md#decision` | You run `run-local` |
| Understand what the Gatekeeper checks | `docs/design.md#the-gatekeepers-checks`, `docs/design.md#the-verdict-store` | You touch publishing |
| Understand the dashboard | `docs/design.md#the-dashboard-slice-6`, `docs/design.md#the-dashboard-listeners-guard` | You touch the Api or the pages |
| Understand evals | `docs/design.md#evals-slice-7`, `docs/adr/0006-evals-held-out-after-the-agent-and-a-networkless-judge.md#decision`, `evals/README.md#a-case` | You write or run a case |
| Run the stack | `README.md#run-the-stack`, `docs/design.md#the-deploy-stack-slice-4` | You need Docker Compose |
| Know where research and decisions go | `AGENTS.md#research-flow`, `docs/research/README.md#flow`, `docs/roadmap/README.md#themes` | You have a finding or an idea |
| Know how to commit and open a PR | `CONTRIBUTING.md#commit-messages`, `CONTRIBUTING.md#linear-history`, `CONTRIBUTING.md#a-good-pr` | Before your first PR |
| Know which docs to update with a change | `CONTRIBUTING.md#keeping-the-docs-true` | Before you commit |
| Know what is still unverified | `docs/design.md#not-verified` | Before trusting a claim about real GitHub or the real `claude` |

## If nothing here covers it

Say the docs do not cover it, name the code area it concerns (see
`docs/design.md#pieces-and-where-they-live`) and suggest a docs issue. Do not answer from the code
or from general knowledge.
