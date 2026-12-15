-- Spec data-retention (slice 7b, PR 1). Analytics' data never expires (DR9); only its receipts do (DR5), now that the watermark
-- (DR6) guards a redelivery without them.

-- DR6: each group's highest applied offset per topic and partition, written in the projector's batch transaction.
CREATE TABLE consumer_offsets (
  group_name text NOT NULL,
  topic text NOT NULL,
  partition int NOT NULL,
  applied_offset bigint NOT NULL,       -- the highest offset whose effect is committed in this database
  updated_at timestamptz NOT NULL,
  PRIMARY KEY (group_name, topic, partition));

-- DR5: processed-event rows are deleted 7 days after processed_at (Retention:ProcessedKeep), by age.
CREATE INDEX processed_events_age ON processed_events (processed_at);

-- DR15: a gift never claimed that expired (Economy's GiftExpired), idempotent by the gift's id.
CREATE TABLE gifts_expired (
  gift_id uuid PRIMARY KEY,
  player_id uuid NOT NULL,
  gems int NOT NULL,
  sent_at timestamptz NOT NULL,
  expired_at timestamptz NOT NULL);

-- Gifts: sent (by the GiftSent's day), claimed (gift_claim credits, by the claim's day) and expired (by the day of expiry). The
-- totals neither claimed nor expired are read live by the API (no window).
DROP MATERIALIZED VIEW agg_gifts;
CREATE MATERIALIZED VIEW agg_gifts AS
SELECT day, sum(sent)::bigint AS sent, sum(gems_sent)::bigint AS gems_sent, sum(claimed)::bigint AS claimed,
       sum(gems_claimed)::bigint AS gems_claimed, sum(expired)::bigint AS expired, sum(gems_expired)::bigint AS gems_expired
FROM (
  SELECT (occurred_at AT TIME ZONE 'UTC')::date AS day, 1 AS sent, gems AS gems_sent, 0 AS claimed, 0 AS gems_claimed,
         0 AS expired, 0 AS gems_expired
  FROM gifts_sent
  UNION ALL
  SELECT (occurred_at AT TIME ZONE 'UTC')::date, 0, 0, 1, amount, 0, 0 FROM gem_credits WHERE reason = 'gift_claim'
  UNION ALL
  SELECT (expired_at AT TIME ZONE 'UTC')::date, 0, 0, 0, 0, 1, gems FROM gifts_expired
) u
GROUP BY day;
CREATE UNIQUE INDEX agg_gifts_key ON agg_gifts (day);
