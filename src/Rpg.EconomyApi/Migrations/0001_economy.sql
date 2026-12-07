-- Spec economy-split 3.5 (PR 4): Economy's own database, rpg_economy. The tables copied from Runs keep their shape (Runs'
-- migrations 0004-0021), with three differences: the account row is `accounts` (from Runs' `players`, E13), a completion mark
-- no longer references a battle session (Runs' table), and the wallet ledger has no pending state (E3: `released | voided`).
-- New: run_locks (E8), the consumer's processed and parked events, economy_cutover (E12).

CREATE TABLE accounts (
  player_id uuid PRIMARY KEY,
  display_name text NOT NULL,
  account_session bigint NOT NULL DEFAULT 0,
  created_at timestamptz NOT NULL DEFAULT now());

-- E8: one row per player, replaced by the next run start; a lock is open while ended_at is NULL. started_seen_at: the run's
-- RunStarted arrived (a lock without it for 10 minutes is checked with Runs when a dust meets it: the orphan check). The pool
-- is kept so a retried run-start call with the same run id answers the same pool.
CREATE TABLE run_locks (
  player_id uuid PRIMARY KEY REFERENCES accounts,
  run_id uuid NOT NULL,
  locked_at timestamptz NOT NULL,
  started_seen_at timestamptz,
  ended_at timestamptz,
  unlocked_characters jsonb,
  card_pool jsonb,
  party jsonb);   -- the run start's character ids: a replay by run id must ask for the same party
CREATE INDEX run_locks_open ON run_locks (locked_at) WHERE ended_at IS NULL;

CREATE TABLE wallets (
  player_id uuid PRIMARY KEY REFERENCES accounts,
  gems bigint NOT NULL DEFAULT 0 CHECK (gems >= 0),
  dust bigint NOT NULL DEFAULT 0 CHECK (dust >= 0),
  account_version bigint NOT NULL DEFAULT 0,
  updated_at timestamptz NOT NULL DEFAULT now());

CREATE TABLE wallet_ledger (
  id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  player_id uuid NOT NULL REFERENCES accounts,
  currency text NOT NULL CHECK (currency IN ('gems', 'dust')),
  delta integer NOT NULL CHECK (delta <> 0),
  reason text NOT NULL,
  ref_battle_id text,
  idempotency_key text NOT NULL UNIQUE,
  created_at timestamptz NOT NULL DEFAULT now(),
  challenge_id text,
  rule_version integer,
  cycle_key text,
  status text NOT NULL DEFAULT 'released' CHECK (status IN ('released', 'voided')),
  released_at timestamptz,
  character_id text,
  rule_ref text,
  voided_at timestamptz,
  void_reason text CHECK (void_reason IN ('rollback', 'already_marked', 'superseded')),
  CONSTRAINT wallet_ledger_void_set CHECK ((status = 'voided') = (voided_at IS NOT NULL AND void_reason IS NOT NULL)));
CREATE INDEX wallet_ledger_player ON wallet_ledger (player_id, id DESC);

CREATE TABLE completion_marks (
  player_id uuid NOT NULL REFERENCES accounts,
  character_id text NOT NULL,
  challenge_id text NOT NULL,
  battle_id text NOT NULL,
  granted_at timestamptz NOT NULL DEFAULT now(),
  cycle_key text NOT NULL DEFAULT 'once',
  PRIMARY KEY (player_id, character_id, challenge_id, cycle_key));

CREATE TABLE reward_rules (
  id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  challenge_id text NOT NULL CHECK (challenge_id <> '' AND challenge_id !~ '[:\s]'),
  currency text NOT NULL CHECK (currency = 'gems'),
  amount integer NOT NULL CHECK (amount >= 0),
  version integer NOT NULL CHECK (version >= 1),
  effective_from timestamptz NOT NULL DEFAULT now(),
  created_by text NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  cycle text NOT NULL DEFAULT 'once' CHECK (cycle IN ('once', 'weekly')),
  ends_at timestamptz,
  UNIQUE (challenge_id, version));
CREATE INDEX reward_rules_latest ON reward_rules (challenge_id, version DESC);

CREATE TABLE reward_cycle_resets (
  id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  challenge_id text NOT NULL,
  player_id uuid REFERENCES accounts,                 -- null = a reset for everyone
  generation integer NOT NULL CHECK (generation >= 1),
  reset_by text NOT NULL,
  reason text,
  reset_at timestamptz NOT NULL DEFAULT now());
CREATE UNIQUE INDEX reward_cycle_resets_scope
  ON reward_cycle_resets (challenge_id, COALESCE(player_id, '00000000-0000-0000-0000-000000000000'::uuid), generation);

CREATE TABLE catalog_versions (
  catalog_version integer PRIMARY KEY,
  catalog_hash text NOT NULL,
  document jsonb NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now());

CREATE TABLE cards (
  card_id text PRIMARY KEY,
  kind text NOT NULL CHECK (kind IN ('character', 'item')),
  rarity text NOT NULL CHECK (rarity IN ('common', 'rare', 'epic', 'legendary', 'mythic')),
  set_id text NOT NULL,
  core boolean NOT NULL DEFAULT false,
  pools text[] NOT NULL DEFAULT '{}',
  retired boolean NOT NULL DEFAULT false,
  catalog_version integer NOT NULL);

CREATE TABLE card_holdings (
  player_id uuid NOT NULL REFERENCES accounts,
  card_id text NOT NULL REFERENCES cards,
  acquired_at timestamptz NOT NULL DEFAULT now(),
  source text NOT NULL CHECK (source IN ('pack', 'craft')),
  PRIMARY KEY (player_id, card_id));

CREATE TABLE card_ledger (
  id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  player_id uuid NOT NULL REFERENCES accounts,
  card_id text NOT NULL REFERENCES cards,
  delta smallint NOT NULL CHECK (delta IN (1, -1)),
  reason text NOT NULL CHECK (reason IN ('pack', 'craft', 'dust')),
  ref_id text,
  idempotency_key text NOT NULL UNIQUE,
  created_at timestamptz NOT NULL DEFAULT now());
CREATE INDEX card_ledger_player ON card_ledger (player_id, id DESC);

CREATE TABLE card_rates (
  rarity text NOT NULL,
  version integer NOT NULL,
  dust_value integer NOT NULL CHECK (dust_value > 0),
  craft_cost integer NOT NULL,
  effective_from timestamptz NOT NULL DEFAULT now(),
  created_by text NOT NULL,
  CHECK (craft_cost > dust_value),
  PRIMARY KEY (rarity, version));

CREATE TABLE pack_types (
  pack_id text NOT NULL,
  version integer NOT NULL,
  name text NOT NULL,
  price_gems integer NOT NULL CHECK (price_gems > 0),
  card_count integer NOT NULL CHECK (card_count >= 1 AND card_count <= 20),
  odds jsonb NOT NULL,
  set_ids text[] NOT NULL,
  retired boolean NOT NULL DEFAULT false,
  pity jsonb NOT NULL DEFAULT '{}',
  first_guarantees jsonb NOT NULL DEFAULT '{}',
  min_rarity text,
  effective_from timestamptz NOT NULL DEFAULT now(),
  created_by text NOT NULL,
  refund_unopened boolean NOT NULL DEFAULT false,
  PRIMARY KEY (pack_id, version));

CREATE TABLE pack_pity (
  player_id uuid NOT NULL REFERENCES accounts,
  pack_id text NOT NULL,
  rarity text NOT NULL,
  missed integer NOT NULL CHECK (missed >= 0),
  PRIMARY KEY (player_id, pack_id, rarity));

CREATE TABLE pack_openings (
  opening_id uuid PRIMARY KEY,
  player_id uuid NOT NULL REFERENCES accounts,
  pack_id text NOT NULL,
  pack_version integer NOT NULL,
  catalog_version integer NOT NULL,
  draw_seed bigint NOT NULL,
  pity_before jsonb NOT NULL,
  result jsonb NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now());
CREATE INDEX pack_openings_player ON pack_openings (player_id, created_at DESC);

CREATE TABLE pack_inventory (
  player_id uuid NOT NULL REFERENCES accounts,
  pack_id text NOT NULL,
  count integer NOT NULL CHECK (count >= 0),
  updated_at timestamptz NOT NULL,
  refund_held_version integer,
  PRIMARY KEY (player_id, pack_id));

CREATE TABLE pack_ledger (
  id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  player_id uuid NOT NULL REFERENCES accounts,
  pack_id text NOT NULL,
  pack_version integer NOT NULL,
  delta integer NOT NULL CHECK (delta <> 0),
  reason text NOT NULL CHECK (reason IN ('buy', 'open', 'refund')),
  request_key uuid NOT NULL,
  opening_id uuid,
  created_at timestamptz NOT NULL);
CREATE INDEX pack_ledger_player ON pack_ledger (player_id, created_at);
CREATE UNIQUE INDEX pack_ledger_request ON pack_ledger (player_id, reason, request_key);

CREATE TABLE account_requests (
  player_id uuid NOT NULL REFERENCES accounts,
  request_key uuid NOT NULL,
  kind text NOT NULL CHECK (kind IN ('pack', 'dust', 'craft', 'pack_buy')),
  request_hash text NOT NULL,
  response jsonb NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (player_id, request_key));

-- The shared consumer host's tables (E14): the events each group handled, and the ones it parked.
CREATE TABLE economy_processed_events (
  event_id uuid PRIMARY KEY,
  group_name text NOT NULL,
  processed_at timestamptz NOT NULL DEFAULT now());

CREATE TABLE economy_parked_events (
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

-- E12: written once by the copy command (Rpg.EconomyApi --copy-from), with the source's row counts and sums.
CREATE TABLE economy_cutover (
  id int PRIMARY KEY CHECK (id = 1),
  copied_at timestamptz NOT NULL,
  source_counts jsonb NOT NULL);
