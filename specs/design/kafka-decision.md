# Decision record: no Kafka (2026-11-29)

**Decision.** Redpanda (the Kafka API) is removed, and so are the domain events it carried: each one repeated a fact a
table already records, and no service read them. The tables are the record; analytics reads them (through views for a
stable interface). RabbitMQ stays for verification jobs, behind the transactional outbox. Implementation:
`specs/drop-kafka.md`.

## Context

Since slice 4 every domain event (battles verified and rejected, rewards, packs and cards, floors and runs verified,
rollbacks, anti-cheat alerts) went through the outbox to four Redpanda topics. No service ever consumed them; only tests
read them back. The architecture has one Postgres database, and every player-facing decision is validated synchronously
there: sequence gaps and conflicts on upload (1102, 1103), the stairs gate (1107), the gem balance and the account
version on a purchase (1413). Verification is asynchronous through RabbitMQ.

## Every role considered for Kafka, and why each failed

| Role | Why not |
|---|---|
| Analytics pipeline | One reader, and the events did not even carry what analytics needs (characters, moves, items, event decisions come from `run_actions`). The tables can be read directly. Kafka pays off only with several independent readers. |
| An event log in Postgres instead | Every event repeated a table (`battle_sessions`, the ledgers, versioned rule tables, `run_floors`, `runs`). A second copy of the facts only has to be kept in step; views give the stable interface. |
| Anomaly detection | Verification already rejects every cheat that changes an outcome, deterministically, by replay. What is left (action timing, "too perfect" play) rests on client-reported signals with no player baseline. |
| Economy reconciliation | The ledger row, the wallet update and the event commit in one transaction, so a stream cannot drift from them. "Wallet = sum of its ledger" is a SQL invariant. |
| Client telemetry | The game is offline-first. Extra traffic would compete with the floor upload on a bad connection, for data the action log mostly holds already. |
| The verification queue instead of RabbitMQ | A worse queue: a slow job (each is a headless Godot replay) blocks its partition, no per-message ack, no delayed retry tiers, no dead-letter queue; parallelism capped by partitions. |
| Replacing the outbox | Kafka cannot join a Postgres transaction either. Only CDC (which usually still uses an outbox table) or making Kafka the record removes the outbox. |
| Kafka first (event sourcing) | An append cannot validate against current state. Acceptance, the stairs gate and purchases would become eventually consistent, and read-your-writes would be lost. |

## Why one database is right here

- Atomic decisions: the verdict, settlement, ledger, wallet and records commit together, which is what makes exactly-once
  payout simple and testable (acceptance scenarios 1 and 2).
- No transaction spans two players today, so the data shards by player id when one primary is not enough. Scaling is a
  sharding step, not a redesign. (Card trading would change that: a trade across two shards needs an escrow saga, run on
  commands with acks: RabbitMQ-shaped, still not Kafka.)
- `Rpg.Economy` alone owns the wallet, ledger and reward tables: a modular monolith with a clear seam.

## When Kafka comes back

Any one of these:
1. **Separate teams own services with their own databases** and consume the same facts (economy, cards, runs split). The
   one transaction becomes a saga and verified battles become facts several teams read independently. The economy module
   is the seam where the first cut would go.
2. **Volume that does not belong in Postgres**: an always-online mode with client telemetry, or far more players.
3. **Writes far outnumber decisions** and eventual consistency is acceptable.

Then the events are designed for their readers at that time (versioned payloads keyed by player, written through the
outbox in the transaction of the change), not revived from today's unused set.

## Kafka returns with the service split (2026-11-29, later the same day)

**Decision (user).** Trigger 1 is taken, as a stated premise: **each service is modelled as owned by a separate team**
with its own database. The system splits into Keycloak (identity), Runs (run authority), a stateless verifier pool,
Economy, Inbox and Analytics; the design is `specs/design/target-architecture.md`. Facts now cross ownership boundaries
and have several independent readers, so Kafka carries them:
- run facts (`RunStarted`, `PrefixAdvanced`, `FloorVerified`, `RunRolledBack`, `RunEnded`), read by Economy (payouts, a
  local view of active runs), Analytics and the Inbox;
- economy facts (`GemsCredited`, `GemsVoided`, the pack and card facts, `PlayerSessionStarted`), read by Analytics and the
  Inbox.

**What stays as decided above.** Postgres decides, in each service's own database; Kafka is never where a player's request
is first accepted. Each service publishes only through its own outbox. The events removed by `drop-kafka` are not
restored: the new ones are designed for these consumers.

