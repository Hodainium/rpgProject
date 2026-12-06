-- Spec run-verify decision 14 (2026-12-06): legacy runs are removed. The runs that existed when 0007 ran were marked legacy
-- (no steps, no stairs gate, never verified); they were test data. Their rows go, children first (no foreign key cascades).
-- In a database created after 0007 nothing changes. The column runs.legacy stays, unread and always false, and is dropped by
-- a later migration (expand/contract): the verifier worker does not migrate, so a worker of the previous build, which still
-- reads the column, keeps working while the services move to this build.

-- A completion mark pays a boss once per cycle, and a ledger row is a payment: deleting the battle under either could pay it
-- again or leave a payment without its battle. None refers to a legacy battle (checked on the dev database); if one ever
-- does, the migration stops (and with it the API's startup, which retries) rather than change the economy silently: resolve
-- the rows by hand, then restart.
DO $$
BEGIN
  IF EXISTS (SELECT 1 FROM battle_sessions b JOIN runs r ON r.run_id = b.run_id
             WHERE r.legacy AND (EXISTS (SELECT 1 FROM completion_marks m WHERE m.battle_id = b.battle_id)
                                 OR EXISTS (SELECT 1 FROM wallet_ledger w WHERE w.ref_battle_id = b.battle_id))) THEN
    RAISE EXCEPTION 'a completion mark or a wallet ledger row refers to a battle of a legacy run: resolve it by hand before migration 0018';
  END IF;
END $$;

CREATE TEMP TABLE legacy_runs ON COMMIT DROP AS SELECT run_id FROM runs WHERE legacy;

-- Their old battle jobs (destination rabbit, topic battle, from before 0007), keyed '{run}/f{floor}/c{cell}[/event]'. Their
-- run facts, if any were written, stay: facts are keyed by player, and a published fact is already in Kafka.
DELETE FROM outbox o USING legacy_runs l
WHERE o.destination = 'rabbit' AND o.topic = 'battle' AND o.key LIKE l.run_id::text || '/%';

DELETE FROM battle_sessions WHERE run_id IN (SELECT run_id FROM legacy_runs);
DELETE FROM battle_sessions_voided WHERE run_id IN (SELECT run_id FROM legacy_runs);
DELETE FROM run_actions_voided WHERE run_id IN (SELECT run_id FROM legacy_runs);
DELETE FROM run_actions WHERE run_id IN (SELECT run_id FROM legacy_runs);
DELETE FROM run_floors WHERE run_id IN (SELECT run_id FROM legacy_runs);
DELETE FROM run_steps WHERE run_id IN (SELECT run_id FROM legacy_runs);
DELETE FROM run_rollbacks WHERE run_id IN (SELECT run_id FROM legacy_runs);
DELETE FROM runs WHERE run_id IN (SELECT run_id FROM legacy_runs);
