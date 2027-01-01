# Spec: data-retention: what each service keeps, for how long, and the job that enforces it

Slice 7b (roadmap "Next up" 1; added 2026-11-08, user). Status: **reviewed** (2026-12-14; every decision in section 0 taken by the user); **PR 1 built** 2026-12-14 on `feat/data-retention-host` (section 9; its deviations accepted by the user the same day); **PR 2 built** 2026-12-14 on `feat/data-retention-runs` (section 10). **Done** 2026-12-15: #175, #176, #178, #179 merged (section 7); synced the same day.
Builds on `run-verify` (4a: steps, checkpoints, voided archives), `settlement-outbox` / `kafka-jobs` (the outboxes),
`game-analytics` (4b: the fact topics, kept forever), `economy-split` (4h: the shared `Rpg.Hosting` outbox and
`FactConsumerHost`), `player-inbox` (4e: the one sweep that exists today), `challenges` / `daily-challenges` (4j, 4l).
The Godot client changes only for mail expiry (DR15): a claim answered 1705 refreshes the mailbox (the gift is gone) instead of an error. Slice 8 `load-and-chaos` measures what this slice leaves.

## 0. Decisions for review

| # | Decision | Recommendation | Why |
|---|---|---|---|
| DR1 | What "the record" of a run is | **A run's inputs are its record and are kept for ever:** `runs`, `run_floors` (floor seeds), `run_actions` rows (action, state hash, times), `battle_sessions` (seed, conditions, action log, verdict), `run_rollbacks`. **Checkpoints are derived data:** `run_actions.snapshot` and `verified_snapshot` are what a replay of those inputs produces (the genesis state is rebuilt by the server, run-verify 2.0), so they may go once nothing will verify the run again | The roadmap rule (user, 2026-11-29): *no history is purged before 4b's aggregates or an archive cover it.* Nothing here is purged that cannot be rebuilt by replaying the kept inputs on the build the run was played on. **No old build is kept running to do it** (user, 2026-12-14, Q2): a final run is never verified again, and replaying one is a manual, offline step with that build checked out. Measured on the old dev database `rpg_db` (39 runs): snapshots are 8.5 MB of 11.4 MB of payload (75%), step verdicts 1.4 MB (12%), battles 1.1 MB (10%), actions 0.4 MB (4%) |
| DR2 | When a run is compacted | **Decided (user, 2026-12-14): 7 days after it is final** (`runs.final_fact IS NOT NULL` and `COALESCE(final_at, ended_at, started_at) < now() - Retention:RunCompactAfter`; `final_at` is when the final fact was claimed, section 10 deviation 7), with no `Pending` step, no undecided dead-lettered step and no `parked_verdicts` row. Compaction, in one transaction per batch of runs under each run's row lock: `snapshot` and `verified_snapshot` set to NULL; `run_steps` of the run deleted except `Rejected` ones (evidence of a 2002, a few rows); `runs.compacted_at` set | A final run is never verified again: `final_fact` is written once (game-analytics G22), the operator reject only takes runs without one (economy-split E19), the verifier only asks for `Pending` steps. Nothing reads a final run's snapshots: not the verifier, not resume, not the dashboards (they read Analytics, which keeps what happened, never the snapshots). The 7 days are only for looking at a fresh incident with the full run in place; after that a replay of the kept inputs rebuilds any state. The job does it rather than the verdict transaction, which stays as light as it is. `run_steps` is read only by the aggregator, the sweeper, the redrive and the Development-only `GET /runs/{id}/steps` |
| DR3 | Voided archives | **`run_actions_voided` and `battle_sessions_voided` rows deleted 30 days after `voided_at`, with no archive** (decided, user, 2026-12-14: a delete, not cold storage) (`Retention:VoidedKeep`), only for final runs. `run_rollbacks` stays for ever | The voided tail is evidence for a rollback: what was claimed against what replayed. After 30 days the trail is `run_rollbacks` (here), the `RunRolledBack` fact and the voided actions' `RunActionAccepted` facts on the fact topics (kept until the data lake of 7c holds them, DR10) (`run.facts`, `run.actions`), and Analytics' `rollbacks` table. Roadmap text: "kept N days, then moved to cold storage or dropped"; dropped, because the kept trail (the rejected step's 2002 verdict with its mismatch reason, `run_rollbacks`, the facts, Analytics) answers who, when, why and how often, and an archive would need storage the stack does not have |
| DR4 | Outboxes (Runs `outbox`, `economy_outbox`, `challenge_outbox`) | **Decided (user, 2026-12-14): delete on confirm.** The relay deletes a row when the broker acknowledges it, instead of setting `published_at`. It's the same fenced write as today's mark: `DELETE ... WHERE id = $1 AND lease_token = $2 AND published_at IS NULL` (one statement for a batch's ids). Dead-lettered rows are not touched: they're an open alert and the redrive's input. Outboxes get no retention rule. The rows already published are deleted once by migration. The `published_at` column stays, always NULL on a live row, so every existing `published_at IS NULL` guard still holds | Every production reader of an outbox reads only unsent rows: the relay's lease and per-key order, the stats and its index (0022), the stale-step sweeper and the redrive. Once published, a row is read by nothing. One write per row instead of two (mark, then a later delete) means fewer dead tuples on the busiest table, and no second process touches it. **Rejected alternative: mark, then a cleanup job deletes marked rows soon after.** It keeps a short window to inspect or re-send, but it costs two writes per row and a job, and the topic and the traces already answer "did it go out". **Accepted cost:** the window to re-send a message the broker acknowledged and then lost. Jobs lose nothing (`run_steps` is the record; the sweeper re-sends a job that is gone from Kafka). For facts the topic becomes the only copy: durable with `acks=all` and replication 3, and accepted for the single-replica local Redpanda |
| DR5 | Processed-event tables | **Decided (user, 2026-12-14): a consumer's processed-event rows are deleted 7 days after `processed_at`, once the consumer is safe without them.** Safe means either (a) every effect of the handler is idempotent by its own key (the Inbox today, I12), or (b) **a per-partition applied-offset watermark**, written in the handler's transaction, drops any redelivered message at or below it (DR6). Every consumer gets a test that re-delivers a fact after its row is gone | Today the rows are the only guard for Challenges' counters, which only add (challenges F6), so a redelivery after a purge would count twice. The danger is real with forever topics: an idle group's committed offsets expire (Redpanda keeps them 7 days by default) and `AutoOffsetReset = Earliest` re-reads every fact since the topic began |
| DR6 | The watermark | **Decided (user, 2026-12-14).** **`FactConsumerHost<T>` stores the highest applied offset per topic and partition in the consumer's own database (`<prefix>_consumer_offsets`), in the same transaction as the batch.** A message at or below the watermark is skipped (counted `result="duplicate"`). Parked events, redriven out of order, keep their own guard: the parked row is deleted in the redrive's transaction | The classic "offsets stored with the data" pattern: exactly-once for Kafka → Postgres without remembering every event id. Kafka's committed offset stays the fast path; the watermark is what makes a reset to the topic start harmless. One change in the shared host covers Economy, Challenges, Inbox and Analytics |
| DR7 | Challenges' closed cycles | **Decided (user, 2026-12-14): a hard close, no grace.** When a daily or weekly cycle closes, its `challenge_progress` rows are deleted, and **a fact for a closed cycle is dropped** (acknowledged, counted `result="late"`, no counter, no tier). The `once` cycle never closes. `challenge_completions` are kept for ever | Nothing reads a closed cycle's counter (the tier it reached is in `challenge_completions`), and once a cycle is closed nothing can change it again. **Why the receipts fit:** every fact of a cycle is handled after the cycle opened, and its receipt lives 7 days (DR5), so it outlives a weekly counter (at most 7 days) and any daily one: a duplicate always meets its receipt while its counter is live. **Accepted cost:** a day's or week's progress is keyed by upload time (spec daily-challenges: `DayKey(ReceivedAt)`), but Challenges sees a fact only after verification; an action uploaded just before the close and verified after it does not count for that cycle, and a verifier backlog at midnight or the weekly reset loses that window's progress for the players in it. Paid rewards are never affected |
| DR8 | Economy's other tables | **Decided (user, 2026-12-14, to match industry practice): `account_requests` deleted 24 hours after creation; `run_locks` deleted 24 hours after `ended_at`** (that table and its rule are gone since 7e2, `remove-run-lock`). Never purged: `wallet_ledger`, `card_ledger`, `pack_ledger`, `completion_marks`, `pack_openings`, `pack_pity`, `gifts`, holdings, wallets | Request keys protect a client retry (seconds to minutes); 24 hours is the common API idempotency window (Stripe's). An ended lock is read by nothing (the orphan check and the dust lock read open ones). The ledgers and marks are the account's record (roadmap 7b) |
| DR9 | Analytics | **Decided (user, 2026-12-14): Analytics data never expires.** No retention rule on its projections, views or leaderboards; if the database ever grows too large, an operator archives it by hand (a dump of old data, outside the system). Its projections are the history the rule above relies on, and its aggregates are materialized views recomputed from them (`REFRESH CONCURRENTLY`), so deleting a projection row would change past figures. Only `processed_events` follows DR5 | Turning the aggregates into append-only daily rollups so old projection rows could go is its own slice if slice 8 measures a need (open question Q3) |
| DR10 | Fact topics | **Since `tiered-storage` (7d, 2026-12-21) no fact expires: 30 days on the broker's disk, every fact in S3; the lake is removed.** Before: **Done by 7c `data-lake` (2026-12-18): 30 days (user, 2026-12-19), set per stack by `tools/lake.sh expire` once the lake is complete and a rebuild from it is proven.** Decided (user, 2026-12-14): the topics will expire, once a data lake holds every fact. The archive is object storage (MinIO locally, S3 in the cloud): a sink copies every fact into files by topic and day, and rebuilds and new consumers read from there. **Built in the next slice, 7c `data-lake`, not here.** Until it is live, `run.actions`, `run.facts`, `run.verified`, `economy.facts` and `challenge.facts` stay `retention.ms=-1`; 7c sets their retention once its sink has caught up and a replay from the lake is proven. This slice adds their size to the dashboards (5). `verify.steps` and its retry topics keep their 7 days (kafka-jobs) | The industry's usual shape: Kafka as the pipe, a data lake as the archive. The rule of this slice holds throughout: no fact leaves Kafka before the lake has it, so G7's rebuild by replay and DR1 and DR3's trail keep a full copy (the lake instead of the topic) |
| DR11 | The job | **Decided (user, 2026-12-14).** **One shared `RetentionHost` in `Rpg.Hosting`** (a `BackgroundService`) running each service's list of rules. Per rule: a lease (`pg_try_advisory_xact_lock` on the rule's name, as the stale-step sweeper), batches of `Retention:BatchSize` (500) rows or runs, a pause between batches, a time budget per pass, metrics. Runs, Economy, Challenges and Inbox host it; **the Inbox's own sweep moves onto it** (same retention values) | One mechanism, one set of metrics and alerts for four services. Small batches keep locks and WAL bursts short beside live traffic; the lease keeps two replicas from doing the same work |
| DR12 | Partitioning | **Decided (user, 2026-12-14): not in this slice.** Deletes and updates in small batches, autovacuum reclaims the space; slice 8 measures bloat and vacuum lag. If it hurts, monthly partitions of `run_actions` / `battle_sessions` by run start are the next step | Converting the run tables to partitioned tables is a large migration on the busiest tables for a gain nobody has measured yet |
| DR13 | Dry run | **Decided (user, 2026-12-14): delete automatically from the first deploy.** `Retention:DryRun` defaults to `false` everywhere; it stays as a pause switch: set to `true`, each rule only counts what it would touch (metrics and one log line per pass) and changes nothing | No approval step to run. The safety comes from the rules themselves: the guard test that no rule names a record table (F11), the per-rule tests, and the metrics that show every pass |
| DR15 | Mail expiry | **Decided (user, 2026-12-14): every mail message expires 30 days after it was sent, read or unread, claimed or not.** The Inbox deletes expired mail (`Inbox:MailExpiry`, 30 days, from the mail's `created_at`, the time the gift or message was sent). **An unclaimed gift expires with its mail:** Economy refuses a claim of a gift older than 30 days (`Economy:GiftExpiry`, the same value, from `gifts.created_at`) with **409 `GiftExpired` (1705)** and nothing is paid. Economy keeps the gift row (the record of what was sent; it is never paid). `GET /inbox/mail` gives each message its `ExpiresAt`. **Expiry is also recorded (user, 2026-12-14, review):** an Economy retention rule, `gift_expiry`, sets `gifts.expired_at` on each unclaimed gift past `GiftExpiry` and, in the same transaction, writes a **`GiftExpired`** fact to `economy.facts` through Economy's outbox. Analytics counts it, so its gifts area reports expired gifts and gems instead of leaving them "unclaimed" for ever | One rule for the player: mail lasts 30 days. **Economy decides a gift's expiry, the Inbox only follows it:** both count from the same sending time, and a claim at 29 days 23 hours is decided by Economy alone, so the mailbox showing a gift a moment longer can never pay an expired one. The claim check is the gift's age, not `expired_at`: the rule only records the expiry (it may run up to one interval late), it never decides it. Without the fact, Analytics' `GiftStat` ("gifts don't expire, so unclaimed = sent - claimed") would count every expired gift as unclaimed for ever. The cap of 100 (I12) stays for a busy month. Prompts (main-menu notices) are not mail and keep today's rule |
| DR14 | Delivery | **Decided (user, 2026-12-14): two pull requests.** PR 1: the `RetentionHost`, the watermark (DR6), outboxes, processed events, Economy, Challenges, the Inbox move and mail expiry (DR15, with its contract changes). PR 2: run compaction and voided archives in Runs | PR 2 is the one that touches the run record; it reviews alone |

## 1. Purpose & enterprise mapping

Nothing is ever deleted today except the Inbox's acknowledged prompts. Every outbox keeps every row it has published, every
consumer remembers every event id it handled, and Runs keeps every checkpoint of every run: about 30 snapshots of 10 KB
per run (target-architecture: snapshots average 9.9 KB), most of a run's size. Slice 8 is about to put load on the
system, and it should measure a system that can run for months.

This slice decides, table by table, what is a record (kept for ever), what is derived or operational (kept for a
window), and adds the job that enforces it, safely beside live traffic.

**Components used:** the Postgres databases of Runs, Economy, Challenges and the Inbox; Kafka only as the existing fact
log that makes the run purges safe (no new topic); `Rpg.Hosting` for the shared job; Prometheus and Grafana. Not used:
Redis (its entries all have TTLs already), the verifier, Analytics' tables (DR9), the Godot client.

**Enterprise mapping:** data lifecycle policy per store; "hot record, derived cache" separation; purges that prove they
never race the readers that still need the rows; offsets stored with the data for exactly-once consumption; metrics
on every pass of an irreversible job, and a switch to pause it.

### 1.1 Table inventory

| Service / table | Kind | Rule |
|---|---|---|
| Runs `runs`, `run_floors`, `run_actions` (action, hash, times), `battle_sessions`, `run_rollbacks`, `players` | record | kept |
| Runs `run_actions.snapshot`, `verified_snapshot` | derived | NULL at compaction (DR2) |
| Runs `run_steps` | operational | deleted at compaction, `Rejected` kept (DR2) |
| Runs `run_actions_voided`, `battle_sessions_voided` | evidence | 30 days after voiding (DR3) |
| Runs `outbox` | operational | deleted by the relay on confirm (DR4) |
| Runs `parked_verdicts` | open alert | kept until redriven (as today) |
| Runs `fact_cutover`, `fact_backfill`, `final_fact_backfill` | one-time | dropped with the backfills (0027, section 10 deviation 12) |
| Economy ledgers, marks, holdings, wallets, `pack_openings`, `pack_pity`, `gifts` | record | kept |
| Economy `account_requests` (`run_locks` until 7e2) | operational | 24 hours (DR8) |
| Economy `economy_outbox` | operational | deleted by the relay on confirm (DR4) |
| Economy `economy_processed_events` | dedupe | 7 days, after DR6 (DR5) |
| Economy `*_parked_events` | open alert | kept until redriven |
| Challenges `challenge_completions`, catalogs, rules, weeks, days | record | kept |
| Challenges `challenge_progress` (closed daily / weekly cycles) | derived | deleted when the cycle closes; later facts dropped (DR7) |
| Challenges `challenge_outbox` / `challenge_processed_events` | operational / dedupe | DR4 / DR5 |
| Inbox `inbox_prompts` (acked), `inbox_processed_events` | operational | as today (30 / 7 days), moved onto the host |
| Inbox `inbox_mail` | player mail | 30 days after sending, read or not, claimed or not (DR15); the cap of 100 stays |
| Analytics projections, views | analytics history | never expires (DR9) |
| Kafka fact topics | archive | for ever: 30 days on the broker's disk, all of it in S3 (DR10, spec `tiered-storage`) |

## 2. Sequence flow

There is no client flow: the game never sees a purge. A compacted run is final, so the client never resumes it or polls
its battles again; `GET /runs/{id}/battles/{seq}` still answers, from `battle_sessions` (the verdict lives there).

### 2.1 A retention pass (every service)

1. `RetentionHost` wakes every `Retention:Interval` (10 minutes) and runs the service's rules in order.
2. Per rule, in a transaction: `pg_try_advisory_xact_lock(hashtextextended('retention:<rule>', 0))`; if another replica
   holds it, the rule is skipped this pass (`result="leased"`).
3. The rule selects up to `BatchSize` eligible keys with `FOR UPDATE SKIP LOCKED` (rows a live transaction holds are left
   for the next pass), applies its change (or, under `DryRun`, only counts), commits, and records the count.
4. It repeats until a batch comes back short or `Retention:PassBudget` (60 s) is spent, sleeping `BatchPause` (200 ms)
   between batches. Then it sets the rule's backlog gauge (a capped count of what is still eligible).

### 2.2 Run compaction (Runs, PR 2)

1. Select final runs past `RunCompactAfter` with `compacted_at IS NULL`, longest final first (`final_at`, else the end), `SKIP LOCKED` on `runs`.
2. Per run, check under its row lock: no `run_steps` row `Pending`, no undecided dead-lettered step, no `parked_verdicts`
   row for it. A run that fails the check is left (counted `result="busy"`) and its age shows on the backlog gauge.
3. `UPDATE run_actions SET snapshot = NULL, verified_snapshot = NULL WHERE run_id = $1 AND (snapshot IS NOT NULL OR verified_snapshot IS NOT NULL)`;
   `DELETE FROM run_steps WHERE run_id = $1 AND status <> 'Rejected'`; `UPDATE runs SET compacted_at = now()`.
4. The Redis run and battle caches need nothing: a final run's entries are immutable, and a miss reads Postgres.

### 2.3 A fact consumed with the watermark (PR 1)

1. `FactConsumerHost` polls a batch; the handler's transaction opens.
2. The host reads `<prefix>_consumer_offsets` for the batch's partitions (`FOR UPDATE`), drops every message at or below
   its partition's watermark, hands the rest to the handler.
3. The handler writes its effect and its processed-event row as today; the host raises each partition's watermark to the
   batch's last offset in the same transaction, commits, then commits the Kafka offsets (as today).
4. A redelivery after a group reset lands at step 2 and is skipped, whether or not the processed row still exists.

## 3. Data contracts

### 3.1 Wire (`src/Rpg.Contracts/`)

Only for mail expiry (DR15):

```csharp
// ApiErrors (17xx, player-inbox):
public const int GiftExpired = 1705;              // 409 (Economy): the gift is older than Economy:GiftExpiry; nothing paid

// InboxMailDto gains, after ClaimedAt:
DateTimeOffset ExpiresAt                          // created_at + Inbox:MailExpiry

// economy.facts, v1 (EconomyFacts; EconomyFactTypes gains GiftExpired). Id FactIds.Of("gift-expired:{giftId}"),
// key the player id, as GiftSent.
public sealed record GiftExpired(Guid GiftId, int Gems, DateTimeOffset SentAt, DateTimeOffset ExpiredAt);

// Analytics GiftStat: gains Expired and GemsExpired (in the window, by the day of expiry); UnclaimedNow and
// GemsUnclaimedNow count only gifts neither claimed nor expired. Its summary comment changes to match.
public sealed record GiftStat(long Sent, long GemsSent, long Claimed, long GemsClaimed, long Expired, long GemsExpired,
    long UnclaimedNow, long GemsUnclaimedNow);
```

The staff dashboard's gifts schema (`web-dashboard/src/api/schemas.ts`) and its JSON golden gain the two fields, and the
Economy page shows an Expired column beside Claimed.

Nothing else changes. `GET /runs/{id}/steps` (Development only) returns what is left of a compacted run (its `Rejected`
steps); no DTO changes for it.

### 3.2 Store

Runs (`src/Rpg.GameServerApi/Migrations/0025_retention.sql`):

```sql
ALTER TABLE runs ADD COLUMN final_at timestamptz, ADD COLUMN compacted_at timestamptz;
CREATE INDEX runs_compactable ON runs ((COALESCE(final_at, ended_at, started_at)))
  WHERE final_fact IS NOT NULL AND compacted_at IS NULL;
CREATE INDEX run_actions_voided_at ON run_actions_voided (voided_at);
CREATE INDEX battle_sessions_voided_at ON battle_sessions_voided (voided_at);
```

0025 also deletes Runs' published outbox rows once (DR4). Then `0026_fresh_fact_backfill.sql` (#178) and
`0027_drop_fact_backfills.sql` (#179, section 10 deviation 12): 0027 drops the one-time backfills' tables and the published fact
rows 0025 kept for them.

Economy (`0006_retention.sql`), Challenges (`0003_retention.sql`), Inbox (`0003_retention.sql`), Analytics
(`0007_consumer_offsets.sql`): each deletes its outbox's published rows once (DR4; in Runs, `0025` does), and gets a `processed_at`
index on its processed-event table where missing, and the watermark table (one per consumer group, named by the host's
table prefix):

```sql
CREATE TABLE <prefix>_consumer_offsets (
  group_name text NOT NULL,
  topic text NOT NULL,
  partition int NOT NULL,
  applied_offset bigint NOT NULL,       -- the highest offset whose effect is committed in this database
  updated_at timestamptz NOT NULL,
  PRIMARY KEY (group_name, topic, partition));
```

Economy adds `gifts.expired_at timestamptz` (set once, by `gift_expiry`, only while `claimed_at IS NULL`; a claim
requires `expired_at IS NULL` as well as the age) and `gifts (created_at) WHERE claimed_at IS NULL AND expired_at IS NULL`.
Analytics adds `gifts_expired (gift_id PK, player_id, gems, sent_at, expired_at)`, filled from `GiftExpired` (idempotent by
gift id), and `agg_gifts` gains `expired` and `gems_expired` by the day of expiry.
Economy adds `account_requests (created_at)` and `run_locks (ended_at) WHERE ended_at IS NOT NULL` indexes; Challenges a
`challenge_progress (cycle_key)` index if the closed-cycle select needs it (decided by `EXPLAIN` at implement time).

A topic deleted and created again (a dev reset) restarts its offsets at 0; the reset scripts also wipe the databases,
so the watermark goes with them. The host logs and refuses to skip if a partition's first offset is above its watermark
by more than the topic could have advanced (`result="watermark_gap"`), so a stale table is visible, never silent.

### 3.3 Shared types (`src/Rpg.Hosting/Retention/`)

```csharp
public sealed record RetentionRule(string Name, Func<RetentionContext, CancellationToken, Task<int>> RunBatch,
    Func<RetentionContext, CancellationToken, Task<long>> CountBacklog)
{
    public IReadOnlyList<string> Tables { get; init; }        // what it deletes from or clears, for the F11 guard (9, deviation 8)
    public string Result { get; init; }                        // its count's result label (deleted, compacted, expired)
    public Func<int>? BatchSize { get; init; }                 // its own batch size, else Retention:BatchSize (10, deviation 8)
}

public sealed class RetentionOptions
{
    public bool DryRun { get; set; }                          // DR13
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(10);
    public int BatchSize { get; set; } = 500;
    public TimeSpan BatchPause { get; set; } = TimeSpan.FromMilliseconds(200);
    public TimeSpan PassBudget { get; set; } = TimeSpan.FromSeconds(60);
    public TimeSpan ProcessedKeep { get; set; } = TimeSpan.FromDays(7);
}
```

Per service, its own keys in the same `Retention` section: Runs `RunCompactAfter` (7 days), `VoidedKeep` (30 days),
`RunCompactBatchRuns` (50 runs per compaction batch);
Economy `RequestKeep`, `RunLockKeep` (24 hours); Challenges has no window of its own (DR7: counters go at the close); Inbox keeps
`Inbox:PromptRetention` and `Inbox:ProcessedRetention` (their meaning does not change). Startup validation: every
window positive, `ProcessedKeep` at least 7 days, `RunCompactAfter` at least 1 day.
**Challenges (user, 2026-12-14):** its startup validation (the `ValidateOnStart` options check in
`src/Rpg.Challenges/Program.cs`, beside the existing one) also requires `ProcessedKeep` to be at least the longest
closing cycle (a week). Otherwise the service refuses to start and says which setting to change. This way a cycle's
counter is always deleted no later than the receipts of its facts, so a duplicate of one of them finds its receipt and is
skipped. Only the `once` counters, which never close, rely on the watermark (DR6) past `ProcessedKeep`. With the
defaults: 7 days against 7.

### 3.4 Kafka and Redis

No new topic, no change to any topic's settings (DR10). No new Redis key; no lock in Redis (the lease is Postgres's).

## 4. Failure modes

| # | Failure | Behaviour | Test |
|---|---|---|---|
| F1 | Two replicas run the same rule | One holds the advisory lock, the other skips the rule this pass | `RetentionHostTests.lease_one_replica` |
| F2 | The process dies mid-batch | The batch transaction rolls back; the next pass picks the same keys. Every rule is idempotent (a delete or a NULL twice is a no-op) | `RetentionHostTests.crash_mid_batch_resumes` |
| F3 | The relay's delete races a lease taken over by another relay | The delete is fenced by `lease_token` like today's mark: a relay whose lease was taken deletes nothing, and the new holder publishes again (at-least-once, as today; consumers dedupe by event id) | `OutboxTests.delete_on_confirm_fenced` (shared `OutboxStore`) |
| F3b | The broker acknowledges, the delete fails (Postgres down, process killed) | The row stays leased, the lease expires, it's published again: a duplicate message with the same event id, which every consumer already drops (today's behaviour when the mark fails) | `OutboxTests.delete_lost_republishes_once_effect` |
| F4 | A compaction races the verifier or the aggregator | Only final runs with no `Pending` or undecided dead-lettered step and no parked verdict; done under the run row lock the aggregator also takes | `RunCompactionTests.never_touches_open_work` (one case per condition) |
| F5 | A fact redelivered after its processed row is gone (acceptance 1, 2) | Skipped by the watermark; the effect happens once | `FactConsumerHostTests.reset_to_earliest_after_purge` (Testcontainers Redpanda: consume, purge, reset the group, consume again; counters unchanged) and one per consumer (Economy, Challenges, Inbox, Analytics) |
| F6 | A parked fact redriven after the purge | The redrive deletes the parked row in its transaction, so it applies once; the watermark does not apply to it (it is behind) | `FactRedriveTests.after_purge_applies_once` |
| F7 | Kafka down (acceptance 3) | Without a confirm, nothing is deleted: every job and fact waits in its outbox for as long as the outage lasts, then is published and deleted | `KafkaRecoveryTests` (existing, now checking that the outbox ends empty) |
| F8 | Redis flushed (acceptance 4) | A compacted run's battle verdict is read from `battle_sessions` on the miss | `RunCompactionTests.battle_verdict_after_flush` |
| F9 | A tampered run (acceptance 5) | The `Rejected` step with its 2002 verdict and the `run_rollbacks` row stay after compaction; the voided tail goes after 30 days | `RunCompactionTests.rejected_evidence_kept` |
| F10 | Load spike (acceptance 7) | Retention yields: small batches, `SKIP LOCKED`, a pause and a budget per pass; its backlog shows on the dashboard and is caught up later | slice 8 runs it under load; here `RetentionHostTests.budget_stops_pass` |
| F11 | A wrong rule deletes the record | The record tables have no rule at all; a guard test lists every rule's table and fails if one names a "kept" table of 1.1 | `RetentionRulesTests.no_rule_on_record_tables` |
| F13 | A gift claimed as it expires | Economy alone decides (its `created_at` and its clock): either paid once or refused 1705; the Inbox deleting the mail a moment later or earlier changes nothing. The claim and `gift_expiry` both lock the gift row (the rule with `SKIP LOCKED`), so a gift ends either claimed or expired, never both | `GiftExpiryTests.claim_at_boundary` |
| F12 | Watermark table stale after a topic reset | Detected on every message against the partition's end (librdkafka's, else asked of the broker): `watermark_gap`, logged, the message is processed (processed rows still guard within 7 days) and an alert fires. An end nobody knows: processed, not skipped, counted (`watermark_unknown`). **Known limit (user, 2026-12-14), closed by `topic-ids` (7b3):** a consumer that was down while its topic was deleted, recreated and refilled past the old offset saw no gap and skipped the new messages up to it. Each watermark row now holds its topic's id; a different id is `topic_recreated` (its own alert), the partition reset and every new message processed. What stays open is `topic-ids` L4 and L5 (a recreate while consumers run, with a refill outrunning them or prefetched old messages), prevented by its L1 rule | `FactConsumerHostTests.AWatermarkPastThePartitionsEnd_IsAGap_AndTheMessageIsProcessed`, `WithThePartitionsEndUnknown_AMessageUnderTheWatermark_IsProcessed` |

