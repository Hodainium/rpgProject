-- Spec game-analytics 3.4: the projection tables of the analytics store (rpg_analytics, its own Postgres server, G2).
-- Every fact is stored as it is, idempotent by event id (processed_events) and by natural key (ON CONFLICT DO NOTHING), so
-- the order facts arrive in never matters (G6). Whether an action is live or verified is derived at read time (0002).

CREATE TABLE processed_events (
  event_id uuid PRIMARY KEY,
  topic text NOT NULL,
  type text NOT NULL,
  partition int NOT NULL,
  "offset" bigint NOT NULL,
  processed_at timestamptz NOT NULL DEFAULT now());

-- A RunEnded or PrefixAdvanced may arrive before RunStarted (G6): every write is an upsert that fills only its own columns.
-- verified_seq = GREATEST (I1, I2: correct without the epoch). The end columns (status, last_seq, floor_reached, ended_at)
-- are written together, only by a RunEnded whose status ranks at or above the stored one (G19, status_rank below).
CREATE TABLE runs (
  run_id uuid PRIMARY KEY,
  player_id uuid NOT NULL,
  ruleset_version text,
  run_structure_id text,
  character_ids text[],
  party_key text,          -- the character ids sorted by ordinal string order, joined with ','
  started_at timestamptz,
  status text NOT NULL DEFAULT 'Active',
  ended_at timestamptz,
  epoch int NOT NULL DEFAULT 0,
  last_seq int,
  verified_seq int NOT NULL DEFAULT 0,
  floor_reached int);
CREATE INDEX runs_player_started ON runs (player_id, started_at);
CREATE INDEX runs_started ON runs (started_at);

CREATE TABLE actions (
  run_id uuid, epoch int, seq int,
  player_id uuid NOT NULL,
  floor int NOT NULL,
  type text NOT NULL,
  cell int, page int, choice int,
  item_id text, kind text, character_id text, price int, chapter text,
  played_at timestamptz NOT NULL,
  received_at timestamptz NOT NULL,
  PRIMARY KEY (run_id, epoch, seq));
CREATE INDEX actions_received ON actions (received_at);

CREATE TABLE offers (
  run_id uuid, epoch int, seq int, placement int,
  item_id text NOT NULL, kind text NOT NULL, source text NOT NULL, price int NOT NULL,
  PRIMARY KEY (run_id, epoch, seq, placement, source));
CREATE INDEX offers_item ON offers (run_id, item_id, seq);

CREATE TABLE battles (
  run_id uuid, epoch int, seq int,
  battle_id text NOT NULL,
  encounter_id text NOT NULL,
  floor int,
  depth int,
  party_unit_ids text[] NOT NULL,
  claimed_outcome text NOT NULL,
  PRIMARY KEY (run_id, epoch, seq));

-- unit_id: the actor P{slot} resolved through the battle's conditions (Party[slot].UnitDefId): data, not a rule.
CREATE TABLE moves (
  run_id uuid, epoch int, seq int, ordinal int,
  unit_id text NOT NULL,
  ability text NOT NULL,
  extra boolean NOT NULL,
  interrupt boolean NOT NULL,
  PRIMARY KEY (run_id, epoch, seq, ordinal));

CREATE TABLE floors (
  run_id uuid, floor int,
  chapter text, end_seq int, verified_at timestamptz, digest jsonb,
  PRIMARY KEY (run_id, floor));

CREATE TABLE floor_rooms (
  run_id uuid, floor int, cell int,
  kind text, encounter_id text, event_id text,
  PRIMARY KEY (run_id, floor, cell));

-- G22: RunVerified as received; the leaderboards' source (spec 7: the boards themselves are PR 3).
CREATE TABLE verified_runs (
  run_id uuid PRIMARY KEY,
  player_id uuid NOT NULL,
  status text NOT NULL,
  character_ids text[] NOT NULL,
  floor_reached int NOT NULL,
  party_moves bigint NOT NULL,
  started_at timestamptz NOT NULL,
  verified_at timestamptz NOT NULL);

CREATE TABLE rollbacks (
  run_id uuid, epoch int,
  rollback_to_seq int NOT NULL,
  reason text NOT NULL,
  terminal boolean NOT NULL,
  rolled_back_at timestamptz NOT NULL,
  PRIMARY KEY (run_id, epoch));

-- G8: a message that failed for its content. event_id: the message-id header, or FactIds.Of("unreadable:{topic}:{partition}:{offset}").
-- headers: [{"key": name, "value": base64}], as received.
CREATE TABLE parked_events (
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

-- G19: Active < Lost = Abandoned = Won < Rejected. A fact never lowers a status.
CREATE FUNCTION status_rank(status text) RETURNS int LANGUAGE sql IMMUTABLE AS $$
  SELECT CASE status WHEN 'Rejected' THEN 2 WHEN 'Won' THEN 1 WHEN 'Lost' THEN 1 WHEN 'Abandoned' THEN 1 ELSE 0 END
$$;
