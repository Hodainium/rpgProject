-- Spec economy-split E8 (PR 4b, user 2026-12-07): one run lock per run instead of one per player. A run start adds its run's
-- lock and never replaces another; each lock is released only by its own run's RunEnded (or dropped by the orphan check). A start
-- Runs never wrote leaves the previous run's lock holding (the safe side); the late-start guard by run id order is gone.
ALTER TABLE run_locks DROP CONSTRAINT run_locks_pkey;
ALTER TABLE run_locks ADD PRIMARY KEY (player_id, run_id);
-- The run that holds a player's cards is the newest open lock (a card acquired at or before any open lock is held by it).
CREATE INDEX run_locks_player_open ON run_locks (player_id, locked_at DESC) WHERE ended_at IS NULL;