Replay mismatches stay verdicts with `errorCode` 2002; this slice changes no verdict and adds no HTTP status.
Acceptance scenario 6 (ruleset changed while open) is slice 9. This slice does not depend on it: compaction only touches final runs, which are never verified again (Q2).

## 5. Observability

| Metric | Type | Labels | Meaning |
|---|---|---|---|
| `rpg_retention_rows_total` | counter | `service`, `rule`, `result` (`deleted`, `compacted`, `expired`, `would_delete`, `busy`, `leased`) | What each rule did (or would do under dry run) |
| `rpg_retention_pass_seconds` | histogram | `service`, `rule` | Time per rule per pass |
| `rpg_retention_backlog` | gauge | `service`, `rule` | Eligible rows or runs still waiting (counted up to 100,000) |
| `rpg_retention_last_success_timestamp_seconds` | gauge | `service`, `rule` | For the stalled alert |
| `rpg_db_table_bytes` | gauge | `service`, `table` (the fixed tables of 1.1) | `pg_total_relation_size`, sampled each pass |
| `rpg_kafka_topic_bytes` | gauge | `topic` (fixed fact topics) | From the API's existing admin client, for DR10 |
| each consumer's existing fact counter (`rpg_analytics_events_total`, `rpg_challenge_facts_total`, `rpg_inbox_facts_total`, Economy's) | existing | `result` gains `duplicate`, `watermark_gap` | DR6 |

