select count(*) >= 2 from battle_sessions
select bool_and(status = 'Verified' and verdict is not null) from battle_sessions
select bool_and(attempts = 1) from battle_sessions
