select count(*) = 1 from runs where status = 'Won'
select count(*) = 2 from run_floors
select count(*) = 0 from run_steps where status in ('Pending', 'Rejected')
