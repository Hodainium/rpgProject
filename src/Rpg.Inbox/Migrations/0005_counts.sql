-- Spec read-optimization RS17, 3.2 (slice 7e, PR 6): what the main menu polls, one row per player, counted again in the transaction
-- of every change (InboxCounts). version: raised by every change, so the game loads the prompts only when something changed.
CREATE TABLE inbox_counts (
  player_id uuid PRIMARY KEY,
  mail_waiting int NOT NULL,
  prompts_waiting int NOT NULL,
  version bigint NOT NULL);

-- The count reads waiting mail only. The predicate is InboxCounts.WaitingMail, word for word.
CREATE INDEX inbox_mail_waiting ON inbox_mail (player_id, created_at)
  WHERE deleted_at IS NULL AND (read_at IS NULL OR (gift_id IS NOT NULL AND claimed_at IS NULL));

INSERT INTO inbox_counts (player_id, mail_waiting, prompts_waiting, version)
SELECT player_id, sum(mail), sum(prompts), 1 FROM (
  SELECT player_id, count(*) AS mail, 0 AS prompts FROM inbox_mail
  WHERE deleted_at IS NULL AND (read_at IS NULL OR (gift_id IS NOT NULL AND claimed_at IS NULL)) GROUP BY player_id
  UNION ALL
  SELECT player_id, 0, count(*) FROM inbox_prompts WHERE acked_at IS NULL GROUP BY player_id) AS waiting
GROUP BY player_id;
