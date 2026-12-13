# Spec: daily-challenges (slice 4l): three daily challenges a day, the same for everyone, counted from verified run stats

Status: **built 2026-12-13 on `feat/daily-challenges`** (uncommitted, awaiting the user's review and playtest; build notes in
section 9). Spec revised 2026-12-13 with the user's answers (section 8). The user's rule: **a daily mirrors exactly how a
weekly works**, on what 4j already built (the same service, database, consumer, outbox, topics, proxy and inbox pipeline), and
adds every piece a weekly has: its pool and draw, its pin table and admin path, its flag on the prompt. Extends 4j `challenges` (`specs/challenges.md`, done): a `daily` cycle and a daily
pool beside the weekly ones, drawn by the same hash. Most of what a daily counts (keys, coins, shop buys, items, armor, challenge
rooms) is not in the verified facts today, so the **verifier reports it**: a small set of **run stats**, counted per action
in the step replay and carried on `ActionVerified` (the path 4j built for milestones).

## 0. Decisions

| # | Decision | Chosen | Why |
|---|---|---|---|
| DC1 | Where the new counts come from | **Run stats: gameplay tags with a count (Lyra's `ALyraPlayerState::AddStatTagStack` / `FGameplayTagStackContainer`).** `RunController` gains `stats: Dictionary` (`Stat.*` tag → int) and one `add_stat(tag, n)`, called where `_tally` already counts today (keys found, keys spent, coins earned, items taken, …). The **step runner** reads `stats` before and after each replayed action and reports the deltas per seq in the `StepVerdict` (`Stats`); Runs copies each action's deltas onto its `ActionVerified` | The counts are computed by the **replay**, so a client cannot claim them (as `Kills`, 4j F18). Lyra keeps player stats exactly so: tags with stack counts, bumped by game code. One place in Godot names what is counted; C# only adds numbers for ids (4j J3). Never hashed, never in a snapshot, so no golden or ruleset hash of play changes. **Considered:** (a) the step runner listens to `Message.Run.*` (Lyra's accolade processors listen to messages), but `GameplayMessages` is presentation only ("no rule listens", spec `gameplay-messages`), `silent` drops them on a replayed tail, and their payloads are shaped for toasts; (b) one criterion type per thing (`keys_found`, `coins`…): a C# change for every new daily. |
| DC2 | The criterion | **One new criterion type `stat`**: `Subjects` = stat ids (any of, summed). **The existing criteria work in a daily too** (`run_won`, `floor_reached`, `clears`, `kill`, `milestone`): the cycle only changes the counter's key, so "Win a run today" needs no new code | Adding a daily later is a catalog entry, and a new *kind* of daily is one `add_stat` call plus a tag: no service change (4j J3's rule). The stats are a small fixed set (3.3), so they are also safe as a validator list. |
| DC3 | Kills, bosses and battles too | **Also stats** (`Stat.Enemies.Defeated`, `Stat.Bosses.Defeated`, `Stat.Battles.Won`), not the existing `kill` facts and `Outcome` | One mechanism for the whole pool. `Stat.Enemies.Defeated` is defined as **the battle's `Kills` summed** (every dead enemy, as 4j 12.7), so a daily and a kill ladder never disagree. **Stats from inside a battle** (breaks, One More turns, ultimates, a battle won with no member dying) are counted by a small `BattleStatCounter` that `RunController.fight` connects to the battle's existing signals (`unit_broken`, `one_more_started`, `ability_activated`, `unit_died`) and adds to `stats` when the battle ends: the run layer reading combat signals, as `BattleMessages` does, changing nothing. The battle kernel is untouched. |
| DC4 | The cycle | **`daily`**: the UTC day, key **`2026-12-13`** (ISO date), ends 00:00 UTC. The day is picked by **when the server received the action** (`ActionVerified.ReceivedAt`), as 4j J7 | A redelivery computes the same key; a battle won at 23:59 and verified after midnight counts for the day it was played. |
| DC5 | The daily set | **The catalog's daily pool (entries with `DailyPool`), `Challenges:DailyCount` (3) drawn per day** by sorting the pool on `SHA-256(dayKey + ":" + entryId)`, first N (4j J8's draw). **An admin may pin a day's set, as a week's:** table `challenge_days`, `PUT` / `DELETE /api/v1/admin/challenges/days/{dayKey}` | The same for every player, no stored schedule, no RNG stream; the pin is the weekly's live-ops override and how e2e picks a day's set. No `Always` for dailies (the weekly's is for The Week's Party, which has no daily twin). |
| DC6 | Tiers | **One tier per daily** (`Tiers: [10]` for "collect 10 keys") | The roadmap's list is one target each. The model allows more if wanted later. |
| DC7 | What a daily pays | **Decided (user, 2026-12-13): the existing `standard` rule, 100 gems per daily, for now** (as every weekly and ladder tier) | No new rule; up to 300 gems a day. A separate `daily` rule can come later through the existing reward PUT if the economy needs it. |
| DC8 | The prompt | **Through the Inbox, as a weekly's (4j J11, player-inbox 2.1):** the Inbox sets `inbox_prompts.daily` from the cycle key's shape (`IsDaily`, beside `IsWeekly`), `InboxPromptDto` carries `Daily`, and `InboxWords` titles it "DAILY COMPLETED!" as it titles a weekly from `Weekly` | Exactly the weekly's path. Considered: the client reading the cycle from its own catalog (no Inbox change), but then a weekly and a daily would be told apart in two different ways. |
| DC9 | The screen | **Decided (user, 2026-12-13): its own first tab "Daily"**, open by default: the day's three rows and "Today · resets in 5h 12m". Tabs: Daily · Weekly · Kills · Bosses · Completions | The thing a player checks every day is first. |
| DC10 | Old verifiers during the deploy | **An action verified by a verifier without stats counts nothing for dailies** (its `Stats` is absent, which is also what an action with no stats looks like). Deploy order: worker and Runs, then the catalog with the daily pool | Unlike 4j's missing fields (12.1, parked), a missing `Stats` cannot be told from "nothing happened". The cost is a few minutes of uncounted dailies during a deploy; parking every stat-less action would park most actions forever. |

