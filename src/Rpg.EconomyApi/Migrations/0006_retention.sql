-- Spec data-retention (slice 7b, PR 1): what Economy keeps, and for how long.

-- DR4: the relay deletes a row once the broker confirmed it; the rows published before this slice go once. Dead-lettered rows stay
-- (an open alert and the redrive's input). published_at stays, always NULL on a live row.
DELETE FROM economy_outbox WHERE published_at IS NOT NULL AND dead_lettered_at IS NULL;

-- DR5: processed-event rows are deleted 7 days after processed_at (Retention:ProcessedKeep), by age.
CREATE INDEX economy_processed_events_age ON economy_processed_events (processed_at);

-- DR6: the highest applied offset per consumer group, topic and partition, written in the handler's transaction. A redelivered
-- fact at or below it is a duplicate whether or not its processed-event row still exists.
CREATE TABLE economy_consumer_offsets (
  group_name text NOT NULL,
  topic text NOT NULL,
  partition int NOT NULL,
  applied_offset bigint NOT NULL,       -- the highest offset whose effect is committed in this database
  updated_at timestamptz NOT NULL,
  PRIMARY KEY (group_name, topic, partition));

-- DR8: request keys protect a client's retry; deleted 24 hours after creation (Retention:RequestKeep). An ended run lock is read by
-- nothing; deleted 24 hours after ended_at (Retention:RunLockKeep).
CREATE INDEX account_requests_age ON account_requests (created_at);
CREATE INDEX run_locks_ended ON run_locks (ended_at) WHERE ended_at IS NOT NULL;

-- DR15: a gift never claimed expires Economy:GiftExpiry (30 days) after it was sent. The claim is refused from its age (1705);
-- expired_at only records it (set once by the gift_expiry rule, with a GiftExpired fact). The row stays: the record of what was sent.
ALTER TABLE gifts ADD COLUMN expired_at timestamptz;
ALTER TABLE gifts ADD CONSTRAINT gifts_claimed_or_expired CHECK (claimed_at IS NULL OR expired_at IS NULL);
CREATE INDEX gifts_expirable ON gifts (created_at) WHERE claimed_at IS NULL AND expired_at IS NULL;
