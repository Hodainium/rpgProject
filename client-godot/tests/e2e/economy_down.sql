select (select count(*) from runs) = 2 and (select count(*) from runs where status = 'Won') = 1 and (select count(*) from runs where status = 'Active') = 1
select count(*) = 0 from run_steps s join runs r using (run_id) where r.status = 'Won' and s.status <> 'Verified'
