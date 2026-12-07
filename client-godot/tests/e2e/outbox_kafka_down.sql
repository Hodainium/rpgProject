select (select status from runs) = 'Won' and (select verified_seq from runs) = (select end_seq from runs) and (select epoch from runs) = 0
select count(*) > 2 and bool_and(status = 'Verified') from run_steps
select count(*) = (select count(*) from run_steps) and bool_and(published_at is not null and dead_lettered_at is null) from outbox where type = 'VerifyStepJob'
select bool_and(published_at is not null and dead_lettered_at is null) from outbox
select bool_or(attempts > 1) from outbox
select bool_and(published_at > (select at from e2e_marks where name = 'kafka-start')) from outbox
select count(*) = 0 from run_rollbacks
