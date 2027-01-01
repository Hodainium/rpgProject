-- Spec remove-run-lock (slice 7e2): a run plays from its own copy of the account's cards, so nothing holds them while it runs.
DROP TABLE run_locks;
-- Lock facts (RunStarted, RunEnded) parked before this build: nothing handles them any more. The topic is stored with its
-- environment prefix. A payout is parked from run.verified and stays.
DELETE FROM economy_parked_events WHERE topic LIKE '%run.facts';
DELETE FROM economy_consumer_offsets WHERE group_name = 'rpg-economy-locks';
