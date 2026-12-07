-- Spec economy-split PR 3 (E3, E19, F6): payouts from verified facts and one final fact per run, still in this database.

-- 1. No ledger row is pending any more (E3): a battle is paid when its ActionVerified is consumed. The rows still pending are
-- voided as 'superseded' and their idempotency keys freed (suffixed as a rollback does), so the ActionVerified written later
-- for their battles (with Facts) pays them once (F6). A pending row never held a completion mark: nothing else to free.
ALTER TABLE wallet_ledger DROP CONSTRAINT wallet_ledger_void_reason_check;
ALTER TABLE wallet_ledger ADD CONSTRAINT wallet_ledger_void_reason_check
  CHECK (void_reason IN ('rollback', 'already_marked', 'superseded'));
UPDATE wallet_ledger SET status = 'voided', released_at = NULL, voided_at = now(), void_reason = 'superseded',
  idempotency_key = idempotency_key || '#voided:' || id
WHERE status = 'pending';
-- The status check still allows 'pending' and its index stays (spec section 7: PRs 1-3 revert alone; reverted, PR 2's code
-- writes pending rows again). Economy's own database (PR 4) is created without it; Runs' copy is dropped in PR 6.

-- 2. E19: the run's one final fact on run.verified, RunVerified or RunRejected, written through this guarded column
-- (UPDATE ... WHERE final_fact IS NULL), so whichever path gets there first writes it, once. Filled for the runs that have
-- one already: a RunVerified in the outbox (no retention yet, 7b), or a Rejected status (those got RunEnded Rejected and no
-- RunRejected: the fact is new).
ALTER TABLE runs ADD COLUMN final_fact text CHECK (final_fact IN ('verified', 'rejected'));
UPDATE runs r SET final_fact = 'verified'
FROM (SELECT DISTINCT (payload ->> 'runId')::uuid AS run_id FROM outbox WHERE type = 'RunVerified') v
WHERE v.run_id = r.run_id;
UPDATE runs SET final_fact = 'rejected' WHERE status = 'Rejected' AND final_fact IS NULL;

-- Their RunRejected facts are written by the API at startup through the normal fact writer (FinalFactBackfill: idempotent
-- by fact id, Rejected runs in run_id order, progress here; done_at set once none is left).
CREATE TABLE final_fact_backfill (
  id int PRIMARY KEY CHECK (id = 1),
  last_run_id uuid,
  runs_done bigint NOT NULL DEFAULT 0,
  done_at timestamptz);
INSERT INTO final_fact_backfill (id) VALUES (1);

-- F26: the ended runs that may wait for the operator reject (the monitor counts them every pass, the list pages them).
CREATE INDEX runs_awaiting_final_fact ON runs ((COALESCE(ended_at, started_at)), run_id)
  WHERE final_fact IS NULL AND status IN ('Lost', 'Abandoned');

-- 3. The payout consumer (group rpg-economy-runs on run.verified, hosted by the API until Economy is its own service, PR 4):
-- the events it has applied (idempotent consumer, F3) and the shared host's parked table (F20). Economy's own database gets
-- the same two tables in PR 4.
CREATE TABLE economy_processed_events (
  event_id uuid PRIMARY KEY,
  group_name text NOT NULL,
  processed_at timestamptz NOT NULL DEFAULT now());

CREATE TABLE economy_parked_events (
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
