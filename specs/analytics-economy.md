# Spec: analytics-economy: Analytics reads the economy and challenge facts

Slice 4k (roadmap "Next up" 1; added 2026-12-06, user). Status: **built 2026-12-12** on `feat/analytics-economy` (reviewed and accepted by the user 2026-12-12; what the build
added or decided beyond the text: section 9).
Builds on `game-analytics` (4b: the service, its store, views, read API), `economy-split` (4h: `economy.facts`) and
`challenges` (4j: `challenge.facts`). The Godot client does not change.

## 0. Decisions for review

| # | Decision | Recommendation | Why |
|---|---|---|---|
| AE1 | Where | **Inside `Rpg.Analytics`** (:5200, `rpg_analytics`): no new service, no new database, no new container | The roadmap puts these figures in Analytics (target architecture: Analytics reads run, economy and challenge facts). One more read model, not one more team. |
| AE2 | Consumers | **Two new consumer groups on the shared `FactConsumerHost<T>`**: `rpg-analytics-economy` on `economy.facts` (handler `EconomyFactProjector`) and `rpg-analytics-challenges` on `challenge.facts` (handler `ChallengeFactProjector`). The run group `rpg-analytics` and `FactProjector` stay as they are. `AutoOffsetReset = Earliest` (as G8), same batching, classification, pause-on-down and dead-letter topic (`analytics.dlq`) | The Inbox's precedent (one group per topic, 4e). `FactProjector` refuses an envelope with an empty run id, which every economy fact but a payout has, so it can't simply subscribe to more topics. Separate groups also mean the high-volume `run.actions` never delays the economy figures, and each stream has its own lag. |
| AE3 | Parking and redrive | **One parked table per consumer** (`economy_parked_events`, `challenge_parked_events`, the shape of `parked_events`). `POST /api/v1/analytics/admin/redrive` redrives all three tables in turn (an `eventId` is looked up in each). The `rpg_analytics_parked_events` gauge is the sum of the three | `FactRedrive<T>` reads every row of its table and hands it to its one handler: a shared table would give an economy row to the run projector. Separate tables keep `FactRedrive` as is. The gauge stays one number, so the existing alert covers the new consumers unchanged. `processed_events` stays shared (event ids are UUIDv5 of distinct prefixes, so they never collide). |
| AE4 | Projection semantics | **Store each fact as it is, idempotent by event id and by natural key** (G6). The only latest-wins row is the wallet snapshot: `wallet_balances` takes a fact's balance only when its `AccountVersion` is above the stored one, gems and dust each with their own version (a fact carries only the balance it changed) | Same rule as 4b: the views come out the same however the facts arrived. `AccountVersion` exists for exactly this (4h PR 5): a redriven old fact must not roll a balance back. |
| AE5 | Verified split | **None for these areas.** Every economy and challenge fact is final: Economy pays only from verified facts (4h E3) and a purchase is a committed change; Challenges counts `run.verified`. The views carry no `verified` column; the response says `VerifiedOnly: true`, and `verified=false` returns the same rows | Nothing to split. Keeping the parameter accepted (not a 400) keeps one read endpoint for every area. |
| AE6 | History | **From the topic start, no backfill.** `economy.facts` exists since 4h PR 5 (2026-12-07), `challenge.facts` since 4j (2026-12-09), both kept forever, so the new groups read everything ever published. Changes from before PR 5 have no facts; the pre-split dev database was discarded, so there is no real history to miss | A backfill would make Economy write facts for old ledger rows; nothing to gain in a pre-production demo. If that changes, Economy owns its backfill (as Runs did, G12). |
| AE7 | Areas | **Seven new areas on the existing `GET /api/v1/analytics/{area}`** (`analytics-reader`, same window and limit rules): `packs`, `pulls`, `cards`, `currency`, `challenges`, `balances`, `gifts` (3.4) | Game-design 10's "Cards" row (packs opened per type and what comes out, dust created and spent, crafts) plus the roadmap's gems by reason and challenge completions; `gifts` added by the user (2026-12-12). One endpoint and one page type, as every other area. |
| AE8 | Balances | **`balances` is a snapshot, not a window:** per currency, accounts, total held, p50, p90 and max, from `wallet_balances` at the last refresh; `from` / `to` are ignored and echoed | Gems and dust in circulation is the one economy figure a sum over a window cannot give (inflation, hoarding). `percentile_cont` is a read-side statistic, not a game rule. |
| AE9 | Not projected | `PlayerSessionStarted` and the text of `GiftSent` (title, body, sender) are acknowledged and counted `result="unused"`; a `GiftSent`'s gems and id are stored (3.3) | A session is Economy's spending lock for one device, not presence: "players online" is Runs' gauge, distinct players per day would come from `RunStarted` (8.1, closed). Mail text is the Inbox's, not a figure. |
| AE10 | Labels | **No pack, card, rarity, challenge, reason or player id becomes a Prometheus label.** The existing `rpg_analytics_events_total` gets the new topics and fact types (fixed sets); no new instrument (5) | The rule of root `CLAUDE.md` and game-design 10. Rarity and reason are small sets but belong to the tables, not to metrics nobody alerts on. |
| AE11 | Delivery | **One pull request** (`feat/analytics-economy`) | About one migration, two handlers, seven queries and their tests. |
| AE12 | The challenge grant's payment fact | **Decided (user, 2026-12-12): Economy sends the challenge and the tier as two fields.** `GemsCredited` gains an optional `Tier` (omitted when null, as `GiftId`), and a `challenge_grant` credit carries the plain challenge id in `ChallengeId` and the tier in `Tier`, instead of today's combined `{challengeId}/t{tier}`. Economy's own ledger (`wallet_ledger.challenge_id`) keeps its combined key: only the fact changes. Grant credits published before the change are stored with `tier` null and stay out of the per-tier `granted` figure; no parsing (dev data only, AE6) | Analytics matches a payment to its completion by player, challenge, tier and cycle. Reading two fields is a contract; splitting a string is a guess at a format Economy never promised. The only other reader of `ChallengeId`, the Inbox, reads it for completion marks only (`InboxFactsHandler`), so the change is additive (schema v1, BACKWARD compatible). |

