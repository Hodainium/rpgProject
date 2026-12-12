select count(*) = 1 from runs
select count(*) = 1 from runs where status = 'Lost' and final_fact = 'verified'
select count(*) = 0 from runs where status = 'Abandoned'
