-- Spec analytics-economy 3.3 (slice 4k): what Analytics keeps of economy.facts (group rpg-analytics-economy) and
-- challenge.facts (group rpg-analytics-challenges). Each fact is stored as it is, idempotent by event id (the shared
-- processed_events) and by its natural key (ON CONFLICT DO NOTHING), so the views come out the same however the facts
-- arrived (AE4). The one latest-wins row is the wallet snapshot, which moves only to a higher AccountVersion, per currency.
-- occurred_at is the envelope's, UTC; day is its UTC day. No verified split (AE5): every one of these facts is final.

-- GemsCredited. run_id: null for a credit that is not about a run (Guid.Empty on the wire). challenge_id and tier as sent
-- (AE12): a challenge_grant credit published before AE12 has its combined id and tier null, and stays out of `granted`.
CREATE TABLE gem_credits (
  event_id uuid PRIMARY KEY,
  player_id uuid NOT NULL,
  run_id uuid,
  reason text NOT NULL,
  amount int NOT NULL,
  challenge_id text,
  tier int,
  character_id text,
  cycle_key text,
  gift_id uuid,
  occurred_at timestamptz NOT NULL);
CREATE INDEX gem_credits_occurred ON gem_credits (occurred_at);
CREATE INDEX gem_credits_gift ON gem_credits (gift_id) WHERE gift_id IS NOT NULL;

CREATE TABLE pack_buys (
  event_id uuid PRIMARY KEY,
  player_id uuid NOT NULL,
  pack_id text NOT NULL,
  pack_version int NOT NULL,
  count int NOT NULL,
  price_each int NOT NULL,
  occurred_at timestamptz NOT NULL);

CREATE TABLE pack_openings (
  opening_id uuid PRIMARY KEY,
  event_id uuid NOT NULL,
  player_id uuid NOT NULL,
  pack_id text NOT NULL,
  pack_version int NOT NULL,
  occurred_at timestamptz NOT NULL);

-- The cards of an opening, in draw order (ordinal 0 first).
CREATE TABLE pack_cards (
  opening_id uuid,
  ordinal int,
  card_id text NOT NULL,
  rarity text NOT NULL,
  auto_dusted boolean NOT NULL,
  dust_gained int NOT NULL,
  pity boolean NOT NULL,
  PRIMARY KEY (opening_id, ordinal));

CREATE TABLE pack_refunds (
  event_id uuid PRIMARY KEY,
  player_id uuid NOT NULL,
  pack_id text NOT NULL,
  pack_version int NOT NULL,
  count int NOT NULL,
  gems int NOT NULL,
  occurred_at timestamptz NOT NULL);