## 1. Purpose & enterprise mapping

Analytics today knows how runs are played. It doesn't know what happens to the account: which packs are bought and
opened, what comes out of them, how much dust is made by duplicates and by dusting and spent on crafts, where gems come
from (completion marks, challenge grants, refunds, gifts), how many are held, and which challenge tiers players reach.
Economy publishes all of it on `economy.facts` (4h) and Challenges on `challenge.facts` (4j); no service turns them into
figures yet. This slice adds that reader.

Components used (all existing):
- **Kafka (Redpanda):** `economy.facts`, `challenge.facts` (read), `analytics.dlq` (parked copies).
- **`Rpg.Analytics`:** two more consumers on `Rpg.Hosting`'s `FactConsumerHost`, more projection tables and
  materialized views in `rpg_analytics`, more areas on the read API, the same refresher, lag monitor and redrive.
- **Not used:** Redis (no board, AE10), the Runs and Economy databases (never read), the Godot client, `Rpg.Client`.

Enterprise mapping: the same fact stream feeding several independent read models (Inbox, Economy's grants, now
Analytics), each with its own consumer group, offsets and idempotency, rebuilt by replay; a read model reconciled
against the source's own balances (3.3, F7).

## 2. Sequence flow

### 2.1 A pack is bought and opened
```
Godot (pack shop) → ServerBridge → Rpg.Client → POST /api/v1/economy/packs/... on Rpg.GameServerApi
  → YARP → Rpg.EconomyApi: one transaction: wallet, ledgers, pack_openings, economy_outbox row (PackBought / PackOpened)
  → Economy's relay → economy.facts (key = player id)
  → Rpg.Analytics, group rpg-analytics-economy, a poll batch:
      one transaction: processed_events (skip a duplicate), pack_buys / pack_openings + pack_cards, wallet_balances
      (only if AccountVersion is newer), then commit the offsets
  → ViewRefresher (every 60 s, one replica): REFRESH MATERIALIZED VIEW CONCURRENTLY agg_packs, agg_pulls, agg_cards,
      agg_currency, agg_balances, ...
  → GET /api/v1/analytics/packs?from=&to= (analytics-reader) reads agg_packs
```
Dusting, crafting, a refund, a gift claim, a completion-mark payout and a challenge grant take the same path with their
own fact type.

