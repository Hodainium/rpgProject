select (select count(*) from runs) = 1 and (select status from runs) = 'Won'
select count(*) = 0 from run_steps where status <> 'Verified'
select to_regclass('wallet_ledger') is null and to_regclass('completion_marks') is null and to_regclass('wallets') is null
