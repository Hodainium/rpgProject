-- Spec read-optimization 2.4: the version of what every player reads the same (the card catalog, the rates and the pack types).
-- Every write of one of them raises it in its own transaction; its row lock puts the publishes in order, and Redis refuses a copy
-- of an older revision.
CREATE TABLE catalog_revision (
  id       int PRIMARY KEY CHECK (id = 1),
  revision bigint NOT NULL
);
INSERT INTO catalog_revision (id, revision) VALUES (1, 1);
