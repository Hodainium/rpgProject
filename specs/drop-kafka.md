# Spec: drop-kafka: Redpanda and the domain events leave; the tables are the record

Status: **draft 2026-11-29 (rewritten for option 2 the same day), awaiting the user's review.** Decided with the user
2026-11-28/29. Why Kafka goes and when it would come back: `specs/design/kafka-decision.md`. Changes
`specs/settlement-outbox.md` (the Redpanda half of the relay, acceptance scenario 3), the plans of roadmap 4b and 4e
(`specs/player-inbox.md` planned events on Redpanda).

## 1. Purpose & enterprise mapping

**What.** Redpanda is removed, and so are the domain events it carried. Nothing has ever consumed them, and each one
repeats a fact a table already records (section 3.1). Without a second reader, a copy of those facts would only be
something to keep in step. The tables are the record; slice 4b's analytics reads them (and `run_actions`, which holds the
gameplay facts analytics needs and no event ever carried), through SQL views if it wants a stable interface.

Two facts exist today only in the events: a rollback's details and the reason and time of a voided reward. They get a
table and two columns first, and the migration fills them from the events already stored, so nothing is lost.

The outbox stays, with one job: delivering `VerifyStepJob`s to RabbitMQ in the transaction that creates their step (D1).

**After this slice:**

| What | Before | After |
|---|---|---|
| `VerifyStepJob` (genesis and upload steps) | outbox → relay → RabbitMQ `verify.segment` | unchanged |
| 18 domain event types | outbox → relay → four Redpanda topics | not written; the tables they repeated stay the record |
| A rollback's details | only in `RunRolledBack` / `AntiCheatAlert` | new table `run_rollbacks` |
| A void's reason and time | only in `RewardVoided` | `wallet_ledger.voided_at`, `void_reason` |

**Enterprise mapping.** Postgres (one table, two columns, a migration), the outbox relay and monitor in
`src/Rpg.GameServerApi`, the writers in `src/Rpg.Economy` and `src/Rpg.VerifierWorker`, `src/Rpg.Verification` (the
outbox destination), `src/Rpg.Contracts` (the event records are deleted). RabbitMQ is unchanged. Redpanda,
`Confluent.Kafka` and the compose service are removed. Redis, the client and the game are not touched (only the e2e
harness's fault list).

**Not in this slice.** Analytics (4b), retention (7b), the inbox (4e; its spec is edited to drop its events).

## 2. Sequence flow

**Unchanged: a step's verification job.**
1. Godot `ServerLink` uploads a batch → `POST /api/v1/runs/{id}/actions`.
2. One transaction: the actions, the step (`run_steps`) and its `VerifyStepJob` outbox row commit together.
3. The relay leases the row, publishes it to RabbitMQ with a confirm, marks it published.
4. The verifier worker consumes it, replays the step in headless Godot and commits the verdict.

**Changed: what a writer commits.** Every writer that inserted an event row now writes only its own tables:
- The verifier's verdict transaction: step verdict, battle verdicts, settlement (ledger rows, marks, wallet), the
  aggregator's decision. On a rollback, also one `run_rollbacks` row (2 below).
- The card account calls (buy, open, refund, dust, craft), the admin calls (reward rules, cycle resets, pack types, card
  rates), settlement and pending gems: unchanged apart from the missing event insert. A void sets `voided_at` and
  `void_reason`.

**A rollback, step by step** (`RunAggregator`):
1. A rejected step makes the aggregator roll the run back: epoch + 1, the tail archived in the `*_voided` tables, pending
   gems voided (now with `voided_at = now`, `void_reason = 'rollback'`) and their marks freed, or the run ended.
2. It inserts `run_rollbacks (run_id, epoch, rollback_to_seq, rejected_step_no, reason, voided_actions, voided_battles,
   terminal, mismatch_seq, rolled_back_at)`, the fields `RunRolledBack` carried plus `AntiCheatAlert`'s seq (the action the
   mismatch was found at; user, 2026-11-29). `rpg_run_rollbacks_total` and
   `rpg_anticheat_events_total` count it as today.

## 3. Data contracts

### 3.1 Every event, and where its fact lives

Checked field by field against the tables (2026-11-29); the implementation re-checks each payload before it deletes it.