Labels are rule and table names, fixed sets; no player, run or event id. Alerts (tested by promtool, as the others):
`RetentionStalled` (a rule without success for 3 intervals), `RetentionBacklogGrowing` (backlog up for 6 h),
`FactWatermarkGap`. Grafana: a "Retention" row on the Overview (table sizes, rows per rule, backlog), and each team's
dashboard shows its own rules (checked by `DashboardTests`).

## 6. Test plan

### 6.1 `tests/Rpg.Hosting.Tests` (Testcontainers Postgres and Redpanda)
- `RetentionHostTests`: lease, crash mid-batch, budget, dry run changes nothing and counts, backlog gauge, `SKIP LOCKED`
  leaves a row a test transaction holds.
- `FactConsumerHostTests`: watermark written in the handler's transaction (a handler that throws leaves it unchanged),
  reset to earliest after a purge skips everything, gap detection.
- `FactRedriveTests.after_purge_applies_once`.
- `OutboxTests` on the shared `OutboxStore`: a confirmed row is deleted; a failed publish, a dead-lettered row and a
  row leased by another relay are kept; F3, F3b. A guard test greps the production sources for reads of the outbox
  tables and fails on any that doesn't require `published_at IS NULL`.
- **Existing tests that read published rows** (about 40 assertions in `OutboxTests`, `RunFactTests`, `RunVerifyTests`,
  `StaleStepTests`, `KafkaRecoveryTests`, `KafkaTopologyTests`, `BackfillTests`, `RedriveTests`, `MigrationTests`,
  `EconomyFactTests`) change to read the message from the topic, or to assert on the row before the relay runs.
  `tools/e2e.sh`'s outbox drain check (unpublished count reaches 0) stays as it is.

