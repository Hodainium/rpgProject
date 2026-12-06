select (select epoch from runs) = 1 and (select rollbacks from runs) = 1
select count(*) = 1 from run_steps where verdict->'mismatch'->>'reason' = 'ConditionsMismatch'
select count(*) = 1 and bool_and(reason = 'ConditionsMismatch' and not terminal and mismatch_seq is not null) from run_rollbacks
select count(*) = 0 from outbox where destination <> 'kafka' or (type <> 'VerifyStepJob' and topic not in ('run.actions', 'run.facts', 'run.verified'))
select count(*) >= 1 from battle_sessions_voided where battle_id ~ '/w2$'
select count(*) = 0 from battle_sessions where status = 'Rejected'
select count(*) = 0 from wallet_ledger where status = 'released'
