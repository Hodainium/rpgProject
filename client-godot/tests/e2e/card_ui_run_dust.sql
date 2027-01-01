select count(*) = 1 and bool_and(status in ('Won', 'Lost')) from runs
select count(*) > 0 and bool_and(status = 'Verified') from run_steps