### 2.2 A challenge tier completes
```
Run upload → Runs → run.verified → Rpg.Challenges (group rpg-challenges) → challenge_outbox → challenge.facts
  → Rpg.Analytics, group rpg-analytics-challenges: processed_events, challenge_completions
  → (Economy's grant arrives separately on economy.facts as GemsCredited, reason challenge_grant)
  → refresher → GET /api/v1/analytics/challenges
```

### 2.3 Operations
- **Redrive:** `POST /api/v1/analytics/admin/redrive` (`ops-admin`) runs the run, economy and challenge redrives in
  that order and returns the summed counts.
- **Rebuild** (`tools/analytics_rebuild.sh`): also seeks `rpg-analytics-economy` and `rpg-analytics-challenges` to
  the start (the database is dropped, so every group must replay).

## 3. Data contracts

### 3.1 Wire (`src/Rpg.Contracts/`)
The consumers read `EconomyFacts.cs` and `ChallengeFacts.cs` at v1 only (another `schemaVersion` is poison, as G8).
One additive change (AE12), still v1:
```csharp
public sealed record GemsCredited(int Amount, long BalanceAfter, string Reason, string? ChallengeId, string? CharacterId,
    string? BattleId, string? CycleKey, int? RuleVersion, long AccountVersion,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? GiftId = null,
    /// <summary>The challenge tier paid (reason challenge_grant only); with it, ChallengeId is the plain challenge id.</summary>
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Tier = null);
```
`ChallengeGrantsHandler` writes `ChallengeId = grant.ChallengeId`, `Tier = grant.Tier`; every other credit's JSON is
unchanged (the existing goldens prove it).

New in `Facts/AnalyticsConsumers.cs` (pinned by the contracts golden test, as `InboxConsumers`):
```csharp
public static class AnalyticsConsumers
{
    public const string EconomyGroup = "rpg-analytics-economy";
    public const string ChallengesGroup = "rpg-analytics-challenges";
}
```
The run group keeps its configuration key (`Analytics:ConsumerGroup`, default `rpg-analytics`).

### 3.2 Read API (`src/Rpg.Contracts/Analytics/Analytics.cs`)
`AnalyticsAreas` gains `Packs = "packs"`, `Pulls = "pulls"`, `Cards = "cards"`, `Currency = "currency"`,
`Challenges = "challenges"`, `Balances = "balances"`, `Gifts = "gifts"` (and `All`). Rows, each inside the existing
`AnalyticsPage<TRow>(AsOf, VerifiedOnly, From, To, Rows)`:

