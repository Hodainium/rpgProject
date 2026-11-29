-- Spec drop-kafka 3.3: Redpanda and the domain events leave; the tables are the record. The two facts only the events held
-- get a home first, filled from the events already stored; then the events go and the outbox carries RabbitMQ jobs only.
-- Deploy: restart the API and the verifier worker together (as for 0012). A worker still on the old build writes redpanda
-- rows and voids without a reason, which the new checks refuse: its step transaction rolls back and RabbitMQ redelivers the
-- step, which succeeds once the new worker runs. A step the old worker kept failing past its retry tiers is in the DLQ:
-- POST /api/v1/admin/steps/redrive brings it back.

-- Nothing writes the two tables until this commits, so no event or void lands between the backfill and the new checks.
LOCK TABLE outbox, wallet_ledger IN SHARE ROW EXCLUSIVE MODE;

-- One row per rollback: what RunRolledBack and its AntiCheatAlert carried (the alert's kind is the reason's category).
CREATE TABLE run_rollbacks (
  run_id uuid NOT NULL REFERENCES runs,
  epoch int NOT NULL,                    -- the epoch the rollback started (the run's epoch after it)
  rollback_to_seq int NOT NULL,
  rejected_step_no int NOT NULL,         -- -1: the start itself disagreed with the anchor
  reason text NOT NULL,                  -- StepMismatchReason
  voided_actions int NOT NULL,
  voided_battles int NOT NULL,
  terminal boolean NOT NULL,             -- the run was ended instead of rolled back
  mismatch_seq int,                      -- the action the mismatch was found at; null only for a migrated rollback whose
                                         -- AntiCheatAlert is missing or malformed
  rolled_back_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (run_id, epoch));

-- A void's time and reason: what RewardVoided carried.
ALTER TABLE wallet_ledger
  ADD COLUMN voided_at timestamptz,
  ADD COLUMN void_reason text CHECK (void_reason IN ('rollback', 'already_marked'));

-- A rollback wrote its RunRolledBack and its AntiCheatAlert in one transaction, and a run's rollbacks are ordered by its
-- row lock, so the n-th alert of a run (by outbox order) is the n-th rollback's.
WITH rolled AS (
  SELECT payload->'payload' AS p, created_at,
         row_number() OVER (PARTITION BY lower(payload->'payload'->>'runId') ORDER BY seq) AS n
  FROM outbox WHERE destination = 'redpanda' AND type = 'RunRolledBack'),
alerts AS (
  SELECT lower(payload->'payload'->>'runId') AS run_id, payload->'payload'->>'seq' AS mismatch_seq,
         row_number() OVER (PARTITION BY lower(payload->'payload'->>'runId') ORDER BY seq) AS n
  FROM outbox WHERE destination = 'redpanda' AND type = 'AntiCheatAlert')
INSERT INTO run_rollbacks (run_id, epoch, rollback_to_seq, rejected_step_no, reason, voided_actions, voided_battles, terminal,
  mismatch_seq, rolled_back_at)
SELECT (p->>'runId')::uuid, (p->>'epoch')::int, (p->>'rollbackToSeq')::int, (p->>'rejectedStepNo')::int, p->>'reason',
       (p->>'voidedActions')::int, (p->>'voidedBattles')::int, (p->>'terminal')::boolean,
       CASE WHEN a.mismatch_seq ~ '^-?[0-9]{1,9}$' THEN a.mismatch_seq::int END, e.created_at
FROM rolled e LEFT JOIN alerts a ON a.run_id = lower(e.p->>'runId') AND a.n = e.n
-- Only well-formed events (a malformed one is skipped, never a failed upgrade), of runs the table holds.
WHERE e.p->>'runId' ~ '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$'
  AND e.p->>'epoch' ~ '^-?[0-9]{1,9}$' AND e.p->>'rollbackToSeq' ~ '^-?[0-9]{1,9}$'
  AND e.p->>'rejectedStepNo' ~ '^-?[0-9]{1,9}$' AND e.p->>'voidedActions' ~ '^-?[0-9]{1,9}$'
  AND e.p->>'voidedBattles' ~ '^-?[0-9]{1,9}$' AND e.p->>'terminal' IN ('true', 'false') AND e.p->>'reason' IS NOT NULL
  AND EXISTS (SELECT 1 FROM runs r WHERE r.run_id = CASE WHEN e.p->>'runId' ~ '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$'
                                                       THEN (e.p->>'runId')::uuid END)
ON CONFLICT DO NOTHING;

-- A voided row and its event match by battle, character, challenge and cycle; a battle replayed after a rollback can be voided
-- again under the same four, so the n-th voided row (by id) takes the n-th event (by outbox order).
WITH events AS (
  SELECT payload->'payload'->>'battleId' AS battle_id, payload->'payload'->>'characterId' AS character_id,
         payload->'payload'->>'challengeId' AS challenge_id, payload->'payload'->>'cycleKey' AS cycle_key,
         CASE WHEN payload->'payload'->>'reason' = 'AlreadyPaid' THEN 'already_marked' ELSE 'rollback' END AS reason,
         created_at,
         row_number() OVER (PARTITION BY payload->'payload'->>'battleId', payload->'payload'->>'characterId',
                                         payload->'payload'->>'challengeId', payload->'payload'->>'cycleKey' ORDER BY seq) AS n
  FROM outbox WHERE destination = 'redpanda' AND type = 'RewardVoided'),
voided AS (
  SELECT id, ref_battle_id, COALESCE(character_id, '') AS character_id, COALESCE(challenge_id, '') AS challenge_id,
         COALESCE(cycle_key, '') AS cycle_key,
         row_number() OVER (PARTITION BY ref_battle_id, COALESCE(character_id, ''), COALESCE(challenge_id, ''),
                                         COALESCE(cycle_key, '') ORDER BY id) AS n
  FROM wallet_ledger WHERE status = 'voided')
UPDATE wallet_ledger l SET voided_at = e.created_at, void_reason = e.reason
FROM voided v JOIN events e ON e.battle_id = v.ref_battle_id AND e.character_id = v.character_id
  AND e.challenge_id = v.challenge_id AND e.cycle_key = v.cycle_key AND e.n = v.n
WHERE l.id = v.id;

-- A voided row with no event (none should exist) gets its own time and 'rollback', so the check below holds.
UPDATE wallet_ledger SET voided_at = created_at, void_reason = 'rollback' WHERE status = 'voided' AND voided_at IS NULL;

ALTER TABLE wallet_ledger
  ADD CONSTRAINT wallet_ledger_void_set CHECK ((status = 'voided') = (voided_at IS NOT NULL AND void_reason IS NOT NULL));

-- What the events held that did not reach a table, said once in the migration log before they go (MigrationRunner logs it).
DO $$
DECLARE
  rolled int;
  unseq int;
  voids int;
BEGIN
  SELECT count(*) INTO rolled FROM outbox o
  WHERE o.destination = 'redpanda' AND o.type = 'RunRolledBack'
    AND NOT EXISTS (SELECT 1 FROM run_rollbacks r WHERE r.run_id::text = lower(o.payload->'payload'->>'runId')
                      AND r.epoch::text = o.payload->'payload'->>'epoch');
  SELECT count(*) INTO unseq FROM run_rollbacks WHERE mismatch_seq IS NULL;
  WITH events AS (
    SELECT payload->'payload'->>'battleId' AS battle_id, payload->'payload'->>'characterId' AS character_id,
           payload->'payload'->>'challengeId' AS challenge_id, payload->'payload'->>'cycleKey' AS cycle_key, count(*) AS n
    FROM outbox WHERE destination = 'redpanda' AND type = 'RewardVoided' GROUP BY 1, 2, 3, 4),
  voided AS (
    SELECT ref_battle_id, COALESCE(character_id, '') AS character_id, COALESCE(challenge_id, '') AS challenge_id,
           COALESCE(cycle_key, '') AS cycle_key, count(*) AS n
    FROM wallet_ledger WHERE status = 'voided' GROUP BY 1, 2, 3, 4)
  SELECT COALESCE(sum(GREATEST(e.n - COALESCE(v.n, 0), 0)), 0) INTO voids
  FROM events e LEFT JOIN voided v ON v.ref_battle_id = e.battle_id AND v.character_id = e.character_id
    AND v.challenge_id = e.challenge_id AND v.cycle_key = e.cycle_key;
  IF rolled > 0 OR unseq > 0 OR voids > 0 THEN
    RAISE NOTICE '0014_drop_events: % RunRolledBack event(s) skipped (malformed or for a run that is gone), % rollback(s) without a mismatch seq (no well-formed AntiCheatAlert), % RewardVoided event(s) matched no voided ledger row',
      rolled, unseq, voids;
  END IF;
END $$;

DELETE FROM outbox WHERE destination = 'redpanda';
ALTER TABLE outbox DROP CONSTRAINT outbox_destination_check;
ALTER TABLE outbox ADD CONSTRAINT outbox_destination_check CHECK (destination = 'rabbit');
