# Spec: topic-ids: a recreated topic resets its consumers' watermarks

Slice 7b3 (roadmap "Next up" 1; added 2026-12-15, user, during the `apache-kafka` review, its Q2). Status: **done**, merged in
#186 (2026-12-16) and synced; what the build measured and changed is section 9.
Builds on `data-retention` (7b: the watermark DR6, its known limit F12) and `apache-kafka` (7b2: the broker is Apache Kafka
4.4.0; its spike showed that Confluent.Kafka 2.16.0's `DescribeTopicsAsync` returns a topic id, and a new one after a delete
and recreate, section 9). Comes before 7c `data-lake`.

**One shared change in `Rpg.Hosting`, one migration per consuming service, no contract change.**

## 0. Decisions for review

| # | Decision | Recommendation | Why |
|---|---|---|---|
| TI1 | Where the id lives | A nullable **`topic_id text`** column in the four watermark tables (`economy_consumer_offsets`, `challenge_consumer_offsets`, `inbox_consumer_offsets`, Analytics' `consumer_offsets`), per row (group, topic, partition), so every partition's row says which incarnation of its topic its offset belongs to | The offset alone is meaningless across a recreate; the pair (id, offset) is not. Per row, not per topic, so the existing upsert stays one statement |
| TI2 | The id's form | **Kafka's base64 form**, as `kafka-topics.sh --describe` prints it (`TopicId: …`): URL-safe base64 of the id's 16 bytes, unpadded, written by `KafkaFactTopicIds.Format` from the two halves. **Not** `Confluent.Kafka.Uuid.ToString()`, which writes standard base64 (`/`, `+`): the PR's first test found the two disagree (section 9) | An operator compares it by eye with the CLI; `uuid` would need a byte-order mapping of the two longs for no gain |
| TI3 | When the host learns the id | **On partition assignment**: the newly assigned topics are looked up with one `DescribeTopicsAsync` call on the consume loop's thread, outside the rebalance callback, before the first batch of those partitions is handled. Cached per topic until the next assignment of that topic. **And again when a partition's offsets go backwards** (TI5), **and on a partition's first message since its assignment** (an idle partition has no last offset to go backwards from). A topic none of whose partitions is still assigned leaves the pending lookups | Assignment is when a stopped consumer comes back, the case F12 leaves open. The callback runs inside `Consume`; an admin round trip there would stretch the rebalance |
| TI4 | A changed id | The stored row's id differs from the message's: **the topic was recreated.** The partition's stored watermark is ignored for the batch (every message processed), the row is overwritten with the new id and the batch's highest offset (as a gap already does), and it **counts as its own result `topic_recreated`** once per partition, with its own alert `FactTopicRecreated` (section 5; **decided, user, 2026-12-16**, in place of the roadmap's `watermark_gap`). The log line names the old and new ids | The new incarnation's offsets restart at 0, so nothing at or below the old watermark was applied. Its messages carry new event ids, so the processed-event rows block none of them. Its own alert because the response differs from a gap's: a gap points at the consumer's table, a recreate at the broker (a fact topic was lost, most likely with the broker's data, so facts published but not yet consumed may be gone) |
| TI5 | A recreate while the consumer runs | The host remembers each assigned partition's last consumed offset. **A message at or below that offset** (not caused by the host's own `Seek` while paused, nor a fresh assignment) closes the batch being gathered (handled with the ids it has), then the topic's id is looked up again before the message is stamped. **Requires `auto.offset.reset=earliest`** on every fact consumer (`KafkaClients.Consumer`, pinned by `FactConsumers_ResetToTheEarliestOffset`): with `latest`, the out-of-range reset on the recreated topic would jump to its end, skip what was written meanwhile, and the offsets would never go backwards | Measured (6.2, 2026-12-16): a topic recreated empty while the consumer runs is not a rebalance; librdkafka keeps the assignment, its old position is out of range, it resets to the earliest offset, and the first new message comes at offset 0 after 9. One batch never mixes two incarnations of a partition. A refill past the old position before the consumer fetches is not seen: limit L4 |
| TI6 | A row without an id | **Adopted:** a stored row with `topic_id` NULL (written before this slice) takes the message's id, and the watermark applies as today. No reset | The dev stack started fresh in 7b2 (AK3) and no topic was recreated since; treating NULL as "changed" would replay every topic once for nothing |
| TI7 | The id unknown | **Decided (user, 2026-12-16): hold, never guess.** The describe fails or times out (2 s): no message of that consumer is handled. The batch is held and every assigned partition paused, exactly as a down database holds (G8: the loop keeps polling for heartbeats and rebalances, nothing is parked, skipped or committed), and the describe is retried with the same backoff (1 s doubling to 30 s). Each failed describe counts **`topic_id_unknown`** once with a warning; once it answers, the held batch is handled and every partition resumed. An alert fires if it lasts (section 5) | Either guess can be wrong: today's rule could skip a recreated topic's new facts (a lost payout), ignoring the watermark could pay a replay twice. Waiting costs little: a broker that serves our fetches answers a metadata request too, so a failure is short, and a consumer that waits beats one that may skip or double. The down hold already exists, so this adds no new machinery |
| TI8 | Who asks | **Only consumers with an `OffsetsTable`.** Runs' verdict consumer (no watermark, guarded by the step's status) builds no admin client and asks nothing | Nothing to compare |
| TI9 | Delivery | **One PR `feat/topic-ids`**: `Rpg.Hosting`, the four migrations, the tests, the alert's wording, `specs/data-retention.md` F12, the system map, the roadmap row | Small and in one place |

## 1. Purpose & enterprise mapping

Closes `data-retention` F12's known limit. Each fact consumer stores, in its own database and in the same transaction as
its effects, the highest offset it applied per topic and partition (DR6), and skips anything at or below it: that is what
makes a group reset to the topic's start harmless after its processed-event rows are purged. But an offset only means
something within one life of a topic. If a consumer is **down** while its topic is deleted, recreated and refilled past
the old offset, it comes back, finds no committed offset (Kafka deletes a deleted topic's group offsets), starts at the
earliest, sees no gap (the new end is past the stored watermark) and **skips the new messages up to the old watermark
for good**: lost effects (a payout not paid, a challenge tier not counted, a prompt never shown, analytics short).

Kafka 4 gives every topic a **topic id** (KIP-516) that changes when the topic is recreated. Stored next to the
watermark, it tells the consumer which life of the topic its offset belongs to. This is the enterprise pattern of
"offsets stored with the data" done fully: the stored position names its log as well as its place in it.

**Components used:** `Rpg.Hosting` (`FactConsumerHost<T>`, `FactWatermark<T>`, `FactMessage`), the Kafka admin API
(`DescribeTopicsAsync`), the four services' Postgres databases (one migration each), Prometheus (an existing counter's
`result` label, the existing alert). Not used: the Godot client, Runs' API, Redis, any contract, any topic's messages.

### 1.1 What changes, file by file
| File | Change |
|---|---|
| `src/Rpg.Hosting/Facts/FactMessage.cs` | `TopicId` (string?, init), stamped by the host like `HighWatermark` |
| `src/Rpg.Hosting/Facts/FactConsumerHost.cs` | One `IAdminClient` per host when `OffsetsTable` is set (TI8), behind `IFactTopicIds` (`KafkaFactTopicIds`; `FactConsumerSettings.TopicIds` swaps it, tests only); the per-topic id cache; lookup after assignment (TI3) and on offsets going backwards (TI5), at a batch boundary; the last consumed offset per partition; the hold of TI7 on the down hold's path |
| `src/Rpg.Hosting/Facts/FactWatermark.cs` | `BeginAsync` reads `topic_id`; `Applied` checks the id before the offset (TI4, TI6) and throws on a message without one (TI7); `AdvanceAsync` writes it and resets a recreated partition; the log line of a recreate |
| `src/Rpg.Hosting/Facts/FactMessage.cs` (`FactResults`) | `TopicIdUnknown = "topic_id_unknown"`, `TopicRecreated = "topic_recreated"` |
| `src/Rpg.Analytics/Migrations/0008_topic_ids.sql`, `src/Rpg.Challenges/Migrations/0004_topic_ids.sql`, `src/Rpg.EconomyApi/Migrations/0007_topic_ids.sql`, `src/Rpg.Inbox/Migrations/0004_topic_ids.sql` | `ALTER TABLE <table> ADD COLUMN topic_id text;` (nullable, TI6) |
| `infra/prometheus/alerts.yml` + `alerts.test.yml` The new `FactTopicRecreated` (TI4) and `FactTopicIdUnknown` (TI7) alerts and their tests; `FactWatermarkGap` keeps its meaning and gains the same new-series branch (section 9) |
| `specs/data-retention.md` F12 | The known limit is closed by this slice |

## 2. Sequence flow

N/A for the client and the API: no request changes. The flow is the fact consumer's, in every service that has a
watermark (Economy, Challenges, Inbox, Analytics).

### 2.1 Assignment (the consumer starts, or a rebalance gives it partitions)
1. The rebalance callback adds the partitions to `_assigned` (as today) and marks their topics "id needed" and the partitions
   "first message pending"; it calls nothing remote. A revoke drops a topic from "id needed" once none of its partitions is
   assigned (a deleted topic would otherwise hold the others for good).
2. Back on the loop thread, before the next batch is handled, the host calls `DescribeTopicsAsync` once for the marked
   topics (2 s timeout) and caches `topic → id`. Failed: the batch is held and every partition paused, the describe retried
   with the down backoff until it answers (TI7); nothing is handled meanwhile.
3. A message is stamped with its topic's cached id when it is taken into the batch, if that id is known and no lookup is
   pending; otherwise right after the lookup, before the batch is handled. A message keeps its first stamp (a held batch is
   not relabelled on retry). A partition's first message since its assignment marks its topic for a lookup too, and closes the
   batch when it already holds messages of that topic whose lookup is done. A message is never handed to the handler without
   an id.

### 2.2 A batch (in the handler's transaction, DR6 unchanged otherwise)
1. `BeginAsync` reads and locks the batch partitions' rows: `applied_offset` and now `topic_id`.
2. `Applied(message)` per message:
   - no stored row: processed (as today);
   - message has an id, row has a different non-null id: **recreated** (TI4): the partition joins the gate's reset set,
     logged and counted `topic_recreated` once, processed;
   - message has an id, row's is NULL: adopted (TI6), go on;
   - message has no id: cannot happen (the host holds instead, TI7); the gate throws, a bug, never a guess;
   - then today's rule: above the watermark processed; at or below with the end unknown processed
     (`watermark_unknown`); stored at or past the end processed (`watermark_gap`); else skipped (`duplicate`).
3. `AdvanceAsync` upserts each partition's highest offset and, when the message had one, its `topic_id`: a reset or gap
   partition takes the batch's offset as it is; any other the greater of the two; an unknown id leaves the stored id.
4. The handler commits; the host commits the Kafka offsets (as today).

### 2.3 The topic recreated while the consumer runs (TI5)
- **Rebalance path:** the topic disappears from the metadata, its partitions are revoked; it comes back, they are
  assigned: 2.1 looks the new id up.
- **No rebalance:** librdkafka's position is out of range on the new topic and resets to the earliest offset; the next
  message's offset is below the partition's last consumed one. The host closes the gathered batch there (handled with the
  old id, without committing that partition's old position), commits the group back to the message at once (so a rebalance
  or crash before the next batch does not start the next owner past the new topic's first messages), looks the topic's id
  up again, and stamps the message with the new id: 2.2 then resets the partition.

## 3. Data contracts

No `Rpg.Contracts` change, no topic, no message, no Redis key.

```sql
-- each of the four services; the column stays NULL until the next batch of that partition (TI6)
ALTER TABLE economy_consumer_offsets ADD COLUMN topic_id text;   -- Kafka's base64 topic id (TI2) of the offset's topic
```

```csharp
// Rpg.Hosting (not a wire contract)
public sealed record FactMessage(...)
{
    public long? HighWatermark { get; init; }
    /// <summary>The topic's id when the message was received (spec topic-ids TI3); never null once the host hands it to a handler (TI7: it holds instead).</summary>
    public string? TopicId { get; init; }
}

public static class FactResults { public const string TopicIdUnknown = "topic_id_unknown", TopicRecreated = "topic_recreated"; /* ... */ }
```

## 4. Failure modes

| # | Failure | Behaviour | Test |
|---|---|---|---|
| T1 | Consumer down; its topic deleted, recreated, refilled past the old offset; consumer started (F12's limit) | The id differs: every message of the new topic is processed, once; the row holds the new id and offset; `topic_recreated` counted once per partition | `FactConsumerHostTopicTests.ARecreatedTopic_WhileTheConsumerIsDown_IsConsumedWhole` (Docker, 6.2) |
| T2 | The same while the consumer runs (TI5), the topic recreated empty and then refilled | Every new message processed once by TI5's path (measured: no rebalance, the offsets go back to 0); no batch mixes the two lives. Refilled past the old position before the consumer fetches: L4 | `FactConsumerHostTopicTests.ARecreatedTopic_WhileTheConsumerRuns_IsConsumedWhole` (Docker) |
| T3 | A group reset to earliest on the same topic (DR6's case) | Same id: every message at or below the watermark is a `duplicate`, as today | `FactConsumerHostTests.AGroupResetToEarliest_AfterThePurge_ChangesNothing` (unchanged, now with ids) |
| T4 | A row written before this slice | Adopts the id, skips as today, no gap | `FactWatermarkTests.ARowWithoutAnId_AdoptsTheMessagesId_AndSkipsAsBefore` |
| T5 | The describe fails | The batch is held, every partition paused, nothing handled, skipped or committed; `topic_id_unknown` per failed describe; retried with the down backoff; once it answers every message is handled once and the partitions resume | `FactConsumerHostTopicTests.ADescribeThatFails_HoldsTheBatch_UntilItAnswers` (a fake admin) and `FactWatermarkTests.AMessageWithoutAnId_Throws` (gate level) |
| T6 | A handler that throws in a reset batch | The transaction rolls back: the old id and offset stay; the retry resets again (the gap is counted again, as data-retention's review notes for gaps) | `FactWatermarkTests.AResetIsWrittenInTheHandlersTransaction` |
| T7 | A parked message of the old topic, redriven after the recreate | Unchanged: the redrive never asks the watermark (F6), its parked row is its guard | `FactConsumerHostTests.ARedriveAfterThePurge_AppliesOnce` (F6: the redrive ignores the watermark; no recreate involved, the rule is the same) |
| T8 | Redelivery within one life (acceptance 1, 2) | Unchanged: the watermark and the receipts | existing |

**Limits (not this slice; no tests here except L4's):**
- **L1, old facts copied into a recreated live topic** (a restore, a replay from 7c's lake): every one is processed again, and
  those older than `Retention:ProcessedKeep` (7 days, no receipt left) apply twice. Owner: 7c `data-lake`, whose rule is to
  restore only into fresh consumers (an empty database, as `tools/analytics_rebuild.sh` does), never into a live topic
  (noted in its roadmap entry).
- **L2, facts lost with the broker's data:** published (the outbox deleted them on confirm) but not yet consumed when the
  topic was lost, they are gone for good. This slice makes it visible (`FactTopicRecreated`), not recoverable. Owner:
  broker durability (replicas in production; later the lake's copy).
- **L3, log truncation:** one broker and a host crash (Kafka leaves flushing to the OS) can lose acknowledged messages and
  reuse their offsets under the same topic id; topic ids do not see it. Accepted for the one-node dev stack (7b2);
  production prevents it with replication factor 3, `acks=all`, `min.insync.replicas=2` and no unclean leader election.
- **L4, a refill that outruns a running consumer** (measured 2026-12-16, user's decision the same day: a documented limit, not a
  lookup per batch): a topic deleted, recreated and refilled past the old position before a running consumer's next fetch is
  read from the old position. librdkafka keeps the position (valid on the new topic), so the offsets never go backwards and
  no rebalance happens: the new offsets below it are never read, the rest are applied under the old id. A lost topic comes
  back empty and fills as producers write, so this takes a bulk copy into a live topic, which **L1's rule forbids** (restore
  only into fresh consumers). Proven by `FactConsumerHostTopicTests.L4_ATopicRefilledPastTheOldPosition_BeforeTheConsumerFetches_IsReadFromTheOldPosition`,
  which asserts today's behaviour: if it fails, librdkafka changed and TI5 and L4 are revisited.
- **L5, prefetched old-life messages after a running recreate** (code review round 3; user's decision 2026-12-16: a limit,
  as L4): with several partitions, librdkafka may hold messages of a partition fetched before the delete. Taken after another
  partition triggered the lookup, they carry the new id, the gate resets that partition's row to their offset, and the new
  topic's messages at or below it are skipped once its end is past it. It needs a recreate while consumers run, prefetched
  messages unread at the delete, and a refill past them before that partition reads the new topic: in practice the bulk
  copy **L1's rule forbids**. The fix, if it is ever wanted: on a changed id, seek every assigned partition of the topic to its
  start and drop what is in flight (it would narrow L4 too). No test: the prefetch timing cannot be forced reliably.

**Acceptance scenarios:** none of the seven directly. It closes the one known way a Kafka → Postgres consumer could
**lose** an effect (the other half of exactly-once, next to scenario 1's "no double effect"). Replay mismatches and 2002
are not involved.

## 5. Observability

- No new metric family. Each consumer's fact counter (`rpg_economy_consumer_events_total`, `rpg_inbox_facts_total`,
  `rpg_challenge_facts_total`, `rpg_analytics_events_total`) gains the `result` values **`topic_recreated`** (TI4) and
  **`topic_id_unknown`** (TI7). Labels stay small fixed sets (no topic id as a label: it would be unbounded over time).
- **New alert `FactTopicRecreated`** (TI4): `sum by (job) (increase(<the four counters>{result="topic_recreated"}[10m])) > 0`
  or a series new in the last 10 minutes (it usually first appears at 1, where `increase()` reads 0; as `VerdictFactsUnreadable`),
  `for: 0m`, severity warning (as `FactWatermarkGap`): "a consumer of {{ $labels.job }} found a fact topic recreated (a new
  topic id); it consumed the new topic from its start. The old topic is gone: facts published to it but not yet consumed
  were lost with it. Check the broker (data loss, a cluster move, a manual delete) and the log line (group, topic, old and
  new id, old watermark)". With a promtool test. `FactWatermarkGap` keeps its expression's meaning (it now means only a stale
  table or a reset on the same topic) and gains the new-series branch, as `FactTopicRecreated` (section 9).
- **New alert `FactTopicIdUnknown`** (TI7): `sum by (job) (increase(<the four counters>{result="topic_id_unknown"}[1m])) > 0`
  `for: 2m`, severity warning: a consumer has been holding its partitions for about two minutes because the broker will not
  say a topic's id. The window is shorter than `for`, so one failed describe never fires. With promtool tests at a 15 s
  sample interval. The consumer-lag alert fires too if it goes on.
- Logs: a recreate is an error naming group, topic, partition, old and new id, old watermark; a failed describe a warning
  naming the topics and the next retry.

## 6. Test plan

### 6.1 Unit (Postgres, `tests/Rpg.Hosting.Tests/FactWatermarkTests` or beside the existing watermark tests in `FactConsumerHostTests`)
- Same id: today's results (`Processed`, `Duplicate`, `WatermarkGap`, `WatermarkUnknown`) unchanged; the id is written.
- A different id: processed, row reset to the batch's offset with the new id, `topic_recreated` once per partition, no `watermark_gap` (two
  messages of one partition count one).
- NULL stored id: adopted (T4). A message without an id: the gate throws (T5, TI7).
- A handler that throws after `BeginAsync`: row unchanged (T6).
- The stored form equals the id `kafka-topics.sh --describe` prints for the same topic, for eight topics (one random id may hold
  neither `_` nor `-`), and a fixed id formats as Kafka does (TI2; Docker, with the test broker's CLI).

### 6.2 Docker (`tests/Rpg.Hosting.Tests`, Testcontainers Kafka `TestKafka.Image`, the existing test handler)
- **T1** (the roadmap's test): a host consumes 10 facts of a one-partition topic; it stops; the topic is deleted,
  recreated and refilled with 15 new facts (new event ids); its processed rows are purged (as after
  `Retention:ProcessedKeep`); the host starts: all 15 are processed, once; the row holds the new id and offset 14.
  **Without the id check this test fails** (offsets 0-9 of the new topic skipped): checked once by disabling it.
- **T2:** the same with the host running throughout, in the order a lost topic comes back: recreated **empty**, the consumer
  fetches from it (5 s), then refilled with 15. It asserts TI5's path from the log (offsets back from 9 to 0, the id changed),
  the 15 applied once, the row at 14 with the new id.
- **L4:** recreated and refilled at once (one producer, no pause): asserts the limit (new 10-14 applied under the old id,
  0-9 never, no `topic_recreated`). `FactConsumers_ResetToTheEarliestOffset` pins TI5's precondition.
- **T5:** an admin fake that fails twice then answers: the host holds (paused, nothing handled or committed, the watermark
  row unchanged), counts `topic_id_unknown` twice, then handles every message once with the id and resumes.

### 6.3 Per service
Each service's existing watermark test (one per consumer: Economy, Challenges, Inbox, Analytics, from `data-retention`)
also asserts that its row's `topic_id` equals the topic's id after a batch, which proves its migration and wiring.

### 6.4 Suites and checks
`tools/dotnet_test.sh` (all projects, two Docker projects at a time) and `tools/godot_tests.sh` (unchanged, must pass);
promtool's alert tests (the new `FactTopicRecreated` and `FactTopicIdUnknown`). No e2e scenario changes; targeted e2e: `economy_split` and `analytics` (a fact consumed
end to end with the new column). Manual, in the PR: on the dev stack, `kafka-topics.sh --describe` on `run.verified` and
the four services' rows show the same id.

## 7. Delivery

One branch `feat/topic-ids` (TI9), commit `feat:`, the docs in the same PR (`specs/data-retention.md` F12's known-limit
text, `specs/design/system-map.md`, the roadmap row; CLAUDE.md rows only if one becomes stale).

## 8. Questions
- **Q1 (TI7), answered (user, 2026-12-16):** with the id unknown, **hold**, as a down database holds, retried with backoff, with
  an alert if it lasts. Neither guess (today's rule, which could skip, or no watermark, which could pay twice) is taken.
- **Q2 (TI4), answered (user, 2026-12-16):** a recreate is **its own result `topic_recreated` with its own alert
  `FactTopicRecreated`**, not the roadmap's `watermark_gap`: it calls for a check of the broker (lost facts), a gap for a
  check of the consumer's table.

## 9. As built (2026-12-16, `feat/topic-ids`)

- **T2's first form found L4.** Recreated and refilled with 15 at once, the running consumer kept its position 10 and read
  10-14 under the old id; 0-9 never came. Options put to the user: a lookup before every batch, a timed lookup with a
  database check at assignment, or a documented limit. **Decided (user, 2026-12-16): the limit (L4)**, on conditions, all met:
  T2 in the realistic order shows TI5's path end to end (out of range, reset to 0, 0 after 9, lookup, id changed, watermark
  reset); `auto.offset.reset=earliest` checked on every fact consumer and pinned (TI5, a test); the fast refill kept as L4's
  test asserting today's behaviour; L4 next to L1, which prevents it.
- **TI2:** `Uuid.ToString()` (Confluent.Kafka 2.16.0) writes standard base64; Kafka's CLI prints URL-safe. Caught by the TI2
  test on its second run (an id with `/`); the host formats the id itself (`KafkaFactTopicIds.Format`).
- **6.2's control:** with the id check disabled, T1 fails (the new 0-9 skipped), checked once.
- **Small choices inside the spec:** a describe
  that answers without one of the topics counts as failed (TI7); `topic_id_unknown` is counted once per failed describe under
  the first topic's name with type `unknown`; the held batch's resume log no longer says "database" (it may be the ids).
- **Code review (3 rounds) changed the host:** a partition's first message since its assignment triggers a lookup too (an idle
  partition has no last offset to go backwards from; test `APartitionIdleSinceItsAssignment_SeesItsTopicRecreated`); a topic no
  longer assigned leaves the pending lookups (a deleted one would hold the others for good); a message is stamped when taken if
  its topic's id is known and no lookup is pending, and keeps its first stamp on a held retry; offsets going backwards commit
  the group back to that message at once, and the batch closed by it does not commit that partition's old position. Alerts:
  `FactTopicRecreated` also fires on a series that first appears at 1 (as `VerdictFactsUnreadable`); `FactTopicIdUnknown`
  is `increase[1m]` with `for: 2m` (one failed describe stays under it; tested at a 15 s sample interval). `FactWatermarkGap` gets the same new-series branch (user, 2026-12-16: folded into this PR; its own flaw since data-retention, with a promtool case).
- **Review round 3's last finding is limit L5 (user, 2026-12-16):** prefetched old-life messages of another partition can take
  the new id after a running recreate; accepted as L4 was, prevented in practice by L1's rule; the rewind is noted as its fix.
- **6.4 as run:** full .NET suite 1752/1752; e2e `economy_split` and `analytics` pass (the real services, consumers and
  migrations against the real broker). Not run, by decision (user, 2026-12-16): `tools/godot_tests.sh` (nothing in Godot
  changed) and the manual CLI/rows check (the TI2 test compares the stored form with the CLI on the pinned broker).
- **Untested (noted, user 2026-12-16):** the review fixes without a test of their own: the commit back when offsets go
  backwards and the closed batch's commit exclusion (the window between two commits cannot be forced reliably in Docker),
  the pending lookups dropped for unassigned topics, and the stamp at take (a held batch keeping its first stamps).
