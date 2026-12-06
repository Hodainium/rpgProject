select (select epoch from runs) = 1 and (select rollbacks from runs) = 1 and (select status from runs) = 'Won'
select count(*) = 1 from battle_sessions_voided where status = 'Rejected' and verdict->>'errorCode' = '2002' and verdict->'mismatch'->>'reason' = 'FinalHashMismatch'
select count(*) = 1 from run_steps where verdict->'mismatch'->>'reason' = 'BattleMismatch'
select count(*) > 0 from run_steps where status = 'Voided'
select count(*) > 0 from run_actions_voided
select count(*) = 0 from battle_sessions where status = 'Rejected'
select (select last_seq from runs) = (select verified_seq from runs)
select (select verified_seq from runs) = (select end_seq from runs)
select count(*) = 1 and bool_and(reason = 'BattleMismatch' and not terminal and mismatch_seq is not null) from run_rollbacks
select count(*) = 0 from outbox where destination <> 'kafka' or (type <> 'VerifyStepJob' and topic not in ('run.actions', 'run.facts', 'run.verified'))
select count(*) = 0 from wallet_ledger where status = 'pending'
select count(*) = 2 and bool_and(verified_at is not null) from run_floors
