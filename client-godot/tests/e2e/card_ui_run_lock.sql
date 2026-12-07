select (select count(*) from runs) = 1 and (select count(*) from runs where status = 'Abandoned') = 1
