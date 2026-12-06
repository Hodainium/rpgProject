select count(*) >= 2 from completion_marks
select count(*) = count(distinct (character_id, challenge_id)) from completion_marks
select (select gems from wallets) = (select sum(delta) from wallet_ledger) and (select sum(delta) from wallet_ledger) = 25 * (select count(*) from completion_marks)
select count(*) = (select count(*) from completion_marks) from wallet_ledger where status = 'released'
select count(*) = count(distinct idempotency_key) from wallet_ledger
select count(*) = 0 from outbox where destination <> 'kafka' or (type <> 'VerifyStepJob' and topic not in ('run.actions', 'run.facts', 'run.verified'))
select count(*) >= 1 from battle_sessions where status = 'Verified'
select bool_and(rule_version = 2 and delta = 25 and challenge_id like 'boss/%') from wallet_ledger
select count(*) >= 3 from reward_rules
