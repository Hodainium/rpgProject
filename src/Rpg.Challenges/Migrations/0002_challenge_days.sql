-- Spec daily-challenges 3.4 (slice 4l): only pinned days, as challenge_weeks; every other day's set is drawn from the catalog's
-- daily pool (DC5). A daily's progress and completions use the existing tables with the day as cycle key (2026-12-13).
CREATE TABLE challenge_days (
  day_key text PRIMARY KEY,
  entry_ids text[] NOT NULL,
  pinned_by text NOT NULL,
  pinned_at timestamptz NOT NULL);
