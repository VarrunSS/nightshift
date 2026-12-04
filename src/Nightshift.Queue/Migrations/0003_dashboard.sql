-- The dashboard (slice 6). The Api reads only this database, so what a shift leaves behind that a person wants to
-- read (the transcript, the agent's summary, the changed files, the Gatekeeper's verdict) is kept here, written by the
-- Dispatcher after the shift. Everything in it is text; the transcript and the summary are untrusted and are only ever
-- shown as text.

CREATE TABLE shift_artifacts (
    shift_id             uuid        PRIMARY KEY REFERENCES shifts (id) ON DELETE CASCADE,
    attempt              integer     NOT NULL,   -- the attempt these belong to; a later attempt replaces them
    transcript           text,                   -- scrubbed, capped by the Dispatcher (see ArtifactLimits)
    transcript_bytes     integer     NOT NULL DEFAULT 0,   -- what the workbench produced, before the cap
    transcript_truncated boolean     NOT NULL DEFAULT false,
    transcript_lines     integer     NOT NULL DEFAULT 0,
    summary              text,                   -- the agent's own summary: untrusted, scrubbed, capped
    changed_files        jsonb       NOT NULL DEFAULT '[]'::jsonb,  -- [{path, added, deleted, binary}], from the agent's patch
    changed_files_total  integer     NOT NULL DEFAULT 0,
    verdict              text        CHECK (verdict IN ('accepted', 'refused')),
    verdict_reasons      jsonb       NOT NULL DEFAULT '[]'::jsonb,
    pr_url               text,
    updated_at           timestamptz NOT NULL DEFAULT now()
);

-- A log of "something about this shift changed", so a dashboard that reconnects can catch up (Last-Event-ID).
-- It holds an id, a shift id and a kind, never text. The Api prunes it.
CREATE TABLE shift_changes (
    id       bigserial   PRIMARY KEY,
    shift_id uuid        NOT NULL,
    kind     text        NOT NULL,
    at       timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX shift_changes_by_time ON shift_changes (at);

CREATE OR REPLACE FUNCTION nightshift_record_change() RETURNS trigger AS $$
DECLARE
    change_id bigint;
    sid       uuid;
    k         text;
BEGIN
    IF TG_TABLE_NAME = 'shift_events' THEN
        sid := NEW.shift_id;
        k := 'event';
    ELSE
        sid := NEW.id;
        k := CASE WHEN TG_OP = 'INSERT' THEN 'created' ELSE 'updated' END;
    END IF;

    INSERT INTO shift_changes (shift_id, kind) VALUES (sid, k) RETURNING id INTO change_id;
    -- Only ids and a kind: a notification never carries text.
    PERFORM pg_notify('nightshift_changes', json_build_object('id', change_id, 'shift', sid, 'kind', k)::text);
    RETURN NULL;
END;
$$ LANGUAGE plpgsql;

CREATE TRIGGER shifts_changed_insert AFTER INSERT ON shifts
    FOR EACH ROW EXECUTE FUNCTION nightshift_record_change();

-- Not on every update: a heartbeat only moves lease_until.
CREATE TRIGGER shifts_changed_update AFTER UPDATE ON shifts
    FOR EACH ROW
    WHEN (OLD.state IS DISTINCT FROM NEW.state
          OR OLD.cancel_requested IS DISTINCT FROM NEW.cancel_requested
          OR OLD.reason IS DISTINCT FROM NEW.reason
          OR OLD.pr_url IS DISTINCT FROM NEW.pr_url)
    EXECUTE FUNCTION nightshift_record_change();

CREATE TRIGGER shift_events_changed AFTER INSERT ON shift_events
    FOR EACH ROW EXECUTE FUNCTION nightshift_record_change();

CREATE INDEX shifts_by_age ON shifts (queued_at DESC, id DESC);
