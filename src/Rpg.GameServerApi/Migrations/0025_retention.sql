-- Spec data-retention (slice 7b, PR 2): what Runs keeps, and for how long.

-- DR4: since PR 1 the relay deletes a row once the broker confirmed it; the rows published before that go once. Dead-lettered
-- rows stay (an open alert and the redrive's input). published_at stays, always NULL on a live row.
-- The run facts' rows go only once both one-time backfills are done: they skip a fact already sent by finding its row
-- (insert-if-absent by id), so deleting it first would send it again. Until then those rows stay, read by nothing else.
DELETE FROM outbox WHERE published_at IS NOT NULL AND dead_lettered_at IS NULL
  AND (topic NOT IN ('run.actions', 'run.facts', 'run.verified')
       OR (EXISTS (SELECT 1 FROM fact_backfill WHERE id = 1 AND state = 'done')
           AND EXISTS (SELECT 1 FROM final_fact_backfill WHERE id = 1 AND done_at IS NOT NULL)));

-- DR1, DR2: a final run's checkpoints (run_actions.snapshot, verified_snapshot) and its steps but the Rejected ones are derived
-- data, cleared Retention:RunCompactAfter (7 days) after the run became final. final_at is when its final fact was claimed
-- (RunFacts' guarded claim; NULL for runs final before this migration, which count from their end instead). compacted_at says
-- the compaction was done (the run's inputs stay).
ALTER TABLE runs ADD COLUMN final_at timestamptz, ADD COLUMN compacted_at timestamptz;
CREATE INDEX runs_compactable ON runs ((COALESCE(final_at, ended_at, started_at)))
  WHERE final_fact IS NOT NULL AND compacted_at IS NULL;

-- DR3: a rollback's voided tail is deleted Retention:VoidedKeep (30 days) after voided_at, only for final runs.
CREATE INDEX run_actions_voided_at ON run_actions_voided (voided_at);
CREATE INDEX battle_sessions_voided_at ON battle_sessions_voided (voided_at);
