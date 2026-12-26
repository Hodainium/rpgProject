-- Spec read-optimization RS23: the dead-lettered steps an operator still has to redrive, counted every 30 s for
-- rpg_verify_dlq_messages and looked up by the redrive. Normally empty: a healthy step never enters it.
CREATE INDEX run_steps_dead ON run_steps (run_id) WHERE status = 'Pending' AND dead_lettered_at IS NOT NULL;