**Not in this slice:** dailies on offline or unverified play (4j's rule); streaks or a daily login reward; rerolling a daily;
per-player daily sets; a "yesterday" view; stats in Analytics (the facts carry them, a projection is a later slice); a
daily leaderboard.

## 1. Purpose & enterprise mapping

**What it does.** Every day at 00:00 UTC three challenges are drawn for everyone from a pool ("Collect 10 keys", "Buy 3 items
in a shop", "Win 10 battles", …). Progress counts across every verified server run that day; each completed daily pays gems
once (through Economy) and pops up on the main menu (Inbox). The Challenges screen shows the day's three on a Daily tab.

**Backend components used** (all exist; no new service, container, topic or consumer group):
- **Verifier worker / headless Godot:** the step runner reports each action's stat deltas in `StepVerdict.Stats`.
- **Runs (`Rpg.GameServerApi`, `Rpg.Verification/RunFacts`):** copies an action's stats from its step's stored verdict onto
  `ActionVerified.Stats` in the aggregator's transaction (as `Milestones`, 4j 2.1). No migration: the verdict is stored whole.
- **`Rpg.Challenges` + `challenges-postgres`:** the `daily` cycle, the day draw, the `stat` criterion, the daily rows in the
  read; migration `0002_challenge_days.sql` (the pin table) and the day-pin admin endpoints, as the week's.
- **Kafka:** `run.verified` (additive field) and `challenge.facts` (unchanged shape; a daily's cycle key is a date).
- **Economy (`Rpg.EconomyApi`):** unchanged; its grant consumer pays a daily as any completion (cap `EconomyGrants:MaxAmount`).
- **Inbox (`Rpg.Inbox`):** migration `0002_prompt_daily.sql` (`inbox_prompts.daily`), `IsDaily`, `InboxPromptDto.Daily` (DC8).
- **API:** `ChallengesProxy` maps the two day-pin paths beside the week's.
- **Not used:** Redis (as 4j J15); no new service, topic or consumer group.

**Enterprise mapping:** an additive schema change on a shared event stream that three consumers read (G11 backward
compatibility proven by the registry check); live-ops configuration (a daily rotation) as data, deterministic and identical
for every client, with operator overrides; extending a producer's facts so a downstream team needs no new integration.

## 2. Sequence flow

### 2.1 Stats from a verified step (Godot → worker → Runs)
```
worker: step_main.tscn replays the step (StepRunner._replay)
  for each action seq:
    before = RunController.stats.duplicate()
    apply the action (RunWire.apply / the battle)          ← add_stat(...) calls happen inside, deterministic
    hash check (unchanged)
    delta = stats - before (only ids > 0)  → _stats_by_seq[seq]
  StepVerdict.stats = [{seq, stat, count}] by seq, then stat as String   (absent when empty: older verdicts unchanged)
Kafka tx: VerifyStepResult{Verdict} on verify.verdicts      (unchanged)
Runs: VerdictApplier stores run_steps.verdict whole (unchanged)
  RunAggregator moves the prefix → ActionVerified × n, each with (NEW) Stats = that seq's deltas, read from its live
  verified step's verdict (RunFacts.ReadStatsAsync, beside ReadMilestonesAsync)
Runs relay → run.verified
```
Each action belongs to exactly one live verified step, so its stats are reported once. A step that is voided by a rollback is
not live: its actions' stats never reach a fact (as milestones).

### 2.2 Counting (Challenges, `rpg-challenges`, unchanged loop)
```
ActionVerified with Stats:
  dayKey = DayKey(ReceivedAt)
  daySet = pinned challenge_days[dayKey] ?? Draw(dayKey, daily pool, DailyCount)      (as the week's set)
  for each entry: cycle once/weekly (as 4j), or daily and in daySet
    stat: n = Σ Stats[s] for s in Subjects → Increment(entry, Add, n)
    any other criterion: as 4j, with the daily's key
RunVerified: as 4j; a daily run_won / floor_reached / clears entry is keyed by DayKey(EndedAt)
  cycle key of a daily = dayKey; then as 4j 2.2: progress upsert, crossed tiers, completion row, ChallengeCompleted
  (the entry's reward rule at the fact's time; event id challenge:{player}:{id}/t1:{dayKey})
```

### 2.3 Paying and the prompt (unchanged paths)
```
challenge.facts ChallengeCompleted (CycleKey "2026-12-13")
  → Economy rpg-economy-grants: ledger challenge_grant, cycle_key 2026-12-13 (4j 2.3, unchanged)
  → Inbox rpg-inbox-challenges: inbox_prompts.daily = IsDaily(CycleKey) (as weekly = IsWeekly)
  → client: InboxWords: prompt.daily → "DAILY COMPLETED!" (as prompt.weekly → "WEEKLY COMPLETED!")
```

### 2.4 The screen
```
Challenges → GET /api/v1/challenges → (NEW) dayKey, dayEndsAt, daily[] (each a ChallengeProgressDto)
  Daily tab (first, default): three ChallengeRows, the day line "Today · resets in 5h 12m"; re-read once when the day ends
  while open (as the week, 4j 13)
```

### 2.5 Operations (as the week's)
- `PUT /api/v1/admin/challenges/days/{dayKey}` pins a day's set (`economy-admin`); `DELETE` unpins (the draw again).
- The catalog PUT carries the daily pool; a reward-rule PUT retunes what a daily pays (4j's endpoints).

## 3. Data contracts

### 3.1 Additive fields (`src/Rpg.Contracts/`, schema versions unchanged: additive optional, G11)
```csharp
namespace Rpg.Contracts.Runs;
// StepVerdict gains (omitted when null):  IReadOnlyList<StatFact>? Stats = null
/// Spec daily-challenges 3.1: what action Seq added to a run stat, by the replay. Count > 0.
public sealed record StatFact(int Seq, string Stat, int Count);

namespace Rpg.Contracts.Facts;
// ActionVerified gains (omitted when null):  IReadOnlyList<StatCount>? Stats = null
public sealed record StatCount(string Stat, int Count);

namespace Rpg.Contracts.Challenges;
// ChallengeCycles gains Daily = "daily" (All = [Once, Weekly, Daily])
// CriterionTypes gains Stat = "stat"        (Subjects: stat ids, any of, summed)
// ChallengeTabs gains Daily = "daily"
// ChallengeEntry gains: bool DailyPool = false   (DC5; only with Cycle "daily", and every daily entry is in the pool)
// ChallengesResponse gains: string? DayKey = null, DateTimeOffset? DayEndsAt = null, IReadOnlyList<ChallengeProgressDto>? Daily = null
public sealed record ChallengeDayRequest(IReadOnlyList<string> EntryIds);     // as ChallengeWeekRequest

namespace Rpg.Contracts.Inbox;
// InboxPromptDto gains: bool Daily = false   (the fact's cycle key is a day, 2026-12-13: "DAILY COMPLETED!"; as Weekly)
```
The JSON Schemas of `ActionVerified` (run.verified) are regenerated; the registry check proves them BACKWARD compatible.
`ChallengeCompleted` is unchanged. Error code: **1601** for an invalid daily entry (unknown stat format, a daily
without `DailyPool`, `DailyPool` on another cycle, `Always` on a daily, a `stat` criterion with a filter it does not take,
`WeeklyParty` on a daily, a bad day key or a pinned id that is not in the daily pool). A daily may have more than one tier (the model allows it); the demo's have one (DC6).

### 3.2 Godot (system code, `game/`)
- `RunController.stats: Dictionary` (`StringName` tag → int), reset at run start and on `load_snapshot` (a step counts only
  its own actions), **never hashed, never in a snapshot, never in the log**; `add_stat(tag, n)` ignores n ≤ 0.
- `RunStats` (`game/run_stats.gd`): the stat tags as constants and `ALL`, the one list the catalog check reads.
- `StepRunner`: deltas per seq as in 2.1, sorted by seq then **`String(stat)`** (never a `StringName` sort, the B24 rule).
- `BattleStatCounter` (`game/battle_stat_counter.gd`, RefCounted): made by `fight()` for each battle, connected to the battle's
  signals, read once at its end (party side only: units the battle marks as party); runs the same in the client and the verifier.
- `run_summary()` is unchanged (it keeps `_tally`); the stat calls sit beside the tally lines they mirror.

### 3.3 The stats and the pool
**Stat tags** (new `Stat.*` tags in `godot_gas/tag_registry.tres` through `sync_tags --add-missing`: the user's folder,
each edit prompts). Where each is added (meanings decided by the user, 2026-12-13):

| Stat | Added when | Where in `RunController` today |
|---|---|---|
| `Stat.Keys.Found` | keys gained; a golden key counts 1 | beside `_tally["keysFound"]` |
| `Stat.Keys.Used` | a key spent on a locked room or chest, **a golden key opening a door included** | beside `_tally["keysSpent"]` and the golden-key unlock in `enter_room` |
| `Stat.Coins.Gained` | `add_coins` with a gain (battle, chest, event, sale) | `add_coins` |
| `Stat.Shop.Bought` | any shop purchase, **keys and gear included** | the `buy` pickup |
| `Stat.Items.Obtained` | an item taken, bought or given, **food included; not keys, not gear** | `_send_taken` (before its `silent` check), by the pickup's kind: not `FloorGenerator.KEYS_KIND` or `EQUIPMENT_KIND`, the rule `run_summary`'s `itemsTaken` already uses |
| `Stat.Gear.Obtained` | a gear piece (`EQUIPMENT_KIND`) taken, bought or given | the same place |
| `Stat.Rooms.ChallengeCleared` | a challenge room's last wave won | beside `_tally["challengesCleared"]` |
| `Stat.Battles.Won` | a battle won | the battle's end |
| `Stat.Enemies.Defeated` | a battle's `Kills` summed (DC3) | beside `_tally["enemiesDefeated"]` |
| `Stat.Bosses.Defeated` | **one per boss fight won** (an encounter with a boss; the Mother Heart's two hearts are one) | the battle's end |
| `Stat.Chests.Opened` | a chest opened | beside `_tally["chestsOpened"]` |
| `Stat.Events.Entered` | an event room entered | beside `_tally["eventsEntered"]` (`_tally_event`) |
| `Stat.Floors.Descended` | the stairs taken (a `next_floor` action) | `next_floor()` |
| `Stat.Coins.Spent` | coins paid (shop, event, chest) | beside `_tally["coinsSpent"]` |
| `Stat.Rooms.ArmoryVisited` | an armory entered | beside `_tally["armoriesVisited"]` |
| `Stat.Levels.Gained` | levels gained by the party, all members summed | beside `Message.Run.LevelsGained` |
| `Stat.Skills.Learned` | a level skill learned | beside `Message.Run.SkillLearned` |
| `Stat.Battle.Breaks` | an enemy's weakness broken by the party | `BattleStatCounter` (`unit_broken`) |
| `Stat.Battle.OneMores` | a party member's One More turn | `BattleStatCounter` (`one_more_started`) |
| `Stat.Battle.Ultimates` | a party member's ultimate (`Ability.Type.Ultimate`, interrupts included) | `BattleStatCounter` (`ability_activated`) |
| `Stat.Battles.Flawless` | a battle won with no party member dying in it (`unit_died`; a member dead before it began does not count) | `BattleStatCounter` at the battle's end |

**Items only, food included, is easy:** food is an ordinary item pickup (eaten at `take()`, spec food-items D7), so it goes
through the same `_send_taken` as every item; keys and gear are told apart by the pickup's kind, which the run summary already
does. One `add_stat` per kind, in one function.

**The daily pool** (content: entries added to `content/demo/challenges/catalog/catalog.tres`, an existing file: shown
`old → new` before the edit; all on `standard` (DC7), tab `daily`, one tier):

| Id | Title | Stat | Target |
|---|---|---|---|
| `daily.keys_found` | Collect 10 keys | `Stat.Keys.Found` | 10 |
| `daily.coins` | Collect 50 coins | `Stat.Coins.Gained` | 50 |
| `daily.shop` | Buy 3 items in a shop | `Stat.Shop.Bought` | 3 |
| `daily.bosses` | Defeat 3 bosses | `Stat.Bosses.Defeated` | 3 |
| `daily.enemies` | Defeat 20 enemies | `Stat.Enemies.Defeated` | 20 |
| `daily.battles` | Win 10 battles | `Stat.Battles.Won` | 10 |
| `daily.challenge_room` | Complete a challenge room | `Stat.Rooms.ChallengeCleared` | 1 |
| `daily.keys_used` | Use 3 keys | `Stat.Keys.Used` | 3 |
| `daily.items` | Obtain 5 items | `Stat.Items.Obtained` | 5 |
| `daily.gear` | Obtain 5 armor pieces | `Stat.Gear.Obtained` | 5 |
| `daily.chests` | Open 3 chests | `Stat.Chests.Opened` | 3 |
| `daily.events` | Enter 3 event rooms | `Stat.Events.Entered` | 3 |
| `daily.stairs` | Take the stairs 5 times | `Stat.Floors.Descended` | 5 |
| `daily.coins_spent` | Spend 100 coins | `Stat.Coins.Spent` | 100 |
| `daily.armory` | Visit an armory | `Stat.Rooms.ArmoryVisited` | 1 |
| `daily.levels` | Gain 10 levels | `Stat.Levels.Gained` | 10 |
| `daily.skills` | Learn 2 skills | `Stat.Skills.Learned` | 2 |
| `daily.breaks` | Break 10 weaknesses | `Stat.Battle.Breaks` | 10 |
| `daily.one_more` | Trigger 5 One More turns | `Stat.Battle.OneMores` | 5 |
| `daily.ultimates` | Use 5 ultimates | `Stat.Battle.Ultimates` | 5 |
| `daily.flawless` | Win a battle without losing a member | `Stat.Battles.Flawless` | 1 |

**And on the existing criteria, no stat needed** (DC2; counted from `RunVerified`, the day of its `EndedAt`):

| Id | Title | Criterion | Target |
|---|---|---|---|
| `daily.win` | Win a run today | `clears` | 1 |
| `daily.floor5` | Reach floor 5 | `floor_reached` (max) | 5 |
| `daily.party2` | Win with a party of only 2 | `run_won`, `PartySize: 2` | 1 |
| `daily.party3` | Win with a party of only 3 | `run_won`, `PartySize: 3` | 1 |

Approved by the user, 2026-12-13: **22 pool entries**. **No chapter dailies** (user, 2026-12-13): the weekly pool is already
every class × chapter win (136 entries) and the completions hold each chapter's first win, so a daily chapter win would only
repeat them; the dailies stay run-to-run tasks.

The targets are the roadmap's; the user tunes them in the catalog (no server change: export and `catalog put`). The catalog
stays out of the ruleset (4j 12.11); `run_stats.gd` and the stat calls are in it (the verifier runs them).

### 3.4 Challenges database (`0002_challenge_days.sql`)
- `challenge_days (day_key PK, entry_ids text[], pinned_by, pinned_at)`: only pinned days, as `challenge_weeks`.
- `challenge_progress` and `challenge_completions` unchanged (a daily's cycle key is a date). Economy's ledger stores it as text.

### 3.5 Inbox database (`0002_prompt_daily.sql`)
- `inbox_prompts.daily boolean NOT NULL DEFAULT false`, beside `weekly`; `IsDaily(cycleKey)` = `^\d{4}-\d{2}-\d{2}$`
  (`IsWeekly` is `^\d{4}-W\d{2}(\.|$)`, so the two never both hold). The read returns it in `InboxPromptDto.Daily`.

### 3.6 Kafka
No new topic or group. `run.verified` carries `ActionVerified.Stats` (additive). Economy's payout handler and Analytics read
`ActionVerified` and ignore the field.

### 3.7 HTTP
| Endpoint | Auth | Answer |
|---|---|---|
| `GET /api/v1/challenges` | player | 200, now with `dayKey`, `dayEndsAt`, `daily` (empty when the catalog has no daily pool) |
| `PUT` / `DELETE /api/v1/admin/challenges/days/{dayKey}` | `economy-admin` | 200 / 204; 400 1601 (as the week's) |
| `GET /api/v1/inbox` (the Inbox's read, unchanged path) | player | each prompt now with `daily` |

`ChallengesProxy` maps the two day paths beside the week's (no rate limit, as the other admin paths).

### 3.8 Redis
None.

### 3.9 Configuration
`Challenges:DailyCount` (3). `Challenges:CycleClockOffset` (Development) moves the day too. e2e's fixture catalog
(`client-godot/tests/fixtures/challenges/catalog.json`) gains a small daily pool with low targets; the e2e scenario pins the day.

### 3.10 Godot UI and tools
- `ChallengeView`: the Daily tab's rows, the day line ("Today · resets in 5h 12m"), `name_of` for daily ids.
- `InboxWords` / `inbox_prompts.gd`: `DAILY_HEADLINE` and `daily_headline_text` beside the weekly's (DC8).
- `challenges_screen`: the Daily tab first and default (DC9), on `UITabStrip`; icon `lorc/sunrise` from our pack, copied and credited.
- `ChallengeCatalog.problems`: a `stat` criterion's subjects must be in `RunStats.ALL`; a daily entry has
  `DailyPool`, rule `daily`.
- Console (tool parity): `challenges daily`; `stats` (the current run's stats); `server challenges day pin <dayKey> <ids…>`
  and `day unpin <dayKey>`, beside `week pin`; `ServerBridge.PinChallengeDay` / `UnpinChallengeDay` inside `#if DEBUG`.

## 4. Failure modes

| # | Situation | Behaviour | Test |
|---|---|---|---|
| D1 | A client claims stats (a tampered log, a forged verdict field) | stats come only from the replay; the client never uploads them; a log that does not replay is 2002 as today (**acceptance 5**) | `test_step_runner::test_stats_come_from_the_replay` |
| D2 | The same `ActionVerified` delivered twice (**acceptance 1**) | 4j's processed-event row; counted once | `Daily_DuplicateFact_CountsOnce` |
| D3 | Challenges killed after its commit, before the offset commit (**acceptance 2**) | redelivered, dropped; one completion, one fact | covered by 4j F2; `Daily_KilledAfterCommit_CompletesOnce` |
| D4 | An action received 23:59:59 UTC, verified after midnight | counts for the day received (DC4), even if that day is no longer shown; completes and pays late, the prompt still comes | `DayBoundary_UsesReceiptTime` |
| D5 | A run spans midnight | each action counts for its own day; the two days' progress are separate | `RunAcrossMidnight_SplitsByDay` |
| D6 | A step voided by a rollback, re-verified later | only the live step's stats reach a fact; no double count | `RolledBackStep_StatsCountOnce` (Runs) |
| D7 | A verifier without stats (deploy window) | `Stats` absent: nothing counted for dailies, everything else as before (DC10) | `NoStats_CountsNothing` |
| D8 | The same stat in two daily entries drawn the same day | both count it | `OneStat_TwoDailies_BothCount` |
| D9 | A daily not in today's set | counts nothing; the set is fixed by the day key (the draw or the pin) | `Daily_OnlyTheDaysSetCounts`, `DailyDraw_Vectors` |
| D10 | A day pinned after facts of that day were counted | later facts count against the pin; counted progress stays (as a week pin) | `DayPin_AppliesFromNow` |
| D11 | Kafka down (**acceptance 3**) | as 4j F8: facts wait in the outboxes, counted and paid once after | e2e `daily_challenges` with `e2e kafka-stop` / `-start` (or covered by 4j's `challenges_kafka_down`; decided at implement) |
| D12 | A step replayed twice by the worker (redelivery) | the verdict is the same (deterministic); Runs applies one | existing; `test_step_runner::test_stats_are_deterministic` (same step twice, windowed order vs headless) |
| D13 | An invalid daily entry or day pin | 400 1601, nothing written | `InvalidDaily_Is400_1601` |
| D14 | Redis flushed (acceptance 4) | N/A: no Redis in Challenges | none |

Acceptance 1, 2, 3 and 5 as above; 6 and 7 untouched.

## 5. Observability
No new metric. Existing ones gain values (never a stat, challenge or day id as a label):
- `rpg_challenge_increments_total{criterion="stat"}`.
- `rpg_challenge_completions_total{tab="daily", cycle="daily", paid}`.
- The Inbox's prompt counters count daily prompts as challenge prompts.
- The Grafana Challenges row (open from 4j, slice 6 left it out) is **not** added here; noted in the roadmap.

## 6. Test plan
- **Contracts:** goldens for `StatFact`, `StatCount`, `ChallengeDayRequest`, the new fields (an old golden without them is
  byte-identical); regenerated `ActionVerified` and `StepVerdict` schemas; day-draw vectors (`challenge-day-vectors.json`:
  day key + pool → ids) in `Rpg.Challenges.Tests` beside the week's.
- **Challenges:** `CriterionMatcher` for `stat` (subjects summed, absent stats, zero counts); `DayKey` and its end; D2-D5,
  D7-D10, D13; the day pin endpoints; a daily `run_won` keyed by `EndedAt`'s day; validator cases for daily entries; the read with a daily section.
- **Runs (Testcontainers):** `ActionVerified` carries each seq's stats from the stored verdict; D6.
- **Inbox:** `IsDaily` vectors (a day, a week, a reset week, `once`); a daily completion makes a prompt with `daily` true and
  `weekly` false; the read returns it. **API:** the proxy forwards the two day paths, as `ChallengesProxy`'s week tests.
- **Godot:** `test_run_stats` (each stat added where the table says, on a fixture run; reset on load); `test_step_runner`
  (D1, D12, verdict without stats unchanged); `test_battle_stat_counter` (breaks, One More, ults, flawless on fixture
  battles; enemy-side events not counted); `test_challenge_catalog` (daily entries, unknown stat); `test_challenges_ui`
  (Daily tab first, day line, "DAILY COMPLETED!").
- **e2e:** `daily_challenges` (`#! challenges`, `#! inbox`): pin today's set to three fixture dailies with low targets, a bot
  run in server mode completes them, the prompts and the gems arrive.
- Both suites green; goldens unchanged (stats are never hashed); the balance gate is not affected.

## 7. Delivery
One PR, `feat/daily-challenges`: (1) contracts and the Godot stats with the step runner; (2) Runs' `ActionVerified.Stats`;
(3) Challenges (cycle, draw, criterion, read, day pin and its migration); (4) the Inbox's `daily` flag and migration, the
proxy's day paths; (5) catalog pool, UI tab, prompt wording, console, e2e. With it: the system map, the roadmap row, the `CLAUDE.md` rows if any become stale, a note in spec
`challenges` (the new cycle and criterion).


## 8. Questions
**Answered (user, 2026-12-13):** every proposed extra daily joins the pool (3.3); Daily is its own first tab (DC9); a golden key opening a door is a key used, a key bought is
a shop buy, "obtain items" counts items only, food included, never gear or keys, one boss fight is one boss (3.3); the
roadmap's targets stay for now; dailies pay `standard` (100) for now (DC7); no chapter dailies (3.3); **a daily mirrors a weekly exactly, adding what that needs** (DC5, DC8, 3.4, 3.5).

**Open:** none.


## 9. Build notes (2026-12-13)
What was built differs from the sections above only here; each was raised with the user.
- **The pool is 25 entries**, not 22: the 21 stat entries of 3.3 and the four on existing criteria (`daily.win` clears 1,
  `daily.floor5` floor_reached 5, `daily.party2` / `daily.party3` run_won with that party size). The user approved all 25.
  In `content/demo/challenges/catalog/catalog.tres` (group "Today", icon key `daily`, one tier, `standard`); exported to
  `infra/challenges/challenge_catalog.json` (241 entries).
- **Validator (both sides):** a daily entry is `DailyPool`, cycle `daily` **and** tab `daily`, and only a daily entry is any
  of them (DC9 made a rule); a `stat` criterion takes only `subjects`, each `^Stat(\.[A-Za-z0-9_]+)+$` on the server and in
  `RunStats.ALL` in Godot.
- **`InboxPromptDto.Daily` is left out when false** (`WhenWritingDefault`), so every older prompt golden stays byte-identical.
- **Where Godot counts** (3.3's table, with three differences): `Stat.Gear.Obtained` is counted in `_receive_equipment`
  (every gear piece the party receives, however it came), not in `_send_taken`; `Stat.Events.Entered` counts an event room
  entered (`_enter_cell`), so the console's `dev_open_event` does not count; `Stat.Battles.Flawless` counts only deaths: the battle's `unit_died` for a party member alive when the battle began (a member revived later still spoiled it). Not `unit_downed`, which here means an enemy hit a party weakness (content-pass H7), not a fall (user, 2026-12-13; the entry is now "Win a battle without losing a member").
- **Tests:** `test_battle_stat_counter` became part of `test_run_stats`, which checks **each of the 21 stats where 3.3 counts it**,
  as the exact stats an action adds: coins gained and spent (clamped to the purse), keys found (a golden key is one), a key
  used on a door (a golden key too), shop buys (a key bought is a shop buy and keys found, never an item; a free pickup is no
  buy), items obtained (bought or given), the armory visited and its gear (never an item), chests opened (a strongbox spends a
  key), an event room entered, the stairs, levels gained and the skills they reach, a challenge room cleared after its last
  wave (and its three battles won), and in a battle breaks, One More turns and ultimates for the party only (enemy moves and an
  enemy breaking the party never count), flawless (a death in the battle spoils it, one before it does not). On a played run:
  every stat known and positive, nothing in the snapshot or the log, reset on a new run and on a loaded snapshot; and **the
  verifier's stats over all steps equal the client's exactly**, each on one of its step's own seqs, sorted, the same on every
  replay, absent on a step that added none. Not covered: a food item (the fixtures have none; food is an `ItemDefinition` like
  any item).
- **Console:** `server challenges day pin|unpin` also takes `today` (the UTC day the server keys); `wait challenge` reads
  `daily`; `stats` prints the current run's stats.
- **e2e:** `daily_challenges` runs on its own catalog (`daily_challenges.challenges-catalog.json`: four dailies, three pinned),
  so the shared fixture catalog and the `challenges` scenario's counts stay as they were. Passed with `challenges`
  (2026-12-13): three DAILY COMPLETED! prompts, 300 gems, the unpinned daily never counted.
- **Ruleset version:** `run_controller.gd`, `run_stats.gd`, `battle_stat_counter.gd` and the step runner are hashed rule
  code, so the ruleset version changes with this slice (no golden replay changed: stats are never hashed).
- The challenge row's icon map gains `daily` (the sunrise, tinted as the header's day icon).

