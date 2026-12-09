select count(*) = 1 from battle_sessions_voided where status = 'Rejected' and verdict->>'errorCode' = '2002'
select (select status from runs) = 'Won'
