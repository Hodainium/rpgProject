select count(*) = 1 from runs where final_fact = 'verified' and compacted_at is not null
select count(*) = 0 from run_actions where snapshot is not null or verified_snapshot is not null
select count(*) = 0 from run_steps
select count(*) = 1 from run_actions where type = 'end'
select count(*) > 0 and bool_and(verdict is not null) from battle_sessions
select (select state from fact_backfill) = 'done'
