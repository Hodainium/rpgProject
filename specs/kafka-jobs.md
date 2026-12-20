# Spec: kafka-jobs: verification jobs move from RabbitMQ to Kafka, measured

Status: **built 2026-11-29**; the baseline measured 2026-11-30 and checked 2026-12-01 (results: 5.4). Roadmap slice 4i. Design intent:
`specs/design/target-architecture.md` section 6 and `specs/design/kafka-decision.md` ("RabbitMQ leaves too"). Changes the
transport sections of `specs/run-verify.md` (3.4), `specs/battle-verify.md` (3.3, 3.6) and `specs/settlement-outbox.md`
(2.1, scenario 3). Includes the load-test baseline (user, 2026-11-29: no separate slice; the 600-seed balance gate runs in
local mode with no broker, so it is no transport baseline).

## 0. Decisions for review

| # | Decision | Recommendation | Why |
|---|---|---|---|
| K1 | Broker | **Redpanda** (Kafka API; version pinned at implement time), one broker locally (user, 2026-11-29: Redpanda for now, Apache Kafka possible later) | One light binary, fast container start in tests (`Testcontainers.Redpanda`), its config already in git history from before `drop-kafka`, Redpanda Console for inspecting topics and the DLQ. Everything this slice uses is plain Kafka protocol (idempotent producer, `acks=all`, consumer groups, cooperative rebalancing, which is client side, the admin API); nothing in K3-K8 needs Apache Kafka. Given up: saying "Apache Kafka" (the story is "the Kafka API on Redpanda"), Kafka-only features such as share groups (KIP-932, Apache Kafka 4.x; not verified on Redpanda, treat as missing), and the `kafka-*.sh` tools (`rpk` instead). **Kept switchable:** all topic administration goes through the .NET admin client, and the e2e script's broker commands sit in one helper, so a later switch touches the compose service, the test container module and that helper. |
| K2 | Partitions | **`verify.steps` 64** (`Kafka:Partitions`, the count used when the topic is created); **retry and dead-letter topics 8 each** | In one consumer group a partition is worked by one member at a time, and K3 adds one job per partition, so replays at once = min(partitions, total slots). Today 1 worker x 2 slots = 2; 64 leaves room for 64 parallel replays (about 64 cores). More partitions also means a slow job blocks a smaller share of the jobs (F8), at little memory cost. **Growing later is safe for this topic:** jobs need no per-key order (the guarded step update makes a duplicate harmless even when two copies run at once on different partitions), so adding partitions only moves where keys land. Per-player fact topics (4b) are different: there order matters and the count is fixed up front. The count belongs to the topic, so each group reads all of it independently; the retry group only holds and re-produces, so 8 partitions each are enough. |
| K3 | Consumer shape | **One consumer per worker process, `Verifier:Segment:Concurrency` slots, one job at a time per partition** (the partition is paused while its job runs). **One poll loop owns the consumer:** slots never call it; they hand their result back to the loop, which does the commit, the seek and the resume | The standard Kafka pattern for long jobs (pause, keep polling, commit, resume). An idle slot takes the next job from any partition, so head-of-line blocking stays per partition, not per consumer. Polling continues during a replay, so a 90 s job never trips `max.poll.interval.ms`. The consumer must not be called from several threads, hence the single owner. All client side: works the same on Redpanda and Apache Kafka. **Stronger option, not built now:** several jobs per partition at once, committing only up to the oldest job still running (what Confluent's Java-only Parallel Consumer does); it removes most of F8, at the cost of more code and finished jobs re-run after a crash (harmless, K6). Built only if the measured F8 tail (5.4) calls for it. |
| K4 | Delayed retries | **Retry topics** `verify.steps.retry.5s`, `.30s`, `.120s`; **one retry consumer per worker process**, subscribed to all three, in the group `rpg-verifier-retry` with dynamic membership, holds each message until its due time, then re-produces it to `verify.steps` (user, 2026-11-29) | The battle-tested Kafka pattern for non-blocking retries (Uber's retry and dead-letter topics, Spring Kafka's retryable topics). Kafka has no message TTL or delayed delivery; one delay per topic keeps due times in order within a partition, so the consumer only ever waits on the head, and pausing is per partition, so the tiers never block each other. The retry consumer runs no Godot (a read, a wait, a send, a commit), so one per worker is plenty and the group still spreads the retry partitions over every worker. Static membership buys it nothing (no long jobs), so it uses dynamic membership: a graceful stop hands over at once, a crash delays some retries by the 10 s session timeout. **Responsibility (user):** the outbox exists only to hand the first job to Kafka in the step's transaction; from then on delivery, retries and dead letters are Kafka's. The attempt count stays on the step row, because the dead-letter mark, the stairs gate and the redrive read it there. **Considered and not chosen: retries in the outbox** (a delayed outbox row written with the attempt, in one transaction). Simpler and transactional, but it hands the queue's job back to the database; retry topics keep it in Kafka, and the step guard already makes every duplicate harmless. |
| K5 | Dead letters | **`verify.steps.dlq`**, written only by the worker; Postgres stays the record (`run_steps.dead_lettered_at`) and the ops redrive stays a fresh outbox row | The redrive already works from Postgres, not from the DLQ. The topic is for inspection and the alert. Since spec `economy-split` 2.1 a redrive also starts a new requeue generation (`run_steps.requeue_gen`), so a late dead-letter result of the old job marks nothing. |
| K6 | Exactly once | **Unchanged**: the guarded step update in the worker's transaction; the offset is committed after the Postgres commit | Kafka transactions cover Kafka to Kafka only. Keying by step puts every copy of one step's job in one partition, so duplicates of a step are processed one after another, never side by side. **Manual commit, not auto commit:** auto commit (`enable.auto.commit=true` alone) commits whatever was polled on a timer, finished or not, so a crash mid-replay would lose the job: at-most-once, wrong for a work queue. Manual commit after the decision is at-least-once, the Kafka form of today's `autoAck: false` on RabbitMQ. One synchronous commit per job is cheap at seconds per job; the librdkafka hybrid (`enable.auto.offset.store=false` plus `StoreOffset` after the decision, committed in the background) is equally safe and would only matter at far higher job rates. |
| K7 | Rebalancing and crash recovery | `partition.assignment.strategy=cooperative-sticky`; **static membership on the main consumer** (the retry consumer is dynamic, K4) (`group.instance.id` = `Verifier:InstanceId`, default the machine name, unique per worker); `session.timeout.ms=10000`, `heartbeat.interval.ms=3000`; the verifier container restarts on failure (`restart: unless-stopped`) | Only moved partitions stop; a joining worker does not pause the others. A crashed worker that restarts takes back its own partitions at once, with no rebalance; one that does not come back loses them after 10 s instead of 45 s. Heartbeats come from the client's background thread, so a long replay never looks dead. The cost: a static member does not leave the group when it stops, so a stop or scale-down that does not come back waits the 10 s too (F18). |
| K8 | The dead `verify.battle` topology | **Removed with RabbitMQ**, and `VerifyBattleJob` with it if `/implement` confirms nothing produces or consumes it | Since `run-verify` every battle verifies inside its step; only tests still build battle jobs. Porting a dead queue to Kafka is waste. Code cleanup, independent of the broker. |
| K9 | Lag metric | **Computed by the API's monitor**: end and earliest offsets with the admin client, the group's committed offsets with an unsubscribed consumer of that group (`IConsumer.Committed`; it never joins the group), no exporter container. **Not** `AdminClient.ListConsumerGroupOffsetsAsync`: against an unreachable broker it kills the process natively (access violation, reproduced on Windows with Confluent.Kafka 2.15.1 and 2.16.0 at implement time; user, 2026-11-29) | One container fewer; the API already polls RabbitMQ queue depth the same way (`BattleVerifyMonitor`). |
| K10 | Baseline first | The first commit of the branch adds the workload tool and one new metric **on RabbitMQ**, and records the numbers here (5.4) before any transport code changes | Every later step of the target architecture is compared against measured numbers. |

**Not in this slice:** stateless verifiers and `verify.verdicts` (4h), any fact topic (`run.actions`, run facts: 4b),
Kafka share groups (0.1), Locust and the full chaos runs (slice 8), routing by ruleset (slice 9), retention (7b).

### 0.1 Share groups (KIP-932): the future path, not usable yet

Researched 2026-11-29 (web sources, not yet tried on a broker). Share groups are Kafka's queue semantics: several
consumers read one partition, each message is locked to one consumer and acknowledged on its own (accept, release,
reject), an expired lock redelivers it, and the broker counts deliveries (5 by default).

**What they would give this design:** no head-of-line blocking (F8), parallelism beyond the partition count, per-message
acks in place of the poll-loop rules (C), redelivery on lock expiry in place of the session-timeout and static-membership
tuning (F7), no job re-run when a worker joins (F6), and a stuck slot's job moving on when it stops renewing its lock
(F19's watchdog would still free the slot). **What they would not change:** delayed retries (a released message comes
back at once, so the retry topics stay), the outbox, at-least-once delivery plus the step guard, the sweeper (retention
and data loss still exist), the Postgres attempt count. They simplify; they fix nothing that is broken here.

**Status found:**
- **Apache Kafka:** early access in 4.0, preview in 4.1, **production-ready in 4.2** (Confluent's GA announcement, the
  Thoughtworks Radar). Lock renewal for long jobs exists (KIP-1222, the `RENEW` acknowledgement); a dead-letter topic for
  share groups (KIP-1191) is accepted, but sources disagree on whether it has shipped.
- **Redpanda:** no support found. Its compatibility page does not mention them, and it does not implement KIP-848 yet,
  whose own request lists share groups as out of scope. Treated as unsupported; the probe (6) checks whether the broker
  advertises the share-group APIs.
- **Our .NET client:** none. Confluent documents share groups for the Java clients only; librdkafka 2.15.0 has a preview
  share consumer (C API only, broker 4.2 or later, "should not be used in production"); Confluent.Kafka exposes nothing.
  Using it now would mean our own P/Invoke bindings to a preview C API, in the verification path, on Apache Kafka
  instead of Redpanda.

**Conditions for adopting them:** Confluent.Kafka ships a production-ready share consumer, and the 5.4 numbers show F7 or
F8 costs worth removing. The broker then moves to Apache Kafka 4.2 or later in the same step (K1 is kept switchable for
it). Only the worker's consumer changes. **Before that, optionally:** a separate `share-groups-spike` after this slice
(Apache Kafka 4.2 in a test container, a minimal P/Invoke wrapper over the preview, checking explicit acks, renewal and the
delivery count, measured against 5.4's F7 and F8), never in production code.

## 1. Purpose & enterprise mapping

**What.** Today a step's `VerifyStepJob` goes outbox → relay → RabbitMQ `verify.segment` → the verifier worker, with TTL
retry queues and a dead-letter queue. After this slice the same job goes outbox → relay → Kafka `verify.steps` → the
worker, with retry topics and a dead-letter topic. **Only the transport changes**: the job record, the step table, the
worker's Postgres reads and writes, the aggregator, settlement, the stairs gate and every verdict stay as they are. RabbitMQ
leaves the system entirely: one messaging platform (the operational reason in `target-architecture.md` 1).

It is a trade, said as one: RabbitMQ fits jobs better (per-message acks, delayed retries, no head-of-line blocking). Each
gap is mitigated (K3-K6) and the cost is measured (section 5).

**After this slice:**

| What | Before | After |
|---|---|---|
| Job transport | RabbitMQ `rpg.verify` exchange, queue `verify.segment` | Kafka topic `verify.steps`, key `runId:stepNo`, 64 partitions |
| Delayed retry | TTL queues `verify.segment.retry.{5s,30s,120s}` dead-lettering back | Topics `verify.steps.retry.{5s,30s,120s}`, held until due, re-produced |
| Dead letters | `verify.segment.dlq` | `verify.steps.dlq` |
| Confirm / ack | publisher confirm; manual ack after the decision | `acks=all`, idempotent producer, delivery report; offset commit after the decision |
| Queue depth | `rpg_verify_queue_depth{queue}` from passive declares | `rpg_verify_consumer_lag{topic}` and `rpg_verify_dlq_messages` from the admin client |
| e2e isolation | a RabbitMQ vhost per scenario | a topic prefix and consumer group per scenario |
| Broker outage test | `rabbit-stop` / `rabbit-start` | `kafka-stop` / `kafka-start` |

**Enterprise mapping (what is actually used).** Kafka API on Redpanda (new compose service `redpanda`, K1); Postgres (one migration for unpublished
outbox rows; no table changes); the outbox relay and monitor in `src/Rpg.GameServerApi`; `src/Rpg.Verification` (the
shared Kafka helpers replace `VerifyMessaging`); `src/Rpg.VerifierWorker` (the consumer); `src/Rpg.Contracts` (topic and
header names); Prometheus and Grafana (lag panels and two alerts). **Not touched:** Redis, `Rpg.Client`, the Godot client
and the game, `Rpg.Economy`. Removed: RabbitMQ (compose service, `RabbitMQ.Client`, `Testcontainers.RabbitMq`, every
`RabbitMq__Uri`).

## 2. Sequence flow

**A step's job, start to verdict (after this slice).**
1. Godot `ServerLink` uploads a batch → `POST /api/v1/runs/{id}/actions` (or starts a run → `POST /api/v1/runs`, which
   writes the genesis step). Unchanged.
2. In the upload's transaction the API writes the `run_steps` row and the job's outbox row
   (`RunStore.InsertStepJobAsync`): destination **`kafka`**, topic **`verify.steps`**, outbox key `runId/epoch/stepNo`
   (the relay's ordering scope, unchanged). Commit, `202 Accepted`. Unchanged apart from the two values.
3. `OutboxRelay` leases the row and hands it to **`KafkaOutboxSink`**: `ProduceAsync` to `verify.steps` with Kafka key
   `"{runId:D}:{stepNo}"`, the job JSON as value, headers `message-id` (the outbox row id), `x-attempt` = 0, `traceparent`.
   The delivery report (`acks=all`) is the confirm; then the row is marked published. A crash between the two produces the
   job again with the same `message-id` (at-least-once; the worker is idempotent).
4. The worker's `StepConsumer` (group `rpg-verifier`) polls. A message from partition *p*: *p* is paused, the job goes to a
   free slot. When all slots are busy the consumer pauses every assigned partition and keeps polling (no fetch, but the
   group membership and rebalance callbacks stay alive).
5. The slot runs `StepProcessor.ProcessAsync` as today: load the step, run headless Godot, and in **one Postgres
   transaction** commit the step verdict, the battle verdicts, the pending settlement and the aggregator's decision
   (`StepStore.CommitAsync`, guarded by `status = 'Pending'`).
6. The decision is carried out on Kafka, then the offset `message.offset + 1` of *p* is committed (synchronously), then *p*
   is resumed at that offset (an explicit seek, so a message fetched before the pause is neither skipped nor read twice):
   - **Ack** (verified, rejected, duplicate, superseded): commit only.
   - **Retry**: produce to the tier's topic (same key and `message-id`, `x-attempt` = n, `x-not-before` = now + delay in
     Unix ms), wait for the delivery report, commit.
   - **Dead letter**: produce to `verify.steps.dlq` with `x-reason`, wait for the delivery report, commit.
7. **Retry tiers.** In the same worker process, **one retry consumer** (group `rpg-verifier-retry`, dynamic membership)
   is subscribed to all three tier topics; every worker runs one, so the group spreads the retry partitions over all
   workers. For the head message of a partition: if `x-not-before` is still ahead, pause that partition and resume it at
   that time (the other partitions, of any tier, keep moving); once due, produce it unchanged to `verify.steps` (same key,
   so the same partition as the first attempt), wait for the report, commit. It never runs Godot.

**Poll-loop rules** (the main consumer; the retry consumer follows the same rules where they apply). The poll loop is the
only caller of the consumer:
- **A message from a partition that already has a job running** (fetched before the pause took effect) is dropped; the
  seek on resume fetches it again.
- **A message that finds every slot busy:** seek its partition back to that message's offset and keep the partition
  paused; resume it when a slot frees.
- **A retry or dead-letter produce that fails:** no commit; seek the partition back to the message's own offset and
  resume it after a short pause (1 s), so it is read again. This is what "read again" means in F4.
- **Partitions assigned while every slot is busy** are paused as they arrive: a rebalance does not keep pause state.
- **A job that finishes on a partition this worker no longer owns** skips its commit: a late commit could move the
  group's offset backwards (only repeats, but wrong).
- **Commit, then seek, then resume,** in that order, always to `message.offset + 1`, so a message fetched before the
  pause is neither skipped nor read twice.
8. The client reads verdicts as today: `GET /runs/{id}/battles/{seq}`, the stairs gate (1107), resume. Unchanged.

**A broker outage.** Uploads keep committing (Postgres decides); the relay's produce fails within `message.timeout.ms`
(10 s, so it fits the relay's publish timeout instead of librdkafka's 300 s default), the row backs off and blocks only its
key; `rpg_outbox_oldest_unpublished_age` rises; verification pauses, so the stairs gate holds players within one floor of
the last verified one. When Kafka is back the outbox drains and every step is verified and settled once.

**Startup.** The API and the worker both ensure the topics with the admin client (create if missing, the configured
partition count, idempotent, the role `VerifyMessaging.DeclareAsync` has today). The broker runs with
`auto.create.topics.enable=false`, so a misspelt topic is an error, not a new topic. No service ever changes a topic's
partition count: fewer than configured logs a warning and shows in `rpg_kafka_partitions{topic}` (K2, F14).

**Who keeps whom alive.** Kafka is pull based: no broker calls a worker or waits for it. The broker's group coordinator
knows only membership and committed offsets; everything about a job is the worker's own business.

| Watcher | Watches | Where it runs | On failure |
|---|---|---|---|
| Process timeout (90 s) | One Godot child | The slot, in the worker | Kill the process tree; a runner error, so a retry tier |
| **Slot watchdog** (process timeout + 30 s) | The slots | The poll loop, in the worker | Unready, finish the other slots, exit non-zero (F19) |
| `max.poll.interval.ms` | The poll loop | librdkafka's own thread, in the worker | The worker leaves the group itself |
| Heartbeats / `session.timeout.ms` (3 s / 10 s) | The process | Sent by librdkafka's thread, timed by the broker | The partitions move |
| `restart: unless-stopped` | The process exiting | Docker | A restart; the static member takes its partitions back |
| `VerifyLagGrowing` | The whole pipeline, from Postgres | Prometheus | An alert for a human |
| **Stale-step sweeper** | Steps whose job is gone from Kafka | The API | A fresh outbox job (F20, 4.1) |

Docker restarts a container whose process exits, not one whose health check fails (Kubernetes would, with a liveness
probe), so the watchdog exits instead of only reporting unhealthy. A hung .NET task cannot be force-stopped; a process
restart is the clean reset, and the step guard makes the re-run safe.

**Who retries what.** Kafka has no delays and no redelivery timer; every delay here is ours:
- Runner errors: the worker's tiers, 1st attempt 5 s, 2nd 30 s, 3rd and later 120 s, dead letter at
  `Verifier:MaxAttempts` (5). Through the retry topics (step 7).
- Waits that are not attempts: Postgres down → the 30 s tier; step 1 waiting for its genesis snapshot → the 5 s tier
  (as today).
- Kafka down, seen by the relay: the outbox backoff, 1 s doubling to 60 s, per row (unchanged).
- A send inside librdkafka: its own retries within `message.timeout.ms` (10 s), before the relay sees a failure.

**Warm Godot processes (later, roadmap 8's verifier-cost note) fit this design unchanged.** They change what happens inside
a slot, not what Kafka sees: one warm process per slot instead of one per step; the process timeout kills that process and
the slot starts a fresh one; the watchdog's deadline is per step; processes are recycled after N steps or a memory limit.
What that slice must prove on its own: no state leaks between steps (the same step gives the same verdict and hash warm as
cold, a golden test) and one ruleset per process (which fits slice 9). Faster steps make the per-job commit a larger share
(the stored-offset hybrid of K6 is the switch if it shows) and shrink F8. Order: this slice first, on cold processes, so
each measurement changes one thing.

## 3. Data contracts

**`src/Rpg.Contracts` (names only, no Kafka dependency; `PurityTests` keep it that way).**
```csharp
namespace Rpg.Contracts.Battle;

/// <summary>The verification job topics (spec kafka-jobs 3). Replaces VerifyTopology's queues and routing keys.</summary>
public static class VerifyTopics
{
    public const string Steps = "verify.steps";
    public const string DeadLetter = "verify.steps.dlq";
    public const string VerifierGroup = "rpg-verifier";
    public const string RetryGroup = "rpg-verifier-retry";

    /// <summary>Shortest delay first; each topic holds one delay, so due times are ordered within a partition.</summary>
    public static readonly IReadOnlyList<RetryTier> RetryTiers =
    [
        new("verify.steps.retry.5s", TimeSpan.FromSeconds(5)),
        new("verify.steps.retry.30s", TimeSpan.FromSeconds(30)),
        new("verify.steps.retry.120s", TimeSpan.FromSeconds(120)),
    ];

    public static string Key(Guid runId, int stepNo) => $"{runId:D}:{stepNo}";

    public const string MessageIdHeader = "message-id";    // the outbox row id, kept through retries and dead letters
    public const string AttemptHeader = "x-attempt";       // runner errors so far, int as UTF-8 text
    public const string ReasonHeader = "x-reason";         // on dead letters: ruleset | poison: ... | attempts | genesis_missing | error
    public const string NotBeforeHeader = "x-not-before";  // on retry topics: Unix ms when the job may run again
    public const string TraceParentHeader = "traceparent";
}

public sealed record RetryTier(string Topic, TimeSpan Delay);
```
`VerifyStepJob(RunId, Epoch, StepNo, RulesetVersion, CreatedAt)` is **unchanged** (the message value, `RpgJson`).
`VerifyTopology` is deleted; `VerifyBattleJob` too, under K8.

**Topics** (created at startup; a prefix `Kafka:TopicPrefix`, default empty, is put before every topic and group name, for
e2e):

| Topic | Partitions | Key | Retention | Written by | Read by |
|---|---|---|---|---|---|
| `verify.steps` | 64 (`Kafka:Partitions`) | `runId:stepNo` | 30 days (7 until 2026-12-19) | the outbox relay; the retry consumer | `rpg-verifier` |
| `verify.steps.retry.5s` / `.30s` / `.120s` | 8 each | `runId:stepNo` | 30 days (1 until 2026-12-19) | the worker | `rpg-verifier-retry` |
| `verify.steps.dlq` | 8 | `runId:stepNo` (a poison message keeps its original key) | 30 days (14 until 2026-12-19) | the worker | nobody (inspection, the DLQ gauge) |

Replication factor `Kafka:ReplicationFactor`, 1 locally (one broker); a production setting would be 3 with
`min.insync.replicas=2`, written in the compose comment, not used.

**Client settings (`Rpg.Verification.VerifyKafka`, shared by the API and the worker).**
- Producer: `acks=all`, `enable.idempotence=true`, `message.timeout.ms=10000`, `linger.ms=0` (the relay awaits each confirm before the next job, so a linger only adds delay: user, 2026-11-29), `compression.type=none`
  (jobs are about 200 bytes).
- Main consumer: `enable.auto.commit=false`, `auto.offset.reset=earliest`, `partition.assignment.strategy=cooperative-sticky`,
  `max.poll.interval.ms=300000` (default; never reached, K3), `session.timeout.ms=10000` and
  `heartbeat.interval.ms=3000` (how long a crashed worker's partitions wait before moving, K7, measured in 5.3 C),
  `group.instance.id` from `Verifier:InstanceId` (static membership, K7).
- Retry consumer: the same settings, its own group `rpg-verifier-retry`, **without** `group.instance.id` (dynamic
  membership, K4).
- Producer partitioner set explicitly to `murmur2_random` (the Java client's default) everywhere, so the stale-step
  sweeper can compute which partition a step's key lands on (F20).
- Fetch: `fetch.min.bytes=1` (the broker answers as soon as one job exists) and `fetch.wait.max.ms=100`, so pickup on a
  pull-based consumer is compared fairly with RabbitMQ's push (5.3).

**Configuration.** `Kafka:BootstrapServers` (replaces `RabbitMq:Uri` in the API and the worker), `Kafka:TopicPrefix`,
`Kafka:Partitions`, `Kafka:ReplicationFactor`. `Verifier:Segment:Concurrency` keeps its meaning (slots per worker).
`infra/.env.example` loses the RabbitMQ user and password.

**Cutover.** Jobs published to RabbitMQ but not consumed when the branch deploys are not carried over; the sweeper
(F20, 4.1) writes them again: their Kafka partitions are quiet because the jobs were never there. Locally, draining the
worker before the switch avoids the wait.

**Message evolution.** The value stays `VerifyStepJob` JSON read by a tolerant reader (unknown fields ignored, as
`RpgJson` does today); a change that is not additive gets a new topic, never a new meaning on the old one. The contract
golden test (6) pins the shape.

**Security.** Local only: the broker binds to 127.0.0.1 with no authentication, as RabbitMQ did. A shared deployment needs
SASL/SCRAM or mTLS and ACLs (the relay may only write `verify.steps`, the worker may read it and write the retry and
dead-letter topics); written as a compose comment, not built.

**Postgres.** Two columns on `run_steps` for the sweeper's backoff: `requeued_at timestamptz` and `requeues int NOT NULL
DEFAULT 0` (4.1). A step redrive sets `requeued_at` too (not `requeues`, so the sweeper's backoff is untouched): the
pickup delay of a job written again is timed from that write (5.1). No new table. Migration `0015_outbox_kafka.sql` adds them, and: the destination check becomes
`destination = 'kafka'`; unpublished rows move (`destination 'rabbit' → 'kafka'`, topic `segment → verify.steps`), published
rows keep their history under a relaxed check (`destination IN ('rabbit','kafka')`, `'rabbit'` allowed only with
`published_at` or `dead_lettered_at` set). `OutboxDestination.Rabbit` becomes `OutboxDestination.Kafka`; the outbox redrive
accepts `kafka` or nothing.

**Redis.** N/A: no key, TTL or lock changes; the transport never touched Redis.

## 4. Failure modes

Replay mismatches are untouched: a verdict with `errorCode` 2002 in Postgres, never a transport error or an HTTP status.

| # | What happens | Answer | Test |
|---|---|---|---|
| F1 | The relay produces a job twice (crash between the delivery report and the mark) | Same key, so same partition: the second copy is read after the first committed and sees a decided step → `duplicate`, one verdict, one settlement | `KafkaJobTests.ADuplicateJob_IsOneVerdictAndOneSettlement` (**scenario 1**) |
| F2 | The worker dies after the Postgres commit, before the offset commit | The partition goes to another member (or the restarted worker) at the last committed offset; the job is read again → `duplicate` | `KafkaJobTests.KilledAfterCommit_BeforeOffsetCommit_NoDoubleReward` via `StepProcessor.AfterCommit` (**scenario 2**) |
| F3 | Kafka down during uploads | Uploads commit; the produce fails within 10 s; rows back off per key; `rpg_outbox_oldest_unpublished_age` rises; afterwards every step is verified and settled once | `KafkaRecoveryTests.KafkaDownDuringUploads_EveryStepVerifiedOnce` (container paused and resumed) and e2e `outbox_kafka_down` (**scenario 3**) |
| F4 | Kafka goes down while a job runs | The verdict commits in Postgres; the offset commit fails; the job is read again later → `duplicate`. A failed retry or dead-letter produce does not commit either, so the message is read again (today's "nack and requeue") | `KafkaJobTests.AFailedOffsetCommit_RereadsTheJobHarmlessly` |
| F5 | A replay longer than `max.poll.interval.ms` | Its partition is paused and the consumer keeps polling: no member leaves, no rebalance | `KafkaJobTests.ALongReplay_DoesNotRebalance` (poll interval set to 10 s, a fake runner taking 20 s, no revocation seen) |
| F6 | A rebalance during a job (a worker joins or leaves) | Cooperative-sticky revokes only moved partitions. A job whose partition moved finishes, skips its offset commit (it no longer owns the partition) and the new owner reads it → `duplicate` | `KafkaJobTests.ARebalanceMidJob_RerunsItHarmlessly` (a second consumer joins while the fake runner holds a job) |
| F7 | The worker process crashes mid-job (no commit at all) | A crashed **Godot child** is not this case: the worker sees a runner error and retries (F11). A crashed **worker** that restarts (`restart: unless-stopped`) rejoins under its static id and takes back its partitions at once; the job runs again from the start. One that does not come back loses its partitions after `session.timeout.ms` (10 s). Against RabbitMQ: it requeues at once when the OS closes the socket, but a lost machine waits for its heartbeat timeout too (60 s default). Measured in 5.3 C | `KafkaJobTests.ACrashedWorker_ItsJobRunsOnAnotherMember` (no restart: moved within the session timeout); `KafkaJobTests.ARestartedWorker_TakesBackItsPartitions_WithoutARebalance` |
| F8 | One slow job | Holds up only the jobs behind it in its own partition; the other slots keep taking from other partitions. **A cost against RabbitMQ**: measured as the pickup delay's tail (5.2) | `KafkaJobTests.ASlowJob_BlocksOnlyItsPartition` (two partitions, one held, the other's jobs still verified) |
| F9 | A poison message (unreadable value) | Produced to the DLQ with `x-reason=poison: unreadable step job` and the original key, then committed: the partition moves on | `KafkaJobTests.APoisonMessage_IsParked_AndThePartitionMovesOn` |
| F10 | An unknown step, a ruleset this worker does not accept, too many runner errors, a missing genesis | As today: the step is marked in Postgres (`dead_lettered_at`, reason) and the job goes to the DLQ with its reason | `KafkaJobTests.APermanentlyFailingStep_EndsInTheDeadLetterTopic_WithItsReason` |
| F11 | A runner error | Produced to the tier for its attempt (5 s, 30 s, 120 s), held until due, back on `verify.steps` | `KafkaJobTests.ARunnerError_ComesBackThroughTheShortestRetryTopic` (comes back after ≥ 4.5 s, as today's F8) |
| F12 | The worker restarts while a retry waits | The tier consumer resumes from its committed offset and waits for the head's due time again: no loss, no early run | `KafkaJobTests.ARetryWaitingAcrossARestart_RunsOnceWhenDue` |
| F13 | Duplicate retry (the re-produce succeeded, its commit failed) | Two copies of the job in one partition, in sequence: the second is `duplicate`, or if the step is still Pending after a second runner error, it counts one more attempt (bounded by `MaxAttempts`, as today) | covered by F1's assertion on a duplicated retry message |
| F14 | The configured partition count differs from the topic's | The topic's count is the truth and no service changes it; fewer than configured logs a warning ("verify.steps has N partitions, configured 64": slots beyond N stay idle). Growing the topic by hand is safe (K2) | `KafkaTopologyTests.APartitionMismatch_WarnsAndKeepsTheTopic` |
| F15 | A topic is missing at produce time | Created at startup; if still missing (deleted by hand) the produce fails and the relay retries it as transient. **Never recreated after startup** (user, 2026-11-29): a quiet recreate would hide the deletion, and the jobs that were in it are lost either way (F20's case). The partition gauge reads 0, the API logs an error naming the topic, and `VerifyTopicMissing` alerts; readiness stays up (uploads still commit). Once an operator recreates the topic, the waiting jobs go out | `KafkaTopologyTests.MissingTopics_AreCreatedAtStartup_AndASecondStartupIsANoOp`, `KafkaTopologyTests.ATopicDeletedByHand_IsNotRecreated_TheJobWaits_AndGoesOutOnceAnOperatorRecreatesIt` |
| F16 | A message too large | `MsgSizeTooLarge` is permanent: the outbox row is dead-lettered at once (jobs are ~200 bytes; this is a guard) | `OutboxTests.AnOversizedJob_IsDeadLetteredAtOnce` |
| F17 | Unpublished `rabbit` rows at deploy | Migration 0015 moves them to `kafka`; they are published after the deploy | `MigrationTests.UnpublishedRabbitRows_MoveToKafka` |
| F18 | Graceful stop | No new fetches; running jobs finish within `Verifier:ShutdownGrace`; their offsets are committed; the consumer closes. As a static member it does not leave the group: a restart takes its partitions back at once, a stop that does not come back hands them over after the 10 s session timeout (K7) | `KafkaJobTests.AGracefulStop_FinishesAndCommits` |
| F19 | A slot stuck outside Godot (a call that never returns) while the poll loop and heartbeats stay healthy | The poll loop's watchdog sees the slot past its deadline: marks the worker unready, lets the other slots finish, commits their offsets and exits non-zero; the restart takes the partitions back and the stuck job runs again (the step guard makes it harmless). The watchdog cannot kill a Godot child: the consumer holds no handle to it, and each Godot run already has its own process timeout (90 s, the whole tree killed), so a slot stuck past that is stuck outside Godot (user, 2026-11-29). RabbitMQ's equivalent is `consumer_timeout` (30 min default) | `KafkaJobTests.AStuckSlot_TripsTheWatchdog_AndTheJobRunsAgain` (a fake runner that never returns) |
| F20 | A job that never reaches a worker: retention expired while workers were down (30 days), the broker lost data (one replica locally), or jobs left in RabbitMQ at the cutover | **Postgres is the record, not the topic.** The sweeper is not a queue: it acts only when a job is provably gone from Kafka, never because a backlog is long. Rule in 4.1 | `StaleStepTests` (6) |
| F21 | The verifier group sits idle long enough for the broker to forget its committed offsets | Not a loss and not F20's case: `auto.offset.reset=earliest` sends the group back to the oldest message still kept, so jobs are read again and the step guard makes the repeats harmless. (`latest` would skip every unread job, which is why it is not used.) F20 is needed only where a job is gone from everywhere: retention, broker data loss, the cutover. RabbitMQ never needed F20 because it keeps a message until it is acknowledged; Kafka deletes by time | `KafkaJobTests.ExpiredGroupOffsets_RereadFromEarliest_Harmlessly` (offsets deleted with the admin client, the group restarted) |

### 4.1 The stale-step sweeper (F20)

A BackgroundService in the API with a lease (one sweeper at a time), every minute. A step is **written again** only when
all of these hold:
1. It is Pending, not dead-lettered, in its run's current epoch, and the run is Active or Verifying.
2. It is older than `Verify:StaleStepMinAge` (10 min: longer than a full retry hop, 120 s, plus a replay, 90 s, with
   room to spare), and no unpublished outbox row exists for it.
3. **Every partition that could hold a copy of its job is quiet, on two sweeps in a row.** The sweeper computes, from the
   step's key and the producer's partitioner (`murmur2_random`), its partition in `verify.steps` and in each retry topic.
   Each must have no work: end offset minus `max(committed offset, oldest kept offset)` is 0 for its group. A job that is
   waiting, running (not yet committed), or held in a retry tier always leaves its partition non-quiet, so a backlog of any
   size is never mistaken for a loss. A job moving between topics leaves both quiet only for milliseconds, which two
   sweeps a minute apart cannot both see.
4. Its last rewrite (`run_steps.requeued_at`) is older than its backoff: 10 min, doubling per rewrite
   (`run_steps.requeues`), capped at 6 h. A guard against a bug in rule 3, not part of the normal path.

The rewrite is the step redrive done automatically: a fresh job in the outbox, in one transaction under the run row lock,
counted in `rpg_stale_steps_requeued_total`, capped per pass. It covers retention loss (the oldest kept offset moved past
the job), broker data loss or a recreated topic (offsets out of range), and the cutover (the job is in RabbitMQ, which is
gone). **Known property:** under sustained saturation a busy partition may stay non-quiet for a long time, so a lost job
there is recovered only once its partition drains; the stairs gate slows uploads when verification falls behind, so it
does drain.

**Acceptance scenarios** (root `CLAUDE.md`). 1, 2 and 3 are moved to Kafka as above, and their wording in `CLAUDE.md`
changes: scenario 2 "worker killed after the DB commit, before the offset commit", scenario 3 "Kafka down during uploads".
4 (Redis flushed) and 5 (tampered log → 2002) are unchanged and keep passing on Kafka (their e2e scenarios run on it).
6 is slice 9. 7 is the baseline below; its full Grafana demo stays in slice 8.

## 5. Observability and the baseline

### 5.1 Metrics

Existing and unchanged: `rpg_step_jobs_total{result}`, `rpg_step_duration_seconds{kind}`, `rpg_step_queue_wait_seconds`
(creation to verdict), `rpg_steps_pending`, `rpg_step_oldest_pending_age_seconds`, `rpg_outbox_*`, `rpg_redrives_total`.
The pending and age gauges come from Postgres, so they read the same before and after the swap: they are the comparison.

New (none carries a run, step, item or player id):

| Metric | Type | Where | Labels | Meaning |
|---|---|---|---|---|
| `rpg_step_pickup_delay_seconds` | histogram [0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10, 30, 60, 120, 300] | worker | `attempt` = `first` \| `retry` | Step `created_at` (or `requeued_at`, when the sweeper or a redrive wrote the job again) to a slot starting the job: outbox, broker and backlog, without Godot time. A postponed job (Postgres down) keeps its `x-attempt`. **Added in the baseline commit, on RabbitMQ.** |
| `rpg_verify_consumer_lag` | gauge | API monitor | `topic` (`steps`, `retry`) | Sum over partitions of end offset minus the group's committed offset |
| `rpg_verify_dlq_messages` | gauge | API monitor | — | Messages in `verify.steps.dlq` within retention. **Since spec `economy-split` (review, user 2026-12-06): undecided steps with `run_steps.dead_lettered_at` set, from Postgres** (the topic's offsets counted commit markers and redriven messages; it is kept for inspection only), and a lag of 2 or less counts 0 when a `read_committed` peek finds nothing left (commit markers) |
| `rpg_kafka_rebalances_total` | counter | worker | `event` = `assigned` \| `revoked` \| `lost` | Partition assignment changes |
| `rpg_kafka_paused_partitions` | gauge | worker | — | Partitions paused right now (a running job each, or slots full) |
| `rpg_verifier_busy_slots` | gauge | worker | — | Slots running a job right now; e2e's `worker-stop` waits for one (added at implement time: a paused partition alone does not prove a running job) |
| `rpg_kafka_partitions` | gauge | API monitor | `topic` | Partitions each job topic has (F14) |
| `rpg_slot_watchdog_trips_total` | counter | worker | — | Slots past their deadline (F19) |
| `rpg_stale_steps_requeued_total` | counter | API | — | Jobs the sweeper wrote again (F20) |
| `rpg_kafka_commit_failures_total` | counter | worker | — | Offset commits that failed (F4, F6) |
| `rpg_retry_hold_seconds` | histogram | worker | `tier` (`5s`, `30s`, `120s`) | Time a retry message actually waited, against its tier's delay |
| `rpg_step_outside_godot_seconds` | histogram [0.005 ... 5] | worker | — | A job that ran Godot: its time in the processor outside the Godot process (Postgres reads, the verdict transaction). **Added 2026-12-01** (5.4: the per-job gap was only derived) |
| `rpg_slot_handback_seconds` | histogram [0.005 ... 5] | worker | — | A job ended in its slot to the poll loop done with it: offset committed, sought, the partition resumed or held (or the job set to be read again). Added 2026-12-01 |
| `rpg_slot_idle_seconds` | histogram [0.005 ... 60] | worker | — | A freed slot to its next job starting; each start is paired with the oldest freed slot, and slots free at startup record nothing. Includes time with no job waiting, so it is read beside the backlog. Added 2026-12-01 |

**Changed 2026-12-01:** `rpg_step_duration_seconds` gets buckets 0.5, 1, 1.5, 2, 2.25, 2.5, 2.75, 3, 3.5, 4, 5, 7.5, 10, 20, 40,
90 (were 0.5, 1, 2, 5, 10, 20, 40, 90, which put nearly every step between 2 and 5 s; 5.4). A slot's time per job is then
Godot (`step_duration`) + `step_outside_godot` + `slot_handback` + `slot_idle`, each measured.

Removed: `rpg_verify_queue_depth{queue}`. Its Grafana panels (both dashboards) move to `rpg_verify_consumer_lag` and
`rpg_verify_dlq_messages`; new panels for rebalances and paused partitions on `run_verification.json`.

**Alerts** (`infra/prometheus/alerts.yml`, a new group `verification`):
- `VerifyLagGrowing`: `rpg_step_oldest_pending_age_seconds > 120` for 5 m (from Postgres, so it fires whatever the
  transport, also when the relay is stuck).
- `VerifyDeadLetters`: `increase(rpg_step_jobs_total{result="dead_letter"}[10m]) > 0`.
- `VerifyTopicMissing`: `min(rpg_kafka_partitions) == 0` for 1 m (a job topic deleted after startup; F15: the API never
  recreates it, an operator does).
- `VerifyWatchdogOrSweeper`: `increase(rpg_slot_watchdog_trips_total[10m]) > 0 or increase(rpg_stale_steps_requeued_total[10m]) > 0`
  (either means something was lost or stuck and recovered on its own; worth a look).

**Traces.** `traceparent` rides the Kafka headers as it rode the AMQP headers: upload → `outbox.publish` (producer span) →
`verify.step` (consumer span) → Npgsql, one trace.

### 5.2 What is measured

The same workload on `main` (RabbitMQ, before any transport change) and on this branch (Kafka):

| Number | Source | Why it matters |
|---|---|---|
| Pickup delay p50 / p95 / p99 | `rpg_step_pickup_delay_seconds` | The transport's own cost, free of Godot time; the head-of-line tail (F8) shows here |
| Time to verdict p50 / p95 / p99 | Postgres: `run_steps.verified_at - created_at` over the workload's runs (exact) | What the player waits for at the stairs |
| Throughput at saturation | Postgres: steps verified per minute while `rpg_steps_pending` > 0 | Whether Kafka's slot model wastes worker time |
| Backlog peak and drain time | `rpg_steps_pending` (max; peak to zero) | Spike and recovery (scenario 7's shape) |
| Recovery after a worker crash | profile C: worker kill to the first verdict of its in-flight step | F7: restart time with static membership, against RabbitMQ's requeue |
| Run wall-clock p50 / p95 | the bots' reports | The player-facing total |
| Step count and step duration p50 / p95 | Postgres, `rpg_step_duration_seconds` | Shows the two workloads were comparable |

Floor seeds come from the server (an HMAC over a random run id), so two workloads never replay identical runs. Same run
count, party, run and policy make them comparable in distribution; the pickup delay is free of step length by
construction, so it is the headline comparison.

### 5.3 The workload

A new watched tool, **`tools/load_baseline.sh`** (spec dev-tools style; every process through `tools/watch.sh`):
1. Starts the local stack with `tools/dev_stack.sh` (API on :5000, one verifier worker, `Verifier:Segment:Concurrency=2`,
   the real headless Godot, the real content).
2. Launches `dev_run.tscn -- --server http://127.0.0.1:5000 --player load-<stamp>-<n> --commands tools/load_commands`
   processes running a fixed script: `new demo.character.warrior,demo.character.cleric,demo.character.ranger,demo.character.arcanist
   run=demo.run.descent`, `wait run`, `loadplay <limit>`, `wait ended 900`. The balance gate draws a party per seed, so the
   workload fixes this one (user, 2026-11-29). `loadplay` (in `tools/load_commands/`, outside the game) repeats `autorun
   policy=smart` across the stairs: in server mode `autorun` returns at each stairs while the next floor's seed waits for the
   verification gate
   (the commands e2e `full_run` already uses; the party is the balance gate's smart four-member party, fixed in the
   script). Muted (`RPG_MUTE`), headless.
3. Writes `build/load/<stamp>-<transport>-<profile>.json` (git-ignored, beside `build/dev-stack`) with the 5.2
   numbers, computed by `tools/load_report.py` (Postgres for the exact figures, the worker's `/metrics` for the histograms),
   and a short text summary.

Profiles (R runs, P at once; R and P are calibrated once on RabbitMQ so that B saturates the two worker slots, then fixed
for both transports and written into 5.4):
- **A steady:** R runs, P at a time, a new one starting as one ends.
- **B spike:** R runs started within 10 s.
- **C worker crash:** profile A; at minute 2 the worker is killed (process tree, no graceful stop) and started again at
  once (as the restart policy would). On RabbitMQ the unacked jobs come back when the socket closes; on Kafka the restarted
  static member takes its partitions back (F7). Variant **C2** does not restart it and runs a second worker instead: its
  partitions move after the 10 s session timeout.

**Fairness rules (F).**
- Each profile runs **3 times** on each transport; 5.4 reports the median and the range.
- The bot count is kept low enough that the **worker slots are the bottleneck**, not the machine: in profile B the slots
  are busy most of the time while the bots are not starved for CPU (both recorded).
- The machine is recorded (CPU, cores, RAM, Docker's limits), and both transports run on it with nothing else running.
- Kafka's fetch settings are named (3: `fetch.min.bytes=1`, `fetch.wait.max.ms=100`) so the pull-based pickup is not
  penalised by a default.

The bot is excluded from the player build (memory: bots play the real build headless), so this runs from the editor
project, as e2e does.

### 5.4 Results

Measured 2026-11-29/30 overnight, R=4, P=2, 3 passes per profile, one worker with 2 slots (C2: two workers). Machine:
AMD Ryzen 7 9800X3D (8 cores, 16 logical), 31 GB RAM, Docker 16 CPUs / 15.2 GiB, nothing else running. RabbitMQ: the
build at `f0ad414` plus the uncommitted workload tool, from a binary snapshot (`build/load/bin-rabbit/`); Kafka: this
branch. Each transport on a fresh database of its own (`rpg_load_rabbit`, `rpg_load_kafka`). Raw reports:
`build/load/2026113*-*.json` (git-ignored). Cells are the median of 3, the range in brackets; times in seconds. Verdict
p99 is not reported by the tool (p50 / p95 only).

| Transport | Profile | Steps | Pickup p50 / p95 / p99 | Verdict p50 / p95 | Steps/min | Backlog peak / drain | Crash recovery | Run wall p50 / p95 |
|---|---|---|---|---|---|---|---|---|
| RabbitMQ | A | 866 [846-898] | 33 [32-36] / 79 [58-93] / 112 [95-115] | 34 [34-37] / 67 [58-72] | 52.3 [51.8-52.7] | 75 [58-80] / 655 [177-728] | | 484 [470-511] / 494 [485-538] |
| RabbitMQ | B | 919 [859-948] | 91 [89-99] / 256 [250-275] / 291 [290-295] | 94 [88-106] / 145 [143-171] | 52.2 [52.1-52.3] | 151 [141-169] / 369 [233-418] | | 1008 [922-1041] / 1046 [955-1081] |
| RabbitMQ | C | 858 [818-944] | 35 [31-37] / 60 [59-98] / 107 [104-116] | 36 [33-38] / 61 [60-73] | 52.3 [51.8-52.4] | 77 [66-78] / 620 [124-704] | 5.8 [5.8-5.9] | 489 [460-526] / 496 [472-542] |
| Kafka | A | 908 [853-916] | 25 [23-25] / 82 [73-96] / 112 [111-115] | 27 [25-27] / 66 [66-79] | 48.8 [46.8-48.9] | 74 [64-90] / 245 [157-854] | | 563 [537-575] / 599 [581-601] |
| Kafka | B | 872 [862-880] | 39 [37-39] / 116 [115-126] / 239 [233-265] | 39 [38-40] / 113 [113-122] | 47.8 [45.9-48.7] | 109 [103-120] / 568 [206-712] | | 1039 [1006-1051] / 1104 [1064-1120] |
| Kafka | C | 900 [826-928] | 26 [23-27] / 97 [60-98] / 115 [108-116] | 27 [25-29] / 76 [62-78] | 47.2 [47.2-48.2] | 76 [76-86] / 719 [133-776] | 5.7 [5.7-5.8] | 587 [516-611] / 613 [536-633] |
| Kafka | C2 | 846 [810-910] | 21 [20-22] / 68 [63-86] / 110 [109-113] | 22 [21-24] / 64 [63-71] | 51.3 [51.0-52.3] | 72 [68-72] / 119 [108-701] | 1.6 [0.1-1.8] | 491 [476-554] / 535 [524-588] |

Every pass: all steps decided, none retried, none dead-lettered, none left pending. Two runs lost (one Kafka A, two
RabbitMQ B passes) are game outcomes, not transport errors.

**Step time and the slot ceiling (checked 2026-12-01).** The worker times only the Godot process of a step
(`rpg_step_duration_seconds`; not the Postgres reads, the verdict transaction or the broker work around it). Its exact
mean (the histogram's sum over its count, every step of every pass counted) is **2.25-2.29 s on RabbitMQ and 2.24-2.31 s
on Kafka**: the same Godot work on both. An earlier draft gave "p50 3.5 s": that figure is an artifact, not a duration.
The histogram's buckets are 2 s and 5 s, nearly every step falls between them, and interpolation returns the midpoint on
every pass. With 2 slots the ceiling is 2 x 60 / 2.27 s, about **53 steps/min**. RabbitMQ reaches 98-99 % of it in every
pass (A-C); Kafka reaches 87-93 % (A-C). C2 does not fit this check: it has 4 slots only until the
first worker is killed at minute 2 (not restarted), then 2.

**Derived, not measured:** the time a slot spends per job outside the Godot process while a backlog stands, computed as
2 x 60 / (measured steps/min) - (mean Godot time). It is **0.02-0.04 s on RabbitMQ and 0.19-0.35 s on Kafka** (pass
medians 0.19 / 0.23 / 0.28 s in A / B / C). The worker has no timer around this gap, so what it is made of is a hypothesis,
not a finding: the per-job offset commit, seek, resume and next fetch (K3), and a slot left idle while the next waiting
jobs sit on partitions already paused behind a running job. Nor is it measured how much of the 2.27 s is Godot booting
and loading content rather than replaying (estimate: most of it; roadmap 8's warm-process note).
**Since 2026-12-01 the worker times the gap** (5.1: `step_outside_godot`, `slot_handback`, `slot_idle`, and finer
step buckets), so the next pass measures what is derived here; the RabbitMQ side cannot be re-measured the same way.

**The difference.** Kafka verifies about 7 % fewer steps per minute at saturation (48.8 against 52.3 in A, 47.8 against
52.2 in B), which is the derived per-job gap above, and the steady run takes about 16 % longer at the median (563 s against
484 s). Why the run time grows more than the throughput falls is not measured either; a likely part is the stairs gate
waiting on the slowest of a floor's steps, which the 64 partitions spread where RabbitMQ's single FIFO queue finishes
them together.
The verdict times are exact, not bucket estimates: each is a step's `verified_at - created_at` from Postgres, and the
report takes percentiles over those per-step values (checked 2026-12-01 by recomputing every pass with `percentile_cont`
in SQL: all 21 passes match to the hundredth). Kafka's p50 is lower than RabbitMQ's in every pass, not only at the median
(A 24.5-27.2 s against 33.8-37.0 s; B 37.6-40.3 s against 87.5-106.4 s).
The exact time to verdict is shorter on Kafka at the median (A 27 s against 34 s, B 39 s against 94 s) and its tail is
not worse (p95: A 66 s against 67 s, B 113 s against 145 s), so the measured cost is throughput, not head-of-line blocking:
neither the Parallel Consumer pattern nor more slots is called for by these numbers (K3, open question on slots).

**Caveats.** Pickup comes from the worker's histogram (buckets 10, 30, 60, 120, 300 s) and is interpolated inside a
bucket, so its p95 / p99 are coarse and can exceed the exact verdict figures; the comparison above uses the verdict times
(Postgres timestamps). The workload is closed-loop (a bot waits at the stairs for its floor's verdicts), so pickup reflects the
order jobs are served in as much as the transport. Drain time varies too widely between passes (100-850 s) to compare;
it depends on when the last run's tail ends. Crash recovery is measured as the first verdict, after the kill, of any step
created before it: in C that is the worker's restart (about 5.8 s on both, so static membership costs nothing over
RabbitMQ's requeue), and in C2 it is the surviving worker's next verdict (1.6 s), not the 10 s session-timeout handover of
the killed worker's partitions, which this number does not isolate.

## 6. Test plan

**Contracts (`tests/Rpg.Contracts.Tests`).**
- `VerifyTopicsTests`: the topic, group and header names and the key format as golden strings (a rename breaks the
  deployed consumers: it must be deliberate); the retry tiers are 5 s, 30 s, 120 s in order and their topics are distinct.
- `PurityTests`: `Rpg.Contracts` references no `Confluent.*` (and still no game logic). The old `RabbitMQ` guard goes.
- `RepoDocsTests`: unchanged rule (CLAUDE.md under 24 KB) after its rows change.

**API (`tests/Rpg.GameServerApi.Tests`, Testcontainers: `Testcontainers.Redpanda` with the pinned image).**
- `OutboxTests`: a step job is produced to `verify.steps` with its key, `message-id` and `traceparent`, then marked; a
  relay crash between report and mark produces it again with the same `message-id`; F16 oversized → dead-lettered.
- `KafkaRecoveryTests` (replaces `RabbitRecoveryTests`): F3, the broker container paused during uploads and resumed.
- `KafkaTopologyTests`: F14, F15; topics created with the configured counts; startup twice is a no-op.
- `MigrationTests`: F17; the 0015 check constraint refuses a new `rabbit` row.
- `RedriveTests`: the outbox redrive with `destination=kafka`; `rabbit` is refused (400).
- `StaleStepTests` (F20, 4.1): a step whose job was deleted from the topic is written again and verified once; a step
  whose job is waiting in a long backlog, running in a slot, or held in a retry tier is left alone however old it is; a
  quiet partition seen on one sweep only is not enough; a step with an unpublished outbox row, a dead-lettered step and a
  step of a voided epoch are left alone; a second rewrite waits for the backoff.
- `PartitionerTests`: the sweeper's computed partition equals the partition the broker reported for the same key, for
  every job topic (the producer and the sweeper must agree).
- `HealthTests`: readiness reports Kafka (the `RabbitMqConnection` health check becomes a Kafka metadata check).
- `RunVerifyTests`, `WalletTests`, `CardCollectionTests`, `AccountSessionTests`: their RabbitMQ fixtures move to the
  Kafka fixture; assertions unchanged.

**Worker (`tests/Rpg.VerifierWorker.Tests`, fake `IGodotProcess` where timing matters).**
- `StepConsumerTests` moved to Kafka: a produced job is verified and the lag reaches 0; F9, F10, F11.
- `KafkaJobTests`: F1, F2, F4, F5, F6, F7, F8, F12, F18, F19, F21, and the ordering test **"a run's steps are verified in parallel
  across partitions and joined by the aggregator"** (several steps of one run on different partitions, two slots, verdicts
  out of order, the verified prefix advances only over contiguous verified steps).
- `RetryHoldTests`: the tier consumer never re-produces before `x-not-before` and re-produces within 1 s after it.

**e2e (`tools/e2e.sh`, `client-godot/tests/e2e/`).** Every scenario that runs the worker now runs on Kafka with its own
topic prefix and consumer group (`e2e_<stamp>_<name>.`), its topics created at setup and deleted at teardown, and
`Kafka__Partitions=4` and `Kafka__RetryPartitions=2` (so parallel scenarios do not create hundreds of partitions on the
shared broker; the test brokers run with auto-create off, like compose). `rabbit-stop` and
`rabbit-start` become `kafka-stop` and `kafka-start` (a scenario that stops the shared broker runs alone, as today);
`outbox_rabbit_down` becomes `outbox_kafka_down`. The "unacknowledged" check before a worker stop reads the group's lag
instead of `rabbitmqctl list_queues`. All e2e scenarios pass.

**First step of `/implement`: the Redpanda probe (E).** Before any design leans on them, a short test against the
pinned Redpanda image checks: static membership (a restarted member with the same `group.instance.id` gets its
partitions back without a rebalance), cooperative-sticky with `Confluent.Kafka`, that a 10 s `session.timeout.ms` is
inside the broker's allowed range, that `Testcontainers.Redpanda` exists for .NET at the pinned version, and whether the
broker advertises the share-group APIs (`ShareGroupHeartbeat`; recorded only, 0.1). Results go
into this spec. If static membership is not supported, K7 falls back to the 10 s session timeout alone (a restarted
worker's partitions then wait up to 10 s) and F7's tests change with it; anything else unsupported stops the slice for a
decision.

**Probe results (2026-11-29, Redpanda v26.2.7 in Docker, Confluent.Kafka 2.16.0, librdkafka bundled).** Nothing unsupported;
the slice goes ahead as specified.
- Static membership works: two static members on a 4-partition topic; one closed and a new client with the same
  `group.instance.id` started: it held its old partitions [0, 2] again **203 ms** after the restart, and the other member saw
  no revocation or assignment at all.
- Cooperative-sticky works with Confluent.Kafka: assignments arrive incrementally (the surviving member received only the moved
  partitions [2, 0] on top of its own).
- `session.timeout.ms=10000` is inside the broker's range (`group_min_session_timeout_ms` 6000, max 300000). A member disposed
  without a restart had its partitions moved after **10.26 s**.
- `Testcontainers.Redpanda` exists at 4.16.0 (the version of the other Testcontainers modules); pinned.
- Share groups: the broker's ApiVersions lists 46 APIs and none of ShareGroupHeartbeat (76), ShareGroupDescribe (77),
  ShareFetch (78), ShareAcknowledge (79), nor KIP-848's ConsumerGroupHeartbeat (68). Recorded only (0.1).

**Godot.** No Godot code changes; `tools/godot_tests.sh` still runs and passes (the slice counts as done only with both
suites green). No golden changes are expected; if one changes, the slice stops and asks.

**The baseline (5.4)** is a measurement, not a test: its numbers are recorded, not asserted. The tool itself gets a dry
run with R = 2 in the slice's check.

**Docs touched by `/implement`.** `CLAUDE.md` (the GameServerApi, VerifierWorker, infra rows; "RabbitMQ (today)"; the
Battle workflow bullets on the queue and the outbox; acceptance scenarios 2 and 3), `specs/design/system-map.md`,
`specs/run-verify.md` 3.4, `specs/battle-verify.md` 3.3 and 3.6, `specs/settlement-outbox.md` 2.1, `specs/dev-tools.md`
(e2e fault list), `specs/design/target-architecture.md` 8 (the baseline is part of 4i), `specs/roadmap.md` (4i and 8
status). `README.md` progress by goal, without the enterprise mapping.

**Files (expected).**
```
infra/docker-compose.yml                         redpanda service (one broker, auto-create off); rabbitmq removed; verifier env + restart policy
infra/.env.example                               RabbitMQ credentials removed
infra/prometheus/alerts.yml, infra/grafana/...   lag and DLQ panels, the verification alert group
Directory.Packages.props                         + Confluent.Kafka, + Testcontainers.Redpanda; - RabbitMQ.Client, - Testcontainers.RabbitMq
src/Rpg.Contracts/Battle/VerifyTopics.cs         new; VerifyBattleJob.cs (VerifyTopology, VerifyBattleJob) deleted
src/Rpg.Verification/VerifyKafka.cs              new: configs, topic ensure, body, parse, headers; VerifyMessaging.cs deleted
src/Rpg.Verification/Outbox.cs                   OutboxDestination.Kafka
src/Rpg.GameServerApi/Outbox/OutboxSinks.cs      KafkaOutboxSink replaces RabbitOutboxSink
src/Rpg.GameServerApi/Infrastructure/            KafkaConnection (producer + admin, health) replaces RabbitMqConnection
src/Rpg.GameServerApi/Battle/BattleVerifyMonitor.cs   lag and DLQ gauges
src/Rpg.GameServerApi/Migrations/0015_outbox_kafka.sql
src/Rpg.GameServerApi/Ops/RedriveEndpoints.cs    destination kafka
src/Rpg.VerifierWorker/StepConsumer.cs           the Kafka consumer with slots and pausing
src/Rpg.VerifierWorker/RetryRelay.cs             new: the tier consumer
src/Rpg.VerifierWorker/WorkerMetrics.cs          the new instruments
tools/dev_stack.sh, tools/e2e.sh                 kafka in place of rabbitmq
tools/load_baseline.sh, tools/load_report.py     new (first commit, on RabbitMQ)
```

## 7. Open questions

- ~~Whether Redpanda Console joins the compose file~~ Decided 2026-12-05 (user) in spec `game-analytics` G21: it joins, under
  the `observability` profile, on 127.0.0.1:8088.
- F20's minimum age (10 min) and backoff: to confirm against the baseline's retry and backlog timings.
- Whether to lower `max.poll.interval.ms` to about 60 s (the loop polls constantly, so a stuck loop would be caught
  sooner); to check against static membership's behaviour on the pinned client first.
- R and P of the workload: calibrated on the first measurement and written into 5.4 (expected a few dozen runs, a handful
  at a time).
- Whether the measured costs (F7 recovery, F8 tail) call for a follow-up (K3's stronger option, more slots
  per worker): decided from the numbers in 5.4, not now.
