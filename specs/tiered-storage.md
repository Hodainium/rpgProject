# Spec: tiered-storage: Kafka keeps every fact, recent ones on its disk and older ones in S3; the data lake goes

Slice 7d (roadmap "Next up" 1; added 2026-12-20, user, after `data-lake` was merged). Status: **spec approved by the user
2026-12-20**; the spike passed, PR 1 (#202) and PR 2 (#203) are merged and proven on the dev stack (section 9); PR 3, a follow-up, is approved 2026-12-23 (section 10); section 7's questions stand as recommended. Replaces 7c `data-lake` (its DL1 chose a lake over this). Builds on `apache-kafka` (7b2: Apache Kafka 4.4.0,
`infra/kafka/Dockerfile`, the JMX exporter), `game-analytics` (4b: Analytics is rebuilt by replaying the fact topics) and `data-retention` (7b).

**Kafka's own tiered storage (KIP-405) with the open-source S3 plugin, on the five fact topics. No fact ever expires. Then the lake and
everything that guarded its retention is removed: Kafka Connect, the sink, the check, the restore, `tools/lake.sh`. No game change, no
`Rpg.Contracts` change.**

## 0. Decisions for review

| # | Decision | Recommendation | Why |
|---|---|---|---|
| TS1 | Tiered storage instead of the lake | **Decided (user, 2026-12-20).** The fact topics keep everything (`retention.ms=-1`); Kafka moves their older segments to S3 | The user does not need the history outside the broker, and wants it simple and hard to delete by accident. With nothing expiring there is nothing to hold, check or restore. What is given up is written in section 1 |
| TS2 | The plugin | **Aiven's `tiered-storage-for-apache-kafka` v1.2.1** (Apache 2.0): `core-1.2.1.tgz` and `s3-1.2.1.tgz` added to `infra/kafka/Dockerfile` with `ADD --checksum`, unpacked under `/opt/rpg/tiered/` | Apache Kafka ships the interface and no S3 implementation. This one is maintained (v1.2.1 is from 2026-11-24), builds and unit-tests against Kafka 4.4 and Java 25, and names SeaweedFS as an S3 backend in its settings. **Its integration tests run on 4.1 only, so 4.4 with SeaweedFS is proven by our spike (6.1).** v1.2.1, not 1.2.0: it fixes uploads that stopped for good after one unexpected error |
| TS3 | The store | **SeaweedFS stays**, same image and volume, moved from profile `lake` to the core services (Kafka uses it now), a new bucket **`rpg-kafka`**, made by a one-shot `store-init` before the broker's first upload | Already running and known. Fallback if the spike fails on it: MinIO or RustFS (the plugin's own test backend), same settings |
| TS4 | Which topics | **The five fact topics only.** Job, retry, verdict and dead-letter topics stay on disk with their 30 days (`JobTopic.Kept`) | Jobs are not history: `run_steps` is their record |
| TS5 | How long facts stay on the broker's disk | **`local.retention.ms` = 30 days** (the user's 30 days, now for the disk only); `retention.ms=-1` | Same window as every other topic, one number to remember. A fact leaves the disk only once it is in S3. Q1 |
| TS6 | Who sets it | **`Kafka:FactLocalRetention`** replaces `Kafka:FactRetention`. Set: the service creates its fact topics with `remote.storage.enable=true`, that `local.retention.ms` and `retention.ms=-1`. Empty (the default): a plain topic, kept forever. `tools/dev_stack.sh` and compose set it; tests and e2e do not | A broker without the plugin refuses a tiered topic, and the tests run the plain image. **No setting can make a fact expire any more** |
| TS7 | Topics that exist | **Altered once, by hand** (`kafka-configs.sh`, commands in 2.2), as services never change a topic | One stack, one time. Kafka has every fact since the lake's retention was lifted on 2026-12-20, so nothing has to be copied back from the lake |
| TS8 | Segments close daily on the fact topics | **`segment.ms` = 1 day** on tiered topics | Only a closed segment is uploaded, and by default one closes after 7 days or 1 GB. A quiet partition's last segment is closed by the broker itself once its facts are older than the local retention, so it goes up too (measured, 9.1) |
| TS9 | `lake.sh expire` and `hold` go in the first PR | Removed together with turning tiering on, **not** later with the rest of the lake | `expire` sets `retention.ms` to 30 days. On a tiered topic that deletes the S3 copy as well: the accident this slice exists to rule out |
| TS10 | Delivery | **The spike, then two PRs.** PR 1 `feat/tiered-storage`: plugin, settings, metrics, alerts, the proof; `expire`, `hold` and their checks out. PR 2 `chore/remove-data-lake`: Kafka Connect, the sink, the check, the restore. **PR 2 only after PR 1 ran on the dev stack** | If the spike or the proof fails, the lake is still whole and nothing was lost |
| TS11 | Deleting a topic | **Not prevented locally; written down for production** (ACLs: no service may delete topics; versioning or object lock on the bucket) | Deleting a tiered topic deletes its S3 data too. e2e and the tests delete their own topics, so `delete.topic.enable=false` cannot be used here |

