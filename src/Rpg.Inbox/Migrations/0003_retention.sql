-- Spec data-retention (slice 7b, PR 1): what the Inbox keeps, and for how long. The Inbox has no outbox; its sweep of acknowledged
-- prompts (Inbox:PromptRetention) and processed-event rows (Inbox:ProcessedRetention) moves onto the shared retention job unchanged.

-- DR6: each group's highest applied offset per topic and partition, written in the handler's transaction.
CREATE TABLE inbox_consumer_offsets (
  group_name text NOT NULL,
  topic text NOT NULL,
  partition int NOT NULL,
  applied_offset bigint NOT NULL,       -- the highest offset whose effect is committed in this database
  updated_at timestamptz NOT NULL,
  PRIMARY KEY (group_name, topic, partition));

-- DR15: every mail message expires Inbox:MailExpiry (30 days) after it was sent, read or not, claimed or not (soft-deleted ones too),
-- and is then deleted for good. A claim remembered for a gift whose mail never came goes with the same window.
CREATE INDEX inbox_mail_age ON inbox_mail (created_at);
CREATE INDEX inbox_gift_claims_age ON inbox_gift_claims (claimed_at);
