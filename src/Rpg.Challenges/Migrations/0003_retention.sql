-- Spec data-retention (slice 7b, PR 1): what Challenges keeps, and for how long.

-- DR4: the relay deletes a row once the broker confirmed it; the rows published before this slice go once. Dead-lettered rows stay.
DELETE FROM challenge_outbox WHERE published_at IS NOT NULL AND dead_lettered_at IS NULL;

-- DR5: processed-event rows are deleted 7 days after processed_at (Retention:ProcessedKeep, at least a week here: spec 3.3).
CREATE INDEX challenge_processed_events_age ON challenge_processed_events (processed_at);

-- DR6: the group's highest applied offset per topic and partition, written in the handler's transaction.
CREATE TABLE challenge_consumer_offsets (
  group_name text NOT NULL,
  topic text NOT NULL,
  partition int NOT NULL,
  applied_offset bigint NOT NULL,       -- the highest offset whose effect is committed in this database
  updated_at timestamptz NOT NULL,
  PRIMARY KEY (group_name, topic, partition));

-- DR7: a closed daily or weekly cycle's counters are deleted at the close (the tier it reached is in challenge_completions). The
-- closed_cycles rule selects by cycle key alone; the primary key leads with the player, so it gets its own index. The once
-- counters never close and are left out.
CREATE INDEX challenge_progress_cycle ON challenge_progress (cycle_key) WHERE cycle_key <> 'once';
