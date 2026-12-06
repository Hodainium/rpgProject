-- Spec run-verify decision 14, open item 8: the contract step. 0018 deleted the legacy runs and left runs.legacy unread so
-- that a verifier worker of the previous build kept working while the services moved; every build since then ignores it.
ALTER TABLE runs DROP COLUMN legacy;
