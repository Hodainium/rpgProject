-- Spec game-analytics G12, 3.2a: when the live fact writers were deployed. The backfill (PR 3) sends only what is older than
-- enabled_at plus the cutover margin, so it never repeats what the live path already sent under a different id. One row, set
-- once, when this migration runs (the same deploy that ships the writers).
CREATE TABLE fact_cutover (
  id int PRIMARY KEY CHECK (id = 1),
  enabled_at timestamptz NOT NULL DEFAULT now());

INSERT INTO fact_cutover (id) VALUES (1);
