-- Spec economy-split E5, F20: the worker results Runs' verdict consumer could not apply for their content (unreadable, or
-- failing every attempt), parked for a redrive. The shared host's shape (Analytics' parked_events, spec game-analytics G8).
CREATE TABLE parked_verdicts (
  event_id uuid PRIMARY KEY,
  topic text NOT NULL,
  partition int NOT NULL,
  "offset" bigint NOT NULL,
  type text,
  key text,
  value bytea NOT NULL,
  headers jsonb NOT NULL,
  reason text NOT NULL,
  attempts int NOT NULL,
  parked_at timestamptz NOT NULL DEFAULT now());

-- Spec economy-split 2.1: the step's requeue generation, one more for each operator redrive. Its job carries it and the
-- worker's result echoes it; a dead-letter result of an older generation is stale and marks nothing (it would otherwise
-- re-mark a step the operator just redrove).
ALTER TABLE run_steps ADD COLUMN requeue_gen int NOT NULL DEFAULT 0;