### 6.2 `tests/Rpg.GameServerApi.Tests`
- `RunCompactionTests`: a played run through the real endpoints and a fake verifier, made final, aged in the database
  (section 10 deviation 4): snapshots NULL, steps gone except `Rejected`, `compacted_at` set; each blocking condition of DR2 keeps the run
  untouched; battle endpoint and run summary answer the same before and after (golden JSON); Redis flushed then read.
- `VoidedRetentionTests`: 30 days, final runs only.
- **Replay golden:** a compacted run's kept inputs (floor seeds, actions, battles) are fed to the headless replay
  (`tests/fixtures/` golden run) and reproduce the deleted checkpoints' state hashes. This is the proof of DR1.

### 6.3 `tests/Rpg.EconomyApi.Tests`, `Rpg.Challenges.Tests`, `Rpg.Inbox.Tests`, `Rpg.Analytics.Tests`
- Per consumer: a fact redelivered after a group reset and a processed-row purge changes nothing (wallet, progress,
  prompts, projections).
- Mail expiry (DR15): the Inbox deletes mail at 30 days whatever its state; Economy answers 1705 to a claim of a gift
  older than 30 days and pays nothing (ledger unchanged), and pays one a second younger; `InboxMailDto.ExpiresAt` golden.
- Gift expiry fact (DR15): `gift_expiry` marks an unclaimed gift past 30 days and writes one `GiftExpired` (a second pass
  writes nothing); a claimed gift is never marked; a claim racing the rule either pays (and the rule then skips it) or is
  refused 1705, never both; Analytics stores the fact once (redelivered: no change), `GiftStat` golden with expired gifts
  out of `UnclaimedNow`; the dashboard's zod schema parses the new golden (Vitest).
