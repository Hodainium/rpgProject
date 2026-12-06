-- Spec game-analytics G17, 3.5: what the leaderboards read. Every board is built from what the replay verified: fewest-moves,
-- deepest-floor and clears from verified_runs (RunVerified as received), streak from player_streaks below. Redis holds the
-- boards (3.7); everything here is the source they are rebuilt from (F4).

CREATE INDEX verified_runs_player ON verified_runs (player_id);

-- The scopes a board accepts besides 'all' (3.6): every character that was ever in a party, from RunStarted or RunVerified
-- (whichever arrives first). Analytics has no content catalog; a character nobody has played has no board.
CREATE TABLE known_characters (character_id text PRIMARY KEY);
INSERT INTO known_characters (character_id)
SELECT DISTINCT x FROM runs, unnest(character_ids) AS x WHERE x IS NOT NULL ON CONFLICT DO NOTHING;

-- G17: per player and scope ('all', or a character id: only the player's runs with that character in the party), the best
-- run of consecutive verified wins ever, and the last win of that streak. A gaps-and-islands query over run_facts ordered by
-- started_at. A win is a run Runs reported verified and Won (RunVerified in verified_runs), as the other boards read. Every run that is not a verified win ends an island, so a Lost (verified or not), Rejected or Abandoned run
-- breaks a streak, and a run not yet ended (Active, or a claimed win still verifying, which analytics shows as Active)
-- splits it until it resolves; once it resolves to Won the island boundary is gone and the two stretches join. Runs whose
-- RunStarted has not arrived yet cannot be ordered and wait until it does. A streak can go down when a late fact arrives
-- (a Lost run between two joined stretches splits them again): once every fact has arrived, the streak equals what in-order
-- delivery gives. Ties between two streaks of the same length go to the earlier one.
CREATE VIEW player_streaks AS
WITH scoped AS (
  SELECT r.player_id, 'all'::text AS scope, r.run_id, r.started_at, (v.status IS NOT DISTINCT FROM 'Won') AS win
  FROM run_facts r LEFT JOIN verified_runs v USING (run_id) WHERE r.started_at IS NOT NULL
  UNION ALL
  SELECT r.player_id, c.character_id, r.run_id, r.started_at, (v.status IS NOT DISTINCT FROM 'Won')
  FROM run_facts r LEFT JOIN verified_runs v USING (run_id)
  CROSS JOIN LATERAL (SELECT DISTINCT x AS character_id FROM unnest(r.character_ids) AS x) c
  WHERE r.started_at IS NOT NULL
), islands AS (
  -- The island of a win: how many breaks came before it in the scope's run order.
  SELECT s.*, count(*) FILTER (WHERE NOT s.win)
                OVER (PARTITION BY s.player_id, s.scope ORDER BY s.started_at, s.run_id) AS island
  FROM scoped s
), streaks AS (
  SELECT i.player_id, i.scope, count(*) AS length,
         (array_agg(i.run_id ORDER BY i.started_at DESC, i.run_id DESC))[1] AS last_run_id
  FROM islands i WHERE i.win
  GROUP BY i.player_id, i.scope, i.island
)
SELECT DISTINCT ON (s.player_id, s.scope)
       s.player_id, s.scope, s.length AS best_streak, s.last_run_id,
       COALESCE(v.verified_at, r.ended_at, r.started_at) AS achieved_at
FROM streaks s
JOIN runs r ON r.run_id = s.last_run_id
LEFT JOIN verified_runs v ON v.run_id = s.last_run_id
ORDER BY s.player_id, s.scope, s.length DESC, COALESCE(v.verified_at, r.ended_at, r.started_at), s.last_run_id;
