select count(*) = 2 from runs
select count(*) = 1 from runs where 'demo.character.vampire' = any(character_ids)
select count(*) = 0 from run_steps where status <> 'Verified'
select count(*) >= 1 from battle_sessions b join runs r using (run_id) where 'demo.character.vampire' = any(r.character_ids) and b.status = 'Verified'
select count(*) = 0 from battle_sessions where status <> 'Verified'
select count(*) = 0 from outbox where destination <> 'kafka' or (type <> 'VerifyStepJob' and topic not in ('run.actions', 'run.facts', 'run.verified'))