- Challenges' startup check: `ProcessedKeep` under 7 days fails to start; 7 days starts.
- Economy: `account_requests` and ended `run_locks` purged; open locks kept. Challenges: closed daily and weekly cycles
  purged at the close, `once` and the current cycles kept; a fact for a closed cycle is dropped (`late`), creates no
  counter and pays no tier, including one handled a second before the close and verified a second after it. Inbox: the moved sweep keeps today's behaviour (its I12 tests
  pass unchanged).

### 6.4 `tests/Rpg.Contracts.Tests`
- `RetentionRulesTests.no_rule_on_record_tables` (F11) over each service's registered rules.

### 6.5 End to end (targeted, `tools/e2e.sh`)
- One scenario: play and verify a run, read its battles, age it past `RunCompactAfter` and let retention compact it, then
  read the run's battles again (after a Redis flush); the client sees nothing different.
- **Built** (section 10, deviation 13): `tests/e2e/retention_compaction`, with the harness action `e2e compact`. With the backfills
  removed (deviation 12), nothing holds a run back.

### 6.6 Suites
`tools/dotnet_test.sh` and `tools/godot_tests.sh` pass (the Godot suite is touched only by the replay golden's fixture).

## 7. Delivery
PR 1 `feat/data-retention-host`: 3.3, DR4-DR8, DR11, DR13, the Inbox move, metrics and alerts. **Merged #175.**
PR 2 `feat/data-retention-runs`: DR1-DR3, migration 0025, the replay golden. **Merged #176.**
**As delivered, two more** (2026-12-15): #178 `feat/data-retention-e2e` (the 6.5 scenario, migration 0026, five e2e outbox checks
fixed for delete on confirm) and #179 `feat/remove-fact-backfills` (section 10 deviation 12, migration 0027); plus #177, a test path
fix found on the way.
Then `/sync-spec data-retention`, the system map and the root `CLAUDE.md` row for `src/Rpg.GameServerApi/` ("Open: no
outbox or step-table retention (7b)" goes).
The outbox texts that say published rows are kept (`settlement-outbox` 7 item 4, `economy-split` "Open: `economy_outbox` keeps
published rows") are updated by PR 1. Applied migrations are not edited.

## 8. Open questions
- **Q1** The windows: 7 days to compaction (decided), 30 for voided archives (decided), closed cycles at the close, late facts dropped (decided); processed rows 7 days (decided). All are configuration.
- **Q2 Decided (user, 2026-12-14): no old builds are kept running, and compaction doesn't wait for slice 9.** Running
  earlier versions of the game as verifiers costs too much upkeep. A finished run is never replayed by the system; a
  manual replay checks out its build. **For slice 9 (its spec decides the details):** when a ruleset change is large,
  runs still in progress on the old ruleset may be cleared instead of verified on the old build. The player loses at most
  that run's unverified progress (about 20 minutes), and what was already verified and paid stays. Two options to
  discuss there: invalidate on every ruleset change, or only when the release is marked as breaking old runs. This changes root
  `CLAUDE.md` acceptance scenario 6 ("verified against its original version"); slice 9's spec rewrites it.
- **Q3 Decided (user, 2026-12-14):** Analytics never expires (DR9); a manual archive if it ever grows too large. Slice 8
  still reports its size (`rpg_db_table_bytes`).
- **Q5 Decided (user, 2026-12-14):** the mailbox shows each message's expiry, as `specs/playtest-fixes.md` B36, built after
  PR 1 ships `ExpiresAt`; not part of this slice.
- **Cleanup note (user, 2026-12-14):** dropping Analytics' receipts table, relying on its natural keys and the watermark,
  is listed in roadmap slice 10 `cleanup`, not done here.
- **Q4 Decided (user, 2026-12-14):** no dry run by default; the job deletes from the first deploy (DR13).
- **Note, not planned (user, 2026-12-15): archiving old runs.** After compaction a run keeps its action log, battles and
  rollbacks in Postgres for good (DR1), very roughly 40 KB a run (a ballpark from 39 dev runs, so about 40 GB per million
  runs). If slice 8 shows that growing too large, the standard path is: monthly partitions of the run tables (DR12) first,
  then export months older than a cutoff (say a year) to object storage and detach and drop those partitions. That would
  change DR1, so it needs its own spec, and it has costs to decide there: old runs leave the game's API (or need a slower
  read path), a replay must fetch the files first, and deleting one player's data from archive files is harder than
  deleting rows. Not a roadmap item; it is triggered only by measured size.

## 9. PR 1 as built (2026-12-14, `feat/data-retention-host`)

What PR 1 holds: `Rpg.Hosting/Retention/` (the host, rules, options, metrics), `Rpg.Hosting/Facts/FactWatermark.cs`, delete on
confirm in the shared relay, the four services' rules and migrations (Economy 0006, Challenges 0003, Inbox 0003, Analytics 0007),
DR15 end to end on the server (contracts, 1705, `GiftExpired`, Analytics, the dashboard's Gifts row), alerts, Grafana rows. The
Godot change of DR15: `CardAccount.GIFT_EXPIRED` (1705); the mailbox screen reads the mailbox again and says "That gift has
expired (gifts last 30 days)." (`expired_text`), with no refusal sound (`test_inbox::test_expired_gift_refreshes_the_mailbox`). Tests: `RetentionHostTests`, `RetentionRulesTests`,
`OutboxDeleteOnConfirmTests` (with the read guard), the watermark tests in `FactConsumerHostTests`, `GiftExpiryTests`,
`ChallengeRetentionTests`, `InboxRetentionTests`, one watermark test per consumer (Economy, Challenges, Inbox, Analytics).

**Accepted as they are (user, 2026-12-14, from the review):** (a) a batch running at a cycle's close can write a counter for the
closed cycle, which the next pass deletes; it can at most complete a tier once, as a fact handled a moment before the close
would: `challenge_completions` is unique on (player, challenge, tier, cycle), a conflict publishes nothing, and retention never
deletes completions. (b) A watermark gap is counted again when its batch is retried: it only inflates the metric, and the alert
fires on any gap.

**Deviations from the text above (all accepted by the user, 2026-12-14):**
1. **The watermark is opened by the handler, handed over by the host.** The host cannot own the transaction (each handler opens
   its own; Runs' verdict consumer even applies one per message), so `FactConsumerHost` passes its group's `FactWatermark` with each
   batch (`IFactHandler.HandleBatchAsync(batch, watermark, ct)`), and the handler opens the gate first in its transaction, skips
   what it names and raises it before the commit. Runs' verdict consumer has no watermark (no `OffsetsTable`): its guarded step
   update is the dedupe and it has no processed-event table to purge.
2. **F11's guard test lives in `tests/Rpg.Hosting.Tests`** (`RetentionRulesTests`), not `Rpg.Contracts.Tests`: that suite references
   no service, and the rules are the services'. It is an allow-list of 1.1's purgeable tables.
3. **The relay deletes one row per confirm**, not one statement per batch: each row's delete is fenced by its own lease check, as
   the mark was.
4. **Analytics hosts the retention job** for `processed_events` only (DR5 applies to it; DR11 named four services).
5. **Inbox**: expired mail is hidden on read (not only deleted by the pass); the `mail` rule deletes soft-deleted mail too; a
   `GiftSent` handled past `MailExpiry` makes no mail (`expired`); `inbox_gift_claims` (a claim seen before its mail) is deleted
   after `MailExpiry` too (rule `gift_claims`), a table 1.1 does not list.
6. **A claim naming an expired gift is refused whole (1705)**, even when other gifts of the same claim are young: the client then
   refreshes the mailbox and claims the rest.
7. **Challenges `late`**: a fact whose every daily or weekly increment falls in a closed cycle is `late`; one that also counts for
   an open cycle (a `once` entry) is counted for that and drops the closed ones.
8. **`RetentionRule`** carries `Tables` (what it deletes from or clears, for the guard) and `Result` (`expired` for gift expiry);
   `RetentionContext` can count other results and keeps state across a pass's batches.
9. **`rpg_kafka_topic_bytes` is not built.** The .NET Kafka admin client has no log-dir call and Redpanda's public metrics hold no
   size per topic, so Prometheus scrapes Redpanda's internal `/metrics` for `vectorized_storage_log_partition_size` only (job
   `redpanda-storage`) and the Overview graphs it by topic.
10. **Runs' one-time delete of its published rows** stays in PR 2's migration 0025 (as 3.2 says): between the PRs the old published
   rows remain, read by nothing.
11. **`Inbox:SweepInterval` is gone** (the shared `Retention:Interval` runs it); `Inbox:MailExpiry` and `Economy:GiftExpiry` are
   new (30 days each).
12. **Runs' final facts are written once on the live path** (`RunFacts`, from the review): writing `RunVerified` / `RunRejected` again
   relied on the published outbox row making the insert a no-op, which delete on confirm ends. A repeated live call (`Again`)
   now writes nothing; the backfills (with their own time) still write, as 0021's claimed-but-unwritten `RunRejected` needs.
   (The backfills were removed later: section 10 deviation 12.) **The forced fact backfill is refused** (`POST /api/v1/admin/analytics/backfill?force=true` → 400, nothing starts; user,
   2026-12-14): it relied on the published rows to skip facts already sent, so it would send them all again past every
   watermark. Every other outbox write was checked: each follows a one-time effect (a guarded status or prefix change, a ledger
   or completion key, a request log, `expired_at` set once), and both backfills keep their progress in their own tables.
13. **The gap check asks the broker** when librdkafka has no end for the partition yet (`QueryWatermarkOffsets`, 1 s: it blocks the consume loop), and an
   end still unknown processes the message instead of skipping it, counted as `result="watermark_unknown"` with a warning
   (review, user 2026-12-14). It should almost never move (a fetch carries the end); no alert reads it. A fetched end is always
   above its messages' offsets, so a cached end can't make a recreated topic's message skip. The known limit is in F12.

## 10. PR 2 as built (2026-12-14, `feat/data-retention-runs`)

What PR 2 holds: migration `0025_retention.sql` (the one-time delete of Runs' published outbox rows, `runs.compacted_at`, the
indexes of 3.2); `src/Rpg.GameServerApi/Runs/RunRetention.cs` with three rules on the shared `RetentionHost`: `run_compaction`
(DR2, 2.2, result `compacted`, `busy`), `voided_actions` and `voided_battles` (DR3); `RunRetentionOptions` (`Retention:RunCompactAfter`
7 days, at least 1; `Retention:VoidedKeep` 30 days); the Runs dashboard's Retention row (rows per rule and backlog, pass time,
table sizes; the alerts of PR 1 already cover every service). Tests: `RunCompactionTests` (compaction with the inputs, the run
summary and the battle read unchanged, also after a Redis flush; F4 for each blocking condition; a run held by a live transaction;
F9; dry run; the options check; the window from `final_at`), `VoidedRetentionTests`, `MigrationTests.Migration0025_*`, Runs' rules in `RetentionRulesTests` (F11).
Also `RunFacts`' final claim stamps `runs.final_at` (deviation 7).

**Deviations from the text above (all reviewed and accepted by the user, 2026-12-14 and 2026-12-15):**
1. **(Removed by deviation 12, with the backfills.) A run the one-time fact backfill still reads is not compacted.** `FactBackfill` (game-analytics G12) rebuilds the facts of
   runs started before `fact_cutover.enabled_at + Backfill:CutoverMargin` from their verified steps' verdicts (milestones, stats,
   the verified time). Until `fact_backfill.state` is `done`, such a run is not compacted; it counts on the backlog (review round 3),
   so a backfill nobody started shows as a backlog that never shrinks. **To decide:** the backfill starts only on an operator's
   `POST /api/v1/admin/analytics/backfill`, so on a database where it never runs (a fresh dev or e2e stack: the runs of its first
   10 minutes) those runs are never compacted.
