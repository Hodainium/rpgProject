select (select epoch from runs) = 1 and (select rollbacks from runs) = 1 and (select status from runs) = 'Won'
select count(*) = 1 from run_steps where verdict->'mismatch'->>'reason' = 'ConditionsMismatch'
select count(*) = 1 and bool_and(reason = 'ConditionsMismatch' and not terminal and mismatch_seq is not null) from run_rollbacks
select count(*) = 0 from outbox where destination <> 'kafka' or (type <> 'VerifyStepJob' and topic not in ('run.actions', 'run.facts', 'run.verified'))
select count(*) = 1 from battle_sessions_voided where status = 'Submitted'
select count(*) = 0 from battle_sessions where status = 'Rejected'
select (select verified_seq from runs) = (select end_seq from runs)
select count(*) = 0 from wallet_ledger where status = 'pending'
select count(*) = count(*) filter (where voided_at is not null and void_reason = 'rollback') from wallet_ledger where status = 'voided'
select (select coalesce(sum(gems), 0) from wallets) = (select coalesce(sum(delta), 0) from wallet_ledger where status = 'released')
select (select count(*) from completion_marks) = (select count(*) from wallet_ledger where status = 'released')
