-- Spec game-analytics G15 (2026-12-14): a choice at the rest stop between floors is counted as event 'rest-stop', not 'unknown'.
-- The game opens an event outside a room only there (its choose action has cell -1), so no floor digest can name it. 'unknown'
-- now means only a room's event on a floor not yet verified. Recomputed from action_facts: older choices get the label too.
DROP MATERIALIZED VIEW agg_events;
CREATE MATERIALIZED VIEW agg_events AS
SELECT a.day, a.verified,
       CASE WHEN a.cell = -1 THEN 'rest-stop' ELSE COALESCE(fr.event_id, 'unknown') END AS event_id,
       COALESCE(a.page, 0) AS page, COALESCE(a.choice, 0) AS choice, count(*) AS chosen
FROM action_facts a
LEFT JOIN floor_rooms fr ON fr.run_id = a.run_id AND fr.floor = a.floor AND fr.cell = a.cell
WHERE a.type = 'choose'
GROUP BY 1, 2, 3, 4, 5;
CREATE UNIQUE INDEX agg_events_key ON agg_events (day, verified, event_id, page, choice);
