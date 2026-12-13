# Spec: challenges (slice 4j): the Challenges service, tiered and weekly challenges counted from verified facts on Kafka

Status: **done (2026-12-12): Part A merged #140, Part B #141, the e2e interrupt cleanup #144; synced to the code 2026-12-12**
(the as-built departures are sections 12 and 13; open: the Grafana row, section 5). Draft for review (2026-12-06), revised 2026-12-09 against what 4h built (PRs #122-#131; section 9 lists every
change and the user's decisions) **and checked against what 4e built** (PRs #134-#136; section 11). Built after 4h `economy-split` (user, 2026-12-06: Economy's own service, its payouts from facts and the shared consumer
host and relay come first) and after 4e `player-inbox` (user, 2026-12-09: the completion prompts are inbox messages,
section 10). Builds on 4b `game-analytics` (the fact topics, `run.verified` above all, which
was designed for this slice: G22; the service template: its own host, Postgres container, consumer and redrive), 4d
`economy-challenges` (cycle keys, the ledger) and the roadmap's 4j entry (the challenge list and the decisions of
2026-12-05). **Challenges is its own service** (user, 2026-12-06), the target architecture's seventh: it decides what a
player completed and what it pays; Economy only applies the payment. Two parts, two pull requests: **Part A, the backend**
(the service, the grant consumer in the Economy service, the additive facts and the two small Godot fact pieces the verifier needs) and
**Part B, the Godot UI** (main menu button, Challenges screen), whose browser demo is approved. **The completion prompts are the Inbox's** (4e).

## 0. Decisions

