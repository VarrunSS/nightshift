-- Webhook delivery ids already seen (slice 5). GitHub redelivers on a timeout and a person can redeliver
-- from the UI; the delivery id is the same each time, so a repeat is recognised here. Rows older than
-- 7 days are pruned by the Api.
CREATE TABLE webhook_deliveries (
    delivery_id text        PRIMARY KEY,
    received_at timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX webhook_deliveries_by_time ON webhook_deliveries (received_at);
