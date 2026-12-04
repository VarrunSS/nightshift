-- Nightshift queue schema (ADR 0002). Times use the database clock, so every Dispatcher agrees.

CREATE TABLE shifts (
    id                  uuid        PRIMARY KEY,
    repo                text        NOT NULL CHECK (repo = lower(repo)),
    issue               integer     NOT NULL CHECK (issue >= 0),
    account             text        NOT NULL,   -- the credential account the shift spends
    workbench           text        NOT NULL,   -- profile name from nightshift.yml
    base_ref            text        NOT NULL,   -- the branch the shift starts from
    state               text        NOT NULL CHECK (state IN
                          ('queued', 'running', 'gating', 'publishing',
                           'succeeded', 'failed', 'skipped', 'cancelled')),
    attempt             integer     NOT NULL DEFAULT 0,  -- fencing token: +1 on every claim
    rate_limit_requeues integer     NOT NULL DEFAULT 0,  -- attempts that did not count (rate limit)
    claimed_by          text,
    lease_until         timestamptz,
    cancel_requested    boolean     NOT NULL DEFAULT false,
    base_sha            text,                   -- written by the Dispatcher before launch, never by the workbench
    label_event_id      text,                   -- GitHub's id of the label event (null for the CLI)
    source              text        NOT NULL,   -- webhook | poller | cli
    not_before          timestamptz NOT NULL DEFAULT now(),
    reason              text,
    pr_url              text,
    queued_at           timestamptz NOT NULL DEFAULT now(),
    started_at          timestamptz,
    finished_at         timestamptz
);

-- One active shift per issue. gating and publishing count: the shift is claimed and being
-- checked or published in those states, and leaving them out would let a duplicate in.
CREATE UNIQUE INDEX one_active_shift_per_issue
    ON shifts (repo, issue)
    WHERE state IN ('queued', 'running', 'gating', 'publishing');

-- A repeated label event (a redelivered webhook, a poller tick) is the same request.
-- Nulls are distinct, so shifts enqueued by hand are not deduplicated by this.
ALTER TABLE shifts
    ADD CONSTRAINT shifts_label_event_unique UNIQUE (repo, issue, label_event_id);

CREATE INDEX shifts_claimable ON shifts (queued_at) WHERE state = 'queued';
CREATE INDEX shifts_leased ON shifts (lease_until) WHERE state IN ('running', 'gating', 'publishing');

-- An account that hit a rate limit is skipped by the claim until paused_until.
CREATE TABLE accounts (
    name         text        PRIMARY KEY,
    paused_until timestamptz,
    reason       text,
    updated_at   timestamptz NOT NULL DEFAULT now()
);

-- Optional per-repo override of the per-repo cap.
CREATE TABLE repo_caps (
    repo        text    PRIMARY KEY CHECK (repo = lower(repo)),
    max_running integer NOT NULL CHECK (max_running >= 1)
);

CREATE TABLE shift_events (
    id       bigserial   PRIMARY KEY,
    shift_id uuid        NOT NULL REFERENCES shifts (id) ON DELETE CASCADE,
    at       timestamptz NOT NULL DEFAULT now(),
    kind     text        NOT NULL,
    data     jsonb       NOT NULL DEFAULT '{}'::jsonb
);

CREATE INDEX shift_events_by_shift ON shift_events (shift_id, id);
