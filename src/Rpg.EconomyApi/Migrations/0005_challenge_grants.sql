-- Spec challenges 3.5 (slice 4j): the grant consumer (rpg-economy-grants on challenge.facts) parks into a table of its own. Not the
-- payouts' economy_parked_events: FactRedrive replays every row of its table, so a shared table would send a parked grant through
-- the payout handler, and the payouts' parked gauge and alert would fire for a grant (F26). economy_processed_events is shared
-- (keyed by event id, group_name 'rpg-economy-grants'); wallet_ledger rows of a grant carry reason challenge_grant.
CREATE TABLE economy_grant_parked_events (
  event_id uuid PRIMARY KEY,
  topic text NOT NULL,
  partition int NOT NULL,
  "offset" bigint NOT NULL,
  type text,
  key text,
  value bytea NOT NULL,
  headers jsonb NOT NULL,
  reason text NOT NULL,
  attempts int NOT NULL,
  parked_at timestamptz NOT NULL DEFAULT now());
