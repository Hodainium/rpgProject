-- Spec live-dashboard 3.3 (slice 7): the players' display names, and the indexes that keep /now and /feed on a bounded recent
-- window of each table. No view: both routes read the projection tables (facts as received), not the 60 s aggregates.

-- L17: the newest name per player, from Economy's PlayerSessionStarted (its DisplayName). Moves only to a fact with a newer
-- occurredAt, so a redelivered or late fact leaves the newest name (G6); a fact without a name writes nothing.
CREATE TABLE players (
  player_id uuid PRIMARY KEY,
  display_name text NOT NULL,
  name_at timestamptz NOT NULL);

-- The feed's newest-first reads (runs (started_at) and actions (received_at) exist since 0001).
CREATE INDEX runs_ended ON runs (ended_at);
CREATE INDEX runs_active_started ON runs (status, started_at) WHERE status = 'Active';
CREATE INDEX rollbacks_at ON rollbacks (rolled_back_at);
CREATE INDEX pack_openings_occurred ON pack_openings (occurred_at);
CREATE INDEX challenge_completions_at ON challenge_completions (completed_at);
