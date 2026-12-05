# Stop 5: How work arrives

About 15 minutes. Harness deep dive.

## What it is

- There are three ways in: the webhook, the poller and `nightshift enqueue`. All three insert one queue row
  through one intake service (`docs/design.md#intake-slice-5`).
- **The allow-list.** `poller.repos` in `nightshift.yml` lists the repos Nightshift accepts work for, from
  every intake path. An issue of a repo that is not listed is refused and logged, and the Dispatcher checks
  the list again at claim time (`docs/design.md#the-allow-list-and-the-intake-service`).
- **Intake queues identifiers only:** a repo, an issue number and a label event or delivery id, never the
  issue's text (`CONTEXT.md#language`).
- **The webhook** is `POST /webhook/github` on its own port, 8081. Checks run cheapest first and nothing is
  parsed before the signature is verified: the HMAC is taken over the raw body bytes and compared in
  constant time (`docs/design.md#the-webhook-listener`).
- **The poller** is the fallback if a delivery is missed. It runs in the Dispatcher, which holds the read
  token, on the `poller.cron` schedule (`docs/design.md#the-poller`).
- **The queue is Postgres.** A claim takes an advisory lock and then claims one row at a time with
  `FOR UPDATE SKIP LOCKED`, so the global, per-repo and per-account caps are exact. A unique index allows one
  active shift per issue (`docs/adr/0002-postgres-queue-with-skip-locked.md#decision`).
- **A lease, not a long transaction.** A claim sets a 90 second lease, the Dispatcher renews it every 20
  seconds, and a reaper requeues an expired shift with backoff, up to 3 attempts
  (`docs/design.md#the-queue-and-the-dispatcher-slice-3`).
- **Readiness is re-checked** with the read token before anything runs: open, not a pull request, still
  labelled, repo allow-listed and not edited after the label event (`docs/design.md#walk-through-it`).

## Look at this

Docs first: `docs/design.md#intake-slice-5`, `docs/adr/0002-postgres-queue-with-skip-locked.md#decision`
and `docs/design.md#one-label-event-three-paths` (how one approval cannot run twice).

Then in code:

- `src/Nightshift.Queue/Intake/` and `src/Nightshift.Api/Webhook/WebhookEndpoint.cs`: the intake service and
  the webhook.
- `src/Nightshift.Queue/ShiftQueue.cs`: the claim statement, the lease and the reaper.
- `src/Nightshift.Dispatcher/Intake/`: the poller.

## Why it matters

Intake is where an outsider's text first meets the system, so it is kept small: a webhook that reads only a
repo name, an issue number and a pull-request flag, and refuses everything else with a fixed reason code
(`docs/design.md#the-webhook-listener`). Throughput is tiny, a handful of shifts a day, so a Postgres queue
is enough and needs no second broker (`docs/adr/0002-postgres-queue-with-skip-locked.md#context`).

## Try it

```sh
dotnet test tests/Nightshift.Dispatch.Tests --filter "FullyQualifiedName~IntakeServiceTests"
dotnet test tests/Nightshift.Dispatch.Tests --filter "FullyQualifiedName~ConcurrencyTests"
```

The first needs no Docker: it checks which repos and issues intake accepts. The second needs Docker
Desktop running, because it uses a real Postgres: eight concurrent claimers over 30 shifts, checked against
the caps at every claim (`docs/design.md#the-queue-and-the-dispatcher-slice-3`). Run test projects one at
a time on a small machine.

## Check yourself

- Why verify the signature before parsing the body? `Q-INTAKE-001`
- Why re-read the issue instead of using the event's text? `Q-INTAKE-002`
- What is the allow-list, and who checks it? `Q-INTAKE-003`
- Why an advisory lock as well as `SKIP LOCKED`? `Q-QUEUE-001`
- What happens when a Dispatcher dies mid-shift? `Q-QUEUE-002`

## End with

Next, where the agent runs. Say `next` or run `/project-tour 6`.
