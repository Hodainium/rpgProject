-- Spec game-analytics 3.5: the derivations (plain views) and the aggregates (materialized views, refreshed CONCURRENTLY by
-- the refresher, G7). Every aggregate is bucketed by UTC day and split by verified (G14), so the read API can sum any window
-- either way. All views read only the projection tables of 0001, so they come out identical however the facts arrived.

-- G6: an action is live unless a later rollback of its run cut below it.
CREATE VIEW live_actions AS
SELECT a.* FROM actions a
WHERE NOT EXISTS (
  SELECT 1 FROM rollbacks r WHERE r.run_id = a.run_id AND r.epoch > a.epoch AND a.seq > r.rollback_to_seq);

-- G14: a live action is verified when its seq is inside the run's verified prefix. day: its UTC receipt day.
CREATE VIEW action_facts AS
SELECT a.*, a.seq <= r.verified_seq AS verified, (a.received_at AT TIME ZONE 'UTC')::date AS day
FROM live_actions a JOIN runs r USING (run_id);

-- G14: a run is verified when Won, or Lost / Abandoned with every action verified. day: its UTC start day. A run abandoned
-- before any upload (last_seq 0) is not: Runs reports it verified only once its genesis replay passes (spec 9, PR 1), which
-- analytics cannot see, and such a run has no action to count.
CREATE VIEW run_facts AS
SELECT r.*,
       COALESCE(r.status = 'Won'
                OR (r.status IN ('Lost', 'Abandoned') AND r.last_seq > 0 AND r.verified_seq >= r.last_seq), false) AS verified,
       (r.started_at AT TIME ZONE 'UTC')::date AS day
FROM runs r;

