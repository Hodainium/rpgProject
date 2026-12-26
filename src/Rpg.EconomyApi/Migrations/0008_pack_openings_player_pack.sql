-- Spec read-optimization RS22: "has this player opened this pack type before?" is asked per pack type with pity, on every
-- collection read and opening; no query uses the date, so this index takes the old one's place.
CREATE INDEX pack_openings_player_pack ON pack_openings (player_id, pack_id);
DROP INDEX pack_openings_player;
