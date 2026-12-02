-- Spec kafka-jobs 3 (Postgres): the verification jobs move from RabbitMQ to Kafka. No new table.
-- 1. The stale-step sweeper's backoff (spec kafka-jobs 4.1, F20): when it last wrote a step's job again, and how often.
ALTER TABLE run_steps
  ADD COLUMN requeued_at timestamptz,
  ADD COLUMN requeues int NOT NULL DEFAULT 0;

-- 2. The outbox's destination becomes 'kafka'. Unpublished rows move (F17: published after the deploy, to verify.steps);
-- published and dead-lettered rows keep their RabbitMQ history, which a new row can never claim.
LOCK TABLE outbox IN SHARE ROW EXCLUSIVE MODE;
ALTER TABLE outbox DROP CONSTRAINT outbox_destination_check;
UPDATE outbox SET destination = 'kafka', topic = 'verify.steps'
WHERE destination = 'rabbit' AND topic = 'segment' AND published_at IS NULL AND dead_lettered_at IS NULL;
-- A legacy battle job (topic 'battle', a VerifyBattleJob) has no Kafka topic (spec kafka-jobs K8: every battle verifies inside
-- its step since run-verify). It must never reach verify.steps, where it would read as step 0 of epoch 0: parked, with a reason.
UPDATE outbox SET dead_lettered_at = now(), dead_letter_reason = 'kafka-jobs: a legacy battle job has no topic (K8)'
WHERE destination = 'rabbit' AND published_at IS NULL AND dead_lettered_at IS NULL;
ALTER TABLE outbox ADD CONSTRAINT outbox_destination_check CHECK (
  destination = 'kafka'
  OR (destination = 'rabbit' AND (published_at IS NOT NULL OR dead_lettered_at IS NOT NULL)));