```csharp
/// <summary>Packs of one type in the window (AE7).</summary>
public sealed record PackStat(string PackId, long Bought, long GemsSpent, long Opened, long Refunded, long GemsRefunded);

/// <summary>What came out of one pack type, by rarity: game-design 10 "what comes out".</summary>
public sealed record PullStat(string PackId, string Rarity, long Pulled, long AutoDusted, long Pity);

/// <summary>One card's life: pulled (packs), auto-dusted, dusted by hand, crafted, and the dust each way.</summary>
public sealed record CardStat(string CardId, string Rarity, long Pulled, long AutoDusted, long Dusted, long Crafted,
    long DustGained, long DustSpent);

/// <summary>A currency flow: Currency gems | dust, Direction in | out, Reason (3.3), the amount and the number of changes.</summary>
public sealed record CurrencyFlowStat(string Currency, string Direction, string Reason, long Amount, long Changes);

/// <summary>One challenge tier in the window: completions (challenge.facts), the amount they were worth, and the gems
/// Economy actually credited for it (GemsCredited challenge_grant; less only while a grant is parked).</summary>
public sealed record ChallengeStat(string ChallengeId, int Tier, long Completions, long Players, long Amount, long Granted);

/// <summary>AE8: a snapshot at AsOf; the window does not apply.</summary>
public sealed record BalanceStat(string Currency, long Accounts, long Held, long P50, long P90, long Max);

/// <summary>Operator gifts (spec player-inbox): sent and claimed in the window (by the day of each), and, as of AsOf, the
/// gifts never claimed and their gems (gifts don't expire, so unclaimed = sent - claimed over all time). One row.</summary>
public sealed record GiftStat(long Sent, long GemsSent, long Claimed, long GemsClaimed, long UnclaimedNow, long GemsUnclaimedNow);
```
`Players` in `ChallengeStat` is distinct players over the whole window (computed at read time from the base table,
not summed from days). Order: by the main count descending, then ids, as the other areas.