| # | Decision | Chosen | Why |
|---|---|---|---|
| J1 | Where progress is counted | **A Kafka consumer, group `rpg-challenges`, on `run.verified`** (`ActionVerified`, `RunVerified`; the run's other final fact, `RunRejected` (4h E19), is read and counted nothing, result `no_match`). Never on `run.actions`. **Every `ActionVerified` counts, also in a run that is later rejected** (user, 2026-12-09): its verified prefix is final, as Economy pays its battles | G22 built the verified stream for this: verified facts are final (I1-I3), so the consumer adds and never takes back; no rollback logic, and no pending state held until the run's final fact (the state 4h E3 removed from payouts). Offline runs never reach the server, so "verified server runs only" (user, 2026-12-05) holds by construction: verified *actions*, whatever the run's end. |
| J2 | Service shape | **Decided (user, 2026-12-06): its own service.** A new ASP.NET Core 10 service **`src/Rpg.Challenges` on :5300** (consumer, catalog, progress, prompts, read API, redrive) with **its own Postgres 16 container `challenges-postgres`**, database `rpg_challenges`, and **its own outbox and relay**. It never connects to the Runs or Economy databases | The target architecture's premise: one team per service, each with its own data. Progression and live ops are typically their own team. 4b's template is reused, not copied (J14). **Considered: a module in Economy** (one local transaction for progress and payment, simpler; but it hides a service boundary the architecture wants and postpones the cross-service payment 4h must build anyway). |
| J3 | How a challenge is described | **Data, not code: a challenge is a *criterion* (what to count, with filters) plus *tiers* (thresholds).** Six criterion types cover the whole list (3.3); a new challenge is a catalog entry; a new *kind* of thing to count is one new criterion type | WoW-style achievement criteria (type + asset + quantity) and the stats-and-goals model of console platforms: Godot reports what happened, the service only matches ids in fact fields and adds numbers. No game rule runs in C#. |
| J4 | Who authors the catalog | **Godot content** (`content/demo/challenges/catalog/`, a `ChallengeCatalog` with entries and *templates*), **exported** by a dev command to `infra/challenges/challenge_catalog.json`, **seeded and versioned by the service** (admin `PUT`) | Display names, icons and the enemy and boss lists live in content; a template ("every enemy tagged `Enemy.Normal`: kill tiers 10…1000") expands at export, so new enemies get their kill challenges with no server change. The service keeps the authority over what counts and what pays. The validator checks every id the catalog names. |
| J5 | Tiers (4d said "no tiers") | **A challenge has 1..N tiers on one counter**; each tier is completed and paid once per cycle. The tier's reward id is `<challengeId>/t<n>` (key-safe), which is what Economy's ledger records | The roadmap changed this rule for 4j. Keeping 4d's key shape keeps the ledger audit trail ("why 100 gems": `kills.slime/t3`, cycle `once`). A one-tier challenge is N = 1. |
| J6 | What a tier pays | **Challenges owns the amounts: a versioned `challenge_reward_rules` table in its database, one named rule `standard` = 100 gems (one pack's price today)**, which every entry names by default. Economy does not decide challenge amounts; it **caps** them with its own setting **`EconomyGrants:MaxAmount` (1,000 gems)** and refuses unknown currencies | Decided: every challenge and tier pays one pack's price, tunable later (user, 2026-12-05). The service that decides "completed" also decides "worth": one rule tunes them all. Economy's cap is the guard at the money boundary: a bug or a compromise in Challenges cannot mint more than the cap per grant. **Not `Economy:MaxRewardAmount`** (user, 2026-12-09): that is the reward rules' validation bound and defaults to 100,000 (`RewardRules.DefaultMaxAmount`), a thousand packs per grant. **Note the size:** about 45 kill ladders × 6 tiers + one-time + weekly ≈ 32,000 gems over a long career (3.3). 4d's `reward_rules` stay for bosses and stars. |
| J7 | Cycles | **`once` or `weekly`** (4d's ISO week, Monday 00:00 UTC). The time that picks the week is **when the server received the deciding action** (`ActionVerified.ReceivedAt`, `RunVerified.EndedAt`), never the verification time | 4d rule 4 (battle time) applied to runs: a run won Sunday 23:50 and verified Monday counts for Sunday's week, and a redelivery computes the same key. |
| J8 | The weekly set | **The catalog lists a weekly *pool*; the service draws `Challenges:WeeklyCount` (3) entries per week** by sorting the pool on `SHA-256(weekKey + ":" + entryId)` and taking the first N, plus every entry marked `always` (The Week's Party) | The same for every player, deterministic, no stored schedule, no RNG stream (a hash order over ids is a live-ops choice, not a game rule). An admin may pin a week's set by hand for an event. |
| J9 | The weekly random party | **Decided (user, 2026-12-06): no run mode, checked on the run's result.** The week's party is **drawn by the service** from the catalog's `weeklyPartyPool` (class ids) the same way as J8: sort the pool on `SHA-256(weekKey + ":party:" + classId)`, take the first `Challenges:WeeklyPartySize` (4). Any ordinary verified **Won** run whose party is **exactly** that set (any order) completes it. The player plays it with **classes they own**; the row names the classes they are missing | Lending classes would widen the attack surface: the start endpoint would need an ownership exception it cannot check synchronously, so a client could start a "weekly-party" run with any classes and play a floor offline before the rejection, and the slice would add a run mode, a week seed and a new 2002 reason. Checking the verified result adds nothing to the run path. **Cost, accepted:** a player who lacks one of the four cannot complete that week's party. |
| J10 | Counting starts with the slice | **`challenge_cutover` row written by the service's first migration**; a fact counts only if its run started at or after it (`ActionVerified.RunStartedAt`, added; `RunVerified.StartedAt`) | Decided (user, 2026-12-05). The new group reads `run.verified` from the earliest offset (kept forever) and 4b's backfill can re-send old facts: both are skipped by the cutover, not by offsets. |
| J11 | Completion prompts | **Through the Inbox (spec `player-inbox`, 4e), not this service.** Each completed tier is a `challenge_completions` row and a `ChallengeCompleted` fact; the Inbox's group `rpg-inbox-challenges` turns it into a prompt ("WEEKLY COMPLETED!" or "CHALLENGE COMPLETED!", the challenge's name, the reward), shown on the main menu one at a time, Isaac style, never in the mailbox; the gems are already granted. Challenges has **no notices endpoints, no `acknowledged_at`, no error 1602** | One pipeline for every main-menu prompt (user, 2026-12-09); the prompt design approved for 4j moved to the inbox's `UINoticeQueue` with its `challenge_notice` content. |
| J12 | Paying across the boundary | **Challenges publishes `ChallengeCompleted` on `challenge.facts` through its own outbox, in the transaction that records the completion; the Economy service (4h) applies it with a new consumer group `rpg-economy-grants`**: processed-event row + ledger row (unique idempotency key) + wallet + its `GemsCredited` fact (4h E15), one transaction in Economy's database, offset committed after. **`Settlement:Enabled` false pauses the grants as it pauses the payouts** (user, 2026-12-09: one money switch); the facts wait on `challenge.facts` | The standard cross-service exactly-once: transactional outbox on the producer, idempotent consumer on the receiver; no distributed transaction, no saga (nothing to compensate: a grant never fails for a business reason, only for a cap or currency violation, which is parked and alerted, never paid). The same pattern as 4h's run payouts (`RunFactsHandler`, `rpg-economy-runs`), here across two services' outboxes. The Inbox (4e) consumes the same topic and turns completions into prompt messages (J11). |
| J13 | How the game reaches the service | **Through the API, as Economy (4h E2): `ChallengesProxy` maps each Challenges path as its own endpoint and forwards it with YARP's direct forwarder (`IHttpForwarder`)**, so the API's authentication and rate limits apply first and nothing unlisted is forwarded (never `/internal/**`). The client keeps one base URL and one token. The service validates the Keycloak token itself too (`Rpg.Hosting` `PlayerAuth`) and refuses service tokens outside `/internal/**` (`UseServiceTokenGuard()`, 403 1304) | The API is already the game's edge. Topology stays out of the client: moving the service or adding replicas changes the API's `Challenges:BaseUrl`, not the game. Challenges down gives 503 1501 on those paths only: no prompts, a "Challenges are unavailable" line on the screen, runs unaffected (F10). **Considered: the client calls :5300 directly** (a second base URL in the client, and rate limits twice). |
| J14 | Shared code, not copies | **Built in 4h** (PR 1, PR 4a, PR 5): `Rpg.Hosting` holds `FactConsumerHost<THandler>` (batching, `FactFailure.Classify`, pause and retry, `FactParking<T>`, `FactRedrive<T>`), the outbox (`OutboxWriter`, `OutboxStore`, `OutboxRelay`, `KafkaOutboxSink`), the migration runner, `PlayerAuth`, `UseServiceTokenGuard()` and `ClientCredentialsTokens`. Challenges uses them as Economy does: its own consumer metrics behind `IFactConsumerMetrics` (`rpg_challenge_consumer_*`), its outbox and relay as `EconomyOutbox.cs` (its routing, its own Kafka producer that creates `challenge.facts`, the shared `rpg_outbox_*` gauges told apart by `job`), its runner lock key `rpg-chal` | Four consumers and two outboxes would otherwise be four and two copies of the hardest code in the backend. Economy (PR 5) is the template for a second service's outbox. |
| J15 | Progress read | **`GET /api/v1/challenges`** (this week's set, the week's party and every catalog entry with the player's counter, tier reached, next threshold, reward). Served from the service's Postgres, **no Redis** | One read per screen visit, small; the roadmap's Redis plan has no row for challenges and nothing here is hot. |

**Not in this slice:** challenges that count unverified or offline play; cycle lengths other than once and weekly; rewards
other than gems; manual cycle resets for challenges (4d's resets stay for bosses and stars); leaderboards of challenges;
an admin UI (the web dashboard, 7); push (polling only, as everywhere).

## 1. Purpose & enterprise mapping

**What it does.** A **Challenges** button on the main menu opens a screen of everything a player can complete across runs:
the week's challenges (reset every Monday), tiered kill counts per enemy and per boss, and one-time completions, on four
tabs. Progress is counted by the Challenges service from verified runs only; every completed tier pays gems once (through
Economy); each completion becomes an inbox message that pops up on the main menu (4e).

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
- **Economy service (`Rpg.EconomyApi`):** the new grant consumer (`rpg-economy-grants`) beside the payout and lock groups,
  its own parked table, the shared processed-events table, the ledger, the wallet and its cache, `GemsCredited` on
  `economy.facts`.
- **API (`Rpg.GameServerApi`):** `ChallengesProxy`, the per-path forwarder for the Challenges paths (J13).
- **Runs (`Rpg.GameServerApi/Runs/RunAggregator`, `Rpg.Verification/RunFacts`):** `ActionVerified` and `RunVerified` gain
  additive fields (3.1); `BattleFacts` gains `Kills`, which reach `ActionVerified.Facts` through the path 4h E3 built.
- **Verifier worker / headless Godot:** two additive facts (kills per enemy on each battle, content milestones per step),
  carried in the `StepVerdict` the worker already publishes on `verify.verdicts`.
- **Inbox service (`Rpg.Inbox`, 4e):** its new group `rpg-inbox-challenges` on `challenge.facts` (spec `player-inbox` 2.1).
- **Not used:** Redis (J15).

**Enterprise mapping:** a new team's service joining an event-driven estate without touching the producers' code paths
(only additive fact fields); a stream processor with exactly-once effects (offset after commit, idempotent by event id); a
**transactional outbox + idempotent consumer** across a money boundary, with a cap enforced by the service that owns the
money; an API gateway in front of internal services; versioned reference data seeded from an authoring tool; shared
platform libraries instead of copies.

## 2. Sequence flow

### 2.1 Facts from a verified run (Runs, unchanged path + new fields)
```
worker verifies a step (headless Godot, stateless since 4h)
  StepVerdict.Battles[i].Facts.Kills = [{enemyId, count}]    ← NEW, GDScript: the battle's enemies that died, matched by
                                                                the content's kill tag query (summons excluded)
  StepVerdict.Milestones = [{milestoneId, seq}]              ← NEW, GDScript: RunMilestone content whose conditions hold
                                                                after action seq (e.g. the party holds items X and Y)
  Kafka tx: VerifyStepResult{Verdict} on verify.verdicts      (unchanged, 4h E6)
Runs verdict consumer (VerdictApplier, one tx)
  run_steps.verdict = the StepVerdict (Milestones included: stored whole, no migration)
  battle_sessions.verdict = each battle's replay result (Facts, Kills included: as 4h E3)
  RunAggregator moves the prefix 40 → 60 (same tx, as G22)
    Runs outbox: ActionVerified × 20; Facts (battles, exists since 4h, now with Kills), (NEW) Milestones (that seq, read
                 from run_steps.verdict), (NEW) RunStartedAt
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
        ActionVerified battle      → kill (+count per enemy; boss ladders match boss ids), also in a run later
                                     rejected (J1)
        ActionVerified + milestone → milestone (+1)
        RunVerified Won            → run_won for each entry whose filters match (party includes, exact weekly party,
                                     party size, chapters, run structure); clears (+1)
        RunVerified any status     → floor_reached (max), run_ended (+1)
        RunRejected                → nothing (no_match)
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
(paused while Settlement:Enabled is false, as the payouts: the facts wait on challenge.facts, J12)
poll batch from challenge.facts
one Postgres transaction (Economy's database):
  INSERT economy_processed_events (event_id, group_name) ON CONFLICT DO NOTHING → 0 rows: duplicate, skip
  currency unknown or amount > EconomyGrants:MaxAmount → poison: park (economy_grant_parked_events + economy-grants.dlq),
         alert, nothing paid
  INSERT accounts (player_id) ON CONFLICT DO NOTHING                       (as the payouts: the account may be new here)
  INSERT wallet_ledger (reason challenge_grant, challenge_id '<id>/t<tier>', cycle_key, rule_ref '<ruleId>@v<version>'
         (Challenges' rule), rule_version NULL (it names Economy's reward_rules), idempotency 'challenge:{eventId}')
         ON CONFLICT DO NOTHING → 0 rows: already paid, skip the rest
  UPDATE wallets (gems += amount, account_version += 1) RETURNING the balance and the version
  economy_outbox: GemsCredited (reason challenge_grant, ChallengeId '<id>/t<tier>', CycleKey, the balance and
         AccountVersion; id gems-credited:challenge:{eventId}; envelope RunId = the completing run)       (4h E15)
commit → commit offsets → delete economy:wallet:{playerId} (best effort, as the payouts: 60 s TTL otherwise)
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

### 2.5 The completion prompts (the Inbox, 4e)
```
challenge.facts ChallengeCompleted → Inbox group rpg-inbox-challenges (added in this slice, spec player-inbox 2.1)
  → one prompt message (challenge_reward: ChallengeId, Tier, TierCount, weekly from CycleKey, gems = Amount)
main menu → the inbox's summary → UINoticeQueue (challenge_notice), one at a time (spec player-inbox 2.3)
```
- Built here: the consumer group and its row of the inbox's mapping table, and the prompt's name (section 11): 4e's
  `InboxWords.title` also looks the id up in the expanded catalog (3.10). Nothing else in the client (the prompt, its read and
  its retry are 4e's). A retired rule (amount 0) publishes no `ChallengeCompleted`, so it makes no message (F16).
- Economy's `GemsCredited` with reason `challenge_grant` is ignored by the Inbox (its F19): one message per completion.

### 2.6 Operations
- `PUT /api/v1/admin/challenges/catalog` (`economy-admin`): a new catalog version (the exported JSON), validated, in force
  from now; facts are matched by the version in force at their time.
- `PUT /api/v1/admin/challenges/rewards/{ruleId}`: a new version of a reward rule (`amount: 0` retires: tiers still
  complete, nothing is paid).
- `PUT /api/v1/admin/challenges/weeks/{weekKey}` pins a week's set; `DELETE` unpins (the draw again).
- `POST /api/v1/admin/challenges/redrive` and Economy's `POST /api/v1/admin/economy-grants/redrive` (`ops-admin`), as 4b;
  the grant redrive reads only `economy_grant_parked_events` and is refused (409) while settlement is paused, as
  `economy-runs/redrive`.

## 3. Data contracts

### 3.1 Additive fact fields (`src/Rpg.Contracts/`, schema versions unchanged: additive optional, G11)
```csharp
namespace Rpg.Contracts.Battle;
// BattleFacts (EncounterId, BossIds, PartyCharacterIds, Completions) gains (omitted when null; GDScript computes it in the replay):
//   IReadOnlyList<KillCount>? Kills = null
public sealed record KillCount(string EnemyId, int Count);

namespace Rpg.Contracts.Runs;
// StepVerdict gains: IReadOnlyList<MilestoneFact>? Milestones = null   (omitted when null)
public sealed record MilestoneFact(string MilestoneId, int Seq);

namespace Rpg.Contracts.Facts;
// ActionVerified already has (4h E3) BattleFacts? Facts and BattleOutcome? Outcome; it gains
//   IReadOnlyList<string>? Milestones = null, DateTimeOffset? RunStartedAt = null
// RunVerified gains:    IReadOnlyList<string>? Chapters = null, DateTimeOffset? EndedAt = null
```
The committed JSON Schemas are regenerated and the registry check (G11) proves them BACKWARD compatible. `Kills` reaches
Economy's payout handler too (it reads `BattleFacts`): additive, ignored there.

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
// LastCompletedAt (as built): the latest recorded_at of the entry's completions this cycle, when Challenges counted the tier;
// the client has not read it since the NEW mark went (13.1).

// src/Rpg.Contracts/Facts/ChallengeFacts.cs, beside EconomyFacts.cs (4h PR 5's layout)
namespace Rpg.Contracts.Facts;
public static class ChallengeFactTopics { public const string ChallengeFacts = "challenge.facts"; }
public static class ChallengeFactTypes { public const string ChallengeCompleted = "ChallengeCompleted"; /* All = [it] */ }
/// The consumers' groups and dead-letter topics, as EconomyRunFacts.
public static class ChallengeConsumers
{
    public const string Group = "rpg-challenges", DeadLetter = "challenges.dlq";
    public const string GrantsGroup = "rpg-economy-grants", GrantsDeadLetter = "economy-grants.dlq";
}
/// v1, on challenge.facts (envelope FactEnvelope<T>; RunId = the run whose fact completed it). Only for amount > 0.
public sealed record ChallengeCompleted(string ChallengeId, int Tier, int TierCount, string CycleKey, string Currency,
    int Amount, string RewardRule, int RuleVersion, DateTimeOffset CompletedAt);
```
Event id: `FactIds.Of("challenge:{playerId}:{challengeId}/t{tier}:{cycleKey}")`; Kafka key: player id. `FactTopics` and
`FactTypes` are not changed (they are Runs' facts); the contract tests' "no type shared with the run facts" and the
known-type check read the third list. `GemsCreditedReasons.ChallengeGrant` (`challenge_grant`) already exists (4h PR 5).

Error codes (**16xx**, new range; 14xx is the cards', 1401-1414 taken): **1601 ChallengeCatalogInvalid** (400: bad id, unknown tab or cycle, tiers not ascending, an
unknown criterion type or a filter it does not take, an unknown reward rule, a `boss/` id). (1602 was the notice ack's;
removed with the notices, J11.) **No code of its own for "down":**
the proxy and the service answer **503 1501** `ServiceUnavailable` with a Retry-After, as Economy (4h E2).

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
  run_id, source_event_id, completed_at, recorded_at DEFAULT now(), UNIQUE (player_id, challenge_id, tier, cycle_key))`,
  indexed by player (as built: `recorded_at` is when Challenges counted it, the read's `LastCompletedAt`).
- `challenge_processed_events (event_id PK, processed_at)`, `challenge_parked_events` (as 4b's `parked_events`).
- `challenge_outbox` (the shared outbox table shape, J14; Economy's `0003_economy_outbox.sql` is the model, with its
  partial index for the gauges).
- `challenge_cutover (id = 1, enabled_at)` (J10).

### 3.5 Economy's database (`Rpg.EconomyApi` migration `0005_challenge_grants.sql`, after 4h's 0001-0003 and 4e's `0004_gifts.sql`)
- **Shared:** `economy_processed_events (event_id PK, group_name, processed_at)`: the grant consumer writes its rows with
  `group_name = 'rpg-economy-grants'` (event ids never collide across topics).
- **New, its own:** `economy_grant_parked_events` (the shape of `economy_parked_events`). Not the payouts' table:
  `FactRedrive` replays every row of its table whatever its topic, so a shared table would send a parked grant through the
  payout handler and back, and the payouts' parked gauge and `EconomyPayoutsParked` would fire for a grant.
- `wallet_ledger` unchanged in shape (`reason` is free text); rows from challenges carry reason `challenge_grant`,
  `challenge_id = '<id>/t<tier>'`, `cycle_key`, `rule_ref = '<ruleId>@v<version>'` (Challenges' rule), `rule_version`
  NULL, idempotency `challenge:{eventId}`.

### 3.6 Kafka
| Topic | Producer → consumer | Key | Partitions | Retention |
|---|---|---|---|---|
| `run.verified` | Runs → `rpg-challenges` (new group, earliest, manual commit after the transaction) | player | 12 (exists) | forever (exists) |
| `challenge.facts` | Challenges (outbox; **created by Challenges**, as Economy creates `economy.facts`) → `rpg-economy-grants`, `rpg-inbox-challenges` (the Inbox, J11; it parks to its existing `inbox.dlq`, shared with `rpg-inbox-economy`); later Analytics (4k) | player | 12 (`Kafka:FactPartitions`) | forever (as G3) |
| `challenges.dlq` | parked copies from `rpg-challenges` | player | `Kafka:FactDeadLetterPartitions` (4) | 30 days |
| `economy-grants.dlq` | parked copies from `rpg-economy-grants` | player | `Kafka:FactDeadLetterPartitions` (4) | 30 days |

JSON Schema for `ChallengeCompleted` committed under `src/Rpg.Contracts/Facts/schemas/` with the registry check (G11).
Start order: Economy may start before Challenges has created `challenge.facts`; its grant consumer subscribes anyway and
reads the topic once it exists (librdkafka's subscription picks it up on a metadata refresh). The implementation proves
this with a test before relying on it (`GrantConsumer_TopicCreatedLater_Reads`); if the shared host treats the missing
topic as an error, Economy creates the topic too (same settings, create-if-missing), and the spec is updated.

### 3.7 HTTP (public paths through the API's proxy, J13)
| Endpoint | Auth | Answer |
|---|---|---|
| `GET /api/v1/challenges` | player | 200 `ChallengesResponse` (no catalog yet: 200 with empty lists); 503 1501 |
| `PUT` / `GET /api/v1/admin/challenges/catalog` | `economy-admin` | 200 `ChallengeCatalogResponse` / the current catalog as a `ChallengeCatalogRequest` (entries and pool, no version), 404 when there is none; 400 1601 |
| `PUT /api/v1/admin/challenges/rewards/{ruleId}` | `economy-admin` | 200 `ChallengeRewardRuleResponse`; 400 1601 |
| `PUT` / `DELETE /api/v1/admin/challenges/weeks/{weekKey}` | `economy-admin` | 200 / 204; 400 1601 |
| `POST /api/v1/admin/challenges/redrive` | `ops-admin` | 202 |
| `POST /api/v1/admin/economy-grants/redrive` (the Economy service, forwarded by `EconomyProxy`) | `ops-admin` | 202; 409 while settlement is paused or `EconomyGrants:Enabled` is false |

`ChallengesProxy` maps exactly these paths (J13; a path not listed is never forwarded, `/internal/**` included) and
forwards the bearer token unchanged; the service validates it. Rate limits as Economy's proxy (4b): the GET has none;
admin paths none. Unreachable or slower
than `Challenges:ProxyTimeout`: 503 1501 with a Retry-After; whatever the service answers is passed through.

### 3.8 Redis
None (J15).

### 3.9 Configuration and infrastructure
- `Rpg.Challenges`: `ConnectionStrings:Challenges`, `Kafka:*` (as 4b), `Challenges:WeeklyCount` (3),
  `Challenges:WeeklyPartySize` (4), `Challenges:MaxBatch` / `BatchWait` / `MaxAttempts` (as 4b), `Challenges:SeedCatalog`
  and `Challenges:SeedRewardRules` (fill only an empty table), `Challenges:CycleClockOffset` (Development only, as 4d).
- API: section `Challenges` (`ChallengesOptions`: `BaseUrl` required, no default (Development sets `http://127.0.0.1:5300`), `ProxyTimeout` 30 s), validated on
  start; YARP is already in `Directory.Packages.props` (4b). Economy service: section `EconomyGrants` (`Enabled` true,
  `MaxAmount` 1,000: the cap, J6); `Settlement:Enabled` pauses the grants too (J12).
- `Rpg.Challenges` also: `UseServiceTokenGuard()` with `Auth:PlayerClients`, readiness (Postgres required), Postgres
  unreachable → 503 1501 with a Retry-After (Economy's `PostgresUnavailableHandler`), its own lag monitor.
- `infra/docker-compose.yml`: `challenges-postgres` (:5435) and `challenges` (:5300, Dockerfile `infra/challenges/Dockerfile`
  with the catalog and reward-rule seed files) under a **`challenges`** profile, as Economy and Analytics;
  `CHALLENGES_POSTGRES_PASSWORD`; `tools/dev_stack.sh` runs the service on the host after the API (the API creates
  `run.verified`); Prometheus scrapes `rpg-challenges`; Redpanda Console shows the new topics and groups.
- `tools/e2e.sh`: **opt-in** (user, 2026-12-09): a scenario with a `#! challenges` line runs its own Challenges (port
  5300 + index, its own database on challenges-postgres, the scenario's topic prefix, `Kafka__FactPartitions=2` and
  `Kafka__FactDeadLetterPartitions=1` as the others), started after the API; `.challenges-sql` checks; `e2e
  challenges-stop` / `challenges-start`. The other scenarios do not start it (Economy then simply has no grants to read).
  The Inbox is opt-in the same way (4e's `#! inbox`): a scenario that checks the completion prompts declares both lines.

### 3.10 Godot (Part B, and the verifier pieces of Part A)
- **Facts (Part A):** `ReplayRunner` fills `Kills` from the battle's dead enemies matched by the content's kill tag query
  (summons excluded); the step runner evaluates every `RunMilestone` after each action of the step and reports the first
  seq each holds (once per run). Facts are never hashed; goldens unchanged.
- **Names (section 11):** the catalog, templates expanded, is indexed in `ContentIndex` beside 4d's `challenges`; one lookup
  names a challenge for the `ChallengeRow` and for 4e's `InboxWords.title` (after 4d's challenges); an id the build does not
  know shows as the id (4e's rule). The server never stores a name (player-inbox I6).
- **Weekly party:** nothing in Godot's run path (J9). The catalog export writes `weeklyPartyPool` (every playable class id,
  sorted as `String`); the screen shows `weekParty` and marks the classes the account does not own.
- **UI (Part B), CommonUI/Lyra, approved from the browser demo (user, 2026-12-06):** everything on the existing framework
  (`UIScreen`, `UIList` with an entry scene, `UIPushButton`, `UIBackButton`, the Modal layer, the theme). Reusable pieces:
  - `ChallengeRow` (entry scene, `set_item(progress, ctx)`): icon, title, tier, subtitle (the criterion in words), a
    `TierPips` strip, a progress bar with "value / next", the inbox's `RewardTile` (4e), a state (in progress, tier done, complete, NEW).
  - `TierPips` (one pip per tier, filled when done).
  - `TabStrip` (CommonUI tab list: buttons bound to pages, previous/next with Q/E and LB/RB, the selected tab remembered).
  - `ChallengesScreen` (Menu layer): Back top left, title, the week's countdown, gems, **tabs Weekly · Kills · Bosses ·
    Completions** (user, 2026-12-06), Weekly first and open by default, one `UIList` per tab with group headers, a
    new-count badge per tab.
  - No prompt of its own: completions pop up through the Inbox's `UINoticeQueue` with its `challenge_notice` (4e, J11);
    rewards are shown with the inbox's `RewardTile` (4j builds no reward component of its own).
  - Main menu: a **Challenges** `UIPushButton` under Collection, with the "N new" badge and the offline text.
  - **Icons from our game-icons pack** (`H:\assets\game-icons\ffffff\transparent\1x1\`, white on transparent, tinted like
    the card icons), copied into `presentation/demo/cards/icons/<author>/` and credited: kills `lorc/crossed-swords`,
    bosses `lorc/crowned-skull`, completions `delapouite/laurels-trophy`, weekly `delapouite/calendar`, the week's
    countdown `lorc/sands-of-time`, gems `lorc/cut-diamond`, done `delapouite/check-mark`.
- `ServerLink` / `ServerBridge.cs` / `GameServerClient`: `GetChallenges`;
  admin `PutChallengeCatalog`, `PutChallengeRewardRule`, `PinChallengeWeek` inside `#if DEBUG`.
- Console (tool parity): `challenges [tab]`, `challenges export`,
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
| F9 | The Challenges database down | the consumer pauses and retries, never parks (4b G8); the read API answers 503 1501; Runs and Economy are unaffected | `DatabaseDown_IsNeverParked`, `ChallengesDown_RunsUnaffected` |
| F10 | The Challenges service down | the proxy answers 503 1501 (Retry-After) on its paths only; no prompts; facts wait on `run.verified` (lag grows, the alert fires) and are counted when it is back | `ProxyAnswers503_WhenServiceDown`, client `test_challenges_unavailable` |
| F11 | A poison message (bad JSON, unknown schema version) | parked (Postgres row + dlq), offset committed, partition moves on; redrive replays it | `Poison_IsParked_AndRedriveCounts` (both consumers) |
| F12 | A grant above `EconomyGrants:MaxAmount` or in an unknown currency | Economy parks it in `economy_grant_parked_events`, pays nothing, `EconomyGrantsParked` fires (never the payouts' alert); the prompt still says the amount (an operator fixes the rule and redrives, or voids) | `GrantOverCap_IsParked_NeverPaid` |
| F13 | A fact from a run started before the cutover | skipped, counted `before_cutover` | `BeforeCutover_IsNotCounted` |
| F14 | Week boundary: a win received Sunday 23:59:59 UTC, verified Monday | counts for Sunday's week (J7) | `WeekBoundary_UsesReceiptTime` |
| F15 | The catalog or a reward rule changes | facts match the versions in force at their time; completions already recorded stay; a removed entry stops counting | `CatalogVersion_AtTheFactsTime`, `RewardRule_AtTheFactsTime` |
| F16 | A reward rule is retired (amount 0) | the tier completes with no gems; no `ChallengeCompleted` is published, so no inbox message | `RetiredRule_CompletesWithoutPaying` |
| F17 | A run claims the week's party but its log does not replay (tampered) | rejected as any run, `errorCode` 2002; never verified, so never counted (**acceptance 5**). A party that differs from the draw is no match (J9) | `WeeklyParty_OnlyAnExactVerifiedWinCounts`, `WeeklyPartyDraw_Vectors` |
| F18 | A tampered battle claims extra kills | the replay computes `Kills`; the client's claim is never read; a log that does not replay is 2002 as today | `KillsComeFromTheReplay` (Godot) |
| F21 | An invalid catalog or reward rule PUT | 400 1601, nothing written | `InvalidCatalog_Is400_1601` |
| F22 | A token forged or for another realm sent straight to :5300 | 401 from the service itself (J13) | `DirectCall_ValidatesToken` |
| F23 | Redis flushed (**acceptance 4**) | N/A for Challenges (no Redis); Economy's wallet cache rebuilds from Postgres as 4h F22 | none new |
| F24 | A service client's token (the verifier's, Runs', Economy's) on a Challenges player path | 403 1304 from `UseServiceTokenGuard()` (4h), never a player | `AServiceClientsToken_IsRefusedEverywhere` |
| F25 | `Settlement:Enabled` false | the grants pause with the payouts; `ChallengeCompleted` waits on `challenge.facts`; each is paid once it is back on; the grant redrive answers 409 meanwhile | `SettlementSwitchedOff_PausesTheGrants_PaidOnceBackOn` |
| F26 | A grant parked, then the payouts' redrive (`economy-runs/redrive`) is called, and the reverse | each redrive reads only its own parked table; a grant never goes through the payout handler | `GrantsAndPayouts_ParkAndRedriveApart` |
| F27 | Battles verified in a run that is later rejected (a later step 2002, or an operator reject) | their kills and milestones count (J1); the `RunRejected` counts nothing | `RejectedRun_VerifiedPrefixCounts_RunRejectedDoesNot` |
| F28 | Economy started before Challenges created `challenge.facts` | the grant consumer reads the topic once it exists (3.6) | `GrantConsumer_TopicCreatedLater_Reads` |

Acceptance 1 is F1, F3 and F5; 2 is F2 and F4 (on both sides of the boundary); 3 is F8; 5 is F17 and F18. 6 and 7 are not
touched.

## 5. Observability

| Metric | Service | Type | Labels |
|---|---|---|---|
| `rpg_challenge_facts_total` | Challenges | counter | `type` (fact type), `result` = `counted` \| `duplicate` \| `before_cutover` \| `no_match` \| `parked` |
| `rpg_challenge_increments_total` | Challenges | counter | `criterion` (the six types) |
| `rpg_challenge_completions_total` | Challenges | counter | `tab`, `cycle`, `paid` = `true` \| `false` |
| `rpg_challenge_consume_batch_seconds` | Challenges | histogram | `mode` = `batch` \| `single` |
| `rpg_challenge_reads_total` | Challenges | counter | `result` (as built) |
| `rpg_challenge_admin_total` | Challenges | counter | `kind`, `result` (as built) |
| `rpg_auth_rejected_total`, `rpg_auth_forbidden_total`, `rpg_redrives_total` | Challenges | counter | as the other services; `rpg_redrives_total` by `target` (as built) |
| `rpg_challenge_fact_delay_seconds` | Challenges | histogram | none (verified fact `occurred-at` → counted) |
| `rpg_outbox_*` (shared, J14) | Challenges | as Runs' and Economy's relays (PR 5 names) | `topic`; the scrape's `job` tells the services apart |
| `rpg_economy_grants_total` | Economy | counter | `result` = `paid` \| `duplicate` \| `parked` |
| `rpg_economy_grant_delay_seconds` | Economy | histogram | none (`ChallengeCompleted` `occurred-at` → paid) |
| `rpg_economy_gems_paid_total` (exists) | Economy | counter | none; grants add to it |
| `rpg_economy_grants_parked` | Economy | gauge | none (rows in `economy_grant_parked_events`) |
| `rpg_economy_consumer_*` (exists) | Economy | as 4h | the grant group's events by topic `challenge.facts` |
| `rpg_challenge_consumer_*` | Challenges | as `rpg_economy_consumer_*` (`IFactConsumerMetrics`) | none (`batch_size`, `delay`, `commit_failures`, `dlq_failures`, as built) |
| `rpg_proxy_requests_total` | API | counter | `route` = `challenges` \| `challenges-admin`, `status_class` |
| `rpg_economy_consumer_lag{group}` (exists) | Economy | gauge | `EconomyLagMonitor.Watched` gains `rpg-economy-grants` on `challenge.facts` |
| `rpg_challenge_consumer_lag{group}` | Challenges | gauge | its own lag monitor (`rpg-challenges` on `run.verified`), as Economy's |
| `rpg_inbox_consumer_lag{group}` (exists, 4e) | Inbox | gauge | `InboxMonitor.Watched` gains `rpg-inbox-challenges` on `challenge.facts` |

Never a challenge, enemy, class, player or week id as a label. Grafana: a "Challenges" row (both lags, counted-to-paid delay
p95, completions per tab, parked on both sides). **Not built yet** (sync 2026-12-12): no dashboard has it; for slice 6. Alerts (with unit tests in `infra/prometheus/alerts.test.yml`, as 4h):
`ChallengesLagging`, `EconomyGrantsLagging` (excused while `rpg_economy_payouts_paused`, as `EconomyPayoutsLagging`),
`EconomyGrantsParked` (any parked grant: money), `ChallengesDown` (`up{job="rpg-challenges"}`), `ChallengesFactsDeadLettered`
(`rpg_outbox_dead_lettered{job="rpg-challenges"} > 0`, as `EconomyFactsDeadLettered`). 4e's `InboxLagging` already reads
`rpg_inbox_consumer_lag` for every group; its description gains the challenge facts.

## 6. Test plan

- **Contracts (pure):** goldens for every new record and the additive fields (an old golden without them is byte-identical);
  the regenerated JSON Schemas; the event id vector (`challenge-id-vectors.json`); as built, the week draw vectors
  (`challenge-week-vectors.json`: week key + pool → ids, and week key + class pool → party) live in `Rpg.Challenges.Tests`
  (`ChallengeRulesTests.WeeklyPartyDraw_Vectors`), beside the draw they pin.
- **Challenges (`tests/Rpg.Challenges.Tests`, new; Testcontainers Postgres + Redpanda):** `CriterionMatcher` per criterion
  type and filter; F1, F2, F5-F7, F9-F11, F13-F17, F21, F22, F24, F27; the catalog validator; one transaction for progress,
  completion and outbox (a failure injected after each insert rolls all back).
- **Economy grants (`tests/Rpg.EconomyApi.Tests`):** F3, F4, F11, F12, F25, F26, F28; the grant's `GemsCredited` (once, none
  on redelivery, none when parked) and the wallet cache deleted. **API (`EconomyLinkTests`' style, a stand-in service):**
  `ChallengesProxy` (F10, the listed paths only, auth, no rate limit on its paths, `/internal/**` never routed).
- **Runs (Testcontainers):** `ActionVerified` and `RunVerified` carry the new fields from the aggregator's transaction
  (chapters from the verified `next_floor` actions, kills inside `Facts` from the stored replay facts, milestones from
  `run_steps.verdict`, `RunStartedAt`, `EndedAt`); Economy's payout handler reads a `BattleFacts` with `Kills` unchanged.
  As built: `ChallengeFactFieldTests` (kills: `AVerifiedBattle_CarriesItsReplayKills`), `PayoutTests.Payout_FactsWithKills_PayAsBefore`,
  F9's `EconomyLinkTests.ChallengesDown_RunsUnaffected`; F18 is `test_battle_facts.gd::test_kills_come_from_the_replay`
  (added 2026-12-12).
- **Godot:** `test_battle_facts` (Kills against the C# golden), `test_run_milestones`, `test_challenge_catalog` (templates
  expand; validator `bad_challenge_catalog`), `test_challenge_row`, `test_challenges_screen`, `test_challenges_unavailable`, console commands.
- **e2e (`tools/e2e.sh`), each with `#! challenges` (opt-in, 3.9; `challenges` and `challenges_kafka_down` also `#! inbox`, for the prompts):** `challenges` (a bot run in server mode with the full stack: kill tiers complete, the inbox's prompt messages match,
  the gems arrive in the wallet), `challenges_kafka_down` (F8), `challenges_weekly_party` (a bot run with the drawn party
  completes it; another party does not), `challenges_service_down` (runs go on; counted after restart).
- Both suites green; the balance gate is not affected (no game rule changes, facts only).

## 7. Delivery

- **Prerequisite: 4h `economy-split`**: met (merged #122-#130; the shared consumer host and outbox, J14).
- **Prerequisite: 4e `player-inbox`**: met (merged #134-#136; section 11). The Inbox service, its handler, `UINoticeQueue`, `challenge_notice` and `RewardTile`; this slice adds the group
  `rpg-inbox-challenges` and its mapping row (J11, 2.5).
- **Part A, backend (`feat/challenges-backend`), in this order:** (1) contracts and the additive facts in Runs, with the
  Godot fact pieces (kills, milestones); (2) the `Rpg.Challenges` service, its database, compose profile and Dockerfile;
  (3) the grant consumer in the Economy service (migration 0005), `ChallengesProxy` in the API and the Inbox's
`rpg-inbox-challenges` group; (4) the catalog types and export, the console
  commands, e2e.
- **Part B, UI (`feat/challenges-ui`):** the Godot components and screens on the framework, as the approved demo
  (artifact "Challenges UI demo (4j)"), then a playtest. Both parts merged (#140, #141); section 13 for Part B.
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

## 9. Revised against what 4h built (2026-12-09)

The spec was written before 4h `economy-split` was built (PRs #122-#130, `specs/economy-split.md` section 9). Each
difference, with the code it was checked against; all decided by the user on 2026-12-09 (Claude's suggestion taken unless
noted).

**Built differently in 4h (the spec was wrong as written):**
1. **Error codes:** 1401-1414 are the cards' (`ApiErrors.cs`), and 4h added 1501 `ServiceUnavailable` for any service that
   is down. Challenges takes **16xx** (1601 catalog invalid; 1602 notice unknown, removed in section 10) and answers **503 1501** when down; no
   1403 of its own (3.2, 3.7, F9, F10, F19, F21).
2. **The proxy** is 4b's per-path forwarder (`EconomyProxy.cs`), not YARP route config: `ChallengesProxy`, a `Challenges`
   options section, YARP already a package (J13, 3.7, 3.9).
3. **Rate limits:** as 4b, GETs none, the ack POST in the `actions` bucket (3.7). The ack left with section 10, so no Challenges
   path has a rate limit now.
4. **Parked grants get their own table** `economy_grant_parked_events`: `FactRedrive` replays every row of its table, and
   `economy_parked_events` is shared by the payout and lock groups (`FactRedrive.cs`, `EconomyEndpoints.cs`);
   `economy_processed_events` stays shared (keyed by event id, with `group_name`) (3.5, F26).
5. **Ledger reason `challenge_grant`**, the existing `GemsCreditedReasons.ChallengeGrant` (2.3, 3.5).
6. **Every gem credit has its `GemsCredited`** (4h E15): the grant writes it with the wallet's `account_version` in its
   transaction; Challenges' rule goes in `rule_ref`, `rule_version` stays null (it names Economy's rules) (2.3, 3.5).
7. **Wallet cache and account row:** the grant deletes `economy:wallet:{id}` after its commit and makes the account row if
   missing, as the payouts (2.3).
8. **Pause:** `Settlement:Enabled` false pauses the grants too; the grant redrive answers 409 meanwhile (J12, 2.3, 2.6, F25).
9. **Redrive path** `/api/v1/admin/economy-grants/redrive`, 4h's naming, forwarded by `EconomyProxy` (2.6, 3.7).
10. **Metrics:** `rpg_gems_granted_total` never existed; grants add to `rpg_economy_gems_paid_total` and count in
    `rpg_economy_grants_total`; consumer metrics per service; each service has its own lag monitor (5).
11. **The cap** is a new `EconomyGrants:MaxAmount` (1,000), not `Economy:MaxRewardAmount` (default 100,000) (J6, 2.3, F12).
12. **Service tokens:** Challenges uses `UseServiceTokenGuard()` (J13, F24).
13. **e2e and dev:** Challenges runs in a scenario **only with `#! challenges`** (user: opt-in); Challenges creates
    `challenge.facts`, and Economy's grant consumer reads it once it exists, proven by a test first (3.6, 3.9, F28).
14. **Rejected runs:** **every `ActionVerified` counts, also in a run later rejected** (user: count them); `RunRejected` is
    read and counts nothing (J1, 2.2, F27).

**Provided by 4h (the spec is simpler):**
15. `ActionVerified.Facts` and `Outcome` exist (E3), filled from `battle_sessions.verdict`: only `BattleFacts.Kills` is new.
16. Milestones need no Runs migration: the whole `StepVerdict` travels on `verify.verdicts` and is stored in
    `run_steps.verdict`; the aggregator lives in `Rpg.GameServerApi/Runs/` (2.1).
17. J14 is built; Challenges follows Economy's PR 5 for its outbox and relay, with runner lock key `rpg-chal` (J14).
18. Contracts in their own file `Facts/ChallengeFacts.cs` with their own topic, type and consumer classes, as
    `EconomyFacts.cs`; `FactTopics` / `FactTypes` stay Runs' (3.2).

**Wording:** 19. J12, J14, section 1 and section 7 no longer speak of 4h as future work. 20. The roadmap's 4h row said PR 6
was only built; it is merged (#129), and the follow-up fix #131 too.

## 10. Prompts moved to the Inbox (2026-12-09)

Decided by the user on 2026-12-09: order 4h → 4e → 4j, and every main-menu prompt goes through one pipeline, the inbox
(spec `player-inbox` I3). Removed here: the notices endpoints (`GET …/notices`, `POST …/notices/ack`), `acknowledged_at` and
its index, error 1602, F19 and F20, the `ChallengeNoticeDto` / `ChallengeNoticesResponse` / `ChallengeAckRequest` records,
the `ChallengePrompt` component and its console commands, `rpg_challenge_notices_acked_total`, `test_challenge_prompts`. Added:
the Inbox's group `rpg-inbox-challenges` on `challenge.facts` (J11, 2.5). The approved prompt design is the inbox's
`UINoticeQueue` (`challenge_notice`); a completion's message names only the challenge, whether it is weekly, and the reward (user, 2026-12-09).

## 11. Checked against what 4e built (2026-12-09)

`/sync-spec` after 4e `player-inbox` merged (#134-#136); 4j itself is not built. Decided by the user on 2026-12-09.

**Already built by 4e (nothing to add here):** `InboxConsumers.ChallengesGroup` (`rpg-inbox-challenges`); `inbox_prompts` with
`tier`, `tier_count`, `weekly` (a `ChallengeCompleted` maps onto it, `player-inbox` 2.1); the Inbox ignores `GemsCredited`
`challenge_grant`; `challenge_notice.tscn`, `reward_tile.tscn` and `UINoticeQueue`; 16xx reserved in `ApiErrors` (4e took
17xx); compose leaves :5435 for `challenges-postgres` (the Inbox took :5436); Economy's next migration is `0005`.

**Changed here:**
1. **e2e:** the Inbox runs in a scenario only with `#! inbox`, so the scenarios that check prompts declare it as well as
   `#! challenges` (3.9, 6).
2. **No rate limit** on any Challenges path: the ack that was in the `actions` bucket left with section 10 (6, 9.3).
3. **Observability:** the Inbox's lag monitor watches `rpg-inbox-challenges` too; 4e's `InboxLagging` covers it (5).
4. **Kafka:** the inbox group parks to 4e's `inbox.dlq` (3.6).
5. The Challenges button stays directly under Collection (3.10).

6. **A prompt's name comes from the client's content** (user, 2026-12-09; player-inbox I6 kept): 4e's `InboxWords.title`
   looks ids up in `ContentIndex.challenges`, which holds only 4d's `ChallengeDefinition`s, so a 4j id (a template's
   `kills.slime` above all) would show as the raw id. The expanded catalog is indexed in `ContentIndex`, and the screen and
   the prompt share one lookup (2.5, 3.10). **Considered: the prompt carries the name** (a field on `ChallengeCompleted` and
   a column in `inbox_prompts`): names editable without a build, but prose on the server, a second naming path beside 4d's
   boss marks, and names frozen at completion. A challenge the build does not know is named by a new build, as any content.

## 12. Part A as built (`feat/challenges-backend`, 2026-12-09)

Built in the order of 7. The user approved each departure below on 2026-12-09, before the PR.

**What exists**
- **Contracts:** `src/Rpg.Contracts/Challenges/` (the catalog, rule, week, progress and redrive records); `ChallengeCompleted`
  (`Facts/ChallengeFacts.cs`, schema `ChallengeCompleted.v1.json`); the additive fields on `ActionVerified` / `RunVerified`
  (`RunStartedAt`, `RunStructureId`, `Chapters`, `Milestones`, `EndedAt`) and `BattleFacts.Kills`; error 1601.
- **Runs:** `RunFacts` fills the new fields in the aggregator's transaction; milestones come from the verified steps' verdicts.
- **`src/Rpg.Challenges`** (:5300, `rpg_challenges` on `challenges-postgres` :5435, compose profile `challenges`): migration 0001;
  `ChallengeFactsHandler` on the shared `FactConsumerHost` (group `rpg-challenges` on `run.verified`); `CriterionMatcher`; the
  catalog validator; the week draw; its outbox to `challenge.facts`; read, admin and redrive endpoints; lag monitor and health.
  The service seeds itself at startup from `Challenges:SeedCatalog` / `SeedRewardRules`: `infra/challenges/challenge_catalog.json`
  (the export of the demo catalog) and `reward_rules.json`. Tests: `tests/Rpg.Challenges.Tests`.
- **Economy:** `ChallengeGrantsHandler` (group `rpg-economy-grants`, migration `0005_challenge_grants.sql`, parked table
  `economy_grant_parked_events`, cap `EconomyGrants:MaxAmount`), gauge `rpg_economy_grants_paused`. **API:** `ChallengesProxy`.
  **Inbox:** the `rpg-inbox-challenges` consumer maps a `ChallengeCompleted` onto `inbox_prompts`.
- **Godot:** `BattleFacts.kills` (`replay_runner.gd`, `kill_counts`); milestones in the step verdict (`step_runner.gd`);
  `game/challenges/` (`RunMilestone`, `ChallengeCatalog`, `ChallengeCatalogEntry`, `ChallengeTemplate`), indexed in
  `ContentIndex` (`milestones`, `challenge_catalogs`) and checked by the content validator (`bad_run_milestone`,
  `bad_challenge_catalog`). `ChallengeCatalog.problems` mirrors the server's `ChallengeValidator` (the filters each type takes,
  20 tiers, a weekly-party pool of at least 4, the service's default party size) and adds the ids the content does not know;
  `challenges export` and `server challenges catalog put` refuse a catalog with problems; `ServerBridge.GetChallenges` and, under `#if DEBUG`, the catalog, rule and week PUTs.
- **Console:** `challenges [weekly|kills|bosses|completions] | export [path] | check`;
  `server challenges catalog put [path] | reward <rule> <amount> | week pin <weekKey> <ids...>`;
  `wait challenge <id> [tier] [seconds]`.
- **Content** (`content/demo/challenges/`): three milestones (`red_moon_rising`, `endless_echo`, `open_veins`) and the
  catalog `catalog/catalog.tres`. It holds five templates: weekly class × chapter, kills, bosses, chapter wins and class wins. It also holds the
  fixed entries: the weekly party, the Descent's win and floors, party wins, the three milestones and clears. All entries use the `standard` rule.
- **e2e:** `tools/e2e.sh` takes `#! challenges`. With it, the scenario gets its own Challenges on port 5600 + index and its own database,
  seeded from `client-godot/tests/fixtures/challenges/catalog.json` with a week's party of one (the titan). The line also enables the
  `.challenges-sql` checks and the `e2e challenges-stop` / `challenges-start` control commands. Scenarios: `challenges`,
  `challenges_weekly_party`, `challenges_service_down`, `challenges_kafka_down`.

**Departures from the plan (approved 2026-12-09)**
1. **Deploy order: Runs before Challenges.** A fact after the cutover that lacks the 4j fields can only come from an older Runs,
   and it will never gain them. So it is **parked** (`PoisonFactException`), never waited on and never counted without its fields.
   The new alert `ChallengesParked` (`rpg_challenge_parked > 0`) reports it. A fact older than the cutover is still `before_cutover`.
2. **No catalog yet → wait.** The consumer pauses (classified Down), so nothing is lost or marked processed. Health is
   Degraded, and the description of `ChallengesLagging` names the cause. `dev_stack.sh` warns when the export file is missing.
3. **`run_ended` counts only Won and Lost**, never an abandon.
4. **Milestones count once per run, on the server.** `RunFacts.ReadMilestonesAsync` takes each milestone's first seq over the
   run's live verified steps. Each step's verdict reports a milestone at its first seq in that step (`step_runner.gd`).
5. **`floor_reached` is 1-based.** Runs' `current_floor` counts `next_floor` actions from 0, so the matcher adds 1. "Floor 10"
   is the tenth floor.
6. **Every reached tier completes.** After an increment, every tier from the first up to the new value is offered. The unique key makes
   a repeat a no-op, so a lowered threshold completes on the next increment, once.
7. **Kills count every dead enemy**, by definition id, with no kill tag query. **`HasItem` is reused** for milestones (no
   `RunHoldsItemsCondition`). The planned `test_run_milestones` is in `test_step_runner`.
8. **Grant order:** Economy checks for a duplicate before the currency and cap checks, so a redelivered grant is never parked (2.3).
9. **Alerts:** `EconomyGrantsLagging` is excused by its own gauge `rpg_economy_grants_paused`, not the payouts' pause.
   `ChallengesParked` is new. `InboxParked` now reads "The Inbox parked a fact".
10. **Replay goldens:** the 19 `tests/fixtures/golden/*.result.json` gained `facts.kills`. State hashes are unchanged.
11. **The catalog is out of the ruleset version** (user, 2026-12-09, after review): no rule reads it, so retuning a ladder
    must not change the version the verifier pins. `RulesetVersion.LIVE_OPS_PATTERNS` leaves out the catalog folder and the
    export-only scripts (`challenge_catalog.gd`, `challenge_catalog_entry.gd`, `challenge_template.gd`); the milestones stay
    in, because the verifier evaluates them. `test_the_catalog_stays_out_of_the_ruleset` fails if a hashed script names
    those types. Spec server-authority 3.5 notes the exception.
12. **A template id clash is an error that names both sides** (user, 2026-12-09). Ids come from the last part of a content id,
    so two packs' `grunt`s would clash. The problem names both full ids and the fix (rename one of them, or `exclude_ids`); it is an error in
    `validate_content` and `test_content_valid`, and the export and `catalog put` refuse the catalog.

**Done after Part B (2026-12-11, #144):** `tools/e2e.sh`'s Ctrl-C cleanup drops the scenarios' Inbox and Analytics
databases too, beside Runs', Economy's and Challenges' (found in review, user 2026-12-09), and stops every scenario's
services from their pid files (testing it showed they outlived the interrupt on Windows and kept their ports), and deletes
the run's Kafka topics and consumer groups (groups retried for up to 20 s: a killed member holds its group until its session ends).
**Left for later:** `challenge_processed_events` retention, with the other processed tables in 7b. Ruleset routing comes in slice 9.

## 13. Part B as built (`feat/challenges-ui`, 2026-12-10, merged #141)

Seen live in the user's demo windows (2026-12-10/11); no separate playtest was held.

**What exists**
- **`ChallengeView`** (`game/challenges/challenge_view.gd`, pure, no nodes): the expanded catalog by id (`entries`, cached on the
  content index as meta), `name_of` (the prompt's name for 4e's `InboxWords.title`, after 4d's challenges; an unknown id stays
  the id), the rows of a tab and their sections (group headers in catalog order), each row's words (title, tier "Tier II of VI",
  subtitle from the criterion, the weekly party's "Not in your collection" note), the week line ("Week 50 · resets in 3d 20h")
  and the ISO instant parser. Every word is an `@export` of the screen (`words`), with defaults.
- **Shared UI parts** (`game/ui/`): `UITierPips` (one diamond per tier, filled when done; drawn, no textures) and `UITabStrip`
  (CommonUI's tab list: `set_tabs([{id, text, page, count}])`, one toggle button per tab bound to its page, Q/E and LB/RB step
  and wrap while its screen is on top and no modifier is held, the selection kept across `set_tabs`, `tab_selected(id)` on a
  change only, focus on a hidden page handed to the selected tab, an optional count as "Kills (8)", unused here).
- **Screens** (`presentation/demo/ui/challenges/`): `challenge_row` (the `UIList` entry: icon tinted per tab, title, tier,
  subtitle, the warning note, bar with "value / next", pips, the inbox's `reward_tile` or "Done"; its height follows its
  content), `challenge_section` (gold header + rows), `challenges_screen` (inherits `menu_frame.tscn`: Back, the description
  window with the hovered row's words, title, the week line, gems, the tab strip, one scroll page per tab). It reads
  `GET /challenges`, then the collection only when the week has a weekly-party row (for the owned marks,
  `ClassPickModel.ownership`), then the wallet. A failed read (503 1501 included) shows "Challenges are unavailable right now.";
  offline, "You must be online to see challenges.". When the week ends while it is open, it reads once more.
- **Main menu:** a plain `Challenges` `UIPushButton` under Collection (`needs_online`, the offline text); it reads nothing.
- **Icons** copied from the pack and credited: `lorc/crossed-swords`, `lorc/sands-of-time`, `delapouite/calendar`,
  `delapouite/laurels-trophy` (crowned-skull, cut-diamond and check-mark were already in).
- **Content:** the catalog's two class templates read "Win through {chapter} with {class}" and "Win with {class}" (no "the":
  the vampire is Vlad, a name; user 2026-12-10). Names are not exported, so `infra/challenges/` is unchanged.
- **Tests:** `tests/game/test_challenges_ui.gd` (names and the prompt, rows, sections, times and the week line, the view out of
  the ruleset, pips, the tab strip including a toggle set in code, focus and modifiers, row states, the screen, unavailable
  and local mode).

**Departures from 2.4 and 3.10** (user, 2026-12-10, unless marked)
1. **No NEW mark** (user, 2026-12-10): no NEW on a row, no count per tab, no "N new" on the main menu. The Inbox's prompts
   already announce each tier (4e); a single "seen" time per account also could not be made exact (the server stamps a
   completion at its transaction's start, so two overlapping writes can commit out of order) and would clear tabs never opened.
2. **The index is in `ChallengeView`, not `ContentIndex`:** `ContentIndex` is hashed into the ruleset, and section 12.11 keeps
   the catalog out of it. `ChallengeView` is in `LIVE_OPS_PATTERNS`; `InboxWords` (hashed) calls it by name, so
   `test_the_view_stays_out_of_the_ruleset` allows `inbox_words.gd` and `ruleset_version.gd`. The cache is rebuilt when a
   table the templates expand from changes size (a rename that keeps the sizes shows after a restart: dev only, accepted).
3. **Generic subtitles** come from the criterion ("Defeated in verified runs", "Win a run through The Void with Ranger");
   no per-entry description field.
4. **The description window** shows the hovered row (the menu frame's preview); a row has no click action.
5. **An id the build does not know** still shows (its id as title) under the server's `group` for it, or in an unnamed
   section at the end of its tab when it has none. A row on a tab the client does not know is not shown.
6. `UITabStrip` listens to `toggled`, so the console's `ui press Kills` (which sets the toggle in code) changes the page; each
   tab names itself in the `ui_text` meta so a count would not hide it.

## 14. Extended by `daily-challenges` (4l, built 2026-12-13)
Spec `daily-challenges` adds a third cycle, `daily` (keyed by the UTC day, `2026-12-13`; drawn from the catalog's daily pool,
`DailyCount` 3, or pinned in `challenge_days`), a `daily` tab (first, and the screen's default), and a sixth criterion, `stat`,
counted from the run stats the verifier reports per action (`StepVerdict.Stats` → `ActionVerified.Stats`). Everything else in
this spec (the consumer, outbox, payment, prompts, proxy) is unchanged; the Inbox flags a daily prompt `daily`.
