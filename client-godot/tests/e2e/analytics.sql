select count(*) = 3 from runs
select count(*) = 1 from runs where status = 'Won' and epoch = 1
select count(*) = 1 from runs where status = 'Lost'
select count(*) = 1 from runs where status = 'Abandoned'
select count(*) = 1 from run_rollbacks
select count(*) = 1 from runs r where r.status = 'Lost' and exists (select 1 from run_steps s where s.run_id = r.run_id and s.to_seq = r.last_seq and s.kind = 'segment')
