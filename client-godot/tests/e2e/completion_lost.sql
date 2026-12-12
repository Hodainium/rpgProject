select count(*) = 1 from runs where status = 'Lost' and final_fact = 'verified'
select count(*) = 1 from run_actions where type = 'end'