## 1. Purpose & enterprise mapping

Analytics is rebuilt by replaying the fact topics from the start, so they must keep every fact. Without help the broker's disk then
grows without bound. 7c solved that with a lake beside Kafka and a retention on the topics, at the price of a sink, a completeness check, a
restore and rules for when facts may expire. This slice solves it inside Kafka: **recent segments on the broker, older ones in object storage, one
topic with one history.** Consumers notice nothing but a slower read of old facts.

**What is given up, knowingly:**
- **The history no longer survives the cluster.** The segments in S3 are found through Kafka's internal topic `__remote_log_metadata`;
  if the broker's volume is lost, the objects are left but no broker knows them. Production's answer is three replicas (and, if the history must outlive Kafka, a lake).
- **Nothing but Kafka reads the history** (the objects are Kafka's log format).
- **A deleted topic is gone, in S3 too** (TS11).

**Components used:** Apache Kafka (tiered storage, its internal metadata topic), the Aiven plugin (new), SeaweedFS (existing), `Rpg.Hosting` and
`Rpg.Verification` (one setting, topic creation), Prometheus and Grafana. **Not used:** Postgres, Redis, the gateway, Keycloak, the game.

Enterprise mapping (kept off the README, `hidden-enterprise-goal`): KIP-405 tiered storage with separate local and total retention; storage decoupled from
brokers, so a replacement broker copies only the local window; replay of old data without a second system.

## 2. Sequence flow

### 2.1 A fact's life
1. As today: the game uploads (Godot → gateway :5000 → Runs, or Economy / Challenges); the service commits its change and the fact's outbox
   row in one Postgres transaction; the relay publishes the fact to its topic. Every consumer reads it from the broker's disk within seconds.
2. A partition's segment closes after a day (or 1 GB) when the next fact arrives, at the latest when its facts reach the local retention (TS8).
3. The broker's remote log manager (every 30 s) uploads the closed segment and its indexes through the plugin to
   `s3://rpg-kafka/`, and records it in `__remote_log_metadata`.
4. After 30 days the broker deletes the local copy, **only of a segment that is uploaded**. The S3 copy stays.
5. A consumer that asks for an old offset gets it from the same topic; the broker fetches it from S3.

### 2.2 Turning it on for a topic that exists (once per stack)
1. `tools/dev_stack.sh start` with the new broker image: the broker has tiering available, no topic uses it yet.
2. Per fact topic: `kafka-configs.sh --alter --entity-type topics --entity-name <topic> --add-config
   remote.storage.enable=true,local.retention.ms=2592000000,retention.ms=-1,segment.ms=86400000`, then read back.
3. Closed segments go up within a minute; watch `rpg-kafka` fill and the copy lag reach 0.

### 2.3 Rebuilding Analytics
`tools/analytics_rebuild.sh` as before 7c: groups back to the first offset, an empty database, Analytics replays. `--from-lake` goes (PR 2). Its check that
every topic still starts at its first fact **stays**: `kafka-get-offsets --time earliest` counts the facts in S3 (confirmed in the spike), so it
shows that nothing expired. It cannot show a topic that was deleted and made again, which starts at 0 too: since PR 3 the script keeps the old database until the new one has all of it (section 10).

### 2.4 Going back
- **Stop uploading:** per topic `remote.log.copy.disable=true` with `local.retention.ms=-2`; S3 stays readable.
- **Leave tiering for good:** Kafka can only drop the S3 part (`remote.storage.enable=false,remote.log.delete.on.disable=true`), and a broker without tiering starts but cannot serve
  a tiered topic (measured, 9.1). So from the first local deletion on (30 days after PR 1), going back means copying the topics. Until then every fact is still on the disk and it costs nothing.

## 3. Data contracts

**`Rpg.Contracts`:** N/A, no wire contract changes. Fact envelopes, keys, partitions, groups and the order within a partition are untouched.

**`Rpg.Hosting` / `Rpg.Verification`:**
```csharp
public sealed class KafkaOptions
{
    /// Null or empty: a fact topic is created plain and kept forever. Set: created tiered, this long on the broker's disk, forever in S3.
    /// Must be positive. Needs a broker with tiered storage; never applied to a topic that exists. Replaces FactRetention.
    public TimeSpan? FactLocalRetention { get; set; }
}

/// Retention: how long a message is kept in all. LocalRetention set: tiered, this long on the broker's disk.
public sealed record JobTopic(string Name, int Partitions, TimeSpan Retention, TimeSpan? LocalRetention = null);
```

**Broker settings (compose, `kafka`):**

| Property | Value | Note |
|---|---|---|
| `remote.log.storage.system.enable` | `true` | Broker-wide switch; each topic still opts in |
| `remote.log.storage.manager.class.name` / `.class.path` | `io.aiven.kafka.tieredstorage.RemoteStorageManager` / `/opt/rpg/tiered/core/*:/opt/rpg/tiered/s3/*` | Own class loader, so its libraries do not meet the broker's |
| `remote.log.metadata.manager.listener.name` | `INTERNAL` | |
| `rlmm.config.remote.log.metadata.topic.replication.factor` / `.min.isr` / `.num.partitions` | `1` / `1` / `4` | Defaults 3, 2 and 50: for a cluster |
| `rsm.config.storage.backend.class` | `io.aiven.kafka.tieredstorage.storage.s3.S3Storage` | |
| `rsm.config.storage.s3.endpoint.url`, `.bucket.name`, `.region`, `.path.style.access.enabled` | `http://seaweedfs:8333`, `rpg-kafka`, `us-east-1`, `true` | |
| `rsm.config.storage.aws.access.key.id` / `.secret.access.key` | from `infra/.env` | `STORE_ACCESS_KEY` / `STORE_SECRET_KEY` (`LAKE_*` until PR 2); never printed |
| `rsm.config.storage.s3.api.call.attempt.timeout` / `.api.call.timeout` | 30 s / 2 minutes | Without them an upload to a store that hangs waits for ever and no metric shows it (9.1) |
| `rsm.config.chunk.size`, the chunk cache | 4 MiB; `DiskChunkCache`, 1 GiB, prefetch 16 MiB | A replay reads chunks in order; why this cache: 9.1 |
| `remote.fetch.max.wait.ms` | the default, 500 ms | Enough with the cache |
| `log.initial.task.delay.ms`, `offsets.retention.minutes` | stay (15 minutes, 35 days) | Job and verdict topics still expire |

**S3:** bucket `rpg-kafka`, objects named by the plugin, read by nobody else. **Redis, queues:** N/A.

## 4. Failure modes

| # | Failure | Behaviour | Test |
|---|---|---|---|
| F1 | The store is down | Producing and reading recent facts go on. Uploads fail and are retried; **nothing is deleted from the disk that is not uploaded**, so it only grows. `KafkaTierCopyFailing` fires | 6.3 `StoreDown_FactsFlow_NothingIsDeleted_ThenCatchesUp` |
| F2 | The store is down during a replay | The fetch fails, the consumer stays at its offset and tries again; no fact is skipped | 6.3 `StoreDown_DuringAReplay_ResumesWithoutAGap`, and through the services' own consumer `StoreDown_DuringAReplay_TheHostSkipsNothing` |
| F3 | The broker dies in the middle of an upload | The segment is uploaded again after the restart; an unfinished upload is never read. Leftover objects are waste, not data | 6.3 `BrokerKilled_DuringAnUpload_EveryFactOnce` |
| F4 | The store is down when the broker starts | The broker starts and serves what is on its disk; uploads begin once the store is there. So compose does not make it wait | 6.1 |
| F5 | The metadata topic cannot be set up within 2 minutes | The broker shuts itself down (its own rule), but its container goes on running: only the health check shows it (`unhealthy`) | 6.1, once |
| F6 | A topic is created tiered on a broker without the plugin | The broker refuses; the service logs it and tries again as for any failed creation; verification does not wait for it | 6.2 |
| F7 | Someone sets a finite `retention.ms` on a fact topic | Kafka would delete from S3 too. No script or setting does it any more (TS6, TS9); the alert `FactTopicExpires` compares each fact topic's first offset with 0 | 6.2 (no script), alert test |
| F8 | A topic is deleted by hand | Its history is gone (TS11). `FactTopicRecreated` fires as today; consumers start over by topic id (`topic-ids`) | existing |

Idempotency is unchanged: the offsets of a fact are the same from disk and from S3, so the watermark (`data-retention` DR6) and the processed
rows guard a replay as before. No dead-letter handling is added.

**Root acceptance scenarios:** 3 (Kafka down during uploads) is unchanged and re-run (`outbox_kafka_down`), since the broker's image changes. 1, 2, 4, 5 and 6 are not touched; the 2002 error contract does not apply.
7 (load spike): slice 8 measures the broker with tiering on.

## 5. Observability

The broker's JMX allowlist (`infra/kafka/jmx-exporter.yml`) gains Kafka's own tiered-storage metrics, per topic, for the five fact topics:

| MBean (`BrokerTopicMetrics`) | Use |
|---|---|
| `RemoteCopyBytesPerSec`, `RemoteFetchBytesPerSec` | Upload and replay traffic |
| `RemoteCopyErrorsPerSec`, `RemoteFetchErrorsPerSec` | `KafkaTierCopyFailing`; a panel |
| `RemoteCopyLagSegments`, `RemoteCopyLagBytes` | What is waiting to go up |
| `RemoteLogSizeBytes` | Size in S3 beside the size on disk |

Exact metric names after the exporter are fixed in the spike; labels are topic (and partition) only.

**Alerts:** `KafkaTierCopyFailing` (copy errors, or a copy lag that does not fall, for 1 hour: not data loss, the disk grows); `FactTopicExpires` (F7; the
source of the first offset is chosen in the spike, left out if Kafka exposes none). **Go:** `LakeSinkDown`, `LakeSinkStuck`, `LakeLagHigh` (PR 2), `EconomyPaymentsPausedLong` (PR 1:
a long pause loses nothing any more). The Economy, Inbox and Challenges alerts say again that the facts wait on the topic, without a limit.
**Grafana:** the Overview gets "fact topics: on disk and in S3"; `data_lake.json` goes (PR 2).

## 6. Test plan

### 6.1 Spike (before PR 1; results in section 9). A throwaway broker, not the dev stack
1. Kafka 4.4.0 with the plugin and SeaweedFS: start, create a tiered topic, close segments, see them uploaded and deleted from the disk, read from offset 0.
2. **Pass:** every record comes back once, in order, with its key, headers and offset; `--time earliest` is still 0; a `Confluent.Kafka` consumer (ours) reads it, not only the Java one.
3. Store stopped: broker keeps serving, starts without it (F4), catches up.
4. An existing topic switched to tiered keeps everything.
5. Numbers: memory with the 1 GB heap, image size, start time, the replay's speed from S3 against disk, the settings left open in section 3.
6. **Fail → stop and report.** The store's fallback (TS3) is tried once; if that fails too, the lake stays and `lake.sh expire` is run again.

### 6.2 Unit tests (no Docker)
- `FactRetentionTests` becomes the new rule: empty → plain and forever; set → tiered, that local retention, `retention.ms=-1`; never a finite total retention; the dead letters unchanged.
- **No script sets a finite `retention.ms` on a fact topic** (the text of `tools/` is searched).
- Pins: the plugin's version and checksums, one SeaweedFS tag, compose's settings, the dashboard's and alerts' metric names (`DashboardTests`, `promtool`).

### 6.3 Docker tests (`Rpg.Hosting.Tests`, the built broker image and SeaweedFS, tiny segments, cleanup every second)
- `AFact_MovesToTheStore_AndReadsTheSame`: uploaded, gone from the disk, read again from offset 0; equal byte for byte.
- F1, F2 and F3 as named in section 4.
- **The proof, `Analytics_RebuiltFromFactsOnlyInTheStore_IsTheSame`** (`Rpg.Analytics.Tests`, taking over from 7c's restore test): the golden stream goes through all five topics; the test waits until the
  first facts of each are only in S3; Analytics is rebuilt into an empty database; every table and view is equal.

The plugin image starts only in these suites; the other Docker projects keep the plain image.

### 6.4 On the dev stack (PR 1)
- A throwaway stack (`DEV_STACK_DB`) with a small `local.retention.ms`: play a run, see its facts leave the disk, `tools/analytics_rebuild.sh`, same numbers.
- Then 2.2 on the real topics, read back; `outbox_kafka_down` and `analytics` e2e.

### 6.5 Removing the lake (PR 2)
- Everything from 7c that nothing uses: `infra/kafka-connect/`, `Rpg.Hosting/Lake/`, `AWSSDK.S3`, `--lake-check` and `--restore-from-lake`, `tools/lake.sh`, `--from-lake`, the e2e directive `#! lake` and `lake_rebuild`, its tests and
  fixtures, dashboard, alerts, Prometheus jobs, the profile `lake`. A repo search for `lake` leaves only specs and history.
- The bucket `rpg-lake`, the `connect-*` topics and the sink's group on the dev stack are deleted **after the user's OK**, once 6.4 passed.
- Full .NET suite, `tools/e2e.sh --check`. `specs/data-lake.md` gets a "withdrawn, replaced by `tiered-storage`" note on top and keeps its record.

**Golden vectors:** the existing Analytics golden stream; no new wire format.

## 7. Questions for the user
The user approved the spec without changing these, so the recommendations apply; both can still be changed before PR 1.
- **Q1, days on the broker's disk (TS5):** recommended 30, as you chose for every topic. 7 would show tiering at work sooner; at this size it makes no other difference.
- **Q2, when the old lake data goes (6.5):** recommended right after 6.4 passed, so nothing stale is left. Alternative: keep the volume until slice 8.

## 8. Out of scope
Tiering the job topics; encrypting or compressing the segments in S3; the plugin's Iceberg mode (alpha); more than one broker; running against AWS itself (the endpoint is a setting);
recovering the S3 data of a lost cluster; the measurement under load (slice 8).

## 9. As built
### 9.1 The spike (2026-12-20): passed, with SeaweedFS
A throwaway stack, since removed. Kafka 4.4.0, the plugin 1.2.1, SeaweedFS 4.58.
- **Pass criteria:** a new tiered topic and an existing one that was switched: segments uploaded, gone from the disk, read again by `Confluent.Kafka` with the same SHA over offset, timestamp, key, headers and
  value; `--time earliest` stays 0. An idle partition's active segment is closed and uploaded too once its facts pass the local retention (TS8).
- **Failures:** F1 to F5 as section 4 now says. F2: the consumer gets a non-fatal `ConsumeException` and stays at its offset. F3: three uploads under way at the kill, nothing lost. A finite `retention.ms` on a tiered
  topic did delete the facts in S3 (F7), and deleting a topic its objects (F8). `remote.log.copy.disable=true,local.retention.ms=-2` leaves S3 readable (2.4).
- **Numbers:** image 740 → 958 MB; start about 4 s; about 1.2 GB in use with the 1 GB heap.
- **The cache decides the replay.** Without one, 600 MB read pulled 4.1 GB from the store (about 100 MB/s): every fetch reads its chunk again. 64 to 256 MB in memory barely helped (2 to 3.6 GB). 1 GiB on disk with 16 MiB
  prefetch: 662 MB pulled, 163 MB/s, 208 from the cache; a topic of 2.5 GB, larger than the cache, 161 to 194 MB/s, also with three readers.
- **Found while building PR 1: a store that hangs (accepts and never answers) is silent by default.** The upload waits for ever: 5 minutes without an error, and the lag metric stays 0, since Kafka counts it only after an
  upload round. With the S3 timeouts above it becomes an ordinary, retried, counted error (`StoreHangs_TheUploadFails_ThenCatchesUp`).
- **`RemoteLogSizeBytes` reads too high after an outage:** failed copies stay counted. The Overview's panel says so.

### 9.2 PR 1 (`feat/tiered-storage`)
- **Broker:** `infra/kafka/Dockerfile` (the plugin, checksummed), the settings in compose's `kafka`, image tag `rpg-kafka:4.4.0-tiered-1.2.1` so that no stack starts an older image with the new settings.
  `seaweedfs` is a core service; `store-init` (`infra/kafka/store-init.sh`) makes the bucket. The broker waits for neither (F4).
- **Topics:** `KafkaOptions.FactLocalRetention`, `JobTopic.LocalRetention` and `JobTopic.Configs()` in `VerifyKafka`. `Kafka:FactRetention` is gone. 30 days are set by `tools/dev_stack.sh` and by compose for Economy and Challenges.
- **Guards:** `tools/fact_topics.sh keep`, run by every `dev_stack.sh start`, gives a fact topic that still has 7c's 30 days its "forever" back (services never change a topic). `analytics_rebuild.sh` refuses, before it drops
  anything, when a fact topic expires or when the broker cannot read a fact that is in S3 only.
- **Metrics:** rules in `jmx-exporter.yml` for the fact topics, with `kafka_log_log_start_offset` as the source for `FactTopicExpires` (critical); two panels on the Overview (on disk and in S3; waiting and errors).
- **A gap in the shared consumer, found by the review and fixed (`FactConsumerHost`):** a fetch error that came while a batch was being gathered threw away the facts already in it, and nothing read them again (reproduced: new facts lost while
  the store was away). Such errors were rare before; with S3 behind the topics they are normal. Now the batch closes there and is handled.
- **Out:** `lake.sh expire` and `hold`, `dev_stack.sh`'s holding, the marker `lake/proven.json` (only `expire` read it), `EconomyPaymentsPausedLong`.
- **Tests:** `tests/Rpg.Hosting.Tests/Tiered/` (the rule, the pins, F1 to F3, the hanging store, no credentials in the broker's log), `RebuildFromStoreTests` in `Rpg.Analytics.Tests` (the proof), and F6 in `RunFactTests`.

### 9.3 On the dev stack (6.4, 2026-12-21): passed
- **Throwaway stack** (`DEV_STACK_DB=tier64`, `Kafka__FactLocalRetention=00:05:00`, the new image): its five fact topics were made tiered by the services (5 minutes on disk, `retention.ms=-1`, `segment.ms` 1 day). A bot run of The Descent
  (smart policy, Warrior, Cleric, Arcanist, Bard) **won**, every verdict in, paid (completion marks and challenge grants). 848 facts (331 / 64 / 332 / 89 / 32). About 20 minutes after the broker started, every partition's
  local start equalled its end and `--time earliest` stayed 0: every fact in S3 only, the idle partitions' open segments included (TS8).
- **Rebuild:** `DEV_STACK_DB=tier64 tools/analytics_rebuild.sh --yes` passed its guards and replayed 517 facts (Analytics keeps none of `ActionVerified`, G8) from S3. All 27 tables (write-time columns left out) and all 15 materialized views
  are identical before and after (row count and an md5 over the sorted rows).
- **The real topics (2.2):** the five altered by hand, read back (`remote.storage.enable=true`, `local.retention.ms=2592000000`, `retention.ms=-1`, `segment.ms=86400000`); `fact_topics.sh check` clean. Each partition holds one open
  segment from 2026-12-16, so nothing was uploaded yet: a segment closes and goes up when the partition's next fact arrives (it is older than a day). Copy lag 0.
- **E2e:** `analytics` and `outbox_kafka_down` (alone) pass. After `outbox_kafka_down` restarted the broker, the real topics kept their settings and all 332 facts of `tier64.run.verified` were read again from S3.
- **Clean-up (user's OK):** the stack went back to its own databases (`dev_stack.sh start`, no warnings, the real topics untouched by `fact_topics.sh keep`, every consumer at lag 0). The `tier64` topics, groups, databases and Redis keys
  were deleted; Kafka removed the deleted topics' folders from `rpg-kafka` by itself within two minutes, leaving the bucket empty.

### 9.4 PR 2 (`chore/remove-data-lake`)
- **Out, all of 6.5:** `infra/kafka-connect/`, the compose profile `lake`, `Rpg.Hosting/Lake/`, `AnalyticsRestore`, `AWSSDK.S3`, `--lake-check`, `--restore-from-lake`, `tools/lake.sh`, `--from-lake`, `--no-lake`, the e2e
  directive `#! lake` with `lake_rebuild`, their tests and fixtures, `data_lake.json`, `LakeSinkDown`, `LakeSinkStuck`, `LakeLagHigh`, the Prometheus jobs `kafka-connect` and `seaweedfs` (only the lake's dashboard read it; the store's
  metrics port is off again), and `FactParking`'s switch for no dead letter (only the restore used it).
- **`FactTopicRecreated`** no longer tells how to start a new life in the lake. It says that the facts in S3 are gone only after a topic delete (after a lost broker volume the objects are still there: do not clear them), and not to rebuild Analytics from the new topic: it starts at offset 0, so the rebuild's guard sees nothing missing.
- **The store's volume keeps its old name, `lakedata`.** It holds `rpg-kafka` too: under a new name the store would start empty and the facts that are in S3 only would be lost (`TheStoresVolume_KeepsItsName`).
- **`infra/.env` changes once by hand:** `LAKE_ACCESS_KEY` → `STORE_ACCESS_KEY`, `LAKE_SECRET_KEY` → `STORE_SECRET_KEY`, the values as they are. Until then every `docker compose` command and `dev_stack.sh start` stop with that name.
- **The first `dev_stack.sh start`** on this version removes the container `rpg-kafka-connect-1` (`--remove-orphans`).
- **Done on the dev stack (2026-12-21, with the user's OK):** the keys renamed, the bucket `rpg-lake`, the topics `connect-configs`, `connect-offsets`, `connect-status` and the group `connect-lake-sink` deleted. Before it, every partition of the five fact topics still started at offset 0; the counts were the same after it.
- **Open, found by the review; section 10 (PR 3) closes both:** nothing alerts when the store itself is down until a segment has failed to upload for an hour (up to about a day later); and `tools/analytics_rebuild.sh` cannot tell
  that a topic was recreated once `FactTopicRecreated` has resolved (10 minutes).
- **e2e:** `analytics` and `challenges` pass (2026-12-21); the other scenarios were not run.

## 10. PR 3: the store-down alert and a rebuild that can be undone (`feat/tiered-storage-rebuild`)
Status: **approved by the user and built 2026-12-23 (10.6).** Closes the two gaps left open in 9.4. The user approved the direction 2026-12-23. **RB3, RB5 and RB7 go beyond
what was approved first, and were approved with the section.** No game change, no `Rpg.Contracts` change, no service code change, no migration.

### 10.1 Decisions

| # | Decision | Recommendation | Why |
|---|---|---|---|
| RB1 | How the store's outage is seen | SeaweedFS's metrics port is back (`-metricsPort=9327`, not published), with the Prometheus job `seaweedfs`; **`StoreDown`: `up{job="seaweedfs"} == 0` for 5 minutes, `warning`**. No dashboard | `KafkaTierCopyFailing` needs a segment to upload and then an hour, so up to about a day. A warning, because no fact is lost and new facts flow (F1) |
| RB2 | The old database | **Renamed to `<database>_previous`, not dropped**, until the new one has passed the comparison; then dropped. So `_previous` exists only while a rebuild is unfinished | The database is the only other record of what the topics held. One marker, and it is the data itself: no state file that could disagree with it |
| RB3 | What is compared | **The rows' primary keys, not only the counts: every key in the old database must be in the new one** (extra rows are fine), **and a column that was filled in the old row must be filled in the new one** | **Changes the approved "compare counts".** Facts that arrive during the rebuild raise the new counts: 5 rows lost and 10 new ones look like a gain. Keys cannot hide it. The columns, because one row can come from two topics: `RunVerified` (`run.verified`) makes a `runs` row too, so if `run.facts` is recreated a verified run keeps its row but loses `started_at` and `ended_at`; its missing `floors` give that away only if it had a verified floor |
| RB4 | Which tables | Every table in `public` **except** `processed_events` (trimmed after 7 days), the three `*parked_events` (**as built:** each fact still parked in the old one must be handled or parked in the new one), `consumer_offsets`, `schema_migrations`, `view_refreshes`. Views are not compared (derived) | A list of exceptions, so that a new projection table is compared without anyone remembering it |
| RB5 | When it is caught up | The topics' end offsets are read once, **after Analytics stopped**; caught up when every group has committed up to them. **No progress for 10 minutes, or the service gone: the old database is put back** | Whatever the old database holds lies before those ends. Waiting for lag 0 might never end under traffic. The limit is on standing still, not on the total: a long replay from S3 is normal |
| RB6 | Something is missing | The tables, the number of missing keys and of emptied columns, and the first five of each are printed, **the old database is put back**, exit 1. `--accept-differences` keeps the new one instead, and prints the same report | A code change may drop rows on purpose. Only the person who made it knows |
| RB7 | Analytics is not running | **Refused before anything is touched** ("start it first"). Today the script goes on and leaves the replay for later | Without the service nothing replays, so nothing can be compared |
| RB8 | One broker | Stays (user, 2026-12-23). Three brokers may be a later slice | |

Not used: comparing topic ids. The consumer overwrites the stored id when it meets the recreated topic (`topic-ids` TI4), so afterwards nothing remembers the old one.

### 10.2 `tools/analytics_rebuild.sh [--yes] [--accept-differences]`
1. **An unfinished rebuild first.** If `<database>_previous` exists, the last run was cut off: the script says so, asks (unless `--yes`), puts the old database back (below), and **stops there**. A
   rebuild is then a new run. This needs neither a running Analytics nor the checks of step 2.
2. **The checks of today, unchanged** (first offsets 0, nothing expires, S3 readable), plus RB7. Then the question. Both databases exist side by side until step 6; the disk space for that is not checked.
3. Stop Analytics, read the end offsets (RB5), reset the three groups to the earliest offset.
4. Rename the database to `_previous` (its remaining connections are ended first; a rename needs none), create the empty one, delete the leaderboard keys, start Analytics the way it ran.
5. Wait until caught up (RB5), printing the progress.
6. Compare (RB3, RB4). **Nothing missing, or `--accept-differences`:** drop `_previous`, exit 0. **Otherwise** put the old one back, exit 1.

**Putting the old database back:** stop Analytics, **reset the three groups to the earliest offset**, drop the new database if it exists, rename `_previous` back, delete the leaderboard keys, start Analytics if it ran.
- **Why the earliest offset:** the groups have moved past facts that only the new database saw. The old database's watermark skips what it has applied (`data-retention` DR6), so rereading everything
  changes nothing and adds only what it missed. If the topic was recreated, the watermark belongs to the new life already, or is reset by TI4.
- **One run at a time** per database (a lock file in `build/dev-stack/`; a killed run's lock is recognised by its process): a second run would take the first one's old database for a cut-off run's.
- **Every step can be repeated.** `_previous` goes away only with the rename, so a second cut at any point leaves step 1 to do again. The old database is dropped in one place only: step 6, after the comparison.

`DEV_STACK_DB=previous`, or a name ending in `_previous`, is refused, by `dev_stack.sh` too: its database would be another stack's marker.
**`tools/dev_stack.sh start`** warns when `<database>_previous` exists: the dashboard may show a half-built database, run `tools/analytics_rebuild.sh`.

### 10.3 Failure modes

| # | Failure | Behaviour | Test (10.5) |
|---|---|---|---|
| F9 | The store is down and nothing is being uploaded | `StoreDown` after 5 minutes | promtool |
| F10 | The store runs but hangs or refuses | `up` stays 1; as today, only `KafkaTierCopyFailing` sees it (S3 timeouts, 9.1) | existing |
| F11 | A fact topic was recreated, `FactTopicRecreated` has long resolved, someone rebuilds | First offset 0, so the checks pass. The old rows are missing in the new database: put back, exit 1 | recreated |
| F12 | As F11, with more new facts than were lost | The same: keys, not counts (RB3) | recreated |
| F13 | The script is killed, at any point | The old database is whole, under one of its two names; the next run puts it back | interrupted |
| F14 | The store or Kafka goes away during the replay | The consumer waits and goes on (F2). The store away for longer than 10 minutes: put back. Kafka itself away for that long: the groups cannot be reset, so nothing is stopped or put back, `_previous` stays and the message says to run the script again once Kafka is there | stub |
| F15 | Facts arrive during the rebuild | The new database has them; after a put-back the old one reads them from the topic | Docker test |

**Limits, accepted:** after a put-back the old database reads the topics from their start, the facts in S3 first. If the store is away just then, new facts wait until it is back (the script says so); nothing is lost. Two filled values that differ are not reported. They differ rightly when new facts arrived during the rebuild (a run moved on, a wallet changed). Dashboards show partial numbers during a
rebuild, as today.

### 10.4 Observability
`StoreDown` joins the group `tiered-storage` in `infra/prometheus/alerts.yml`. Its text: no fact is lost, the disk grows, old facts cannot be read (a rebuild refuses or waits), check `docker compose ps seaweedfs` and its logs, never
remove the volume `lakedata`. `FactTopicRecreated` stops saying that the script cannot tell that facts are missing: it now puts the old database back. No new metric, no dashboard.
Prometheus runs under the profile `observability`, so without it there is no alert, as for all the others.

### 10.5 Test plan
- **promtool** (`alerts.test.yml`): `StoreDown` silent after 4 minutes, firing after 6, resolved when the store is back; a 2-minute restart never fires. The two `FactTopicRecreated` texts updated.
- **Pins** (`TieredConfigTests`): the store's metrics port equals the Prometheus target and is not published.
- **`tools/e2e.sh --check`** (stand-in for docker, no infrastructure): today's refusals stay; new ones: Analytics not running, a stack named `previous`. Then the order of the calls: `_previous` is never dropped before the comparison;
  a missing key puts it back, and so does an emptied column; with `--accept-differences` it is dropped; an existing `_previous` is put back and nothing else happens; no progress puts it back.
- **Docker test** (`Rpg.Analytics.Tests`): `OldDatabase_ReadFromTheStart_ChangesNothing_AndTakesWhatItMissed`: after a full projection the receipts are deleted (as retention does), new facts are published, the groups go back to the
  earliest offset; the old rows are unchanged and the new facts are in. This is the claim the put-back rests on.
- **Live, on a throwaway stack** (`DEV_STACK_DB=rebuild`, with a bot run's facts), results in 10.6:
  1. *Normal:* exit 0, no `_previous` left, tables equal.
  2. *Recreated:* one fact topic deleted and made again, more new facts published than it had; exit 1, the missing keys named, the old numbers back and the new facts in. Once with `run.facts` and a verified run
     lost on floor 1 as the only run: only its emptied columns show the loss.
  3. *Interrupted:* killed after the rename, and again during the replay; the next run puts the old database back both times.
- The real dev database is not rebuilt. Clean-up of the throwaway stack only after the user's OK. Then the .NET suite and the e2e `analytics`; 2.3 and the script's header are brought up to date.

### 10.6 As built
- **Alert:** as RB1. `StoreDown` in `alerts.yml`, the job `seaweedfs`, the metrics port in compose; promtool cases and the pin `TheStoresMetricsPort_IsScraped_AndNotPublished`.
- **Script:** `tools/analytics_rebuild.sh` as 10.2. The comparison streams each old table's keys and filled columns into a temporary table of the new database; a table without a primary key is compared by whole rows. A
  table that is gone or has another primary key is reported with all its rows. `REBUILD_STALL_SECONDS` (600) is the limit of RB5. A `DEV_STACK_DB` over 40 letters is refused: Postgres cuts names at 63, and the marker with them.
- **Found by the review and fixed:** two runs at once could have dropped both databases (now a lock whose takeover from a killed run is atomic, and `_previous` is looked for again right before the drop); `dev_stack.sh` still started a stack named `previous`; with Kafka away
  the put-back stopped Analytics and got no further (F14 now says what happens); the warning of `dev_stack.sh start` did not show while Analytics ran; a group whose offsets could not be read for a moment counted as progress; one
  failed question to Docker ended a replay (now five in a row); a rename whose answer was lost counted as failed; an unrelated topic without a leader, or missing topics, blocked the put-back; a failed restart was not reported; facts parked in the old database
  could go with it unseen (RB4); other stacks and e2e looked for their databases through `rpg_analytics`, which a cut-off rebuild has renamed (now through `postgres`).
- **Tests:** `PutBackTests` (Docker) and 23 cases in `tools/e2e.sh --check`, each on a copy of the script with stand-ins.
- **Live (`DEV_STACK_DB=rebuild`, 2026-12-23):**
  1. *Normal:* exit 0, every table identical (81 facts of real runs, with the final script; about 50 s).
  2. *Recreated `run.facts`,* which held 3 facts of a verified run abandoned on floor 1, then 11 new ones: no row was missing, `runs: 1 rows lost a column` named it, exit 1, the old data identical. With `--accept-differences`
     (the same report) the new one was kept.
  3. *Recreated `run.actions`,* with a run played during the rebuild: 46 actions, 15 battles, 47 moves and 6 offers named as missing, exit 1; the old rows unchanged and the new run's action in the old database.
  4. *Killed* after the rename, and again while Analytics replayed: `dev_stack.sh start` warned, the next run put the old database back, identical both times. Two runs at once: the second was refused.
  5. *A fact parked in the old database only* was named as missing. `StoreDown` fired with the store stopped and cleared once it was back.
- **Suites:** .NET 1807 of 1807 (before the last script changes; the tests that read the scripts again after them), the e2e `analytics`, promtool.
