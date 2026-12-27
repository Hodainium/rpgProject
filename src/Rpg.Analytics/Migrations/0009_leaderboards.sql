-- Spec read-optimization RS15 (replaces game-analytics G17's sorted sets in Redis): the staff leaderboards as a materialized view,
-- refreshed with the others. Every board and scope ('all', or a character id: the runs with that character in the party), its best
-- 100 entries, from the query that rebuilt the Redis boards: only what the replay verified (verified_runs, player_streaks).
-- Ties: the value, then the whole second it was achieved in (earlier first), then the player id, then the run id.
-- The 100 is Leaderboards.Size: change both.
CREATE MATERIALIZED VIEW agg_leaderboards AS
WITH scoped AS (
  SELECT 'all'::text AS scope, v.player_id, v.run_id, v.status, v.floor_reached, v.party_moves, v.verified_at
  FROM verified_runs v
  UNION ALL
  SELECT c.character_id, v.player_id, v.run_id, v.status, v.floor_reached, v.party_moves, v.verified_at
  FROM verified_runs v CROSS JOIN LATERAL (SELECT DISTINCT x AS character_id FROM unnest(v.character_ids) AS x) c
), candidates AS (
  -- sort_value: lower is better on every board.
  SELECT 'fewest-moves'::text AS board, scope, player_id, run_id, party_moves::bigint AS value, party_moves::bigint AS sort_value,
         verified_at AS achieved_at
  FROM scoped WHERE status = 'Won'
  UNION ALL
  SELECT 'deepest-floor', scope, player_id, run_id, floor_reached::bigint, -floor_reached::bigint, verified_at
  FROM scoped
  UNION ALL
  SELECT 'clears', scope, player_id, (array_agg(run_id ORDER BY verified_at DESC, run_id DESC))[1], count(*), -count(*),
         max(verified_at)
  FROM scoped WHERE status = 'Won' GROUP BY scope, player_id
  UNION ALL
  SELECT 'streak', scope, player_id, last_run_id, best_streak::bigint, -best_streak::bigint, achieved_at
  FROM player_streaks
), ranked AS (
  SELECT board, scope, player_id, run_id, value, achieved_at,
         row_number() OVER (PARTITION BY board, scope
                            ORDER BY sort_value, floor(extract(epoch FROM achieved_at)), player_id, run_id) AS rank
  FROM candidates
)
SELECT board, scope, rank::int AS rank, player_id, run_id, value, achieved_at FROM ranked WHERE rank <= 100;

-- REFRESH ... CONCURRENTLY needs a unique index; the read uses it too.
CREATE UNIQUE INDEX agg_leaderboards_key ON agg_leaderboards (board, scope, rank);
