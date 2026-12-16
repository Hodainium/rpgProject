-- Spec topic-ids (slice 7b3): each watermark row names the life of its topic its offset belongs to, Kafka's base64 topic id
-- (TI1, TI2). NULL on a row written before this slice: its next batch adopts the message's id (TI6).
ALTER TABLE challenge_consumer_offsets ADD COLUMN topic_id text;
