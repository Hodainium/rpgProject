-- Spec data-retention 10, deviation 12 (user 2026-12-15): the one-time fact backfills (game-analytics G12, economy-split E19) are
-- removed; runs from before the fact writers are not sent to Analytics (0026, which marked the backfill done on a new database,
-- is superseded). Their progress rows and the fact cutover go, and so do the
-- published fact rows migration 0025 kept for them (a backfill skipped a fact it found there; nothing else reads a sent row).
DELETE FROM outbox WHERE published_at IS NOT NULL AND dead_lettered_at IS NULL;
DROP TABLE fact_backfill, final_fact_backfill, fact_cutover;