**RabbitMQ leaves too (user, 2026-11-29, on a mentor's advice; slice 4i `kafka-jobs`).** With Kafka a hard dependency,
running a second broker only for verification jobs is a cost of its own, and the target employer's world is
Kafka-centric (Bloomberg open-sourced its own queue, BlazingMQ, in 2023, so "few RabbitMQ" does not mean "no queues"). The
earlier row "the verification queue instead of RabbitMQ" still names the real costs (a slow job holds up its partition,
parallelism capped by partitions, no per-message ack or delayed retry, no built-in dead-letter queue); they are now
mitigated rather than avoided: jobs keyed by step across many partitions (a run's steps stay parallel), the partition
paused during a replay, retry and dead-letter topics, the guarded step update for exactly once. The cost is measured
against the RabbitMQ baseline. How to say it: "I consolidated on one messaging platform; RabbitMQ is the better fit for
jobs, so I mitigated each gap and measured the cost," never "Kafka is better than RabbitMQ."

**Why this is not a contradiction.** Kafka left because nothing was separated: every reader could query the tables and
every decision committed in one transaction. It returns because the split removes both. The reason for the split is
ownership and isolation, never throughput (contention is per player; load is answered by batching, pooling, replicas and
sharding by player).

**Interview line.** "I removed Kafka when it had no reader, and brought it back when facts started crossing ownership
boundaries."

## Consequences

- One broker fewer to run, monitor and explain. The outbox has one job (jobs to RabbitMQ).
- Acceptance scenario 3 becomes "RabbitMQ down during uploads: the jobs wait in the outbox and every step is verified and
  settled exactly once afterwards".
- Two facts that only the events held get a home first: one `run_rollbacks` row per rollback, and the time and reason of a
  voided reward on its ledger row.
- Slice 4b's analytics reads the tables and `run_actions`.

## The interview story

Kept here for the final project guide (2026-11-29, worked out with the user over two sessions).

**The reason, in one sentence.** "My decisions must be synchronous, my asynchronous work is jobs done once rather than
facts read by many, and nothing produces enough volume to need a log, so the database plus a work queue covers it, and
Kafka would have no reader."

**The reason, in three parts.**
1. Every player-facing decision is checked on the spot (uploads in order, the stairs gate, purchases, the account
   fence), so Postgres is the record and Kafka cannot sit in the write path.
2. The work that can wait (verifying a step) is a job done once by one worker with acks, retries and a dead-letter
   queue: a queue's shape. Kafka's shape is one fact read by many independent readers.
3. No fact has several readers and nothing has log-sized volume (the game is offline-first: no telemetry).
"One consumer" alone is not the reason: a queue has one consumer per message by design. What is missing is a fact that
several separate systems read independently.

**The story, about a minute.**
> "I started with Kafka in the design. Every fact went through a transactional outbox to Redpanda, and I built and
> tested the producer side: idempotent, acks=all, keyed by player, a broker outage drained with no lost event. Then I
> looked for readers and none needed it. Analytics could read the tables; anomaly detection would rest on signals the
> client controls; reconciling the wallet is a SQL invariant because the ledger, wallet and event commit together;
> telemetry would compete with the floor upload in an offline-first game. Every event also repeated a table, so I
> removed Kafka and the events with it. The structural reason: one database, every decision validated synchronously, so
> a reward is paid in the same transaction as the battle's verdict. RabbitMQ stays for verification jobs. If economy,
> cards and runs belonged to separate teams with their own databases, that transaction would become a saga and verified
> battles would be facts several teams consume. That is where Kafka earns its place, and my economy module is the seam
> where I would cut."

**Questions to expect, and the answers.**
- *Why not Kafka as the queue?* One slow job (a headless Godot replay) blocks its partition; no per-message ack, delayed
  retries or dead-letter queue; parallelism capped by partitions. Share groups (KIP-932) are new.
- *Couldn't Kafka replace the outbox?* No: it cannot join a Postgres transaction either. Only CDC (which usually still
  uses an outbox table) or making Kafka the record removes it.
- *Why not write to Kafka first and let a worker update SQL?* A request may write to one system only. Kafka first means
  event sourcing: an append cannot validate against current state, so seq checks, the stairs gate and the balance check
  become eventually consistent and read-your-writes is lost. Speed is not the issue (both take milliseconds); the
  conditional write is.
- *Why keep the outbox?* RabbitMQ cannot join the transaction, so the step and its job commit together and the relay
  delivers at least once; idempotent consumers make duplicates harmless. A `published` flag on `run_steps` would also
  work; one relay with retries, dead-lettering and metrics for any job kind is why the table stays.
- *Isn't one database a single point of failure?* A standby with failover; analytics on a replica or its own schema;
  sharding by player when one primary is not enough.
- *How does Instagram accept a like without checking first?* Cheap synchronous checks (auth, rate limit, the post in a
  cache or sharded store), an idempotent write, then fan-out on a log to many readers (counters, notifications, ranking,
  spam, analytics), and orphans fixed afterwards. A wrong like costs nothing for a few seconds; a wrong payout is money.
- *What about card trading?* A direct trade is one transaction locking both accounts in a fixed order. An auction house
  is where a log could start to fit: the sale stays transactional, but price history, notifications, market analytics
  and fraud detection (on server-owned trade data, unlike gameplay timing) read the same facts.
- *What about CDC to a search index, a cache invalidator, a warehouse?* Those stores must exist for their own reasons.
  The game has no server-side search, its writers already invalidate the cache, and one analytics store is one reader
  (logical replication does that without a broker).
- *Where would you use Kafka?* A market-data pipeline: simulated ticks with independent readers (bars, alerts, storage,
  a dashboard, a backtest by replay). Kafka-shaped at any scale.

**Be exact.** "I built and tested the producer side and the outbox in front of it", never "I ran Kafka in production".