2. **A busy run is remembered for the rest of the pass** (`RetentionContext.PassState`) and counts towards the batch size, so a
   batch of busy runs never stops the pass early and the next batch moves on. Busy runs stay on the backlog gauge.
3. **The F11 guard accepts a column by name.** `run_compaction` names `run_actions.snapshot` and `run_actions.verified_snapshot`:
   those two columns are allowed, the table `run_actions` stays a record table.
4. **The tests age a run in the database** (`ended_at`, `final_at`, `voided_at`), not with a test clock: the pass compares them with the API's
   clock.
5. **Two older migration tests stop before 0025** (`Migration0018_*`, `UnpublishedRabbitRows_MoveToKafka`): they read published
   outbox rows that 0025 now deletes; 0025 has its own test.
6. **A retry against a compacted run answers as before** (review, user 2026-12-14). The repeat check of an upload or an end
   compared the stored snapshot, which compaction deletes: a client back after more than 7 days offline with an unacknowledged
   batch would have got `SequenceConflict`, dropped its save and stopped on a raw "resume: … (1101)". `RunStore`'s repeat check now
   skips the snapshot when `runs.compacted_at` is set (the action, the state hash and the battle are still compared; the run is
   final and nothing is written), so the client sees nothing different (section 2). No client change.
   `RunCompactionTests.ARetriedUploadOrEnd_AnswersTheSame_AfterCompaction`.
