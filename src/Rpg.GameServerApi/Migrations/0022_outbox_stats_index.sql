-- Spec economy-split PR 5 (review): the outbox gauges (OutboxStore.StatsAsync, shared with Economy) read only unpublished rows,
-- pending or dead-lettered, through this index: published rows (kept until retention, 7b) are never scanned.
CREATE INDEX outbox_stats ON outbox (destination, created_at) WHERE published_at IS NULL;
