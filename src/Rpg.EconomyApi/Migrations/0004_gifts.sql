-- Spec player-inbox 3.4 (slice 4e): gifts an operator sends, held until the player claims them (I4, I5). The amount is fixed here
-- when the gift is sent, so neither the client nor the Inbox can name or change it. No foreign key to accounts: a gift may be
-- sent to a player who has never opened the account yet (the claim makes the account row). The claim's ledger row is reason
-- gift_claim with idempotency key gift:{giftId} (wallet_ledger's unique key is the second guard after claimed_at).
CREATE TABLE gifts (
  gift_id uuid PRIMARY KEY,
  player_id uuid NOT NULL,
  gems int NOT NULL CHECK (gems > 0),
  request_key text NOT NULL,
  title text NOT NULL,
  body text NOT NULL,
  sender text NOT NULL,
  created_by text NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  claimed_at timestamptz,
  UNIQUE (request_key, player_id));
CREATE INDEX gifts_unclaimed ON gifts (player_id) WHERE claimed_at IS NULL;

-- A claim is an account action like the card actions (2.3): its request key replays the stored answer from account_requests.
ALTER TABLE account_requests DROP CONSTRAINT account_requests_kind_check;
ALTER TABLE account_requests ADD CONSTRAINT account_requests_kind_check
  CHECK (kind IN ('pack', 'dust', 'craft', 'pack_buy', 'gift_claim'));
