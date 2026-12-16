-- Spec data-retention 10 (deviation 12): a database with no runs has nothing for the one-time fact backfill (game-analytics G12)
-- to send. Every run it will ever hold is written by code that sends its facts live, so the backfill is marked done here, and
-- compaction's backfill gate (RunRetention) does not hold back the runs of a new deployment's first Backfill:CutoverMargin.
-- A database that already has runs keeps its state: an operator posts the backfill once (POST /api/v1/admin/analytics/backfill).
UPDATE fact_backfill SET state = 'done', finished_at = now()
WHERE id = 1 AND state = 'idle' AND NOT EXISTS (SELECT 1 FROM runs);
