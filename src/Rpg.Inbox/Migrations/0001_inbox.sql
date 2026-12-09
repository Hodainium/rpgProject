-- Spec player-inbox 3.3 (slice 4e): the Inbox's own database, rpg_inbox. Ids and amounts for prompts (the client words them, I6);
-- mail keeps its text. Nothing here is money: a gift's gems are held and paid by Economy, the Inbox only shows them (I4).

-- Main-menu prompts: one per (player, source), a boss battle's marks grouped into one (I7, source_key mark:{battleId}:{challengeId}).
CREATE TABLE inbox_prompts (
  id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  player_id uuid NOT NULL,
  kind text NOT NULL,                              -- challenge_reward
  challenge_id text NOT NULL,
  tier int,
  tier_count int,
  weekly boolean NOT NULL,
  gems int NOT NULL CHECK (gems >= 0),
  source_key text NOT NULL,
  created_at timestamptz NOT NULL,
  acked_at timestamptz,
  -- Raised by every change (a later mark's gems): the ack names the version the player saw, so a changed prompt shows again.
  version bigint NOT NULL DEFAULT 1,
  -- The characters whose marks are counted (I7): Economy pays one mark per character per battle and challenge, so a mark of a
  -- counted character adds nothing. The prompt is idempotent by its own data, not by inbox_processed_events.
  characters text[] NOT NULL DEFAULT '{}',
  UNIQUE (player_id, source_key));
CREATE INDEX inbox_prompts_waiting ON inbox_prompts (player_id, id) WHERE acked_at IS NULL;
-- The retention sweep (Inbox:PromptRetention) reads acknowledged prompts by age.
CREATE INDEX inbox_prompts_acked ON inbox_prompts (acked_at) WHERE acked_at IS NOT NULL;

-- The mailbox: gifts (from Economy's GiftSent) and text messages (the admin send). Deleting is soft, so a redelivered fact never
-- brings a message back (I12).
CREATE TABLE inbox_mail (
  id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  player_id uuid NOT NULL,
  kind text NOT NULL,                              -- gift | message
  sender text NOT NULL,
  title text NOT NULL,
  body text NOT NULL,
  gems int NOT NULL DEFAULT 0 CHECK (gems >= 0),
  gift_id uuid UNIQUE,
  source_key text NOT NULL,
  created_at timestamptz NOT NULL,
  read_at timestamptz,
  claimed_at timestamptz,
  deleted_at timestamptz,
  UNIQUE (player_id, source_key));
CREATE INDEX inbox_mail_live ON inbox_mail (player_id, id DESC) WHERE deleted_at IS NULL;

-- 2.1, F14: a claim that arrived before its gift's mail (only after a redrive) is remembered, and the mail is inserted claimed.
CREATE TABLE inbox_gift_claims (
  gift_id uuid PRIMARY KEY,
  claimed_at timestamptz NOT NULL);

-- The shared consumer host's tables (spec economy-split E14): the events each group handled, and the ones it parked.
CREATE TABLE inbox_processed_events (
  event_id uuid PRIMARY KEY,
  group_name text NOT NULL,
  processed_at timestamptz NOT NULL DEFAULT now());
-- Only a shortcut (every write is idempotent by its own key), so the sweep deletes rows past Inbox:ProcessedRetention.
CREATE INDEX inbox_processed_events_age ON inbox_processed_events (processed_at);

CREATE TABLE inbox_parked_events (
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

-- I8: counting starts with the slice. The groups read economy.facts from the earliest offset (kept forever); a fact that
-- occurred before this row makes nothing (before_cutover), or every player would get every reward since 4h as a prompt.
CREATE TABLE inbox_cutover (
  id int PRIMARY KEY CHECK (id = 1),
  enabled_at timestamptz NOT NULL DEFAULT now());
INSERT INTO inbox_cutover (id) VALUES (1);
