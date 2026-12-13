-- Spec daily-challenges 3.5 (slice 4l): a prompt from a daily challenge (its cycle key is a UTC day, 2026-12-13) says
-- "DAILY COMPLETED!", as weekly says "WEEKLY COMPLETED!". Every existing prompt is not daily.
ALTER TABLE inbox_prompts ADD COLUMN daily boolean NOT NULL DEFAULT false;
