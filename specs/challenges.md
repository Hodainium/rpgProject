# Spec: challenges (slice 4j): the Challenges service, tiered and weekly challenges counted from verified facts on Kafka

Status: **draft for review (2026-12-06).** Built after 4h `economy-split` (user, 2026-12-06: Economy's own service, its payouts from facts and the shared consumer
host and relay come first) and before 4e. Builds on 4b `game-analytics` (the fact topics, `run.verified` above all, which
was designed for this slice: G22; the service template: its own host, Postgres container, consumer and redrive), 4d
`economy-challenges` (cycle keys, the ledger) and the roadmap's 4j entry (the challenge list and the decisions of
2026-12-05). **Challenges is its own service** (user, 2026-12-06), the target architecture's seventh: it decides what a
player completed and what it pays; Economy only applies the payment. Two parts, two pull requests: **Part A, the backend**
(the service, the grant consumer in the Economy service, the additive facts and the two small Godot fact pieces the verifier needs) and
**Part B, the Godot UI** (main menu button, Challenges screen, the completion prompts), whose browser demo is approved.

## 0. Decisions

| # | Decision | Chosen | Why |
|---|---|---|---|
| J1 | Where progress is counted | **A Kafka consumer, group `rpg-challenges`, on `run.verified`** (`ActionVerified`, `RunVerified`). Never on `run.actions` | G22 built the verified stream for this: verified facts are final (I1-I3), so the consumer adds and never takes back; no rollback logic. Offline runs never reach the server, so "verified server runs only" (user, 2026-12-05) holds by construction. |
| J2 | Service shape | **Decided (user, 2026-12-06): its own service.** A new ASP.NET Core 10 service **`src/Rpg.Challenges` on :5300** (consumer, catalog, progress, prompts, read API, redrive) with **its own Postgres 16 container `challenges-postgres`**, database `rpg_challenges`, and **its own outbox and relay**. It never connects to the Runs or Economy databases | The target architecture's premise: one team per service, each with its own data. Progression and live ops are typically their own team. 4b's template is reused, not copied (J14). **Considered: a module in Economy** (one local transaction for progress and payment, simpler; but it hides a service boundary the architecture wants and postpones the cross-service payment 4h must build anyway). |
| J3 | How a challenge is described | **Data, not code: a challenge is a *criterion* (what to count, with filters) plus *tiers* (thresholds).** Six criterion types cover the whole list (3.3); a new challenge is a catalog entry; a new *kind* of thing to count is one new criterion type | WoW-style achievement criteria (type + asset + quantity) and the stats-and-goals model of console platforms: Godot reports what happened, the service only matches ids in fact fields and adds numbers. No game rule runs in C#. |
| J4 | Who authors the catalog | **Godot content** (`content/demo/challenges/catalog/`, a `ChallengeCatalog` with entries and *templates*), **exported** by a dev command to `infra/challenges/challenge_catalog.json`, **seeded and versioned by the service** (admin `PUT`) | Display names, icons and the enemy and boss lists live in content; a template ("every enemy tagged `Enemy.Normal`: kill tiers 10…1000") expands at export, so new enemies get their kill challenges with no server change. The service keeps the authority over what counts and what pays. The validator checks every id the catalog names. |
| J5 | Tiers (4d said "no tiers") | **A challenge has 1..N tiers on one counter**; each tier is completed and paid once per cycle. The tier's reward id is `<challengeId>/t<n>` (key-safe), which is what Economy's ledger records | The roadmap changed this rule for 4j. Keeping 4d's key shape keeps the ledger audit trail ("why 100 gems": `kills.slime/t3`, cycle `once`). A one-tier challenge is N = 1. |
| J6 | What a tier pays | **Challenges owns the amounts: a versioned `challenge_reward_rules` table in its database, one named rule `standard` = 100 gems (one pack's price today)**, which every entry names by default. Economy does not decide challenge amounts; it **caps** them (`Economy:MaxRewardAmount`) and refuses unknown currencies | Decided: every challenge and tier pays one pack's price, tunable later (user, 2026-12-05). The service that decides "completed" also decides "worth": one rule tunes them all. Economy's cap is the guard at the money boundary: a bug or a compromise in Challenges cannot mint more than the cap per grant. **Note the size:** about 45 kill ladders × 6 tiers + one-time + weekly ≈ 32,000 gems over a long career (3.3). 4d's `reward_rules` stay for bosses and stars. |
| J7 | Cycles | **`once` or `weekly`** (4d's ISO week, Monday 00:00 UTC). The time that picks the week is **when the server received the deciding action** (`ActionVerified.ReceivedAt`, `RunVerified.EndedAt`), never the verification time | 4d rule 4 (battle time) applied to runs: a run won Sunday 23:50 and verified Monday counts for Sunday's week, and a redelivery computes the same key. |
| J8 | The weekly set | **The catalog lists a weekly *pool*; the service draws `Challenges:WeeklyCount` (3) entries per week** by sorting the pool on `SHA-256(weekKey + ":" + entryId)` and taking the first N, plus every entry marked `always` (The Week's Party) | The same for every player, deterministic, no stored schedule, no RNG stream (a hash order over ids is a live-ops choice, not a game rule). An admin may pin a week's set by hand for an event. |
| J9 | The weekly random party | **Decided (user, 2026-12-06): no run mode, checked on the run's result.** The week's party is **drawn by the service** from the catalog's `weeklyPartyPool` (class ids) the same way as J8: sort the pool on `SHA-256(weekKey + ":party:" + classId)`, take the first `Challenges:WeeklyPartySize` (4). Any ordinary verified **Won** run whose party is **exactly** that set (any order) completes it. The player plays it with **classes they own**; the row names the classes they are missing | Lending classes would widen the attack surface: the start endpoint would need an ownership exception it cannot check synchronously, so a client could start a "weekly-party" run with any classes and play a floor offline before the rejection, and the slice would add a run mode, a week seed and a new 2002 reason. Checking the verified result adds nothing to the run path. **Cost, accepted:** a player who lacks one of the four cannot complete that week's party. |
| J10 | Counting starts with the slice | **`challenge_cutover` row written by the service's first migration**; a fact counts only if its run started at or after it (`ActionVerified.RunStartedAt`, added; `RunVerified.StartedAt`) | Decided (user, 2026-12-05). The new group reads `run.verified` from the earliest offset (kept forever) and 4b's backfill can re-send old facts: both are skipped by the cutover, not by offsets. |
| J11 | Completion prompts | **Each completed tier is a `challenge_completions` row with `acknowledged_at`**; the main menu reads the unacknowledged ones and shows them **one window at a time, Isaac style** ("CHALLENGE COMPLETE! Slime Slayer · Tier III · You were rewarded 100 gems", no emblem); OK acknowledges that one. **They never appear in an inbox list** | Your ask (2026-12-06). The prompt informs; the money moves through Economy (J12). The prompt can exist a few seconds before the gems are in the wallet; it is only read on the next main-menu visit, and the menu re-reads the wallet after the prompts. |
| J12 | Paying across the boundary | **Challenges publishes `ChallengeCompleted` on `challenge.facts` through its own outbox, in the transaction that records the completion; the Economy service (4h) applies it with a new consumer group `rpg-economy-grants`**: processed-event row + ledger row (unique idempotency key) + wallet, one transaction in Economy's database, offset committed after | The standard cross-service exactly-once: transactional outbox on the producer, idempotent consumer on the receiver; no distributed transaction, no saga (nothing to compensate: a grant never fails for a business reason, only for a cap or currency violation, which is parked and alerted, never paid). It is the pattern 4h uses for run payouts, proven first on one message type. The Inbox (4e) later consumes the same topic and turns completions into prompt messages; the prompt endpoint (3.6) is then retired. |
| J13 | How the game reaches the service | **Through the API: the API forwards `/api/v1/challenges/**` to the service (YARP reverse proxy)**, so the client keeps one base URL, one token and the API's rate limits. The service validates the Keycloak token itself too (`Rpg.Hosting` `PlayerAuth`) | The API is already the game's edge. Topology stays out of the client: moving the service or adding replicas changes the proxy's config, not the game. Challenges down gives 503 on those paths only: no prompts, a "Challenges are unavailable" line on the screen, runs unaffected (F19). **Considered: the client calls :5300 directly** (a second base URL in the client, and CORS and rate limits twice). |
| J14 | Shared code, not copies | **Done in 4h** (user, 2026-12-06), which this slice requires: **`Rpg.Hosting` holds** 4b's consumer loop (batching, poison/down classification `FactFailure.Classify`, pause and retry, parking, redrive) as a generic `FactConsumerHost<THandler>`, and the outbox relay (`Rpg.GameServerApi/Outbox/OutboxRelay.cs`) with the outbox writer. Analytics, Runs, Economy and Challenges all use them | Four consumers and two outboxes would otherwise be four and two copies of the hardest code in the backend. The move is behaviour-neutral: Analytics' and Runs' test suites must pass unchanged before Challenges uses it. |
| J15 | Progress read | **`GET /api/v1/challenges`** (this week's set, the week's party and every catalog entry with the player's counter, tier reached, next threshold, reward); **`GET …/notices`**, **`POST …/notices/ack`**. Served from the service's Postgres, **no Redis** | One read per screen visit, small; the roadmap's Redis plan has no row for challenges and nothing here is hot. |

**Not in this slice:** challenges that count unverified or offline play; cycle lengths other than once and weekly; rewards
other than gems; manual cycle resets for challenges (4d's resets stay for bosses and stars); leaderboards of challenges;
an admin UI (the web dashboard, 7); push (polling only, as everywhere).

## 1. Purpose & enterprise mapping

**What it does.** A **Challenges** button on the main menu opens a screen of everything a player can complete across runs:
the week's challenges (reset every Monday), tiered kill counts per enemy and per boss, and one-time completions, on four
tabs. Progress is counted by the Challenges service from verified runs only; every completed tier pays gems once (through
Economy); the next time the player is on the main menu each completion pops up as its own window, closed one after another.

**The design rule that keeps it reusable:** Godot (the verifier) reports *facts* (an enemy died, a run was won by this party
through these chapters, a milestone held); the service counts facts against *criteria* named in data and decides what each
tier pays; Economy applies the payment. The same pipeline runs a "kill 1000 slimes" ladder, a weekly class win and a
one-time item combination.

**Backend components used:**
- **`Rpg.Challenges` (new service, :5300):** the `run.verified` consumer, the catalog, progress, completions, its outbox and
  relay to `challenge.facts`, the read and admin API, redrive.
- **Postgres `challenges-postgres` (new container), database `rpg_challenges`:** catalog and reward rule versions, pinned
  weeks, progress counters, completions (the prompts), processed and parked events, the outbox.
- **Kafka (Redpanda):** consumes `run.verified`; produces `challenge.facts` (new); `challenges.dlq` and
  `economy-grants.dlq` (new) for parked messages.
- **Economy service (from 4h):** the new grant consumer (`rpg-economy-grants`), its processed-events table, the ledger
  and the wallet in Economy's database.
- **API (`Rpg.GameServerApi`):** the reverse proxy for `/api/v1/challenges/**` (J13).
- **Runs (`RunAggregator`, `RunFacts`):** `ActionVerified` and `RunVerified` gain additive fields (3.1).
- **Verifier worker / headless Godot:** two additive facts (kills per enemy on each battle, content milestones per step).
- **Not used:** Redis (J15).

**Enterprise mapping:** a new team's service joining an event-driven estate without touching the producers' code paths
(only additive fact fields); a stream processor with exactly-once effects (offset after commit, idempotent by event id); a
**transactional outbox + idempotent consumer** across a money boundary, with a cap enforced by the service that owns the
money; an API gateway in front of internal services; versioned reference data seeded from an authoring tool; shared
platform libraries instead of copies.

## 2. Sequence flow

### 2.1 Facts from a verified run (Runs, unchanged path + new fields)
```
worker verifies a step (headless Godot)
  StepVerdict.Battles[i].Facts.Kills = [{enemyId, count}]    ← NEW, GDScript: the battle's enemies that died, matched by
                                                                the content's kill tag query (summons excluded)
  StepVerdict.Milestones = [{milestoneId, seq}]              ← NEW, GDScript: RunMilestone content whose conditions hold
                                                                after action seq (e.g. the party holds items X and Y)
RunAggregator moves the prefix 40 → 60 (one transaction, as G22)
  Runs outbox: ActionVerified × 20, each with (NEW) Facts (battle actions), Milestones (that seq), RunStartedAt
  if the run is now verified: RunVerified with (NEW) Chapters, EndedAt
Runs relay → run.verified (keyed by player)
```

### 2.2 Challenges counts and records (`rpg-challenges`, in `rpg_challenges`)
```
poll batch from run.verified (≤ 500 or 100 ms)
one Postgres transaction (Challenges database):
  for each message:
    INSERT challenge_processed_events (event_id) ON CONFLICT DO NOTHING → 0 rows: duplicate, skip
    run started before challenge_cutover → skip (counted before_cutover)
    increments = CriterionMatcher(catalog version in force at the fact's time, the week's set and party, fact)
        ActionVerified battle      → kill (+count per enemy; boss ladders match boss ids)
        ActionVerified + milestone → milestone (+1)
        RunVerified Won            → run_won for each entry whose filters match (party includes, exact weekly party,
                                     party size, chapters, run structure); clears (+1)
        RunVerified any status     → floor_reached (max), run_ended (+1)
    for each (challengeId, cycleKey, op, n):
      UPSERT challenge_progress SET value = value + n (or GREATEST for max) RETURNING old, new
      for each tier t with old < threshold(t) ≤ new:
        INSERT challenge_completions (…, amount = reward rule in force at the fact's time) ON CONFLICT DO NOTHING
          → 1 row and amount > 0: INSERT challenge_outbox ChallengeCompleted (event id 3.2)
commit → commit the batch's offsets
challenge relay → challenge.facts (keyed by player)
```
Counters only add or take a max, so the result is the same in any order (G6: correct in any order, no reliance on
per-player order). Poison and down failures as 4b G8, through the shared host (J14).

### 2.3 Economy applies the grant (`rpg-economy-grants`, in Economy's database)
```
poll batch from challenge.facts
one Postgres transaction (Economy's database):
  INSERT economy_processed_events (event_id) ON CONFLICT DO NOTHING → 0 rows: duplicate, skip
  currency unknown or amount > Economy:MaxRewardAmount → poison: park (economy-grants.dlq + row), alert, nothing paid
  INSERT wallet_ledger (reason challenge, challenge_id '<id>/t<tier>', cycle_key, idempotency 'challenge:{eventId}')
         ON CONFLICT DO NOTHING
  UPSERT wallets (gems += amount, version += 1)
commit → commit offsets
```

### 2.4 The Challenges screen (client)
```
main menu (server mode, signed in) → Challenges
  GET /api/v1/challenges  (API → proxy → Challenges) → { weekKey, weekEndsAt, weekParty, weekly[], challenges[] }
  NEW on a row = LastCompletedAt after the screen was last left (kept per account in user://, client only); the main
  menu's badge counts them; leaving the screen clears them (separate from acknowledging a prompt)
  tabs: Weekly · Kills · Bosses · Completions (from each entry's tab), every row the ChallengeRow component
  The Week's Party row marks the classes the account does not own (from the collection the client already reads)
offline / local mode: the button shows the offline text ("You must be online to see challenges."), like Shop
service down (503): the screen shows "Challenges are unavailable right now." and Back
```

### 2.5 The completion prompts (client)
```
main menu becomes active (server mode, signed in, no run waiting)
  GET /api/v1/challenges/notices?limit=20 → oldest first
  push ChallengePrompt (Modal) for the first → OK → POST /api/v1/challenges/notices/ack {ids:[id]} → 204 → next … none left
  then GET /api/v1/wallet once (the gems shown on the menu)
```
- After 4e: the same window, fed by the inbox's prompt messages from `challenge.facts` (J12); this endpoint is retired.
- A failed ack is retried in the background; the id is remembered for the session so it is not shown twice (at least once
  across sessions, like 4e 2.3). More than three waiting: "OK to all" acks the rest in one call.
- Never during a run; never in local mode; skipped silently when the service is down.

### 2.6 Operations
- `PUT /api/v1/admin/challenges/catalog` (`economy-admin`): a new catalog version (the exported JSON), validated, in force
  from now; facts are matched by the version in force at their time.
- `PUT /api/v1/admin/challenges/rewards/{ruleId}`: a new version of a reward rule (`amount: 0` retires: tiers still
  complete, nothing is paid).
- `PUT /api/v1/admin/challenges/weeks/{weekKey}` pins a week's set; `DELETE` unpins (the draw again).
- `POST /api/v1/admin/challenges/redrive` and Economy's `POST /api/v1/admin/economy/grants/redrive` (`ops-admin`), as 4b.

## 3. Data contracts

### 3.1 Additive fact fields (`src/Rpg.Contracts/`, schema versions unchanged: additive optional, G11)
```csharp
namespace Rpg.Contracts.Battle;
// BattleFacts gains (omitted when null; GDScript computes it in the replay):
//   IReadOnlyList<KillCount>? Kills = null
public sealed record KillCount(string EnemyId, int Count);

namespace Rpg.Contracts.Runs;
// StepVerdict gains: IReadOnlyList<MilestoneFact>? Milestones = null   (omitted when null)
public sealed record MilestoneFact(string MilestoneId, int Seq);

namespace Rpg.Contracts.Facts;
// ActionVerified gains: BattleFacts? Facts = null, IReadOnlyList<string>? Milestones = null, DateTimeOffset? RunStartedAt = null
// RunVerified gains:    IReadOnlyList<string>? Chapters = null, DateTimeOffset? EndedAt = null
```
The committed JSON Schemas are regenerated and the registry check (G11) proves them BACKWARD compatible.

### 3.2 New contracts (`src/Rpg.Contracts/Challenges/`)
```csharp
namespace Rpg.Contracts.Challenges;

public static class ChallengeTabs { public const string Weekly = "weekly", Kills = "kills", Bosses = "bosses", Completions = "completions"; }
public static class CriterionTypes
{   // a small fixed set: also a metric label
    public const string Kill = "kill", RunWon = "run_won", FloorReached = "floor_reached", Milestone = "milestone",
                        RunEnded = "run_ended", Clears = "clears";
}

/// One criterion: what is counted. Every filter is optional; all given filters must match. Ids only, never rules.
public sealed record ChallengeCriterion(string Type,
    IReadOnlyList<string>? Subjects = null,        // kill: enemy ids (any of); milestone: milestone id
    IReadOnlyList<string>? PartyIncludes = null,   // run_won: every id in the winning party
    int? PartySize = null,                         // run_won: exactly this many characters
    IReadOnlyList<string>? Chapters = null,        // run_won / floor_reached: the route went through all of these
    string? RunStructureId = null,
    bool WeeklyParty = false);                     // run_won: the party is exactly this week's drawn party (J9)

public sealed record ChallengeEntry(string Id, string Tab, string Cycle /* once | weekly */, ChallengeCriterion Criterion,
    IReadOnlyList<long> Tiers,                     // ascending thresholds; [1] for a one-shot
    string RewardRule = "standard",                // a challenge_reward_rules id (J6)
    string? Group = null,                          // the screen's section header ("The Cellar", "Party")
    string? TitleKey = null, string? IconKey = null, // resolved by the client from content; the id when unknown
    bool WeeklyPool = false, bool Always = false); // J8

public sealed record ChallengeCatalogRequest(IReadOnlyList<ChallengeEntry> Entries, IReadOnlyList<string> WeeklyPartyPool);
public sealed record ChallengeCatalogResponse(int Version, DateTimeOffset EffectiveFrom, int Entries, string CreatedBy);
public sealed record ChallengeRewardRuleRequest(string Currency, [property: JsonRequired] int Amount);   // 0 = retire
public sealed record ChallengeRewardRuleResponse(string RuleId, string Currency, int Amount, int Version,
    DateTimeOffset EffectiveFrom, string CreatedBy);
public sealed record ChallengeWeekRequest(IReadOnlyList<string> EntryIds);

/// GET /api/v1/challenges
public sealed record ChallengesResponse(string WeekKey, DateTimeOffset WeekEndsAt, IReadOnlyList<string> WeekParty,
    IReadOnlyList<ChallengeProgressDto> Weekly, IReadOnlyList<ChallengeProgressDto> Challenges);
public sealed record ChallengeProgressDto(ChallengeEntry Entry, long Value, int TiersDone, long? NextThreshold,
    int RewardPerTier, string Currency, DateTimeOffset? LastCompletedAt);

/// GET /api/v1/challenges/notices, POST /api/v1/challenges/notices/ack
public sealed record ChallengeNoticeDto(Guid Id, string ChallengeId, int Tier, int TierCount, string CycleKey,
    string Currency, int Amount, DateTimeOffset CompletedAt, ChallengeEntry Entry);
public sealed record ChallengeNoticesResponse(IReadOnlyList<ChallengeNoticeDto> Notices, int Remaining);
public sealed record ChallengeAckRequest(IReadOnlyList<Guid> Ids);

namespace Rpg.Contracts.Facts;
/// v1, on challenge.facts (envelope FactEnvelope<T>; RunId = the run whose fact completed it). Only for amount > 0.
public sealed record ChallengeCompleted(string ChallengeId, int Tier, int TierCount, string CycleKey, string Currency,
    int Amount, string RewardRule, int RuleVersion, DateTimeOffset CompletedAt);
```
Event id: `FactIds.Of("challenge:{playerId}:{challengeId}/t{tier}:{cycleKey}")`; Kafka key: player id. `FactTopics` gains
`ChallengeFacts = "challenge.facts"`, `ChallengesDeadLetter = "challenges.dlq"`, `EconomyGrantsDeadLetter =
"economy-grants.dlq"`; `FactTypes` gains `ChallengeCompleted`.

Error codes (14xx, new range): **1401 ChallengeCatalogInvalid** (400: bad id, unknown tab or cycle, tiers not ascending, an
unknown criterion type or a filter it does not take, an unknown reward rule, a `boss/` id), **1402 ChallengeNoticeUnknown**
(404 on ack of an id that is not the caller's; acking an already acknowledged id is 204), **1403 ChallengesUnavailable**
(503 from the proxy when the service does not answer).

### 3.3 The catalog and the challenges (content, `content/demo/challenges/catalog/`)
Godot types (system, `game/challenges/`): `ChallengeCatalog` (`entries`, `templates`, `weekly_party_pool`),
`ChallengeCatalogEntry` (the fields of `ChallengeEntry`, display name and icon from content), `ChallengeTemplate` (a
`GameplayTagQuery` over enemies or classes, an id pattern such as `kills.{enemy}`, tiers, tab, group), `RunMilestone`
(`id`, `display_name`, `conditions: Array[RunCondition]`; first conditions `RunHoldsItemsCondition`,
`RunPartySizeCondition`; composites AllOf, AnyOf, Not as in 4d). Export: console `challenges export` →
`infra/challenges/challenge_catalog.json` (sorted by id as `String`, never `StringName`).

**The list** (from the roadmap's 4j entry and the answers of 2026-12-06; every tier pays 100 gems through `standard`):

| Tab | Entries | Criterion | Tiers | Count |
|---|---|---|---|---|
| **Weekly** (3 drawn per week from the pool + 1 always) | "Win a run through **The Void** with the **Ranger** in the party" and the like: pool = every class × each of the 8 chapters, written as a template; a **win** is required | `run_won`, `PartyIncludes:[class]`, `Chapters:[chapter]` | 1 | 3 / week |
| | **The Week's Party**: win a run with exactly the 4 classes the week drew, all owned (J9) | `run_won`, `WeeklyParty` | 1 | 1 / week |
| **Kills** | one ladder per normal enemy (template over `Enemy.Normal`; about 34 today) | `kill`, `Subjects:[enemy]` | 10 · 50 · 100 · 250 · 500 · 1000 | ~204 tiers |
| **Bosses** | one ladder per boss (template over `Enemy.Boss`, the Mother Heart's two hearts excluded by tag; 11 today) | `kill`, `Subjects:[boss]` | 1 · 5 · 10 · 20 · 50 · 100 | ~66 tiers |
| **Completions** (one-time) | Beat The Descent; beat it through each chapter (The Void, The Vault, …) | `run_won`, `RunStructureId`, `Chapters` | 1 | 1 + 8 |
| | Reach floor 5 / 8 / 10 for the first time | `floor_reached` (max) | 5 · 8 · 10 | 3 tiers |
| | Win with a party of only 1, only 2, only 3 | `run_won`, `PartySize` | 1 | 3 |
| | Win with each class in the party (17) | `run_won`, `PartyIncludes` | 1 | 17 |
| | Hold two items together, by the party at the same time: **Red Moon Rising** (Heart of the Red Moon + Crimson Thirst), **Endless Echo** (Hollow Crown + Echo Crown), **Open Veins** (Burst Vein + Hemophilia) | `milestone` | 1 | 3 |
| | Win 1 · 5 · 10 · 25 · 50 verified runs | `clears` | 5 tiers | 5 |

The roadmap's "chest run with the Pyromancer" is a win through **The Vault** (user, 2026-12-06).

### 3.4 Challenges database (`rpg_challenges`, migrations embedded in `Rpg.Challenges`, runner from `Rpg.Hosting`)
- `challenge_catalogs (version PK, entries jsonb, weekly_party_pool text[], effective_from, created_by)`.
- `challenge_reward_rules (rule_id, version, currency, amount, effective_from, created_by, PK (rule_id, version))`; seed
  `standard`, gems, 100 (`infra/challenges/reward_rules.json`).
- `challenge_weeks (week_key PK, entry_ids text[], pinned_by, pinned_at)`: only pinned weeks; others are drawn (J8).
- `challenge_progress (player_id, challenge_id, cycle_key, value bigint, updated_at, PK (player_id, challenge_id, cycle_key))`.
- `challenge_completions (id uuid PK, player_id, challenge_id, tier, cycle_key, reward_rule, rule_version, currency, amount,
  run_id, source_event_id, completed_at, acknowledged_at null, UNIQUE (player_id, challenge_id, tier, cycle_key))`; index
  on `(player_id) WHERE acknowledged_at IS NULL`.
- `challenge_processed_events (event_id PK, processed_at)`, `challenge_parked_events` (as 4b's `parked_events`).
- `challenge_outbox` (the shared outbox table shape, J14).
- `challenge_cutover (id = 1, enabled_at)` (J10).

### 3.5 Economy's database (a migration in the Economy service, after 4h's)
- `economy_processed_events` and `economy_parked_events` (from 4h's fact consumer; the grant consumer reuses them).
- `wallet_ledger` unchanged in shape; rows from challenges carry reason `challenge`, `challenge_id = '<id>/t<tier>'`,
  `cycle_key`, idempotency `challenge:{eventId}`.

### 3.6 Kafka
| Topic | Producer → consumer | Key | Partitions | Retention |
|---|---|---|---|---|
| `run.verified` | Runs → `rpg-challenges` (new group, earliest, manual commit after the transaction) | player | 12 (exists) | forever (exists) |
| `challenge.facts` | Challenges (outbox) → `rpg-economy-grants`; later Inbox (4e), Analytics | player | 12 | forever (as G3) |
| `challenges.dlq` | parked copies from `rpg-challenges` | player | 1 | 30 days |
| `economy-grants.dlq` | parked copies from `rpg-economy-grants` | player | 1 | 30 days |

JSON Schema for `ChallengeCompleted` committed under `src/Rpg.Contracts/Facts/schemas/` with the registry check (G11).

### 3.7 HTTP (public paths through the API's proxy, J13)
| Endpoint | Auth | Answer |
|---|---|---|
| `GET /api/v1/challenges` | player | 200 `ChallengesResponse`; 503 1403 |
| `GET /api/v1/challenges/notices?limit=` | player | 200 `ChallengeNoticesResponse` (oldest first, limit 1-50, default 20) |
| `POST /api/v1/challenges/notices/ack` | player | 204; 404 1402 |
| `PUT` / `GET /api/v1/admin/challenges/catalog` | `economy-admin` | 200 `ChallengeCatalogResponse` / the current version; 400 1401 |
| `PUT /api/v1/admin/challenges/rewards/{ruleId}` | `economy-admin` | 200 `ChallengeRewardRuleResponse`; 400 1401 |
| `PUT` / `DELETE /api/v1/admin/challenges/weeks/{weekKey}` | `economy-admin` | 200 / 204; 400 1401 |
| `POST /api/v1/admin/challenges/redrive` | `ops-admin` | 202 |
| `POST /api/v1/admin/economy/grants/redrive` (the Economy service) | `ops-admin` | 202 |

The proxy forwards the bearer token unchanged; the service validates it (J13). Player reads share the API's per-player
rate limit.

### 3.8 Redis
None (J15).

### 3.9 Configuration and infrastructure
- `Rpg.Challenges`: `ConnectionStrings:Challenges`, `Kafka:*` (as 4b), `Challenges:WeeklyCount` (3),
  `Challenges:WeeklyPartySize` (4), `Challenges:MaxBatch` / `BatchWait` / `MaxAttempts` (as 4b), `Challenges:SeedCatalog`
  and `Challenges:SeedRewardRules` (fill only an empty table), `Challenges:CycleClockOffset` (Development only, as 4d).
- API: `ReverseProxy` routes for `/api/v1/challenges/**` and `/api/v1/admin/challenges/**` to `Challenges:BaseUrl`
  (`http://localhost:5300`); YARP joins `Directory.Packages.props`. Economy service: `EconomyGrants:ConsumerEnabled` (true),
  `Economy:MaxRewardAmount` (unchanged, the cap).
- `infra/docker-compose.yml`: `challenges-postgres` and `challenges` (Dockerfile `infra/challenges/Dockerfile`) under a
  **`challenges`** profile, as Analytics; `tools/dev_stack.sh` runs the service on the host like Analytics; Prometheus
  scrapes :5300; Redpanda Console shows the new topics and groups.

### 3.10 Godot (Part B, and the verifier pieces of Part A)
- **Facts (Part A):** `ReplayRunner` fills `Kills` from the battle's dead enemies matched by the content's kill tag query
  (summons excluded); the step runner evaluates every `RunMilestone` after each action of the step and reports the first
  seq each holds (once per run). Facts are never hashed; goldens unchanged.
- **Weekly party:** nothing in Godot's run path (J9). The catalog export writes `weeklyPartyPool` (every playable class id,
  sorted as `String`); the screen shows `weekParty` and marks the classes the account does not own.
- **UI (Part B), CommonUI/Lyra, approved from the browser demo (user, 2026-12-06):** everything on the existing framework
  (`UIScreen`, `UIList` with an entry scene, `UIPushButton`, `UIBackButton`, the Modal layer, the theme). Reusable pieces:
  - `ChallengeRow` (entry scene, `set_item(progress, ctx)`): icon, title, tier, subtitle (the criterion in words), a
    `TierPips` strip, a progress bar with "value / next", the `RewardChip`, a state (in progress, tier done, complete, NEW).
  - `TierPips` (one pip per tier, filled when done; reused by the prompt). `RewardChip` (gem icon + amount; reused by the
    shop later).
  - `TabStrip` (CommonUI tab list: buttons bound to pages, previous/next with Q/E and LB/RB, the selected tab remembered).
  - `ChallengesScreen` (Menu layer): Back top left, title, the week's countdown, gems, **tabs Weekly · Kills · Bosses ·
    Completions** (user, 2026-12-06), Weekly first and open by default, one `UIList` per tab with group headers, a
    new-count badge per tab.
  - `ChallengePrompt` (Modal layer): "CHALLENGE COMPLETE!" with **no emblem icon** (user, 2026-12-06), the "1 of N"
    counter, title, tier, `TierPips`, "You were rewarded 100 gems" (`ui_count_up`), OK, and "OK to all" when more than
    three wait; one at a time, oldest first.
  - Main menu: a **Challenges** `UIPushButton` under Collection, with the "N new" badge and the offline text.
  - **Icons from our game-icons pack** (`H:\assets\game-icons\ffffff\transparent\1x1\`, white on transparent, tinted like
    the card icons), copied into `presentation/demo/cards/icons/<author>/` and credited: kills `lorc/crossed-swords`,
    bosses `lorc/crowned-skull`, completions `delapouite/laurels-trophy`, weekly `delapouite/calendar`, the week's
    countdown `lorc/sands-of-time`, gems `lorc/cut-diamond`, done `delapouite/check-mark`.
- `ServerLink` / `ServerBridge.cs` / `GameServerClient`: `GetChallenges`, `GetChallengeNotices`, `AckChallengeNotices`;
  admin `PutChallengeCatalog`, `PutChallengeRewardRule`, `PinChallengeWeek` inside `#if DEBUG`.
- Console (tool parity): `challenges [tab]`, `challenges notices`, `challenges ack <id|all>`, `challenges export`,
  `server challenges catalog put`, `server challenges reward <ruleId> <amount>`, `server challenges week pin <weekKey>
  <ids…>`, `wait challenge <id> [tier] [s]`.

## 4. Failure modes

| # | Situation | Behaviour | Test |
|---|---|---|---|
| F1 | The same `ActionVerified` delivered twice (redelivery, rebalance, 4b backfill) | `challenge_processed_events` drops it; nothing counts twice | `DuplicateFact_CountsOnce` |
| F2 | Challenges killed after its commit, before the offset commit (**acceptance 2**) | the batch is redelivered; every event is processed already; no double count, no second `ChallengeCompleted` (same event id, outbox conflict skip) | `KilledAfterCommit_NoDoubleCompletion` (Testcontainers + Redpanda) |
| F3 | `ChallengeCompleted` delivered to Economy twice (relay republish, rebalance) (**acceptance 1**) | `economy_processed_events` and the ledger key: one payment | `DuplicateGrant_PaysOnce` |
| F4 | Economy killed after its commit, before the offset commit (**acceptance 2**) | redelivered, dropped by the processed-event row; one payment | `GrantKilledAfterCommit_PaysOnce` |
| F5 | Two replicas cross the same tier during a rebalance | the completion's unique key: one row, one fact | `ConcurrentCrossing_CompletesOnce` |
| F6 | Facts arrive out of order (RunVerified before its ActionVerified) | counters only add or take a max; the final state is the same | `AnyOrder_SameProgress` (property test over permutations) |
| F7 | One fact jumps several tiers | every crossed tier completes and pays, lowest first; one prompt each | `JumpOverTiers_CompletesEachTier` |
| F8 | Kafka down while runs are verified (**acceptance 3**) | facts wait in the Runs outbox, completions in the Challenges outbox; once it is back every tier is counted and paid exactly once | e2e `challenges_kafka_down` |
| F9 | The Challenges database down | the consumer pauses and retries, never parks (4b G8); the read API answers 503 1403; Runs and Economy are unaffected | `DatabaseDown_IsNeverParked`, `ChallengesDown_RunsUnaffected` |
| F10 | The Challenges service down | the proxy answers 503 1403 on its paths only; no prompts; facts wait on `run.verified` (lag grows, the alert fires) and are counted when it is back | `ProxyAnswers503_WhenServiceDown`, client `test_challenges_unavailable` |
| F11 | A poison message (bad JSON, unknown schema version) | parked (Postgres row + dlq), offset committed, partition moves on; redrive replays it | `Poison_IsParked_AndRedriveCounts` (both consumers) |
| F12 | A grant above `Economy:MaxRewardAmount` or in an unknown currency | Economy parks it, pays nothing, the parked-grants alert fires; the prompt still says the amount (an operator fixes the rule and redrives, or voids) | `GrantOverCap_IsParked_NeverPaid` |
| F13 | A fact from a run started before the cutover | skipped, counted `before_cutover` | `BeforeCutover_IsNotCounted` |
| F14 | Week boundary: a win received Sunday 23:59:59 UTC, verified Monday | counts for Sunday's week (J7) | `WeekBoundary_UsesReceiptTime` |
| F15 | The catalog or a reward rule changes | facts match the versions in force at their time; completions already recorded stay; a removed entry stops counting | `CatalogVersion_AtTheFactsTime`, `RewardRule_AtTheFactsTime` |
| F16 | A reward rule is retired (amount 0) | the tier completes and prompts with no gems; no `ChallengeCompleted` is published | `RetiredRule_CompletesWithoutPaying` |
| F17 | A run claims the week's party but its log does not replay (tampered) | rejected as any run, `errorCode` 2002; never verified, so never counted (**acceptance 5**). A party that differs from the draw is no match (J9) | `WeeklyParty_OnlyAnExactVerifiedWinCounts`, `WeeklyPartyDraw_Vectors` |
| F18 | A tampered battle claims extra kills | the replay computes `Kills`; the client's claim is never read; a log that does not replay is 2002 as today | `KillsComeFromTheReplay` (Godot) |
| F19 | An ack of another player's notice or an unknown id | 404 1402, nothing changes | `Ack_OtherPlayersNotice_Is404` |
| F20 | An ack lost on the way | retried in the background; at most shown again in a later session | client `test_challenge_prompts` |
| F21 | An invalid catalog or reward rule PUT | 400 1401, nothing written | `InvalidCatalog_Is400_1401` |
| F22 | A token forged or for another realm sent straight to :5300 | 401 from the service itself (J13) | `DirectCall_ValidatesToken` |
| F23 | Redis flushed (**acceptance 4**) | N/A: no Redis | none |

Acceptance 1 is F1, F3 and F5; 2 is F2 and F4 (on both sides of the boundary); 3 is F8; 5 is F17 and F18. 6 and 7 are not
touched.

## 5. Observability

| Metric | Service | Type | Labels |
|---|---|---|---|
| `rpg_challenge_facts_total` | Challenges | counter | `type` (fact type), `result` = `counted` \| `duplicate` \| `before_cutover` \| `no_match` \| `parked` |
| `rpg_challenge_increments_total` | Challenges | counter | `criterion` (the six types) |
| `rpg_challenge_completions_total` | Challenges | counter | `tab`, `cycle`, `paid` = `true` \| `false` |
| `rpg_challenge_consume_batch_seconds` | Challenges | histogram | none |
| `rpg_challenge_fact_delay_seconds` | Challenges | histogram | none (verified fact `occurred-at` → counted) |
| `rpg_challenge_notices_acked_total` | Challenges | counter | `result` = `ok` \| `unknown` |
| `rpg_outbox_*` (shared, J14) | Challenges | as the Runs relay | `topic` |
| `rpg_economy_grants_total` | Economy | counter | `result` = `paid` \| `duplicate` \| `parked` |
| `rpg_economy_grant_delay_seconds` | Economy | histogram | none (`ChallengeCompleted` `occurred-at` → paid) |
| `rpg_gems_granted_total` (exists) | Economy | counter | `reason` gains `challenge` |
| `rpg_proxy_requests_total` | API | counter | `route` = `challenges` \| `challenges-admin`, `status_class` |
| consumer lag | both | gauge | the lag monitor gains groups `rpg-challenges` and `rpg-economy-grants` |

Never a challenge, enemy, class, player or week id as a label. Grafana: a "Challenges" row (both lags, counted-to-paid delay
p95, completions per tab, parked on both sides). Alerts: lag, any parked grant (money), the service down.

## 6. Test plan

- **Contracts (pure):** goldens for every new record and the additive fields (an old golden without them is byte-identical);
  the regenerated JSON Schemas; the event id vector; the week draw vectors (`challenge-week-vectors.json`: week key + pool →
  ids, and week key + class pool → party).
- **Challenges (`tests/Rpg.Challenges.Tests`, new; Testcontainers Postgres + Redpanda):** `CriterionMatcher` per criterion
  type and filter; F1, F2, F5-F7, F9-F11, F13-F17, F19, F21, F22; the catalog validator; one transaction for progress,
  completion and outbox (a failure injected after each insert rolls all back).
- **Economy grants (the Economy service's tests, from 4h):** F3, F4, F11, F12. **API:** the proxy (F10, auth pass-through).
- **Runs (Testcontainers):** `ActionVerified` and `RunVerified` carry the new fields from the aggregator's transaction
  (chapters from the verified `next_floor` actions, kills from the stored replay facts, `RunStartedAt`, `EndedAt`).
- **Godot:** `test_battle_facts` (Kills against the C# golden), `test_run_milestones`, `test_challenge_catalog` (templates
  expand; validator `bad_challenge_catalog`), `test_challenge_row`, `test_challenges_screen`, `test_challenge_prompts` (queue,
  OK, OK to all, ack retry, nothing in local mode), `test_challenges_unavailable`, console commands.
- **e2e (`tools/e2e.sh`):** `challenges` (a bot run in server mode with the full stack: kill tiers complete, the prompts match,
  the gems arrive in the wallet), `challenges_kafka_down` (F8), `challenges_weekly_party` (a bot run with the drawn party
  completes it; another party does not), `challenges_service_down` (runs go on; counted after restart).
- Both suites green; the balance gate is not affected (no game rule changes, facts only).

## 7. Delivery

- **Prerequisite: 4h `economy-split`** (the Economy service, the shared consumer host and relay, J14).
- **Part A, backend (`feat/challenges-backend`), in this order:** (1) contracts and the additive facts in Runs, with the
  Godot fact pieces (kills, milestones); (2) the `Rpg.Challenges` service, its database, compose profile and Dockerfile;
  (3) the grant consumer in the Economy service and the API proxy; (4) the catalog types and export, the console
  commands, e2e.
- **Part B, UI (`feat/challenges-ui`):** the Godot components and screens on the framework, as the approved demo
  (artifact "Challenges UI demo (4j)"), then a playtest.
- With Part A: `specs/design/target-architecture.md` (the seventh service, the new topic), `specs/roadmap.md`, the system
  map and the root `CLAUDE.md` row for `src/Rpg.Challenges`.

## 8. Questions answered (user, 2026-12-06)

- **Service:** Challenges is its own service (J2, J12, J13).
- **Q1 (J9):** no lending and no run mode: the week's party is drawn by the service and checked on the verified result; the
  player must own the four classes.
- **Q2:** three weekly class challenges per week, each a **win**.
- **Q3:** the "chest run" is a win through **The Vault**.
- **Q4:** the item pairs are Claude's pick (3.3).
- **Q5:** **tabs** (Weekly · Kills · Bosses · Completions), Weekly first and open by default; the prompt has no emblem icon.
