select (select count(*) from runs) = 1 and (select status from runs) = 'Won'
select count(*) = 0 from run_steps where status <> 'Verified'
select (select count(*) from wallet_ledger) = 0 and (select count(*) from completion_marks) = 0
