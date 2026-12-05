# Stop 8: Dashboard and evals

About 15 minutes. Harness deep dive.

## What it is

**The dashboard**

- An Angular app that the Api serves, plus a JSON API and a server-sent event stream, all on the dashboard
  listener (`127.0.0.1:8080`). It lets the owner watch shifts, enqueue and cancel
  (`docs/design.md#the-dashboard-slice-6`).
- **The Api reads only Postgres.** It never reads GitHub and never talks to the Dispatcher, so every fact on a
  page was written to the database first (`docs/design.md#the-dashboard-slice-6`).
- **Every request passes a guard** in order: a `Host` allow-list (421, against DNS rebinding), a bearer token
  (401), and JSON-only writes (415). There is no CORS and no cookie
  (`docs/design.md#the-dashboard-listeners-guard`).
- **The stream uses `fetch`, not `EventSource`,** because the token is bearer only and `EventSource` cannot set
  headers (`docs/design.md#sse-get-apiv1stream`).
- **The token lives in `sessionStorage`.** Any script in the page could read it, which is the weakest part of
  the design and is accepted for a loopback-only listener
  (`docs/design.md#token-handling-and-its-trade-off`).
- **Agent text is rendered as text only,** and `npm run lint` fails on `innerHTML` and similar
  (`docs/design.md#the-source-rules`).

**Evals**

- An eval answers one question: given an issue on a repo at a fixed commit, does the agent's bundle make hidden
  tests pass without breaking the repo's own checks? (`evals/README.md#evals`; `docs/design.md#evals-slice-7`).
- **Two phases:** the agent works on the issue, then a judge scores its bundle with tests the agent never saw
  (`docs/design.md#evals-slice-7`).
- **The held-out tests are added only after the agent finishes.** The agent's workbench, prompt, repo and input
  never hold one (`docs/design.md#evals-slice-7`, `docs/adr/0006-evals-held-out-after-the-agent-and-a-networkless-judge.md#decision`).
- **The judge has no network at all:** the `eval` workbench uses `network: none`, because the code under test is
  the agent's and `internal: true` would still reach other containers
  (`docs/design.md#evals-slice-7`).
- **The score comes from what the judge measured,** never from the agent's own `result.json`
  (`docs/adr/0006-evals-held-out-after-the-agent-and-a-networkless-judge.md#decision`).
- **One case exists, `slugify-edges`, and only the fake agent has been through it**
  (`evals/README.md#cases`, `docs/design.md#not-verified`).

## Look at this

Docs first: `docs/design.md#the-dashboard-slice-6`, `docs/design.md#evals-slice-7`,
`docs/adr/0006-evals-held-out-after-the-agent-and-a-networkless-judge.md#alternatives-considered` and
`evals/README.md#a-case`.

Then in code:

- `src/Nightshift.Api/Dashboard/DashboardGuard.cs`: the guard.
- `dashboard/src/app/core/stream.service.ts` and `dashboard/scripts/check-source.mjs`: the `fetch` stream and
  the source rules.
- `src/Nightshift.Cli/Evals/EvalRunner.cs`: the two phases; `agent-host/src/judge.ts`: the judge.
- `evals/cases/slugify-edges/`: the one case.

## Why it matters

Both are about not taking an output on faith. The dashboard treats everything the agent wrote as hostile text.
The eval gives a change to the prompt, the model, the CLI version or the guard something to be compared on
(`docs/design.md#evals-slice-7`).

## Try it

```sh
npx task lint-dashboard
npx task eval-check
```

`lint-dashboard` needs no Docker: it runs the source rules and their tests. `eval-check` **needs Docker** and
the first run builds the workbench image, so it takes a while. It proves each case is sound with no agent: the
base fails the held-out tests and the reference solution passes them (`README.md#run-an-eval`).

## Check yourself

- Why `fetch` and not `EventSource`? `Q-DASH-001`
- Where does the dashboard keep its token, and what is the trade-off? `Q-DASH-002`
- Why do the held-out tests arrive after the agent? `Q-EVAL-001`
- Why does the judge have no network? `Q-EVAL-002`

## End with

Next, a real commit from this repo. Say `next` or run `/project-tour 9`.
