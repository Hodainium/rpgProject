-- Spec game-analytics G12, 3.2a: the one-time backfill of the run facts of the history before the cutover. One row: the
-- job's state and progress. Runs go in run id order and each batch commits its facts and its progress together, so a
-- restart resumes after last_run_id; the batch holds this row FOR UPDATE SKIP LOCKED, so two API instances never run the
-- same batch.
CREATE TABLE fact_backfill (
  id int PRIMARY KEY CHECK (id = 1),
  state text NOT NULL DEFAULT 'idle' CHECK (state IN ('idle', 'running', 'done')),
  last_run_id uuid,
  runs_done bigint NOT NULL DEFAULT 0,
  rows_written bigint NOT NULL DEFAULT 0,
  paused boolean NOT NULL DEFAULT false,    -- waiting for the outbox to catch up (the throttle)
  started_at timestamptz,
  finished_at timestamptz);

INSERT INTO fact_backfill (id) VALUES (1);