7. **The window counts from `runs.final_at`** (review fix: DR2 says "7 days after it is final"; 2.2 and 3.2 said the end). 0025 adds
   `final_at`, stamped by `RunFacts`' guarded final claim (the one writer of `final_fact` outside migrations); the age is
   `COALESCE(final_at, ended_at, started_at)`, so a run final before 0025 counts from its end, and `runs_compactable` indexes that.
   A run the operator closes long after its end keeps its 7 days.
8. **Compaction has its own batch size** (review, user 2026-12-14): `Retention:RunCompactBatchRuns`, 50 runs per transaction
   (about 1,500 checkpoint rows), against 500 rows for the row rules, so the first pass after a deploy (every old run due at once)
   writes in small bursts. The shared host gained an optional `RetentionRule.BatchSize` (read at each pass); slice 8 tunes the value.
9. **(Superseded by deviation 12: 0027 deletes the kept rows with the backfills.) 0025 keeps the published run facts while a one-time backfill is unfinished** (review fix). Both backfills skip a fact already
   sent by finding its outbox row (insert-if-absent by id); deleted first, it would be sent again past every watermark. So 0025 deletes
   the published `run.actions` / `run.facts` / `run.verified` rows only if `fact_backfill` is `done` and `final_fact_backfill` has its
   `done_at`; the job rows always. Rows kept this way are read by nothing else and wait for a later cleanup (slice 10 `cleanup`).
   The same reliance exists for rows the relay deleted on confirm since PR 1. Checked once on the dev database `rpg_db` (user's
   request, 2026-12-14): the fact backfill never ran (`idle`), the final-fact backfill finished at the cutover, and the one run both
   paths send facts for (started inside the cutover margin) still has all 24 of its fact rows, so nothing was sent twice and a
   backfill posted later skips them. A new deployment starts empty, so no startup warning was added.
