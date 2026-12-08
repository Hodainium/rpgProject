-- Spec economy-split E15, 3.5 (PR 5): Economy's own outbox, the shared outbox's shape (Runs' `outbox` after its migrations
-- 0004, 0009 and 0015), drained by Economy's relay to economy.facts. Every account change inserts its fact here in its own
-- transaction (Rpg.Economy.EconomyFactWriter); ids are deterministic, so the same fact written twice is one row.
CREATE TABLE economy_outbox (
  id uuid PRIMARY KEY,                       -- the fact's event id; also the Kafka message-id header
  seq bigint GENERATED ALWAYS AS IDENTITY,   -- relay order (a uuid is not ordered)
  destination text NOT NULL CHECK (destination = 'kafka'),
  topic text NOT NULL,                       -- unprefixed: economy.facts
  key text NOT NULL,                         -- the player id: the ordering scope
  type text NOT NULL,
  payload jsonb NOT NULL,
  traceparent text,
  created_at timestamptz NOT NULL DEFAULT now(),
  published_at timestamptz,
  leased_until timestamptz,
  attempts int NOT NULL DEFAULT 0,
  dead_lettered_at timestamptz,
  dead_letter_reason text,
  lease_token uuid);
CREATE INDEX economy_outbox_unpublished ON economy_outbox (seq) WHERE published_at IS NULL AND dead_lettered_at IS NULL;
CREATE INDEX economy_outbox_key ON economy_outbox (destination, key, seq) WHERE published_at IS NULL AND dead_lettered_at IS NULL;
-- The gauges (OutboxStore.StatsAsync) read only unpublished rows, pending or dead-lettered (review: no scan of published rows).
CREATE INDEX economy_outbox_stats ON economy_outbox (destination, created_at) WHERE published_at IS NULL;
