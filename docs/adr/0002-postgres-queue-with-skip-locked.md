# ADR 0002: Queue shifts in Postgres, claimed under an advisory lock with SKIP LOCKED

## Status

Accepted (2026-12-04). Amended the same day after the
[trust boundaries review](../research/trust-boundaries-review.md): serialised claims, a lease with
a heartbeat, and `gating` in the one-active index. Related:
[ADR 0003](0003-trust-boundaries-and-separate-gatekeeper.md), amendment 10.

Amended (slice 3): the schema is built (`src/Nightshift.Queue/Migrations/0001_init.sql`) and differs from
the sketch below in these ways. Tables are `shifts`, `accounts` (pause), `repo_caps` (optional per-repo
cap) and `shift_events`. `labelled_at` is replaced by `label_event_id` (nullable; unique with repo and
issue, so a repeated label event is a duplicate, and shifts queued by the CLI have none). Added columns:
`base_ref`, `source`, `not_before` (backoff and rate-limit delays), `cancel_requested`, `claimed_by`,
`pr_url`, `rate_limit_requeues`. A rate-limited requeue raises `rate_limit_requeues` instead of lowering
`attempt`, so the fencing token only moves forward; the attempt limit counts `attempt - rate_limit_requeues`.
Fencing is on (id, claimed_by, attempt). Expired leases of `running` shifts are requeued with an exponential
backoff (30 s doubling, at most 15 min) or failed at the limit; expired `gating`/`publishing` shifts are not
requeued but reported, and the Dispatcher asks the Gatekeeper for its stored verdict first. The claim is
one statement under `pg_advisory_xact_lock` and the three caps are exact (tested with 8 concurrent
claimers). `publishing` exists and is fenced but the Dispatcher does not use it yet: the Gatekeeper
verifies and publishes in one call, so a shift goes `running`, `gating`, final.

## Context

Nightshift needs a queue with four properties: one active shift per issue, caps on how many run at
once (globally, per repo and per account), work over a cap that waits instead of being dropped,
and an audit trail of what each shift did. Throughput is tiny: a handful of shifts a day, with at
most two at once. A shift takes minutes, so nothing here is hot.

## Decision

- **Postgres is the queue,** accessed with Npgsql and plain SQL. Schema changes are DbUp
  migrations in `Nightshift.Queue`. Postgres is already needed to record shifts, so a separate
  broker would be a second thing to run for no gain at this volume.
- **A shift is one row.** Sketch (not final; the migration is slice 3):

  ```sql
  CREATE TABLE shift (
    id           uuid PRIMARY KEY,
    repo         text        NOT NULL,
    issue        integer     NOT NULL,
    account      text        NOT NULL,   -- the credential account it spends
    workbench    text        NOT NULL,   -- profile name from nightshift.yml
    state        text        NOT NULL CHECK (state IN
                   ('queued','gating','running','publishing',
                    'succeeded','failed','skipped','cancelled')),
    attempt      integer     NOT NULL DEFAULT 0,     -- fencing token
    lease_until  timestamptz,
    base_sha     text,                   -- recorded by the Dispatcher, never by the workbench
    labelled_at  timestamptz NOT NULL,   -- the label event, for the edit-after-label check
    reason       text,                   -- why it was skipped or failed
    queued_at    timestamptz NOT NULL DEFAULT now(),
    finished_at  timestamptz
  );

  -- One active shift per issue. `gating` is included because a shift is already
  -- claimed and being checked in that state; leaving it out would let a duplicate in.
  CREATE UNIQUE INDEX one_active_shift_per_issue
    ON shift (repo, issue)
    WHERE state IN ('queued','gating','running','publishing');

  CREATE TABLE account_pause (
    account       text PRIMARY KEY,
    paused_until  timestamptz NOT NULL   -- bounded: never further than a set maximum
  );
  ```
- **Claims are serialised.** `SELECT ... FOR UPDATE SKIP LOCKED` stops two Dispatchers from taking
  the same row, but it does not stop them overshooting a cap: under READ COMMITTED each can see
  N-1 running and each claim one more. A claim therefore runs in a short transaction that first
  takes `pg_advisory_xact_lock`, then claims **one row per statement**, checking the global,
  per-repo and per-account caps and the account pause in that statement.
- **No long transactions.** A shift's lifetime is never held in a transaction. A claim sets
  `lease_until` to 90 seconds ahead, and the Dispatcher renews it every 20 seconds while the shift
  lives. A row whose lease has expired returns to `queued`. Every state change is conditioned on the
  `attempt` value the worker holds, so a worker that lost its lease cannot overwrite the new owner.
- **Over a cap, wait.** A row that cannot be claimed stays `queued`. Nothing is dropped.
- **Rate limits pause an account.** When the subscription reports a limit, the account is paused
  until the reset time, capped at a maximum so a bad value cannot stall the queue forever.
- **Enqueue is idempotent.** A repeated label event hits the unique index and is ignored, and
  webhook deliveries are deduplicated by delivery id.

## Consequences

- Caps are exact, not eventual, at the cost of one lock held for a claim's few milliseconds.
- A crashed Dispatcher's shifts return to the queue after at most 90 seconds, and the fencing
  token stops the old process from writing back. What happens to its workbench is the reaper's job
  (slice 4).
- Queue logic is SQL, so it needs a real Postgres to test. Those tests use Testcontainers, are
  tagged `Category=Docker` and are skipped by `npx task test-short`.
- If volume ever outgrows one Postgres, the queue would have to move; the claim function is the
  seam.

## Not verified

- The exact claim statement. Whether one statement can check all three caps and pick the row, or
  whether it needs a second query under the same lock.
- That the 90 s lease and 20 s heartbeat tolerate Docker Desktop pauses and laptop sleep.
- Whether `publishing` belongs in the one-active index. It is included here so that a shift that
  is being published cannot be duplicated.