10. **A late job for a compacted step is `run_gone`, not unknown** (review round 4). The step input endpoint answers 409
   `run_gone` (status Voided, the run no longer needs it) when the step is missing and its run is compacted; a missing step of any
   other run stays the 404 `unknown_step` that `VerifyJobsForUnknownSteps` alerts on (its comment updated).
   `RunCompactionTests.ALateJobForACompactedStep_IsRunGone_NotAnUnknownStep`.
11. **`tools/lost_runs_report.sh`** counted run-verify runs by their `run_steps` rows; it now also counts a compacted run, which
   keeps none (review round 4), so verified Lost runs older than a week stay in the report.
12. **The one-time fact backfills are removed** (user, 2026-12-15: old runs need not reach Analytics). Both jobs go: the fact
   backfill (game-analytics G12: `FactBackfill`, `POST /api/v1/admin/analytics/backfill`, `BackfillStatus`, the `Backfill`
   settings) and the startup `RunRejected` backfill (economy-split E19: `FinalFactBackfill`), with their code in `RunFacts` and
   `FactIds` and their tests. Migration 0027 drops `fact_backfill`, `final_fact_backfill` and `fact_cutover`, and deletes the
   published fact rows 0025 kept for them. Compaction loses its backfill gate (deviation 1): a final run is compacted on age
   alone, so no stack has to post anything first. `MigrationTests.Migration0027_*`. (Migration 0026, merged in #178 before
   this decision, marked the backfill done on a database without runs; it stays, as merged migrations do, and 0027 supersedes it.)
13. **E2E (6.5) built:** `client-godot/tests/e2e/retention_compaction` plays and verifies a run, reads its battle verdicts, then the
   new harness action `e2e compact` ages the final runs past `RunCompactAfter` and waits until retention (`Retention__Interval`
   2 s) compacted them; after a Redis flush the game reads the same verdicts, and the `.sql` checks that the checkpoints and steps
   are gone and the inputs kept. PR 1's delete on confirm had left five e2e checks reading published outbox rows (`verify_battle`,
   `outbox_kafka_down`, `challenges`, `challenges_kafka_down`, `daily_challenges`); they now check that the outbox is empty, and
   `outbox_kafka_down` reads the failed and successful publishes from `rpg_outbox_published_total` (`.metrics`).

**The replay golden (6.2)** is `test_step_runner::test_a_compacted_runs_inputs_rebuild_every_checkpoint_on_the_{scripted,keyed}_run`
(the user's go-ahead, 2026-12-14): the committed fixture runs are cut into steps as the server cuts them, each step after genesis is
started from the state the previous replay reached (never a stored snapshot) with the actions, claimed hashes, floor seeds and
battles alone, and every step verifies at the hash the log holds for its checkpoint. It uses the fixture runs of `tests/fixtures/`
rather than a run stored by the API: the server stores whatever the client claims, so only a run the Godot game played can be
replayed for real.