| Event | Its fact lives in | Gap |
|---|---|---|
| BattleVerified, BattleRejected | `battle_sessions` (status, `verdict` = the whole `BattleVerdict`, `verified_at`) | none |
| RewardPending, RewardGranted | `wallet_ledger` (delta, status, rule version, challenge, cycle key, character, `released_at`), `completion_marks` | none (`BalanceAfter` follows from the ledger's order) |
| RewardVoided | `wallet_ledger` status `voided` | **time and reason**: new `voided_at`, `void_reason` (`rollback`, `already_marked`) |
| PackPurchased, PackOpened, PackRefunded | `pack_ledger`, `pack_openings` (seed, pity, result), `wallet_ledger` | none |
| CardDusted, CardCrafted | `card_ledger`, `wallet_ledger` (dust), `card_rates` (the version in force) | none |
| RewardRuleChanged | `reward_rules` (append-only versions, `created_by`) | none |
| RewardCycleReset | `reward_cycle_resets` (`reset_by`, `reason`, `generation`) | none |
| PackTypeChanged, CardRatesChanged | `pack_types`, `card_rates` (versioned) | none, if `pack_types` records who changed it; else a `created_by` column |
| FloorVerified | `run_floors.verified_at`, `end_seq` | none |
| RunVerified | `runs` status, `run_steps`, `run_floors` | none |
| RunRolledBack | `runs.epoch`, `rollbacks` (a count) and `rollback_reason` (the last only), the `*_voided` archives | **one row per rollback**: new `run_rollbacks` |
| AntiCheatAlert | the same rollback (its kind is the reason's category) and the mismatch seq | `run_rollbacks.reason` (the kind is derived from it, as the worker does today) and `run_rollbacks.mismatch_seq` |

### 3.2 Contracts

**No HTTP contract changes.**

**Deleted from `src/Rpg.Contracts`:** `Events/DomainEvent.cs` (`DomainEvent<T>`, `EventTypes`, `EventTopics`, the battle
and reward payloads), `Events/CardEvents.cs`, `Events/RunEvents.cs`, and their golden JSON in `Rpg.Contracts.Tests`.
`BattleFacts`, `BattleVerdict`, `StepVerdict` and every HTTP record stay.

**`src/Rpg.Verification`:** `OutboxDestination.Redpanda` is removed (`Rabbit` stays); `OutboxWriter` is unchanged.

**Deleted writers:** `EconomyEvents` (`RewardRules.cs`), `CardStore.EventAsync`, `VerdictStore.WriteEventAsync`,
`RunAggregator.WriteAsync` (the event part), the event inserts in `ChallengeSettlement` and `PendingGems`.

### 3.3 Migration `0014_drop_events.sql`

```sql
-- One row per rollback (spec drop-kafka 3.1): what RunRolledBack carried.
CREATE TABLE run_rollbacks (
  run_id uuid NOT NULL REFERENCES runs,
  epoch int NOT NULL,                    -- the epoch the rollback started
  rollback_to_seq int NOT NULL,
  rejected_step_no int NOT NULL,         -- -1: the start itself disagreed with the anchor
  reason text NOT NULL,                  -- StepMismatchReason
  voided_actions int NOT NULL,
  voided_battles int NOT NULL,
  terminal boolean NOT NULL,             -- the run was ended instead of rolled back
  mismatch_seq int,                      -- the action the mismatch was found at (AntiCheatAlert's seq); null only for a
                                         -- migrated rollback whose alert is missing or malformed
  rolled_back_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (run_id, epoch));

ALTER TABLE wallet_ledger
  ADD COLUMN voided_at timestamptz,
  ADD COLUMN void_reason text CHECK (void_reason IN ('rollback', 'already_marked')),
  ADD CONSTRAINT wallet_ledger_void_set CHECK ((status = 'voided') = (voided_at IS NOT NULL AND void_reason IS NOT NULL));
  -- both: a void always says when and why (user, 2026-11-29)

-- Backfill from the events already stored, then drop them. A voided row with no event (none should exist) gets its
-- created_at and 'rollback', so the new check holds.
INSERT INTO run_rollbacks (...) SELECT ... FROM outbox WHERE destination = 'redpanda' AND type = 'RunRolledBack'
  -- mismatch_seq: the run's n-th AntiCheatAlert (written in the same transaction as its n-th RunRolledBack)
  ON CONFLICT DO NOTHING;
UPDATE wallet_ledger l SET voided_at = e.created_at, void_reason = ... FROM outbox e
  WHERE e.destination = 'redpanda' AND e.type = 'RewardVoided' AND <the event's battle, character, challenge, cycle = the row's>;
UPDATE wallet_ledger SET voided_at = created_at, void_reason = 'rollback' WHERE status = 'voided' AND voided_at IS NULL;

DELETE FROM outbox WHERE destination = 'redpanda';
ALTER TABLE outbox DROP CONSTRAINT outbox_destination_check;
ALTER TABLE outbox ADD CONSTRAINT outbox_destination_check CHECK (destination = 'rabbit');
```
The `...` are the payload fields of section 3.1, read from `payload->'payload'`; the implementation spells them out and
the migration test checks them. Restart the API and the verifier worker together once per database: an old worker's
transaction that still inserts a `redpanda` row fails the check and RabbitMQ redelivers the step, so nothing is lost, but
it succeeds only once the new worker runs.

**RabbitMQ:** unchanged. **Redpanda topics:** all four removed. **Redis:** N/A, nothing changes.

**Configuration.** Section `Kafka` removed; `Outbox:MaxAttempts` and `Outbox:KafkaMessageTimeout` removed (they applied
only to Redpanda rows; a RabbitMQ row is never dead-lettered for a transient failure, unchanged). The redrive endpoint
accepts only `destination: "rabbit"` or none; `"redpanda"` is a 400.

**Removed:** `KafkaOutboxSink`, `KafkaOptions`, `Confluent.Kafka` (`Directory.Packages.props`, the API's csproj),
`Testcontainers.Redpanda`, the compose service `redpanda`, Redpanda in `tools/dev_stack.sh`.

## 4. Failure modes

**Nothing to lose or duplicate.** No event exists any more; every fact is a row in the transaction of the change itself.
The exactly-once guards (guarded step update, the aggregator's monotone prefix, ledger and mark keys, account request
keys) are untouched. `run_rollbacks`' primary key (run, epoch) makes a redelivered rollback decision a no-op, like the
epoch it records.

**Idempotency, retries, dead letters for jobs:** unchanged (lease, fencing token, backoff, permanent errors dead-lettered,
redrive).

**Acceptance scenarios (root `CLAUDE.md`).**

| # | After |
|---|---|
| 1 Duplicate request → one settlement | unchanged; its checks read the ledger and marks |
| 2 Worker killed after commit, before ack | unchanged |
| **3** | **"RabbitMQ down during uploads → the steps commit, their jobs wait in the outbox, and once it is back every step is verified and settled exactly once"** (was "Redpanda down", D2) |
| 4 Redis flushed | unchanged |
| 5 Tampered log → 2002 | unchanged; the rejection is read from `battle_sessions` / `run_steps`, the rollback from `run_rollbacks` |

**New scenario 3, tested twice.**
- .NET `OutboxTests.RabbitDown_JobsDrainInOrderWhenItReturns`: the real RabbitMQ container stops; step jobs are written
  and fail to publish (backing off, never dead-lettered); the container starts; every job is published once.
- e2e `outbox_rabbit_down` (run alone: the RabbitMQ container is shared), faults `e2e rabbit-stop` / `rabbit-start`:
  RabbitMQ stops before a floor's upload; the batches are still accepted (the API needs only Postgres); the stairs wait
  (1107, retried) while the outbox holds the jobs; RabbitMQ starts; the jobs drain, the worker reconnects, every step is
  verified, the boss settles once, the run is Won. Checks: no job dead-lettered, some job with `attempts > 1`, gems = the
  rule's amount per mark, every job published after the restart time.
- If the API or the worker does not reconnect to a restarted RabbitMQ, that is a bug this slice fixes.

**Replay mismatches** are unchanged: a verdict with `errorCode` 2002.

## 5. Observability

- **Kept, now only `destination="rabbit"`:** `rpg_outbox_published_total`, `rpg_outbox_publish_duration_seconds`,
  `rpg_outbox_pending`, `rpg_outbox_oldest_unpublished_age_seconds` (the job lag), `rpg_outbox_dead_lettered`. The
  Grafana panels keep their queries.
- **Gone:** every `destination="redpanda"` series.
- **Unchanged:** `rpg_run_rollbacks_total`, `rpg_anticheat_events_total`, `rpg_settlements_total`,
  `rpg_ledger_transitions_total` and the card and rule metrics: they count the changes themselves, not events.
- **Added:** the API counts the rollbacks it decides at upload (a forged start) in `rpg_anticheat_events_total{kind}` too,
  like the worker (user, 2026-11-29); before, only their `AntiCheatAlert` event recorded them.
- **Traces:** the step job's `traceparent` and the relay's `outbox.publish` span stay.

## 6. Test plan

**.NET (`tools/dotnet_test.sh`).**
- `MigrationTests.Migration0014_*`: `RunRolledBack` rows become `run_rollbacks` rows with every field; `RewardVoided` rows
  fill `voided_at` / `void_reason` on the matching ledger row; a voided row with no event gets the fallback; every
  `redpanda` row is gone and `rabbit` rows stay; the check refuses a `redpanda` row; a second run changes nothing.
- `StepProcessorTests`: a rollback writes one `run_rollbacks` row with the right fields, a terminal one `terminal = true`,
  a redelivered decision none; a void sets `voided_at` and the reason (both paths of `PendingGems`).
- Every assertion that read an event now reads the fact's table, with the same meaning: `SettlementTests`,
  `StepProcessorTests`, `ChallengeSettlementTests` and the worker `Harness` (`OutboxTypesAsync("redpanda")` goes),
  `RewardRuleTests`, `CardCollectionTests`, `RunVerifyTests`, `WalletTests`, `SettlementContractTests`,
  `RunVerifyContractTests`. Example: "one `RewardGranted` per mark" becomes "one released ledger row per mark".
  Assertions on `VerifyStepJob` rows stay on the outbox.
- `OutboxTests`: the Redpanda tests go (`Relay_PublishesEventsToRedpanda_*`, `AKafkaEvent_*`, `RedpandaDown_*`,
  `CardEvents_RedpandaDown_*`, `ARowForAnUnknownTopic_*`); `Relay_RedpandaRows_DeadLetterAtMaxAttempts_*` becomes
  `Relay_RabbitRows_NeverDeadLetterForTransientFailures`; the fake-sink tests (order, backoff, permanent errors, crash
  after publish, leases, fencing, two relays) run on `rabbit`; new `RabbitDown_JobsDrainInOrderWhenItReturns`.
- `RedriveTests`: `destination: "redpanda"` is a 400.
- `Rpg.Contracts.Tests`: the event goldens go; a purity guard: no project references `Confluent.Kafka` or
  `Testcontainers.Redpanda`, and nothing references an outbox destination other than `rabbit`.
- `StackFixture` starts Postgres, Redis and RabbitMQ only.

**Godot (`tools/godot_tests.sh`).** `e2e.gd`'s fault list: `redpanda-stop|start|check` replaced by `rabbit-stop|start`;
`test_e2e_tools`' lint follows.

**e2e (`tools/e2e.sh`).** `outbox_redpanda_down` and `card_redpanda_down` are deleted; `outbox_rabbit_down` is new. The
scenarios with a `redpanda-check` line lose it. Every scenario `.sql` check that counted events (about 20 files: card,
reward, settle, verify, genesis, floor-rooms, snapshot) checks the fact's table instead, e.g. a `BattleRejected` count
becomes a `battle_sessions` rejected count, a `RunRolledBack` one a `run_rollbacks` count. The harness loses `redpanda-*`.

**Goldens.** No combat or run golden changes (no game code).

**Docs, in the same PR.** Root `CLAUDE.md` (the current-state rows, planned components (Redpanda goes; analytics reads
the tables), the outbox rule becomes "verification jobs reach RabbitMQ only through the outbox relay", scenario 3),
`client-godot/CLAUDE.md` if it names Redpanda, `README.md`, `specs/design/enterprise-mapping.md` (the event-log and
analytics rows), `specs/design/game-design.md` section 10 (the pipeline line), `specs/roadmap.md` (4b: analytics reads
the tables and views; the Redis plan's "fed from Redpanda"; slices 6, 7 and 7b), `specs/player-inbox.md` (no
`InboxMessageCreated`, `InboxMessagesRead`, `GiftGranted` events; its Redpanda failure row goes), `specs/settlement-outbox.md`
and the other specs that list events (a note at the top: superseded in part by this spec).

## 7. Decisions for review

- **D1. The outbox stays, unchanged apart from Redpanda.** It now carries one message kind, so a `job_published_at`
  column on `run_steps` with the same relay would also work: the transactional outbox with the step table as the outbox.
  Kept as is: it is correct and tested end to end (leases, fencing, redrive, metrics, scenarios 1 and 2), any later job
  kind reuses it, and rewriting it buys a table, not a capability. Its per-key ordering costs nothing for jobs whose key
  is unique.
- **D2. Scenario 3 becomes "RabbitMQ down".** The question it asks ("a broker is down while the system writes: is
  anything lost?") still applies to the one broker left.
- **D3. No event log at all (option 2, user 2026-11-29).** Every event repeated a table, analytics needs `run_actions`
  anyway, and with one database and one team, views give 4b a stable interface without a second copy of the facts.
  The two facts that only the events held get their own home first (`run_rollbacks`, the void columns).
- **D4. Where it goes in the roadmap.** A small slice (4b0) on `feat/drop-kafka`. Proposed: after 5j3 `overtime-all`,
  before 4e `player-inbox`, so 4e and 4b are specified without events. Your call.
