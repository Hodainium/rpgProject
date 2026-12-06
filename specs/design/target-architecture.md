# Target architecture: services, their data, and how they talk (2026-11-29)

Design intent, not a slice spec. Each step below gets its own `specs/<slice>.md` through `/spec` before any code.
Today's system is the modular monolith that `CLAUDE.md` describes; this is where it goes next.

## 1. Decision and premise

**Premise, stated on purpose: each service is modelled as owned by a separate team**, with its own database, its own
deploys and its own on-call. Under that premise the system splits into the services of section 3, and Kafka comes back
as the way facts cross from one owner to another (`specs/design/kafka-decision.md`, "Kafka returns with the service
split").

What the split is for: **ownership and isolation.** A bad migration, a load spike or an outage in one service does not
stop the others, and each can change its schema and deploy on its own.

What it is **not** for: throughput. Contention in today's database is per player (the run row lock, the account advisory
lock `acct:<id>`, each player's wallet row), so the domains do not fight over locks; they share the primary's CPU, disk
and write-ahead log, and Runs is most of that write volume, so a split by domain barely relieves it. Load is answered by
batching (uploads of up to 50 actions, done), connection pooling, read replicas, partitioning with retention (7b) and,
past one primary, sharding by player id (no transaction crosses two players).
Measured 2026-11-29 on the dev database: run snapshots average 9.9 KB (p90 19 KB, largest 27.7 KB), action payloads 93
bytes, battle conditions 1.5 KB, battle logs 0.5 KB. Nothing is large, so no object storage and no document store; the
volume to watch is the number of checkpoints over time (about 30 per run in those short runs), which is retention's job.

**One messaging platform (user, 2026-11-29, on a mentor's advice).** Kafka carries both the facts between services and
the verification jobs; RabbitMQ leaves (slice 4i `kafka-jobs`). The reason is operational: one platform to run, monitor
and upgrade instead of two, in the Kafka-centric style of the target employer. It is a trade, not an upgrade: RabbitMQ
fits jobs better (per-message acks, delayed retries, no head-of-line blocking), so each gap is mitigated (section 6) and
the cost is measured against the RabbitMQ baseline.

## 2. Principles

- **Postgres decides, Kafka moves everything between services.** A player's request is validated against current state
  in the owning service's database (seq order, the stairs gate, epochs, gem balance, the account fence) and committed
  there. Kafka is never where a request is first accepted: a log append cannot refuse a stale seq or an overdraft.
- **Each service publishes only through its own outbox**, written in the transaction of the change. An outbox lives in the
  database of the change it reports; it can never move to another service's database.
- **Each fact comes from the service that owns it.** The Inbox learns about gems from Economy's `GemsCredited`, never by
  guessing from a run fact, because only Economy knows whether anything was paid and how much.
- **Choreography, not orchestration:** services react to facts and publish their own; no coordinator drives the chain.
  The trace id rides every hop (`OutboxMessage.TraceParent` today) so one trace shows verify → Runs → Economy → Inbox.
- **New events, designed for their consumers.** The 18 events removed by `drop-kafka` are not restored from git.
- **Every boundary has a written failure answer** (section 9) and a test (section 10).

## 3. Event store and event bus

A run already is event sourced: a seed plus an ordered log of actions, its state rebuilt by replay, its snapshots
checkpoints. The log is kept in Postgres, and has to be, because Postgres is the **event store** and Kafka the **event
bus**:
1. **Conditional appends.** An upload is accepted only if its seq is the next one and its epoch is current (1102, 1108),
   and a retry must match the stored body. Kafka cannot append "only if this run's last event is N"; its idempotent
   producer removes duplicates of one producer's retries, not a client re-sending in a new HTTP request.
2. **Reads by run.** Resume, the floor digest and every step's input read one run's log or latest checkpoint; Kafka has
   no index by run.
3. **The whole history.** Kafka deletes by time or size, and compaction keeps only the latest value per key; a run log is
   kept whole, and a rollback voids a tail.
4. **One transaction** with the step, the outbox row and the run's state.

Event-sourced systems usually keep their events in a store with "append if the version is still N" (EventStoreDB /
KurrentDB, or Marten, on Postgres) and publish them to a bus. Here every accepted action is published to Kafka through the
outbox (`run.actions`, section 5), so the events are in both places, each for its job.

## 4. Services

| Service | Its one responsibility | Owns | Publishes | Consumes |
|---|---|---|---|---|
| **Keycloak** (identity) | Who the player is | Accounts, credentials, email verification, resets, Google sign-in (identity brokering), realm roles | — | — |
| **Runs** (run authority; today's `Rpg.GameServerApi` minus the economy) | What really happened in a run | Players (by Keycloak id), runs, floors and seeds, the ordered action log, battle sessions, steps, verdicts, epochs, rollbacks, its outbox | Verification jobs, run actions, run facts | Verdicts |
| **Verifier pool** | Replay a step, deterministically | Nothing: stateless, no database access (from 4h) | Verdicts | Verification jobs |
| **Economy** (from `Rpg.Economy`) | What the player owns and earns | Wallets, gem and dust ledgers, reward rules and cycles, completion marks, the card catalog and collection, packs, pity, the account session and version, later a card market; its outbox | Economy facts | Run facts |
| **Challenges** (4j, added 2026-12-06) | What the player completed and what it pays | The challenge catalog and reward rules, progress counters, completions (the main-menu prompts), its outbox (spec `challenges`) | Challenge facts (`ChallengeCompleted`) | Verified run facts (`run.verified`) |
| **Inbox** (4e) | What the player should be told | Notices, read state, admin messages | — | Run facts, economy facts |
| **Analytics** (4b) | How players behave | Its own read store and aggregates, live counters, leaderboards | — | Run actions, run facts, economy facts |

All publishing and consuming above is on Kafka. Verdicts belong to Runs, not to a verification service: they change run
state directly (the stairs gate 1107, rollback with a new epoch, a win becoming Won), and those decisions must be checked
synchronously against the run.

**Stateless verifiers (4h).** Runs builds the `StepRequest` (today `StepStore` does it inside the worker) and puts it on
the job; the worker runs Godot and publishes the verdict; Runs consumes it and applies it in one transaction (step status,
battle verdicts, the `RunAggregator` decision, its outbox), idempotent by step id. The worker count then adds no database
connections, and settlement leaves the worker (Economy settles from run facts). Until 4h, the workers keep reading and
writing Postgres as today and only their transport changes (4i).

## 5. Channels and topics

| Conversation | Channel | Example |
|---|---|---|
| "This happened": a fact, any number of readers, no reply | **Kafka fact topics** | `PrefixAdvanced` → Economy, Analytics, Inbox |
| "Do this job once": one worker, retries, a dead-letter topic | **Kafka job topics** | A step to verify → a verdict |
| "I need an answer now": the answer decides the request | **Synchronous HTTP** | Run start: Runs asks Economy whether the account owns the party, and for the card pool |
| "Who is this?" | **Keycloak tokens**, checked locally against its JWKS | Every request; roles `economy-admin`, `ops-admin` as realm roles |

| Topic | Producer | Content | Key | Consumers |
|---|---|---|---|---|
| `verify.steps` (+ retry and dead-letter topics) | Runs | One job per step | `runId:stepNo` | The verifier pool |
| `verify.verdicts` (4h) | Verifier pool | One verdict per step | `runId` | Runs |
| `run.actions` | Runs | Every accepted action, with its seq and floor | `playerId` | Analytics |
| Run facts | Runs | `RunStarted`, `PrefixAdvanced`, `FloorVerified`, `RunRolledBack`, `RunEnded` | `playerId` | Economy (payouts; a local view of active runs for the dust lock), Analytics, Inbox |
| Economy facts | Economy | `GemsCredited`, `GemsVoided`, `PackBought`, `PackOpened`, `PackRefunded`, `CardDusted`, `CardCrafted`, `PlayerSessionStarted` | `playerId` | Analytics, Inbox |
| `challenge.facts` (4j) | Challenges | `ChallengeCompleted` (a tier completed, with its amount) | `playerId` | Economy (applies the grant, capped), Inbox (the prompt), Analytics |
| Trade facts (later, with a card market) | Economy | `TradeCompleted` | `playerId` | Analytics (price history), Inbox, fraud review |

Rules for every fact topic (fixed in each slice's spec):
- Keyed by player id, so one player's facts arrive in order within a partition.
- Versioned payloads with a compatibility check in CI; old events stay readable.
- Every consumer is idempotent by event id (a processed-events table in its own database, in the transaction of its effect).
- A message a consumer cannot process is retried, then parked on a dead-letter topic; the partition keeps moving and an
  alert fires.
- Consumer lag per group is a metric with a Grafana panel and an alert.
- A read model (Analytics, Economy's run view) can be rebuilt by replaying from the start.

## 6. Verification jobs on Kafka (4i)

**Built 2026-11-29** as spec `kafka-jobs` (the authority for the details below; the baseline numbers are pending).

- **Keyed by step, not by run,** so a run's steps spread over the partitions and are verified in parallel, as in 4a: the
  `RunAggregator` already accepts verdicts in any order and advances the verified prefix only over contiguous verified
  steps, so no job needs per-run order.
- **Many partitions** (the number fixed in the spec, e.g. 64) so parallelism stays above the worker count; adding
  partitions later reshuffles keys, so the number is chosen up front.
- **One job at a time per partition;** the offset is committed after the worker's Postgres commit; the partition is
  paused while Godot runs, so a long replay does not exceed `max.poll.interval.ms` and trigger a rebalance.
- **Retry tiers as topics** (`verify.steps.retry.5s`, `.30s`, `.120s`, as today's 5 s / 30 s / 120 s), then
  `verify.steps.dlq`; the ops redrive (`/admin/steps/redrive`) moves dead-lettered jobs back.
- **Queue age becomes consumer lag** of the verifier group (the `rpg_verify_queue_depth` panel and its alert move to it).
- **Exactly once is unchanged:** Kafka's transactions cover Kafka to Kafka only, so the Postgres commit and the offset
  commit stay two steps, made safe by the guarded step update the worker already has.
- The known costs, measured against the RabbitMQ baseline: a slow job holds up its partition, parallelism is capped by
  partitions, a rebalance pauses work and re-runs in-flight jobs.

Considered and not chosen: **streaming verification** (actions keyed by run to a verifier that keeps each run's Godot
state warm, recovering from the last verified snapshot after a rebalance). It loses parallel steps within a run, and what
it saves (restoring a ~10 KB snapshot) is small; process startup is the real cost, which warm processes fix without it.

## 7. Flows

**A verified boss win pays out.**
1. The verifier verifies the step (a job from `verify.steps`).
2. Runs commits the verdict and the advanced verified prefix, with an outbox row; its relay publishes `PrefixAdvanced`.
3. Economy consumes it and, in one transaction, writes the ledger row, the wallet, the completion mark, its processed-event
   row and its own outbox row; its relay publishes `GemsCredited`.
4. The Inbox consumes `GemsCredited` and writes the notice; Analytics counts both facts.

The split adds the two relay polls (`OutboxOptions.PollInterval`, 250 ms by default) and milliseconds per hop: well
under a second, on top of a replay that already takes seconds. Today's pending → released → voided ledger states move to
Economy: a release arrives as `PrefixAdvanced`, a void as `RunRolledBack`, and a rollback must win over a late release for
the same run.

**A rollback.** Runs commits the rollback (epoch + 1, voided tail, `run_rollbacks` row) and publishes `RunRolledBack`;
Economy voids the run's pending gems and frees their marks, then publishes `GemsVoided`; the Inbox tells the player.

**Run start.** Runs calls Economy synchronously: does the account own this party, what is its card pool, is the session
current. The run starts only on an answer.

**Login and the login reward.** The game logs in with Keycloak (OAuth2 authorization code with PKCE through the system
browser and a loopback redirect), then calls `POST /api/v1/account/session` on Economy. Economy owns the account session
(the 1412 fence protects its card actions), so it pays a seasonal login reward in that same transaction (a reward rule
and cycle like any other, keyed by player, season and day) and publishes `PlayerSessionStarted` for Analytics and the
Inbox. A service never sends itself an event through Kafka to do its own work.

**Dusting during a run.** The run lock needs to know whether a run is active. Economy keeps a local view of active runs
from `RunStarted` / `RunEnded`. That view can be briefly stale; whether that is acceptable for the lock, or the lock needs
a synchronous call to Runs, is decided in the Economy split's spec.

## 8. Order

After 5j3 `overtime-all`:
1. **Load-test baseline** (the first part of slice 8, scenario 7): the monolith on RabbitMQ measured, so every later step
   is compared against numbers. **Folded into 4i** (user, 2026-11-29: no separate slice); the workload is
   `tools/load_baseline.sh` (spec `kafka-jobs` 5.3). Its numbers are **pending** (spec `kafka-jobs` 5.4).
2. **4i `kafka-jobs`: built 2026-11-29** (spec `specs/kafka-jobs.md`): Kafka in (Redpanda), RabbitMQ out; the transport of
   verification jobs swapped and nothing else. The measurement on RabbitMQ and on Kafka (the cost of Kafka's job
   semantics) is still **pending**.
3. **4f `player-auth` on Keycloak.**
4. **4b `game-analytics` as its own service:** the first fact topics and consumers (`run.actions`, run facts), no saga.
5. **4h `economy-split`**, whole (moved first, user 2026-12-06), with the stateless verifiers and `verify.verdicts`: its
   own database, payouts from run facts, economy facts, the run-start call, the run view for the dust lock, the shared
   consumer host and outbox relay; measured again.
6. **4j `challenges`** (added 2026-12-06): the Challenges service, paid through Economy's grant consumer.
7. **4e `player-inbox` as a consumer** of run, economy and challenge facts.
8. Optional: a card market inside Economy (atomic trades, `TradeCompleted` fan-out).

## 9. Failure at each boundary

| What fails | What happens |
|---|---|
| Keycloak down | No new logins; players already logged in keep playing (tokens are checked locally until they expire) |
| Economy down | Run starts are refused (no ownership answer); runs in progress and their verification continue; payouts and card actions wait; the player can still play in local mode (nothing rewarded) |
| Kafka down | Jobs and facts wait in each service's outbox and drain in order when it returns; decisions are unaffected; verification pauses, so the stairs gate (1107) holds players within one floor of the last verified one |
| The verifier pool down | Jobs wait at the group's offset; lag alerts; the stairs gate holds players as above |
| A consumer down or lagging | Its messages wait at its offset; the others carry on; lag alerts; it catches up |
| A poison message | Retried, then parked on a dead-letter topic; the partition keeps moving |
| A duplicate or out-of-order message | Idempotent by event or step id; per-player order within a fact partition; a rollback beats a late release |

## 10. Tests that make it convincing

Each lands with its slice, automated:
- Duplicate delivery of a job or of `PrefixAdvanced` → one verdict, one payout (scenario 1).
- A worker or consumer killed after its Postgres commit, before its offset commit → no double effect (scenario 2).
- Kafka down during uploads → the outboxes hold everything, then every step is verified and settled once (scenario 3).
- A run's steps verified in parallel across partitions, joined by the aggregator.
- A long replay that does not cause a rebalance; a rebalance mid-job that re-runs it harmlessly.
- A rollback before a late release → no gems paid.
- A poison message parked while the partition moves on; the redrive brings it back.
- Analytics wiped and rebuilt by replay → identical aggregates.
- Consumer lag visible in Grafana during a load spike, then recovered (scenario 7), compared with the RabbitMQ baseline.
- Economy down at run start → the documented refusal.

## 11. Open questions (spec time)

- Apache Kafka (KRaft) or Redpanda (4i). Decided in spec `kafka-jobs` K1: Redpanda for now, kept switchable.
- The partition count of `verify.steps` and the consumer settings (4i). Decided in spec `kafka-jobs` K2, K3, K7: 64
  partitions, one job per partition at a time, cooperative-sticky with static membership.
- The analytics store: a separate Postgres database, or a column store such as ClickHouse (4b).
- Economy down at run start: refuse, or allow a core-classes-only run (4h).
- The dust lock's run view: from facts, or a synchronous call (4h).
- Keycloak's Google brokering and email delivery in development (4f).
