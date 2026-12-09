-- Roadmap open issue (found in economy-split PR 6's schema check, user 2026-12-07): battle_sessions.dead_lettered_at and
-- dead_letter_reason have not been written since run-verify (slice 4a) moved dead-lettering to run_steps; the rows the older
-- per-battle worker marked belonged to legacy runs, deleted by 0018. Both columns go from battle_sessions and from its
-- rollback archive battle_sessions_voided (made LIKE battle_sessions in 0007), and the pending index loses its condition on
-- them. No CASCADE: anything else that depends on these columns fails the migration instead of being dropped with them.
DROP INDEX battle_sessions_pending;
ALTER TABLE battle_sessions DROP COLUMN dead_lettered_at, DROP COLUMN dead_letter_reason;
ALTER TABLE battle_sessions_voided DROP COLUMN dead_lettered_at, DROP COLUMN dead_letter_reason;
CREATE INDEX battle_sessions_pending ON battle_sessions (submitted_at) WHERE status = 'Submitted';
