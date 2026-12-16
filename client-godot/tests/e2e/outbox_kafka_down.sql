select (select status from runs) = 'Won' and (select verified_seq from runs) = (select end_seq from runs) and (select epoch from runs) = 0
select count(*) > 2 and bool_and(status = 'Verified') from run_steps
select count(*) = 0 from outbox
select count(*) = 0 from run_rollbacks