-- When the materialized views were last refreshed (the API's asOf); one row.
CREATE TABLE view_refreshes (id int PRIMARY KEY CHECK (id = 1), refreshed_at timestamptz);
INSERT INTO view_refreshes (id, refreshed_at) VALUES (1, NULL);

-- Characters (game-design 10): runs, wins, ended runs and floors reached per character of the party. Runs whose RunStarted
-- has not arrived yet (no party, no start day) wait until it does.
CREATE MATERIALIZED VIEW agg_characters AS
SELECT r.day, r.verified, c.character_id,
       count(*) AS runs,
       count(*) FILTER (WHERE r.status = 'Won') AS wins,
       count(*) FILTER (WHERE r.status <> 'Active') AS ended_runs,
       COALESCE(sum(r.floor_reached) FILTER (WHERE r.status <> 'Active'), 0) AS floors_reached_sum
FROM run_facts r
CROSS JOIN LATERAL (SELECT DISTINCT x AS character_id FROM unnest(r.character_ids) AS x) c
WHERE r.started_at IS NOT NULL
GROUP BY r.day, r.verified, c.character_id;
CREATE UNIQUE INDEX agg_characters_key ON agg_characters (day, verified, character_id);

-- Parties: one row per set of characters (party_key), any slot order.
CREATE MATERIALIZED VIEW agg_parties AS
SELECT r.day, r.verified, r.party_key,
       count(*) AS runs,
       count(*) FILTER (WHERE r.status = 'Won') AS wins,
       COALESCE(sum(r.floor_reached) FILTER (WHERE r.status <> 'Active'), 0) AS floors_reached_sum
FROM run_facts r
WHERE r.started_at IS NOT NULL AND r.party_key IS NOT NULL
GROUP BY r.day, r.verified, r.party_key;
CREATE UNIQUE INDEX agg_parties_key ON agg_parties (day, verified, party_key);

-- Moves: the party's decisions in live battles (the action log holds only those), One More and interrupts counted apart.
CREATE MATERIALIZED VIEW agg_moves AS
SELECT a.day, a.verified, m.unit_id, m.ability,
       count(*) AS uses,
       count(*) FILTER (WHERE m.extra) AS extra,
       count(*) FILTER (WHERE m.interrupt) AS interrupts
FROM moves m JOIN action_facts a USING (run_id, epoch, seq)
GROUP BY a.day, a.verified, m.unit_id, m.ability;
CREATE UNIQUE INDEX agg_moves_key ON agg_moves (day, verified, unit_id, ability);

-- Items: offered (every offer of a live action, character ''), and taken / bought per receiving character. A take or buy is
-- counted under the source of the latest earlier live offer of the same item in its run; with none, Shop for a buy, Other
-- for a take. character_id '' stands for none (the unique index needs a value).
CREATE MATERIALIZED VIEW agg_items AS
WITH offered AS (
  SELECT a.day, a.verified, o.item_id, o.kind, o.source, ''::text AS character_id,
         count(*) AS offered, 0::bigint AS taken, 0::bigint AS bought, 0::bigint AS coins_spent
  FROM offers o JOIN action_facts a USING (run_id, epoch, seq)
  GROUP BY 1, 2, 3, 4, 5
), taken AS (
  SELECT a.day, a.verified, a.item_id, COALESCE(a.kind, 'Item') AS kind,
         COALESCE((SELECT o.source FROM offers o JOIN live_actions l USING (run_id, epoch, seq)
                   WHERE o.run_id = a.run_id AND o.item_id = a.item_id AND o.seq < a.seq
                   ORDER BY o.seq DESC, o.epoch DESC, o.source LIMIT 1),
                  CASE WHEN a.type = 'buy' THEN 'Shop' ELSE 'Other' END) AS source,
         COALESCE(a.character_id, '') AS character_id,
         a.type, a.price
  FROM action_facts a
  WHERE a.type IN ('take', 'buy') AND a.item_id IS NOT NULL
)
SELECT day, verified, item_id, kind, source, character_id,
       sum(offered)::bigint AS offered, sum(taken)::bigint AS taken, sum(bought)::bigint AS bought,
       sum(coins_spent)::bigint AS coins_spent
FROM (
  SELECT * FROM offered
  UNION ALL
  SELECT day, verified, item_id, kind, source, character_id, 0, count(*), count(*) FILTER (WHERE type = 'buy'),
         COALESCE(sum(price) FILTER (WHERE type = 'buy'), 0)
  FROM taken GROUP BY 1, 2, 3, 4, 5, 6
) u
GROUP BY day, verified, item_id, kind, source, character_id;
CREATE UNIQUE INDEX agg_items_key ON agg_items (day, verified, item_id, kind, source, character_id);

-- Events (G15): a choose action's cell looked up in its floor's verified digest; 'unknown' until that floor is verified
-- (and for choices outside a room: the rest stop).
CREATE MATERIALIZED VIEW agg_events AS
SELECT a.day, a.verified, COALESCE(fr.event_id, 'unknown') AS event_id,
       COALESCE(a.page, 0) AS page, COALESCE(a.choice, 0) AS choice, count(*) AS chosen
FROM action_facts a
LEFT JOIN floor_rooms fr ON fr.run_id = a.run_id AND fr.floor = a.floor AND fr.cell = a.cell
WHERE a.type = 'choose'
GROUP BY 1, 2, 3, 4, 5;
CREATE UNIQUE INDEX agg_events_key ON agg_events (day, verified, event_id, page, choice);

-- Runs: how far runs get and where they end. An Active run's floor is the highest floor of its live actions (-1: none).
CREATE MATERIALIZED VIEW agg_runs AS
SELECT r.day, r.verified, COALESCE(r.run_structure_id, '') AS run_structure_id, r.status,
       COALESCE(r.floor_reached, (SELECT max(l.floor) FROM live_actions l WHERE l.run_id = r.run_id), -1) AS floor_reached,
       count(*) AS runs
FROM run_facts r
WHERE r.started_at IS NOT NULL
GROUP BY 1, 2, 3, 4, 5;
CREATE UNIQUE INDEX agg_runs_key ON agg_runs (day, verified, run_structure_id, status, floor_reached);

-- Encounters: live battles by encounter and claimed outcome (on verified rows, the outcome the replay proved, G14).
CREATE MATERIALIZED VIEW agg_encounters AS
SELECT a.day, a.verified, b.encounter_id, b.claimed_outcome AS outcome, count(*) AS battles
FROM battles b JOIN action_facts a USING (run_id, epoch, seq)
GROUP BY 1, 2, 3, 4;
CREATE UNIQUE INDEX agg_encounters_key ON agg_encounters (day, verified, encounter_id, outcome);

-- Live tiles (G9): per UTC hour of the last 48, runs started (start time), runs won (end time), battles and items taken
-- (receipt time). A view, not counters, so a redelivery, the backfill or a rebuild can never count twice.
CREATE MATERIALIZED VIEW agg_live_hourly AS
WITH since AS (SELECT date_trunc('hour', now(), 'UTC') - interval '47 hours' AS t)
SELECT hour, verified, sum(started)::bigint AS runs_started, sum(won)::bigint AS runs_won,
       sum(battles)::bigint AS battles, sum(taken)::bigint AS items_taken
FROM (
  SELECT date_trunc('hour', r.started_at, 'UTC') AS hour, r.verified, 1 AS started, 0 AS won, 0 AS battles, 0 AS taken
  FROM run_facts r, since WHERE r.started_at >= since.t
  UNION ALL
  SELECT date_trunc('hour', r.ended_at, 'UTC'), r.verified, 0, 1, 0, 0
  FROM run_facts r, since WHERE r.status = 'Won' AND r.ended_at >= since.t
  UNION ALL
  SELECT date_trunc('hour', a.received_at, 'UTC'), a.verified, 0, 0, 1, 0
  FROM battles b JOIN action_facts a USING (run_id, epoch, seq), since WHERE a.received_at >= since.t
  UNION ALL
  SELECT date_trunc('hour', a.received_at, 'UTC'), a.verified, 0, 0, 0, 1
  FROM action_facts a, since WHERE a.type IN ('take', 'buy') AND a.received_at >= since.t
) u
GROUP BY hour, verified;
CREATE UNIQUE INDEX agg_live_hourly_key ON agg_live_hourly (hour, verified);

-- Review flags (G16), per player over the runs started in the last 7 days: hints for a person, never evidence. A function
-- rather than a plain view, because the fast-gap floor is configuration (Analytics:FastGapMs). Only players with at least one
-- abandoned run, rollback or fast-gap action; ordered by fast-gap actions, then rollbacks, then abandoned runs.
CREATE FUNCTION review_flags(fast_gap_ms int)
RETURNS TABLE (player_id uuid, runs bigint, abandoned bigint, rollbacks bigint, fast_gap_actions bigint)
LANGUAGE sql STABLE AS $$
  WITH recent AS (
    SELECT r.run_id, r.player_id, r.status FROM runs r WHERE r.started_at >= now() - interval '7 days'
  ), gaps AS (
    SELECT l.run_id, l.played_at - lag(l.played_at) OVER (PARTITION BY l.run_id ORDER BY l.seq) AS gap
    FROM live_actions l JOIN recent USING (run_id)
  ), per_run AS (
    SELECT r.run_id, r.player_id, (r.status = 'Abandoned')::int AS abandoned,
           (SELECT count(*) FROM rollbacks b WHERE b.run_id = r.run_id) AS rollbacks,
           (SELECT count(*) FROM gaps g WHERE g.run_id = r.run_id
              AND g.gap < make_interval(secs => fast_gap_ms / 1000.0)) AS fast
    FROM recent r
  )
  SELECT p.player_id, count(*)::bigint, sum(p.abandoned)::bigint, sum(p.rollbacks)::bigint, sum(p.fast)::bigint
  FROM per_run p
  GROUP BY p.player_id
  HAVING sum(p.abandoned) + sum(p.rollbacks) + sum(p.fast) > 0
  ORDER BY 5 DESC, 4 DESC, 3 DESC, 1
$$;
