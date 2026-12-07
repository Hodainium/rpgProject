select (select status from runs) in ('Won', 'Lost') and (select card_pool from runs) is not null and jsonb_array_length((select card_pool from runs)) >= 80
select count(*) = 0 from run_steps where status <> 'Verified'
select count(*) = 0 from outbox where destination <> 'kafka' or (type <> 'VerifyStepJob' and topic not in ('run.actions', 'run.facts', 'run.verified'))
