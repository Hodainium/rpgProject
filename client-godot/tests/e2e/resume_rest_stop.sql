select count(*) = 1 from runs where current_floor >= 1 and epoch = 0
select count(*) >= 1 from run_actions n join run_actions c on c.run_id = n.run_id and c.seq = n.seq + 1 where n.type = 'next_floor' and c.type = 'choose' and c.floor = n.floor
select count(*) > 4 and bool_and(status = 'Verified') from run_steps
select count(*) = 0 from run_floors f join runs r using (run_id) where f.floor <= r.current_floor - 1 and f.verified_at is null