-- Dusting by hand (a pack's duplicates are in pack_cards).
CREATE TABLE card_dusts (
  event_id uuid PRIMARY KEY,
  player_id uuid NOT NULL,
  card_id text NOT NULL,
  rarity text NOT NULL,
  dust int NOT NULL,
  occurred_at timestamptz NOT NULL);

CREATE TABLE card_crafts (
  event_id uuid PRIMARY KEY,
  player_id uuid NOT NULL,
  card_id text NOT NULL,
  rarity text NOT NULL,
  cost int NOT NULL,
  occurred_at timestamptz NOT NULL);

-- GiftSent without its text (AE9: the mail is the Inbox's, not a figure).
CREATE TABLE gifts_sent (
  gift_id uuid PRIMARY KEY,
  player_id uuid NOT NULL,
  gems int NOT NULL,
  occurred_at timestamptz NOT NULL);

-- AE4, F2: the latest balance per currency, each with the AccountVersion it is as of. A fact carries only the balance it
-- changed (gems: GemsCredited, PackBought; dust: PackOpened, CardDusted, CardCrafted), so the other stays as it was; null
-- until a fact of that currency arrives.
CREATE TABLE wallet_balances (
  player_id uuid PRIMARY KEY,
  gems bigint,
  gems_version bigint,
  dust bigint,
  dust_version bigint);

CREATE TABLE challenge_completions (
  event_id uuid PRIMARY KEY,
  player_id uuid NOT NULL,
  challenge_id text NOT NULL,
  tier int NOT NULL,
  cycle_key text NOT NULL,
  run_id uuid,
  tier_count int NOT NULL,
  currency text NOT NULL,
  amount int NOT NULL,
  reward_rule text NOT NULL,
  rule_version int NOT NULL,
  completed_at timestamptz NOT NULL,
  UNIQUE (player_id, challenge_id, tier, cycle_key));
CREATE INDEX challenge_completions_tier ON challenge_completions (challenge_id, tier, completed_at);

-- AE3: one parked table per consumer, the shape of parked_events (the shared redrive hands a table's rows to its one handler).
CREATE TABLE economy_parked_events (LIKE parked_events INCLUDING ALL);
CREATE TABLE challenge_parked_events (LIKE parked_events INCLUDING ALL);

-- Packs: bought (count) and their gems (count × price each), opened, refunded and their gems, per pack type and day.
CREATE MATERIALIZED VIEW agg_packs AS
SELECT day, pack_id, sum(bought)::bigint AS bought, sum(gems_spent)::bigint AS gems_spent, sum(opened)::bigint AS opened,
       sum(refunded)::bigint AS refunded, sum(gems_refunded)::bigint AS gems_refunded
FROM (
  SELECT (occurred_at AT TIME ZONE 'UTC')::date AS day, pack_id, count::bigint AS bought, count::bigint * price_each AS gems_spent,
         0::bigint AS opened, 0::bigint AS refunded, 0::bigint AS gems_refunded
  FROM pack_buys
  UNION ALL
  SELECT (occurred_at AT TIME ZONE 'UTC')::date, pack_id, 0, 0, 1, 0, 0 FROM pack_openings
  UNION ALL
  SELECT (occurred_at AT TIME ZONE 'UTC')::date, pack_id, 0, 0, 0, count, gems FROM pack_refunds
) u
GROUP BY day, pack_id;
CREATE UNIQUE INDEX agg_packs_key ON agg_packs (day, pack_id);

-- Pulls: what came out of each pack type, by rarity (game-design 10).
CREATE MATERIALIZED VIEW agg_pulls AS
SELECT (o.occurred_at AT TIME ZONE 'UTC')::date AS day, o.pack_id, c.rarity,
       count(*) AS pulled, count(*) FILTER (WHERE c.auto_dusted) AS auto_dusted, count(*) FILTER (WHERE c.pity) AS pity
FROM pack_cards c JOIN pack_openings o USING (opening_id)
GROUP BY 1, 2, 3;
CREATE UNIQUE INDEX agg_pulls_key ON agg_pulls (day, pack_id, rarity);

-- Cards: pulled, auto-dusted, dusted by hand, crafted, dust gained (duplicates and by hand) and spent (crafts).
CREATE MATERIALIZED VIEW agg_cards AS
SELECT day, card_id, rarity, sum(pulled)::bigint AS pulled, sum(auto_dusted)::bigint AS auto_dusted,
       sum(dusted)::bigint AS dusted, sum(crafted)::bigint AS crafted, sum(dust_gained)::bigint AS dust_gained,
       sum(dust_spent)::bigint AS dust_spent
FROM (
  SELECT (o.occurred_at AT TIME ZONE 'UTC')::date AS day, c.card_id, c.rarity, 1 AS pulled, c.auto_dusted::int AS auto_dusted,
         0 AS dusted, 0 AS crafted, c.dust_gained AS dust_gained, 0 AS dust_spent
  FROM pack_cards c JOIN pack_openings o USING (opening_id)
  UNION ALL
  SELECT (occurred_at AT TIME ZONE 'UTC')::date, card_id, rarity, 0, 0, 1, 0, dust, 0 FROM card_dusts
  UNION ALL
  SELECT (occurred_at AT TIME ZONE 'UTC')::date, card_id, rarity, 0, 0, 0, 1, 0, cost FROM card_crafts
) u
GROUP BY day, card_id, rarity;
CREATE UNIQUE INDEX agg_cards_key ON agg_cards (day, card_id, rarity);

-- Currency flows: amount and wallet changes per currency, direction and reason. Gems in: each GemsCredited reason (a refund's
-- gems are counted here once, as their own credit). Gems out: pack_buy. Dust in: auto_dust (a pack's duplicates; one change
-- per opening that made dust), dust (by hand). Dust out: craft.
CREATE MATERIALIZED VIEW agg_currency AS
SELECT (occurred_at AT TIME ZONE 'UTC')::date AS day, 'gems'::text AS currency, 'in'::text AS direction, reason,
       sum(amount)::bigint AS amount, count(*) AS changes
FROM gem_credits GROUP BY 1, 4
UNION ALL
SELECT (occurred_at AT TIME ZONE 'UTC')::date, 'gems', 'out', 'pack_buy', sum(count::bigint * price_each)::bigint, count(*)
FROM pack_buys GROUP BY 1
UNION ALL
SELECT (o.occurred_at AT TIME ZONE 'UTC')::date, 'dust', 'in', 'auto_dust', sum(c.dust_gained)::bigint, count(DISTINCT c.opening_id)
FROM pack_cards c JOIN pack_openings o USING (opening_id) WHERE c.auto_dusted GROUP BY 1
UNION ALL
SELECT (occurred_at AT TIME ZONE 'UTC')::date, 'dust', 'in', 'dust', sum(dust)::bigint, count(*) FROM card_dusts GROUP BY 1
UNION ALL
SELECT (occurred_at AT TIME ZONE 'UTC')::date, 'dust', 'out', 'craft', sum(cost)::bigint, count(*) FROM card_crafts GROUP BY 1;
CREATE UNIQUE INDEX agg_currency_key ON agg_currency (day, currency, direction, reason);

-- Challenges: completions and the amount they were worth (by the completion's day), and the gems Economy credited for them
-- (challenge_grant credits that carry their tier, AE12, by the credit's day). The gap is a grant parked in Economy (F8).
CREATE MATERIALIZED VIEW agg_challenges AS
SELECT day, challenge_id, tier, sum(completions)::bigint AS completions, sum(amount)::bigint AS amount,
       sum(granted)::bigint AS granted
FROM (
  SELECT (completed_at AT TIME ZONE 'UTC')::date AS day, challenge_id, tier, 1 AS completions, amount, 0 AS granted
  FROM challenge_completions
  UNION ALL
  SELECT (occurred_at AT TIME ZONE 'UTC')::date, challenge_id, tier, 0, 0, amount
  FROM gem_credits WHERE reason = 'challenge_grant' AND challenge_id IS NOT NULL AND tier IS NOT NULL
) u
GROUP BY day, challenge_id, tier;
CREATE UNIQUE INDEX agg_challenges_key ON agg_challenges (day, challenge_id, tier);

-- Balances (AE8): a snapshot per currency of the accounts whose balance is known, no day. percentile_cont is a read-side
-- statistic, rounded to whole units.
CREATE MATERIALIZED VIEW agg_balances AS
SELECT 'gems'::text AS currency, count(*) AS accounts, sum(gems)::bigint AS held,
       round(percentile_cont(0.5) WITHIN GROUP (ORDER BY gems))::bigint AS p50,
       round(percentile_cont(0.9) WITHIN GROUP (ORDER BY gems))::bigint AS p90, max(gems) AS max
FROM wallet_balances WHERE gems IS NOT NULL HAVING count(*) > 0
UNION ALL
SELECT 'dust', count(*), sum(dust)::bigint,
       round(percentile_cont(0.5) WITHIN GROUP (ORDER BY dust))::bigint,
       round(percentile_cont(0.9) WITHIN GROUP (ORDER BY dust))::bigint, max(dust)
FROM wallet_balances WHERE dust IS NOT NULL HAVING count(*) > 0;
CREATE UNIQUE INDEX agg_balances_key ON agg_balances (currency);

-- Gifts: sent (by the GiftSent's day) and claimed (gift_claim credits, by the claim's day). The unclaimed totals are read live
-- by the API from gifts_sent and the claims (no window).
CREATE MATERIALIZED VIEW agg_gifts AS
SELECT day, sum(sent)::bigint AS sent, sum(gems_sent)::bigint AS gems_sent, sum(claimed)::bigint AS claimed,
       sum(gems_claimed)::bigint AS gems_claimed
FROM (
  SELECT (occurred_at AT TIME ZONE 'UTC')::date AS day, 1 AS sent, gems AS gems_sent, 0 AS claimed, 0 AS gems_claimed
  FROM gifts_sent
  UNION ALL
  SELECT (occurred_at AT TIME ZONE 'UTC')::date, 0, 0, 1, amount FROM gem_credits WHERE reason = 'gift_claim'
) u
GROUP BY day;
CREATE UNIQUE INDEX agg_gifts_key ON agg_gifts (day);