### 3.3 Store (`src/Rpg.Analytics/Migrations/0004_economy.sql`)
Projection tables (each insert `ON CONFLICT DO NOTHING` on its key; `occurred_at` is the envelope's, UTC):

| Table | Key | Columns | From |
|---|---|---|---|
| `gem_credits` | `event_id` | player_id, run_id (null for `Guid.Empty`), reason, amount, challenge_id, tier, character_id, cycle_key, gift_id, occurred_at | `GemsCredited`, its `ChallengeId` and `Tier` as sent (AE12; tier null for a grant credit from before AE12) |
| `pack_buys` | `event_id` | player_id, pack_id, pack_version, count, price_each, occurred_at | `PackBought` |
| `pack_openings` | `opening_id` | event_id, player_id, pack_id, pack_version, occurred_at | `PackOpened` |
| `pack_cards` | `(opening_id, ordinal)` | card_id, rarity, auto_dusted, dust_gained, pity | `PackOpened.Cards`, draw order |
| `pack_refunds` | `event_id` | player_id, pack_id, pack_version, count, gems, occurred_at | `PackRefunded` |
| `card_dusts` | `event_id` | player_id, card_id, rarity, dust, occurred_at | `CardDusted` (dusting by hand; a pack's duplicates are in `pack_cards`) |
| `card_crafts` | `event_id` | player_id, card_id, rarity, cost, occurred_at | `CardCrafted` |
| `gifts_sent` | `gift_id` | player_id, gems, occurred_at | `GiftSent` (no text, AE9) |
| `wallet_balances` | `player_id` | gems, gems_version, dust, dust_version | latest by version (AE4): `GemsCredited.BalanceAfter`, `PackBought.GemsAfter` (gems); `PackOpened`, `CardDusted`, `CardCrafted` `.DustAfter` (dust) |
| `challenge_completions` | `event_id`, unique `(player_id, challenge_id, tier, cycle_key)` | run_id, tier_count, currency, amount, reward_rule, rule_version, completed_at | `ChallengeCompleted` |
| `economy_parked_events`, `challenge_parked_events` | `event_id` | as `parked_events` | AE3 |

Materialized views (unique index on their key for `CONCURRENTLY`; added to `ViewRefresher.Views`; `day` is the UTC
day of `occurred_at`, of `completed_at` for challenges):

| View | Key | Columns |
|---|---|---|
| `agg_packs` | day, pack_id | bought, gems_spent (count × price_each), opened, refunded, gems_refunded |
| `agg_pulls` | day, pack_id, rarity | pulled, auto_dusted, pity |
| `agg_cards` | day, card_id, rarity | pulled, auto_dusted, dusted, crafted, dust_gained (auto + by hand), dust_spent |
| `agg_currency` | day, currency, direction, reason | amount, changes. Gems in: each `GemsCredited` reason. Gems out: `pack_buy`. Dust in: `auto_dust` (pack duplicates), `dust` (by hand). Dust out: `craft` |
| `agg_challenges` | day, challenge_id, tier | completions, amount, granted (from `gem_credits` reason `challenge_grant`, by its occurred day) |
| `agg_balances` | currency | accounts, held, p50, p90, max (no day, AE8) |
| `agg_gifts` | day | sent, gems_sent (`gifts_sent` by its day), claimed, gems_claimed (`gem_credits` reason `gift_claim` by its day). The unclaimed totals are read live from `gifts_sent` left-joined to the claims (no window) |

A refund's gems arrive as their own `GemsCredited` (reason `refund`), so `agg_currency` counts them once; `agg_packs`
reports the refunded packs and their gems as a pack figure, not a second credit.

### 3.4 Read API mapping
`packs` → `agg_packs`, `pulls` → `agg_pulls`, `cards` → `agg_cards`, `currency` → `agg_currency`,
`challenges` → `agg_challenges` (+ distinct players from `challenge_completions` in the window), `balances` →
`agg_balances`, `gifts` → `agg_gifts` (+ the unclaimed totals). Same role (`analytics-reader` or `ops-admin`), same `limit` (1-500), same window (UTC dates, at most
366 days), same `asOf` (the last refresh).

### 3.5 Configuration (`Analytics` section)
`EconomyConsumerEnabled`, `ChallengesConsumerEnabled` (default true; tests switch them off as `ConsumerEnabled`). Batch
size, wait, attempts and backoff are shared with the run consumer.

**Redis:** none. **RabbitMQ:** none (gone since 4i).

## 4. Failure modes

| # | Case | Behaviour | Test |
|---|---|---|---|
| F1 | A fact delivered twice (redelivery, a lost partition, the rebuild) | `processed_events` drops it (`result="duplicate"`); natural keys hold even if that row were gone | `EconomyProjector_SameFactTwice_CountsOnce`, `Challenges_SameFactTwice_CountsOnce` |
| F2 | Facts of one account out of order (a redriven old fact after newer ones) | Every table but `wallet_balances` is order-free; the balance moves only to a higher `AccountVersion`, per currency | `WalletBalance_OlderFactAfterNewer_KeepsNewer`, `WalletBalance_GemsAndDustVersionsAreSeparate` |
| F3 | A fact that can't be read (bad JSON, unknown `schemaVersion`, missing header, empty player id) | Poison at once: parked in its consumer's table and copied to `analytics.dlq`, partition moves on; redrive after a fix | `EconomyProjector_UnknownSchemaVersion_Parks`, `Redrive_HandlesEachTablesRowsWithItsOwnHandler` |
| F4 | A fact type this build doesn't know (a newer Economy) | `ignored`, offset committed (F13 of 4b) | `EconomyProjector_UnknownType_Ignored` |
| F5 | `rpg_analytics` down | Down, never parked: the economy and challenge consumers pause and retry with backoff, as the run consumer (G8) | `EconomyConsumer_DatabaseDown_PausesAndResumes` (the host's own tests cover the loop; this one proves the wiring) |
| F6 | Kafka down, or Economy's relay behind | Nothing to read; the figures lag, the lag gauge shows it per topic; Economy's balances are unaffected (its outbox waits, 4h F27) | Covered by `Rpg.Hosting.Tests`; lag per topic: `Monitor_ReadsLagOfTheNewTopics` |
| F7 | Projection and Economy disagree | Invariant: for an account whose facts start at version 1, `wallet_balances` equals Σ in − Σ out of its flows, per currency | `Reconcile_BalanceEqualsFlows` (unit, fact sequences) and the e2e check (6.4) |
| F8 | A challenge grant parked in Economy (over the cap, 4j F12) | `completions` counts it, `granted` doesn't until Economy pays it: the gap is the signal | `Challenges_GrantedLagsCompletionWhileParked` |

Root `CLAUDE.md` acceptance scenarios: **1** (duplicate delivery → counted once: F1), **3** (Kafka down → every fact
counted once when it's back: the facts wait in Economy's and Challenges' outboxes, the groups resume from their
offsets; F1 + F6), **4** (no Redis use, nothing to fall back from). 2, 5, 6 and 7 don't apply: no verification work, no
replay (no 2002 here), no ruleset routing, no load profile in this slice.

## 5. Observability
No new instrument (AE10). Changes to the existing ones (`Rpg.Analytics` meter):
- `rpg_analytics_events_total{topic, type, result}`: `topic` adds `economy.facts`, `challenge.facts`; `type` accepts
  `EconomyFactTypes.All` and `ChallengeFactTypes.All` (anything else stays `unknown`); `result` adds `unused` for
  `PlayerSessionStarted` (AE9).
- `rpg_analytics_consumer_lag{topic}`: the monitor also reads `economy.facts` (group `rpg-analytics-economy`) and
  `challenge.facts` (group `rpg-analytics-challenges`).
- `rpg_analytics_end_to_end_seconds{topic}` and `rpg_analytics_process_seconds{mode}`: the new consumers record into them.
- `rpg_analytics_refresh_seconds{view}`: seven more views.
- `rpg_analytics_parked_events`: the sum of the three parked tables (AE3).

Grafana (`infra/grafana/provisioning/dashboards/analytics_pipeline.json`): the lag and end-to-end panels get the two
topics (they already split by `topic`). Alerts unchanged: the lag alert sums every topic, the parked alert reads the sum.

## 6. Test plan

### 6.1 Contracts (`tests/Rpg.Contracts.Tests`)
- `AnalyticsConsumers` strings pinned; the seven area names pinned; each new row record serialized to a golden JSON.
- AE12: a new golden of a `challenge_grant` `GemsCredited` with `tier`; the existing `GemsCredited` goldens unchanged
  (no `tier` key when null).

### 6.1a Economy (`tests/Rpg.EconomyApi.Tests`)
- `Grant_FactCarriesChallengeAndTierApart`: a granted `ChallengeCompleted` publishes `GemsCredited` with the plain
  challenge id and its tier; the ledger row keeps its combined key.

### 6.2 Analytics (`tests/Rpg.Analytics.Tests`, Testcontainers Postgres and Redpanda)
Projector-level (the handler called directly with built envelopes):
- Every economy fact type lands in its table with every column (one test per type), the `challenge_grant` id split,
  `RunId = Guid.Empty` stored as null, `PlayerSessionStarted` and `GiftSent`'s text not stored.
- F1, F2, F3, F4, F8 as named in section 4.
- `Reconcile_BalanceEqualsFlows`: generated fact sequences (buy, open with duplicates, dust, craft, refund, mark, grant,
  gift claim) shuffled; after projection and refresh, `agg_balances` and `agg_currency` agree with the sequence's own
  totals however it was ordered.

Views and API (refresh, then `GET`):
- Each area's numbers for a fixed fact set (a golden of the seven responses), the window edges (a fact at 23:59:59 UTC
  and one at 00:00:00), `limit`, `verified=false` gives the same rows with `VerifiedOnly: true` (AE5), `balances` ignores
  the window, `Players` is distinct over the window, not summed per day.
- 403 without `analytics-reader`; 404 for an unknown area lists the new ones.

Consumer wiring (real Redpanda):
- Facts published on both topics are projected by their groups; a poison economy fact parks into
  `economy_parked_events` and `analytics.dlq`; `POST /admin/redrive` after a fix projects it (and leaves the run
  consumer's parked rows to the run projector); the lag gauge has both new topics; F5.

### 6.3 Rebuild script
`tools/analytics_rebuild.sh` seeks all three groups; checked by the existing rebuild e2e step.

### 6.4 End to end (`tools/e2e.sh`, targeted)
A scenario of its own, `analytics_economy` (not `analytics`, whose runs need the fixture content, which the card catalog's
character check refuses; section 9): on the real content with the demo card catalog, the admin grant pays 100 gems; a
Descent pack is bought and opened; `server card-rate common 1 2` makes a common cheap to craft (Economy wants the craft cost above the dust value), so two
owned cards are dusted and a Blood Moon common the pack cannot hold is crafted; then a run on the one-floor Descent completes the
scenario's one challenge (`analytics_economy.challenges-catalog.json`: any kill of a demo enemy, tier 1, 100 gems), won or
lost. Its `.analytics-sql` checks the areas' views (one buy and one open, five pulls, two dusts and one craft, the gems and
dust flows, the completion and its grant), no parked rows, and that `wallet_balances` equals Economy's `wallets` row
(F7 across the boundary, through `{economy:<select>}`, section 9). Only that scenario and `challenges` run for this slice
(targeted e2e).

### 6.5 Suites
`dotnet build` and `dotnet test` from the root; Godot suite untouched but run once (the slice touches no GDScript).

## 7. Delivery
One PR, `feat/analytics-economy` (AE11): contracts (incl. AE12's `Tier`), the grant handler's fact in Economy, migration, two handlers, wiring, the read API, monitor, rebuild
script, dashboard panels, tests. Root `CLAUDE.md`: the `src/Rpg.Analytics/` row and the `Rpg.Inbox`-style mention of
which topics Analytics consumes; `specs/roadmap.md` 4k status and "Next up"; `specs/design/system-map.md`.

## 8. Open questions
None. Closed 2026-12-12 (user):
1. **Sessions:** not projected (AE9). `PlayerSessionStarted` is Economy's spending lock for one device (spec
   account-session), not a sign of who is playing. "Players online" already exists (Runs' presence, the
   `rpg_players_online` gauge, graphed over time in Grafana). Distinct players per day or week, if the dashboard (7) wants
   it, comes from the run facts Analytics already reads (`RunStarted`), not from sessions.
2. **Gifts:** added as the `gifts` area (AE7, 3.2).

## 9. Implementation notes (2026-12-12)
What the build added or decided beyond the text above:
- **E2e (6.4):** `analytics_economy` is a new scenario, not an extension of `analytics` (see 6.4). `tools/e2e.sh` gained two
  small hooks for it: a scenario's own challenge catalog (`<scenario>.challenges-catalog.json` beside it, else the
  fixtures' catalog), and `{economy:<select>}` in an `.analytics-sql` line, replaced by that select's one value from the
  scenario's Economy database, read again on every retry.
- **Read API test (6.2):** the seven responses are checked against expected records written in `EconomyReadApiTests`, not a
  golden file: each response carries its refresh time.
- **Test broker budget:** Testcontainers' Redpanda refuses new partitions past its memory limit, and every test creates its
  own topics. `AnalyticsFactory.CreateAsync` creates the economy and challenge topics only when asked
  (`economyTopics: true`, the consumer tests) and no topics at all with `kafkaTopics: false` (every projector-only and read
  API test, the existing ones of 4b included; no assertion changed). `ViewSnapshot` compares the run views unless asked for
  the economy ones (the captured run stream has no economy facts).
- **Monitor:** one offsets reader per consumer group; a topic that does not exist yet reads a lag of 0 (it was left out of
  the lag map before), so the map always holds the five watched (group, topic) pairs.
- **Grafana:** the end-to-end delay panel is split by topic; the parked panel's title names the three consumers.
