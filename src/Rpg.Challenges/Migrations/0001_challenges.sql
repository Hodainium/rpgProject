-- Spec challenges 3.4 (slice 4j): the Challenges service's own database, rpg_challenges. Ids and numbers only: what a player
-- completed and what it pays. The gems are Economy's (it applies ChallengeCompleted from challenge.facts); names are the client's.

-- J4, F15: the catalog, versioned. A fact is matched by the version in force at its time (the latest effective_from at or before
-- it; before the first version, the first version).
CREATE TABLE challenge_catalogs (
  version int PRIMARY KEY CHECK (version >= 1),
  entries jsonb NOT NULL,
  weekly_party_pool text[] NOT NULL,
  effective_from timestamptz NOT NULL,
  created_by text NOT NULL);

-- J6: what a tier pays, versioned by rule. amount 0 retires a rule: tiers still complete, nothing is paid (F16).
CREATE TABLE challenge_reward_rules (
  rule_id text NOT NULL,
  version int NOT NULL CHECK (version >= 1),
  currency text NOT NULL,
  amount int NOT NULL CHECK (amount >= 0),
  effective_from timestamptz NOT NULL,
  created_by text NOT NULL,
  PRIMARY KEY (rule_id, version));

-- J8: only pinned weeks; every other week's set is drawn from the catalog's weekly pool.
CREATE TABLE challenge_weeks (
  week_key text PRIMARY KEY,
  entry_ids text[] NOT NULL,
  pinned_by text NOT NULL,
  pinned_at timestamptz NOT NULL);

-- One counter per player, challenge and cycle. Counters only add or take a max, so any order gives the same value (F6).
CREATE TABLE challenge_progress (
  player_id uuid NOT NULL,
  challenge_id text NOT NULL,
  cycle_key text NOT NULL,
  value bigint NOT NULL CHECK (value >= 0),
  updated_at timestamptz NOT NULL,
  PRIMARY KEY (player_id, challenge_id, cycle_key));

-- Each tier once per cycle (F5: the unique key; J11: each row is a ChallengeCompleted, the Inbox's prompt).
CREATE TABLE challenge_completions (
  id uuid PRIMARY KEY,
  player_id uuid NOT NULL,
  challenge_id text NOT NULL,
  tier int NOT NULL CHECK (tier >= 1),
  cycle_key text NOT NULL,
  reward_rule text NOT NULL,
  rule_version int NOT NULL,
  currency text NOT NULL,
  amount int NOT NULL CHECK (amount >= 0),
  run_id uuid NOT NULL,
  source_event_id uuid NOT NULL,
  completed_at timestamptz NOT NULL,        -- the deciding fact's time (J7)
  recorded_at timestamptz NOT NULL DEFAULT now(),   -- when it was counted: the read's LastCompletedAt (the client's NEW marker)
  UNIQUE (player_id, challenge_id, tier, cycle_key));
CREATE INDEX challenge_completions_player ON challenge_completions (player_id, challenge_id, cycle_key);

-- The shared consumer host's tables (spec economy-split E14): the events handled, and the ones parked.
CREATE TABLE challenge_processed_events (
  event_id uuid PRIMARY KEY,
  processed_at timestamptz NOT NULL DEFAULT now());

CREATE TABLE challenge_parked_events (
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

-- J12, J14: Challenges' own outbox, the shared outbox's shape (Economy's 0003_economy_outbox.sql), drained by its relay to
-- challenge.facts. A completion inserts its fact here in the transaction that records it; ids are deterministic.
CREATE TABLE challenge_outbox (
  id uuid PRIMARY KEY,                       -- the fact's event id; also the Kafka message-id header
  seq bigint GENERATED ALWAYS AS IDENTITY,   -- relay order (a uuid is not ordered)
  destination text NOT NULL CHECK (destination = 'kafka'),
  topic text NOT NULL,                       -- unprefixed: challenge.facts
  key text NOT NULL,                         -- the player id: the ordering scope
  type text NOT NULL,
  payload jsonb NOT NULL,
  traceparent text,
  created_at timestamptz NOT NULL DEFAULT now(),
  published_at timestamptz,
  leased_until timestamptz,
  attempts int NOT NULL DEFAULT 0,
  dead_lettered_at timestamptz,
  dead_letter_reason text,
  lease_token uuid);
CREATE INDEX challenge_outbox_unpublished ON challenge_outbox (seq) WHERE published_at IS NULL AND dead_lettered_at IS NULL;
CREATE INDEX challenge_outbox_key ON challenge_outbox (destination, key, seq) WHERE published_at IS NULL AND dead_lettered_at IS NULL;
CREATE INDEX challenge_outbox_stats ON challenge_outbox (destination, created_at) WHERE published_at IS NULL;

-- J10: counting starts with the slice. The group reads run.verified from the earliest offset (kept forever) and 4b's backfill can
-- send old facts again: a fact of a run started before this row counts nothing (before_cutover).
CREATE TABLE challenge_cutover (
  id int PRIMARY KEY CHECK (id = 1),
  enabled_at timestamptz NOT NULL DEFAULT now());
INSERT INTO challenge_cutover (id) VALUES (1);
