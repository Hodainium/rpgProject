-- Spec economy-split PR 6 (E12, E13, 3.6): the contract step. Since the PR 4 cutover Economy owns these tables in its own
-- database (rpg_economy, filled once by `Rpg.EconomyApi --copy-from`), and nothing in Runs reads or writes them: they are
-- dropped here. Runs keeps players (id and display name), runs, floors, actions, battle sessions, steps, rollbacks, its
-- outbox and the fact backfill.
-- The guard (user, 2026-12-07): this runs by itself at the API's start and nothing dropped here can be recovered, so it
-- refuses while the economy tables hold data that Economy's copy never confirmed. The confirmation is the row the copy
-- (`Rpg.EconomyApi --copy-from`) writes into economy_copy_marker, or `Rpg.EconomyApi --mark-copied` for a database copied
-- before the marker existed (it checks Economy's economy_cutover against these tables first). Empty tables need no marker
-- (a new database). The refusal's SQLSTATE RPG01 stops the API with this message (Rpg.Hosting MigrationRefusal).
-- What needs the marker: everything dropped here that Economy would not seed again by itself. Every player table, the
-- players' account sessions, the operator's challenge resets, and rule or rate versions an operator wrote (the seeders
-- write created_by = 'seed'). Left out: the card catalog (catalog_versions, cards) and the seeded versions.
DO $guard$
DECLARE
  data_checks text[] := ARRAY[
    'wallets', 'wallet_ledger', 'completion_marks', 'card_holdings', 'card_ledger', 'pack_inventory', 'pack_ledger',
    'pack_openings', 'pack_pity', 'account_requests', 'economy_processed_events', 'economy_parked_events',
    'reward_cycle_resets',
    'players WHERE account_session <> 0',
    'reward_rules WHERE created_by <> ''seed''', 'card_rates WHERE created_by <> ''seed''',
    'pack_types WHERE created_by <> ''seed'''];
  c text;
  has_rows boolean := false;
BEGIN
  FOREACH c IN ARRAY data_checks LOOP
    EXECUTE 'SELECT EXISTS (SELECT 1 FROM ' || c || ')' INTO has_rows;   -- the fixed text above, no input
    EXIT WHEN has_rows;
  END LOOP;
  IF has_rows THEN
    IF to_regclass('economy_copy_marker') IS NULL THEN
      RAISE EXCEPTION USING ERRCODE = 'RPG01',
        MESSAGE = 'migration 0023 would drop economy data that no copy to Economy has confirmed (no economy_copy_marker)',
        HINT = 'Copy it first: Rpg.EconomyApi --copy-from (a database copied at the 4b cutover: Rpg.EconomyApi --mark-copied; data to throw away: Rpg.EconomyApi --mark-discarded --yes-discard <database>), then start the API again.';
    END IF;
    -- A separate statement, planned only once the table is known to exist.
    IF NOT EXISTS (SELECT 1 FROM economy_copy_marker) THEN
      RAISE EXCEPTION USING ERRCODE = 'RPG01',
        MESSAGE = 'migration 0023 would drop economy data that no copy to Economy has confirmed (economy_copy_marker is empty)',
        HINT = 'Copy it first: Rpg.EconomyApi --copy-from (a database copied at the 4b cutover: Rpg.EconomyApi --mark-copied; data to throw away: Rpg.EconomyApi --mark-discarded --yes-discard <database>), then start the API again.';
    END IF;
  END IF;
END
$guard$;

-- One statement, no CASCADE: these tables' foreign keys point at each other, at players and (completion_marks.battle_id) at
-- battle_sessions, all of which a drop of the referencing table allows; a dependency nobody expected on one of them (a
-- view, a key from a Runs table) fails this migration instead of disappearing with it.
DROP TABLE
  -- account-session's request log and the card collection (card-collection, pack-shop, slice 5)
  account_requests, card_ledger, card_holdings, card_rates, pack_ledger, pack_inventory, pack_openings, pack_pity, pack_types,
  cards, catalog_versions,
  -- the wallet, its ledger and the reward rules (economy-rewards, economy-challenges)
  wallet_ledger, wallets, completion_marks, reward_cycle_resets, reward_rules,
  -- PR 3's payout consumer tables (the shared host's), hosted by Economy since PR 4b and copied by the cutover
  economy_processed_events, economy_parked_events;

-- E13: the session belongs to Economy's accounts.
ALTER TABLE players DROP COLUMN account_session;
