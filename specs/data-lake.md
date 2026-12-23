# Spec: data-lake: every fact archived in object storage, Analytics rebuilt from it, the fact topics given a retention

> **Withdrawn 2026-12-21, replaced by `tiered-storage` (7d, user 2026-12-20):** Kafka itself now keeps every fact, the older ones in S3. The sink,
> the check, the restore, the retention and `tools/lake.sh` are removed; nothing below exists any more. Kept as the record of what was built and measured.

Slice 7c (roadmap "Next up" 1; added 2026-12-14, user, during the `data-retention` review, its DR10). Status: **Done** (PR 1 #196, PR 2 #198, PR 3 #199, 2026-12-19, section 9; reviewed 2026-12-16, every
question of section 7 decided by the user). Builds on `data-retention` (DR10: the fact topics stay `retention.ms=-1` until a lake holds every
fact and a rebuild of Analytics from it is proven), `apache-kafka` (7b2: Apache Kafka 4.4.0, `infra/kafka/Dockerfile`,
the JMX exporter) and `topic-ids` (7b3: its rule L1, a restore goes only into fresh consumers, never into a live topic).

**New infrastructure (an object store, Kafka Connect with one sink connector), one restore path in `Rpg.Hosting` used by
Analytics, a completeness check, and then a retention on the five fact topics. Trimmed by the user (2026-12-16) to what
the retention needs: the query tool and the topic-recreate tooling are out (section 8). No `Rpg.Contracts` change, no game change.**

## 0. Decisions for review

| # | Decision | Recommendation | Why |
|---|---|---|---|
| DL1 | A lake, not Kafka's tiered storage | **A real lake: files in object storage written by a sink, readable without Kafka.** Kafka's tiered storage (KIP-405) is **not** used in this slice | The roadmap asks for three things: the topics **expire**, a **rebuild** reads the archive, and a **query engine** (DuckDB) can look at it (the files are readable by any engine; the tool itself is out of this trimmed slice, section 8). Tiered storage gives only the second: the topic still keeps everything (its total retention stays unbounded, only the local part moves), the remote segments are in Kafka's log format (with the Aiven plugin, chunked and optionally compressed or encrypted), readable only through a broker, and Apache Kafka ships no S3 implementation (a third-party plugin in the broker's classpath). It solves broker disk, which is not our problem. It stays a candidate for slice 8 if the load runs show broker disk pressure |
| DL2 | The sink | **Decided (user, 2026-12-16): Kafka Connect** (the `connect-distributed.sh` runtime that ships in the pinned `apache/kafka:4.4.0` image) running **Confluent's S3 sink connector** (`io.confluent.connect.s3.S3SinkConnector`, `confluentinc/kafka-connect-s3` from Confluent Hub), the plugin zip added to the image with a checksum, version pinned at the spike (6.1). One worker, one connector `lake-sink`, 4 tasks (as built; was one per partition: the five topics have 60, and four carry them, section 9). **Licence:** the Confluent Community License: free to use, run, modify and run in production; source public; the one restriction is offering it as a service that competes with Confluent, which this project never does. Source-available, not OSI open source: noted, accepted (it costs nothing, unlike Redpanda's tiered storage in 7b2) | The industry's usual shape (Kafka as the pipe, Connect as the copy, a lake as the archive) with **the most deployed S3 connector**; mature, widely documented, runs on plain Apache Kafka Connect (no Confluent Platform). No sink code of ours to own. **Rejected:** Aiven's S3 sink (Apache 2.0, same pattern, but less deployed; the first draft's pick, changed by the user); Redpanda Connect (another runtime beside Kafka for one job); **our own .NET sink on `FactConsumerHost`** (would know the topic id, but it reimplements Connect: partition assignment, rebalances, file rolling, offset commits after upload); **Apache Iceberg's Kafka Connect sink** (exactly-once Parquet tables, but a catalog service, a .NET restore through DuckDB, and per-type payloads in one table: a later slice if wanted, section 8) |
| DL3 | The object store | **Decided (user, 2026-12-16): SeaweedFS** (Apache 2.0) **as the local stand-in**, one container in `weed server -s3` mode, pinned by tag; buckets created by a one-shot init container. **Not MinIO** (the roadmap's name): MinIO stopped publishing community images in October 2025 and archived its repository in 2026. Everything we write talks **only the S3 API** (the connector, `AWSSDK.S3` in .NET, any query engine later), so the cloud's S3 or another store is a config change. **Production target:** a cloud object store (AWS S3, or its Azure and Google equivalents) or, on premises, **Ceph's Object Gateway** (S3 API), the usual self-hosted store at large companies; either is reached by changing the endpoint, region and credentials, no code change | SeaweedFS is the most cited successor to MinIO for this role, actively developed, one container. **Rejected:** Garage (AGPL-3.0; its single node needs a layout and key setup step); a community MinIO fork (Chainguard, pgsty: an unmaintained upstream is not what we pin); Ceph itself locally (several daemons; its single-container demo images are not maintained for real use: memory and start time in every dev stack and test for no gain, since the slice only needs the S3 API) |
| DL4 | The file format | **Decided (user, 2026-12-16): JSON lines, no Parquet in this slice.** The raw ("bronze") layer, **three gzipped files per flush, line-aligned**: the **values** with `ByteArrayFormat` and `ByteArrayConverter`, one fact per line, **the envelope's bytes exactly as produced** (so the values file is itself JSON lines, extension `.jsonl.gz` through `format.bytearray.extension`); the **keys** (`store.kafka.keys=true`, `StringConverter`, `.keys.json.gz`) and the **headers** (`store.kafka.headers=true`, the five headers `message-id`, `fact-type`, `schema-version`, `occurred-at`, `traceparent` through `StringConverter`, written as JSON, `.headers.json.gz`). Line *i* of the three files is one record; its **offset is the file's start offset + i** (contiguous offsets, F9). A value containing a line break is impossible (`RpgJson` writes compact JSON; a test pins it, 6.2) | The facts are JSON envelopes without an embedded schema; Parquet would need Connect structs with schemas (a schema registry, or schemas in every message) and a re-serialized value. Bytes kept as produced are what the restore needs (the handler parses exactly what Kafka would have given it), and any engine (DuckDB, Spark, Trino) reads the values files directly. **Parquet later:** a compaction step from bronze into a typed ("silver") layer, if querying gets slow; not this slice (Q4). The spike confirms the exact names and shapes of the keys and headers files (6.1) |
| DL5 | The layout | Bucket **`rpg-lake`**, `topics.dir=facts`, the **`TimeBasedPartitioner`** with `timestamp.extractor=Record`, `partition.duration.ms=86400000`, `path.format='date'=YYYY-MM-dd`, `timezone=UTC`: objects `facts/<topic>/date=<yyyy-MM-dd>/<topic>+<partition>+<start offset, 10 digits>.jsonl.gz` (and its `.keys` / `.headers` siblings). `<topic>` is the topic's full name, prefix included (`DEV_STACK_DB` stacks and e2e get their own directories). The date is **the record's timestamp** (the producer's create time, i.e. the relay's send), so a day's directory holds that day's facts. The partition and start offset make every object's name **deterministic**: a retried flush of the same records overwrites the same object | Connector's own naming (`topic+partition+startOffset`); the Hive-style `date=` directory is what DuckDB, Spark and Athena prune on |
| DL6 | Delivery | **Decided (user, 2026-12-16): at least once, deduplicated on read.** The connector commits a partition's offset only after its objects are uploaded; a crash between the two re-reads the records and writes them again. **Confluent's sink is exactly-once only with deterministic rotation** (by record count `flush.size` and record time `rotate.interval.ms`); record-time rotation closes a file only when a later record arrives, so **an idle partition's last records would stay unwritten** until its next fact: on a quiet dev stack for days, and past the retention a loss. So this slice also rotates **by wall-clock** (DL7), which makes boundaries non-deterministic after a restart: an object may overlap another. **Every reader deduplicates on (topic, partition, offset)** and orders by offset. `errors.tolerance=none`, `behavior.on.null.values=fail`, no dead-letter queue: a record the sink cannot write stops the task (an alert), it is never skipped | A lake with a hole is worse than a late lake: the rule is "the lake holds all", and a lake that always catches up within minutes is what `check` and the e2e proof can wait for. With the value as opaque bytes there is nothing in a fact that can fail to convert, so a stopped task means a store or network problem, which retrying fixes. Deduplication is cheap (a sort by offset per partition) |
| DL7 | Flushing | Roll a file at **`flush.size=10000`** records, or **`rotate.schedule.interval.ms=60000`** (wall clock, UTC), whichever first; `rotate.interval.ms` (record time) also 60000. So the lake is at most about a minute behind, idle partitions included | Small enough that "caught up" is quick to reach in tests and e2e; large enough to avoid one object per fact. Slice 8 measures and adjusts |
| DL8 | The topic's life | The object names cannot carry the topic id (Connect does not know it). A fact topic is **recreated only by an operator** (`FactTopicRecreated`, `topic-ids` TI4). **Trimmed (user, 2026-12-16): no tooling, a runbook step in the alert's text:** stop `lake-sink` (Connect's REST `PUT /connectors/lake-sink/stop`), delete its offsets (`DELETE /connectors/lake-sink/offsets`; as built: the alert comes after the new topic is in use, so the sink may already have copied its first facts into the old directory and committed them; without this they would be missing from the new life. Every topic is copied again from its first retained offset, and readers drop the repeats), change `topics.dir` in `infra/kafka-connect/lake-sink.json` to `facts-<n>` (the next free number; in the file, because every stack start registers it again), write `lake/lives.json` by hand and run `lake-init`, which starts the sink again. `lives.json` holds: per recreated topic, the directory its current life starts in and the topic's new id. The restore and `check` read `lives.json` if it exists and read each topic from its current life's first directory onward (a topic not recreated simply continues in the new directory); without the file, every topic has one life starting in `facts`. **Rejected:** detecting it in the sink (impossible in Connect), ignoring it (a recreate on the same day would overwrite the old life's objects with equal start offsets: silent loss), a `lake.sh new-life` command (the first draft: tooling for an incident that may never happen) | Rare (an incident), so a manual step is acceptable; the alert's text names it |
| DL9 | The restore | **Lake first, then Kafka, handed over by offset.** A one-shot command of the service binary, **`Rpg.Analytics --restore-from-lake`** (as Economy's `--copy-from`), on an **empty** database only (refused otherwise: `topic-ids` L1). Per consumer group and per topic partition: (1) read the lake's objects for the partition in offset order, deduplicated; (2) hand them to the group's `IFactHandler` in batches exactly as `FactConsumerHost` would (same `FactMessage`: topic, partition, offset, key, value, headers, the **live topic's current id**; the watermark raised per batch); (3) **set the group's committed offset to the lake's last offset + 1**, which must be **at or above the topic's earliest retained offset**, otherwise the lake has a hole and the restore stops with an error naming the partition and the missing range; (4) exit. The service then starts normally and reads the rest from Kafka. **Never writes to Kafka** | Writing the lake back into topics (an S3 source connector) needs restore topics and a switch-over from them to the live ones, and a copy into a live topic is exactly what L1 forbids. Reading the lake directly into the handler reuses every line of the projection code, and the handover is one number per partition. Only Analytics is a pure projection of facts; Economy, Challenges and the Inbox are sources of truth for their own state and are not rebuilt from facts (their consumers use the lake only if a future fresh consumer needs history) |
| DL10 | The restore's place | The generic part in **`Rpg.Hosting/Lake/`**: `LakeReader` (list, download, gunzip, parse, deduplicate, order), `LakeRestore<THandler>` (the loop of DL9 for one `FactConsumerSettings<THandler>`), `LakeOptions`. Analytics calls it for its three groups (`rpg-analytics`, `rpg-analytics-economy`, `rpg-analytics-challenges`) | One mechanism any fact consumer can use, as `FactConsumerHost` and `RetentionHost` are |
| DL11 | Rebuild script | **`tools/analytics_rebuild.sh` gains `--from-lake`**: the same steps (stop, drop and recreate the database, delete the boards), then `--restore-from-lake`, then the normal start. **Without `--from-lake` it refuses** once any fact topic's earliest offset is above 0 (the topic has expired data, a replay from the topic alone would be incomplete), naming the option | Today's rebuild resets the groups to the earliest offset and replays; after this slice that silently loses the expired part |
| DL12 | Querying | **Out of this slice (user, 2026-12-16).** The lake is queryable by any engine that reads gzipped JSON lines over S3 (DuckDB on a laptop; Trino, Spark or Athena as shared engines); a query tool or engine is a later slice (section 8) | Nothing in this slice depends on it: the restore, `check` and the retention read the files with `AWSSDK.S3` |
| DL13 | The gate before any retention | `tools/lake.sh check` reports, per fact topic and partition, the lake's contiguous range against the topic's: **lake complete** means the lake's offsets for the partition run without a gap from the topic's first offset ever written (0 in the current life) up to the connector's committed offset, and the connector's lag is under `flush.size` (DL7). `tools/lake.sh expire` applies the retention (DL14) **only if** `check` passes for every partition of the five topics **and** the restore proof (6.5) has passed on this stack (a marker object `lake/proven.json` that the e2e scenario writes with the time and commit). Both refuse otherwise and say why | The roadmap's rule turned into a check instead of a promise: no topic gets a retention before the lake holds all of it and a rebuild from the lake is proven |
| DL14 | The topics' retention | **30 days (user, 2026-12-19; 7 days until then, decided 2026-12-16): `retention.ms` = 2592000000** on `run.actions`, `run.facts`, `run.verified`, `economy.facts`, `challenge.facts`. Existing topics changed once by `tools/lake.sh expire` (`kafka-configs.sh --alter`, through the AK8 CLI wrapper); new topics created with it where the lake runs: **`Kafka:FactRetention`** (default **forever**, so tests, e2e without the lake and any stack without a sink keep everything); compose sets it to 30 days on the services only under the `lake` profile's env file. `verify.*`, the verdict and the dead-letter topics keep theirs | The same as the main job topics (`verify.steps`, `verify.verdicts`) and Kafka's default, so the stack's main topics share one window (the retry and dead-letter topics keep 30 days too). 30 days is still far beyond the sink's alerts (5: `LakeSinkDown` after 5 minutes, `LakeLagHigh` after 1 hour); a sink outage left unfixed for a week loses facts (F8). 30 days was the first draft's proposal. A service never alters an existing topic's settings (as it never changes a partition count today, `kafka-jobs` F14) |
| DL15 | The lake's own retention | **None: the lake keeps every fact for ever** (no lifecycle rule on the bucket). Removing data from it is an operator's manual job, as for Analytics (DR9) | The lake is the archive the rest of the retention rests on |
| DL16 | Where it runs | **Decided (user, 2026-12-16).** A compose profile **`lake`**: `seaweedfs`, `lake-init` (bucket, connector registration, one-shot) and `kafka-connect`. **`tools/dev_stack.sh start` starts it** with the core stack (the lake must see every fact from the first one, or `check` fails for ever on that stack's history; a stack started before it is reset or proven complete by `check`). e2e starts it only for the `lake` scenarios (`targeted-e2e`) | A partial lake is not a lake: the dev stack runs the sink from the start. Tests stay light |
| DL17 | Delivery | Spike first (6.1), then **three PRs**: PR 1 `feat/data-lake-sink` (store, Connect, connector, metrics, alerts, `lake.sh check`); PR 2 `feat/data-lake-restore` (`Rpg.Hosting/Lake`, `--restore-from-lake`, `--from-lake`, the tests and the proof scenario); PR 3 `feat/data-lake-retention` (`Kafka:FactRetention`, `lake.sh expire`, docs, `data-retention` DR10 marked done) | Each PR leaves the system correct: until PR 3 nothing expires |

## 1. Purpose & enterprise mapping

Today every fact topic (`run.actions`, `run.facts`, `run.verified`, `economy.facts`, `challenge.facts`) is kept for ever
(`retention.ms=-1`, `game-analytics` G3, `data-retention` DR10), because it is the only full copy of the history: a new
consumer and `tools/analytics_rebuild.sh` replay them from offset 0. That makes the broker the archive, which it is not
built to be: its disk grows without bound, a broker loss is a history loss, and nobody can ask the history a question
without writing a consumer.

This slice moves the archive to object storage, the usual shape in industry: **Kafka is the pipe with a finite window,
a data lake is the history.** A Kafka Connect sink copies every fact into gzipped JSON-lines files by topic and day; Analytics
can be rebuilt from the lake plus the topics' recent window; and, once a
check proves the lake complete and a rebuild from it is proven, the fact topics get a 30-day retention.

**Components used:** Apache Kafka 4.4.0 (the fact topics, Connect's three internal topics), Kafka Connect (new, same
image), Confluent's S3 sink connector (new), SeaweedFS as the S3 store (new), `Rpg.Hosting` (the restore), `Rpg.Analytics` (the
restore command), Prometheus, Grafana and Alertmanager rules (`observability`), the dev stack and e2e scripts. **Not used:**
Postgres outside Analytics' restore, Redis (the rebuild deletes Analytics' boards as today), the gateway, Keycloak, the game.

Enterprise mapping (kept off the README, `hidden-enterprise-goal`): a Kafka Connect sink to S3, a raw zone partitioned
Hive-style, at-least-once delivery deduplicated by (topic, partition, offset), a completeness check gating topic retention,
a rebuild that hands over from the archive to the stream by offset, and ad-hoc SQL over the lake.

## 2. Sequence flow

### 2.1 A fact reaches the lake
1. The game plays and uploads as today (Godot → gateway :5000 → Runs :5600, or Economy / Challenges through the gateway).
2. The service commits its change and its fact row in one Postgres transaction; its outbox relay publishes the fact to its
   topic (key, the envelope as value, the five headers) and deletes the row on the broker's acknowledgement (DR4).
3. Kafka Connect's sink task (consumer group `connect-lake-sink`, subscribed by `topics.regex` to the five fact topics with
   any `DEV_STACK_DB` prefix: `^([a-z_][a-z0-9_]*\.)?(run\.actions|run\.facts|run\.verified|economy\.facts|challenge\.facts)$`)
   fetches the records and buffers them per partition and per day.
4. At a rotation (DL7) it uploads, per (partition, day) with records, the values, keys and headers files under
   `s3://rpg-lake/facts/<topic>/date=<day>/<topic>+<partition>+<start offset>…` (multipart uploads), then commits the
   partition's offset. A failed upload is retried (`s3.part.retries`, `retry.backoff.ms`); the offset is not committed until
   the upload succeeded.
5. Prometheus scrapes Connect's JMX exporter (task state, records read and written, the consumer's records lag); Grafana's
   Platform dashboard shows the lake row; alerts fire if the task stops or lags (5).

### 2.2 Rebuild Analytics from the lake (`tools/analytics_rebuild.sh --from-lake`)
1. Stop Analytics; drop and create its database; delete its board keys in Redis (as today).
2. `Rpg.Analytics --restore-from-lake`: migrate the empty database; refuse if any projection or `processed_events` row
   exists (L1). For each of its three groups, and each partition of the group's topics: describe the live topic (id,
   earliest and end offsets); read the lake's objects of the current life for the partition, deduplicate, order; handle them
   in batches through the group's handler with its watermark, as the live loop does; check that the last offset + 1 is at or
   above the earliest retained offset (else stop: a hole, nothing committed); commit the group's offset to it (the group has
   no members: Analytics is stopped). Exit 0 with a summary per topic (facts restored, offsets handed over).
3. Start Analytics as it ran; its consumers continue from the handed-over offsets with Kafka's recent window; the first view
   refresh rebuilds the boards.

### 2.3 Expire the topics (`tools/lake.sh expire`, once per stack)
1. `check` (DL13) for every partition of the five topics; the proof marker exists.
2. `kafka-configs.sh --alter --entity-type topics --entity-name <topic> --add-config retention.ms=2592000000` per topic.
3. The broker deletes whole segments older than 30 days from then on; the lake already holds them.

## 3. Data contracts

**No `Rpg.Contracts` change:** nothing new crosses HTTP. The lake's line format is a file contract, defined in
`Rpg.Hosting/Lake/LakeRecord.cs` and pinned by a golden (6.2):

```csharp
namespace Rpg.Hosting.Lake;

/// <summary>
/// One Kafka record from the lake (spec data-lake DL4): line i of a values file and of its keys and headers siblings, at the
/// file's start offset + i. Value is the produced bytes, untouched.
/// </summary>
public sealed record LakeRecord(string Topic, int Partition, long Offset, string? Key, byte[] Value, IReadOnlyList<LakeHeader> Headers);

public sealed record LakeHeader(string Key, string? Value);

/// <summary>A values file's identity, parsed from its name (DL5): which records it may hold, and its two siblings.</summary>
public sealed record LakeObject(string Directory, string Topic, DateOnly Date, int Partition, long StartOffset, string ValuesName,
    string KeysName, string HeadersName);

public sealed class LakeOptions
{
    public const string Section = "Lake";
    public string ServiceUrl { get; set; } = "http://127.0.0.1:8333";   // the store's S3 endpoint
    public string Bucket { get; set; } = "rpg-lake";
    public string Prefix { get; set; } = "facts";
    public string AccessKey { get; set; } = "";                         // from infra/.env, never logged
    public string SecretKey { get; set; } = "";
    public int RestoreBatchSize { get; set; } = 500;                    // as the live consumers' batch
}
```

`FactMessage` is built from a `LakeRecord` with the topic's unprefixed name, its partition and offset, the value's bytes,
the headers' UTF-8 bytes, and the live topic's id (DL9). A values file whose keys or headers sibling is missing or has
another line count is an error (the restore stops, `check` reports it): the three are uploaded by one flush. The golden pins that a record from the lake and the same
record from Kafka make equal `FactMessage`s.

**Kafka:** no new topic of ours. Connect creates its three internal topics, `connect-configs` (1 partition, compacted),
`connect-offsets` and `connect-status` (compacted), replication 1 locally. Its consumer group is `connect-lake-sink`. The
five fact topics get `retention.ms=2592000000` in PR 3 (DL14). Connector config `infra/kafka-connect/lake-sink.json`
(registered by `lake-init` with `PUT /connectors/lake-sink/config`, idempotent):

| Setting | Value |
|---|---|
| `connector.class` | `io.confluent.connect.s3.S3SinkConnector` |
| `storage.class` | `io.confluent.connect.s3.storage.S3Storage` |
| `topics.regex` | as 2.1 step 3 |
| `value.converter` | `org.apache.kafka.connect.converters.ByteArrayConverter` |
| `key.converter`, `header.converter` | `org.apache.kafka.connect.storage.StringConverter` |
| `format.class` | `io.confluent.connect.s3.format.bytearray.ByteArrayFormat`; `format.bytearray.extension=.jsonl` (separator: the line separator, the default) |
| `store.kafka.keys`, `store.kafka.headers` | `true`, with `keys.format.class` / `headers.format.class` chosen at the spike so both are JSON lines (DL4) |
| `s3.compression.type` | `gzip` |
| `topics.dir` | `facts` (`facts-<n>` after a new life, DL8) |
| `partitioner.class` | `io.confluent.connect.storage.partitioner.TimeBasedPartitioner`, `timestamp.extractor=Record`, `partition.duration.ms=86400000`, `path.format='date'=YYYY-MM-dd`, `locale=en-US`, `timezone=UTC` |
| `flush.size`, `rotate.interval.ms`, `rotate.schedule.interval.ms` | 10000, 60000, 60000 (DL7) |
| `errors.tolerance`, `behavior.on.null.values` | `none`, `fail` |
| `store.url`, `s3.bucket.name`, `s3.region`, `s3.path.style.access.enabled` | the store's endpoint, `rpg-lake`, `us-east-1`, `true`; credentials from `infra/.env` (`LAKE_ACCESS_KEY`, `LAKE_SECRET_KEY`) through the worker's environment (`AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY`), never in the JSON file |

**Object store:** bucket `rpg-lake`, no lifecycle rule (DL15), versioning off. `lake/lives.json` (DL8, written by hand
after a recreate, normally absent) and `lake/proven.json` (DL13) are the only objects outside `facts/`.

**Redis:** no key, no lock.

## 4. Failure modes

| # | Failure | What happens | Test |
|---|---|---|---|
| F1 | The sink is down (Connect stopped, task failed) | Kafka keeps the facts (forever until PR 3; then 30 days); the group's offset stays; on restart the task resumes from its committed offset. `LakeSinkDown` fires after 5 minutes, `LakeLagHigh` after an hour of lag | 6.4 `Sink_StoppedAndStarted_LosesNothing` (Docker); alert unit tests |
| F2 | The store is down | Nothing is committed, so nothing is lost. Two shapes (measured, section 9). **It refuses connections:** the tasks fail for good (`LakeSinkDown`); once the store is back they are restarted (Connect's REST `POST /connectors/lake-sink/restart?includeTasks=true&onlyFailed=true`, in the alert text; `lake-init` does it at every stack start) and rewrite from the committed offset. **It hangs:** the tasks stay running and their lag reads 0, so only the missing offset commits show it (`LakeSinkStuck`); they go on by themselves once it answers | 6.4 `StoreDown_ThenBack_EveryRecordLands`, `StoreHangs_ThenAnswers_EveryRecordLands` (Docker) |
| F3 | A worker crashes after the upload, before the commit | The records are read again and written again; with the wall-clock rotation (DL6, DL7) the new file may start at the same offset (overwritten) or overlap the old one; the readers' dedup removes the overlap | 6.2 `Reader_Dedups_OverlappingObjects` (unit); 6.4 `Sink_KilledMidFlush_LakeStillComplete` (Docker) |
| F4 | A record the sink cannot write | None expected (values are opaque bytes; the fact topics carry no tombstones). If one happens the task stops (`errors.tolerance=none`, `behavior.on.null.values=fail`), alerting; no DLQ, never skipped | Config test: `LakeSinkConfigTests.ToleranceIsNone_AndNoDeadLetter` |
| F4b | A flush uploads the values file but not its keys or headers sibling (crash between the uploads) | The offset is not committed, so the records are written again; the reader pairs a values file only with siblings of the same name and line count, and a values file left without them is superseded by the rewrite (its records come again in the new files). `check` reports an unpaired values file older than one rotation | 6.2 `Reader_SkipsAnUnpairedValuesFile_WhenTheRewriteCoversIt`, `Check_ReportsAnOldUnpairedFile` |
| F5 | A fact topic is recreated (incident) | `FactTopicRecreated` fires (topic-ids); its runbook text gains DL8's steps; the restore reads only the current life (DL8) | 6.2 `Reader_ReadsOnlyTheCurrentLife`; the alert's text pinned by `alerts.test.yml` |
| F6 | A restore into a database that is not empty | Refused before any read, exit 2, nothing written (`topic-ids` L1) | 6.3 `Restore_IntoANonEmptyDatabase_IsRefused` |
| F7 | The lake has a hole (lake's end + 1 below the topic's earliest retained offset, or a gap inside the lake's range) | The restore stops with an error naming topic, partition and missing range; no group offset is committed, so a fixed lake can be restored again into a fresh database. `lake.sh check` reports the same and `expire` refuses | 6.3 `Restore_WithAHole_StopsAndCommitsNothing`; 6.2 `Check_FindsAGap` |
| F8 | Retention reached while the sink is down | Data loss in the lake: prevented by the gap between the alerts (1 hour) and the retention (30 days), and by `tools/lake.sh hold` (9.4); `check` would show the hole | `hold` in `tools/e2e.sh --check` |
| F8b | The whole stack was off for longer than the retention (found in PR 3) | Kafka deletes expired facts 30 s after its start by default (measured), before the sink, or Economy with a payout to make, is up. The broker's first cleanup waits 15 minutes; `dev_stack.sh start` puts the topics on hold first (9.4) | `FactRetentionTests.TheBrokersFirstCleanup_WaitsForTheConsumers` |
| F9 | Transaction markers or aborted records leave offset gaps | The fact topics are written by non-transactional outbox producers, so their offsets are contiguous; the gap check (DL13) treats any gap as a hole. The spike confirms no fact producer is transactional; if one is, `check` learns the topic's markers (read with `isolation.level=read_committed`) | 6.1 spike item |
| F10 | `--restore-from-lake` while Analytics runs | The group has members: the offset commit fails, the restore exits non-zero after handling into its own database. Since the database must be empty and Analytics is running on it, this is already refused by F6; the script stops Analytics first | Covered by F6 |
| F11 | `tools/analytics_rebuild.sh` without `--from-lake` after expiry | Refused, naming the option (DL11) | 6.6 script test |

Idempotency: the sink is at least once (DL6); the restore is idempotent by construction (a fresh database each time,
and the handlers' own `processed_events` and watermark as live).

**Root acceptance scenarios covered:**
- **3 (Kafka down during uploads):** with the broker down the sink pauses with it and resumes from its committed offset;
  every fact relayed after the broker returns reaches the lake once (after dedup). Test: 6.4
  `KafkaDown_ThenBack_LakeComplete` (Docker).
- **7 (load spike, visible in Grafana):** the lake row shows the sink's lag rising and draining; slice 8 runs it. Test here:
  the dashboard row and its queries pinned by `DashboardTests`.
- Scenarios 1, 2, 4, 5 and 6 are not touched (no settlement, no verification, no Redis, no ruleset). Replays are not
  verified here: the 2002 error contract does not apply.

## 5. Observability

Kafka Connect runs with the same JMX exporter agent as the broker (`apache-kafka` AK5), its own allowlist
`infra/kafka-connect/jmx-exporter.yml`, Prometheus job **`kafka-connect`**. Labels are connector, task, topic and
partition: fixed small sets (five topics, the configured partitions), never an id.

| Metric (as exported) | Type | Use |
|---|---|---|
| `kafka_connect_connector_task_status{connector, task, status}` | gauge | `LakeSinkDown` |
| `kafka_connect_sink_task_sink_record_read_total{connector, task}` | counter | Records read |
| `kafka_connect_sink_task_sink_record_send_total{connector, task}` | counter | Records handed to the sink |
| `kafka_connect_sink_task_offset_commit_completion_total` / `…_skip_total` | counter | Commits (after uploads) |
| `kafka_connect_sink_task_put_batch_max_time_ms{connector, task}` | gauge | Slow store |
| `kafka_consumer_fetch_manager_records_lag{client_id, topic, partition}` (the sink's consumer) | gauge | `LakeLagHigh`, the Grafana lag panel |
| `kafka_connect_task_error_total_record_failures{connector, task}` | counter | Should stay 0 (F4) |

Ours, from `tools/lake.sh check` run by nothing automatic (a CLI), so **no metric**; the restore prints its summary and,
when run in the service, adds:

| Metric | Type | Labels | Use |
|---|---|---|---|
| `rpg_lake_restore_records_total` | counter | `service`, `topic`, `result` (`processed`, `duplicate`, `deduplicated_in_lake`) | **Not built (9.3):** the command prints it |
| `rpg_lake_restore_seconds` | histogram | `service`, `topic` | **Not built (9.3):** the command prints it (slice 8 measures it at volume) |

**Alerts** (`infra/prometheus/alerts.yml`, unit tests in `alerts.test.yml`):
- `LakeSinkDown`: fewer than the 4 tasks of `lake-sink` running for 5 minutes (each holds a quarter of the partitions; no series counts as none). Text: check the store, then restart the failed tasks (F2).
- `LakeSinkStuck` (added, section 9): a running task without an offset commit for 10 minutes (it makes one every 10 s, idle or not): the store hangs, which neither other alert sees.
- `LakeLagHigh`: the sink's summed records lag above 10 000 for 1 hour (half a day of local traffic; slice 8 tunes it). Text: the
  topics keep 30 days, so this is not data loss yet; find why the sink is slow.
- `FactTopicRecreated` (existing): text gains DL8's runbook steps (F5).

**Grafana:** its own dashboard `data_lake.json` (as built: there is no Platform dashboard; task state, facts read per second by topic, commits, lag by topic,
put batch time, the store's requests and size), and the fact-topic size panel of `data-retention` (5) gains the retention line once PR 3 applies it.
SeaweedFS's own metrics endpoint is scraped too (`seaweedfs` job: request errors, bytes stored) if its exporter needs no
extra container (spike).

## 6. Test plan

### 6.1 Spike (before PR 1, results recorded in section 9)
- Confluent's S3 sink: latest release from Confluent Hub, licence file read, runs on Connect 4.4.0 from `apache/kafka:4.4.0`
  (no Confluent Platform classes missing); `ByteArrayFormat` keeps the value byte for byte with the `.jsonl` extension; the
  shapes and names of the keys and headers files and that they are line-aligned with the values file (DL4); the time-based
  path with the record's timestamp (DL5); its file names after a crash with wall-clock rotation (DL6, F3, F4b); retry and
  failure behaviour with the store down (F2).
- SeaweedFS: image tag, start time in compose and in Testcontainers, S3 compatibility with the connector and `AWSSDK.S3`
  (path-style addressing); memory.
- The fixture for 6.4: Connect with the pinned connector and SeaweedFS as Testcontainers on the shared broker's network
  (`apache-kafka` AK6); its start time measured, so the suite's cost is known before PR 1.
- Connect's start time and memory in compose (the JVM: heap 512 MB proposed).
- No fact producer is transactional (F9): `kafka-dump-log.sh` on a fact segment shows no control batches.

### 6.2 Unit tests (`tests/Rpg.Hosting.Tests`, no Docker)
- **Golden:** `tests/fixtures/lake/object-1.jsonl.gz` (written by the real connector at the spike from known facts) parses to
  the expected `LakeRecord`s; each becomes the same `FactMessage` as the Kafka capture of the same facts
  (`tests/fixtures/analytics/stream-1.jsonl`): `LakeRecordGoldenTests.LakeAndKafka_GiveTheSameFactMessage`.
- `LakeObject.Parse`: names in `facts` and in a later life's `facts-<n>`, prefixed topics (dots in the name), padding, the
  values file and its two siblings; a foreign name is ignored with a warning.
- `FactValues_HaveNoLineBreak`: every fact type serialized by `RpgJson` from the schema samples is one line (DL4).
- `LakeReader`: overlapping and repeated objects deduplicate to one record per offset, ordered (F3); only the current life
  is read (F5); `Check` finds a gap inside the range and a missing start (F7).
- Handover arithmetic: lake end + 1 against the earliest offset, both sides of the boundary, an empty lake on an empty topic.
- `LakeSinkConfigTests`: `lake-sink.json` has `errors.tolerance=none`, `behavior.on.null.values=fail`, no DLQ setting, the
  five topics in the regex (and only them), the partitioner and path of DL5, the rotations of DL7, the converters and
  formats of DL4, keys and headers stored; no secret in the file.

### 6.3 Restore (`tests/Rpg.Analytics.Tests`, Docker: Kafka, Postgres, SeaweedFS)
- **The proof:** the golden stream is produced to the topics and consumed by Analytics (database A); the same stream is
  written as lake objects (by the test, in the connector's format) and the topics' first half deleted
  (`DeleteRecordsAsync`, as expiry does); a fresh database B is restored from the lake and then consumes the rest from Kafka.
  Every view and projection of B equals A's: `RestoreFromLake_PlusTheTopicsTail_EqualsTheFullReplay`.
- `Restore_IntoANonEmptyDatabase_IsRefused` (F6); `Restore_WithAHole_StopsAndCommitsNothing` (F7);
  `Restore_SetsEachGroupsOffset_ToTheLakesEndPlusOne`; `Restore_StampsTheLiveTopicId` (the watermark rows carry it).

### 6.4 The sink (`tests/Rpg.Hosting.Tests`, Docker: Kafka, Connect with the connector, SeaweedFS; one shared fixture)
Each test produces known facts, acts, produces more, then waits (bounded, 2 minutes) until the lake's check passes for the
test's topic and asserts that the deduplicated lake holds every produced fact once, byte for byte, with its key and headers.
Every test uses its own topic prefix, so the tests share the fixture without seeing each other's facts.
- `Sink_CopiesEveryFact_ByteForByte`: values, keys and headers equal what was produced; the layout of DL5; the three files
  line-aligned (DL4).
- `Sink_StoppedAndStarted_LosesNothing` (F1): the Connect container stopped while facts are produced, then started.
- `StoreDown_ThenBack_EveryRecordLands` (F2): SeaweedFS paused while facts are produced; the task fails or stalls; the store
  resumed and the task restarted through Connect's REST API (the alert's runbook step).
- `Sink_KilledMidFlush_LakeStillComplete` (F3, F4b): the Connect container killed (`SIGKILL`) right after the first object of
  a rotation appears in the store, then started; overlapping or unpaired files may exist, the check still passes.
- `KafkaDown_ThenBack_LakeComplete` (acceptance 3): the broker paused while the producer retries, then resumed; every fact
  sent after it returned is in the lake once.
- `PinTests` (no Docker): the Connect image's `FROM` equals `TestKafka.Image`; the connector zip's checksum is the one pinned.

### 6.5 E2E (`client-godot/tests/e2e/lake_rebuild`, run only for this slice's PRs, `targeted-e2e`)
Play and verify a run with the smart bot on the dev stack with the `lake` profile; wait until `lake.sh check` passes;
snapshot Analytics' views; delete the first records of every fact topic (simulating expiry); `analytics_rebuild.sh
--from-lake --yes`; the views equal the snapshot; then write `lake/proven.json` (DL13).

### 6.6 Scripts, alerts, dashboards
- `alerts.test.yml`: `LakeSinkDown`, `LakeLagHigh` fire and resolve; promtool as today.
- `DashboardTests`: the lake row exists and queries only allowlisted metric names.
- `RepoDocsTests` unchanged; a script test (bash, in `tools/e2e.sh`'s self-check) that `analytics_rebuild.sh` refuses
  without `--from-lake` when a topic's earliest offset is above 0 (F11), and `lake.sh expire` refuses without the marker.

## 7. Open questions

- ~~Q1, the sink~~: **decided (user, 2026-12-16): Kafka Connect with Confluent's S3 sink** (DL2).
- ~~Q1b, exactly-once or fresh~~: **decided (user, 2026-12-16): wall-clock rotation and dedup on read** (DL6, DL7).
  Confluent's exactly-once mode (rotation by record count and record time only) was rejected: an idle partition's last facts
  would stay out of the lake until its next fact. Revisit only if slice 8 shows the fact topics are never idle (then removing
  `rotate.schedule.interval.ms` is the whole change).
- ~~Q2, the store~~: **decided (user, 2026-12-16): SeaweedFS** as the local stand-in (DL3); production targets cloud S3 or Ceph's
  Object Gateway on premises, by endpoint config.
- ~~Q3, the topics' retention~~: **decided (user, 2026-12-16): 7 days; changed to 30 on 2026-12-19** (DL14).
- ~~Q4, Parquet~~: **decided (user, 2026-12-16): JSON lines only in this slice** (the raw layer, DL4); a Parquet ("silver")
  layer, possibly in Iceberg, is its own later slice if slice 8 shows slow queries.
- ~~Q5, the dev stack~~: **decided (user, 2026-12-16): the lake runs with every `dev_stack.sh start`** (DL16; about 1 GB more
  memory for Connect and the store).

Every question is decided; the spec is ready for `/implement data-lake` (the spike of 6.1 first).

## 8. Out of scope
**Trimmed out (user, 2026-12-16), each a candidate for a later slice:** a query tool or engine over the lake (DuckDB as a
CLI, or Trino as a shared engine: DL12); `lake.sh new-life` (DL8 is a runbook step); (the sink's Docker suite was
trimmed too, then restored at the user's request the same day: 6.4).
Kafka's tiered storage (DL1; slice 8 if broker disk shows pressure); a silver Parquet layer and table formats (Iceberg, Delta;
Iceberg's own Kafka Connect sink with a REST catalog is the natural next step if a typed, exactly-once lake is wanted);
rebuilding Economy, Challenges or the Inbox from facts; the dashboard reading the lake; the lake for `verify.*` topics (jobs
are not history: `run_steps` is their record); cloud deployment (the S3 endpoint is config).

## 9. As built
### 9.1 The spike (6.1, 2026-12-16 to 2026-12-18)
- **Connector:** Confluent's S3 sink 12.1.16 (zip sha256 `53442ec5…cd61d`, checked in the Dockerfile) runs on Connect 4.4.0 from
  `apache/kafka:4.4.0`; its licence file is the Confluent Community License 1.0.
- **Files:** the layout of DL5; values byte for byte, one per line; the siblings end in `.keys.json.gz` (a JSON string per line)
  and `.headers.json.gz` (`{"headers":[{"key":…,"value":…}]}` per line), aligned with the values.
- **Memory:** every busy partition keeps three uploads open. With the default buffers each reserves a whole part (25 MB; 5 MB is
  S3's minimum), so the 60 partitions ended a 512 MB worker with `OutOfMemoryError` even at 5 MB, and needed a 1.25 GB heap.
  **`s3.elastic.buffer.enable=true`** (128 KB, growing) carries 100,000 records over the 60 partitions in 512 MB; the container
  takes about 640 MB, the store about 75 MB.
- **Topic discovery:** with `topics.regex` a topic created later is found at the next metadata refresh, Kafka's default 5 minutes;
  kept (user, 2026-12-16), since it is then read from offset 0. Only the tests shorten it.
- **Store outages** (metrics read every 30 s, facts trickling in): a hanging store leaves the tasks `RUNNING` with a lag of 0 while
  4,000 facts waited; offset commits stopped. A stopped store failed the tasks until they were restarted. Hence F2's two shapes and
  `LakeSinkStuck`.
- **Metric names:** Kafka 4 exports each topic's consumer metrics twice (`run.facts` and, deprecated, `run_facts`); the exporter's
  rules keep the first, or every sum would double. `sink-record-active-count` reads 0 before the upload, so it is not used.
- **F9:** `kafka-dump-log.sh` on the dev stack's fact topics: no transactional or control batch.
- **SeaweedFS 4.58:** works with the connector and `AWSSDK.S3` 4.1; `-ip=seaweedfs` lets it find its data after the container is
  recreated; its metrics need no extra container. Broker, store, Connect and `lake-init` start in about 11 s in the tests.

### 9.2 PR 1, the sink (`feat/data-lake-sink`)
- `infra/kafka-connect/`: `Dockerfile`, `connect.sh` (heap and metrics agent for the worker only), `worker.properties`,
  `lake-sink.json`, `lake-init.sh` (bucket, connector, resume, restart of failed tasks, then waits until the sink runs; idempotent), `jmx-exporter.yml`. Compose profile
  `lake`: `seaweedfs` (:8333), `kafka-connect` (:8083), `lake-init`; volume `lakedata`; `LAKE_ACCESS_KEY` and `LAKE_SECRET_KEY` in
  `infra/.env`.
- `tools/dev_stack.sh start` starts it (`--no-lake` leaves it out). Without the two keys, or when it does not start, it warns and
  goes on: the topics still keep everything, and the sink catches up later (since PR 3 the script makes sure of the first: 9.4).
- `Rpg.Hosting/Lake/`: `LakeOptions`, `LakeSink`, `LakeRecord`, `LakeObject`, `LakeLines`, `ILakeStore` / `S3LakeStore`, `LakeReader`,
  `LakeCheck`, `LakeCheckCommand`. `Rpg.Analytics --lake-check` runs the check and exits; `tools/lake.sh check` calls it (exit 0, 1, 2).
- **The check, beyond DL13:** "less than one file behind" became an age: every fact older than 10 minutes must be in the lake (a count
  called a lake complete that a dead sink never wrote to, and grew with what was produced while the files were read). It also fails when the topic's first retained offset is past the lake's end (facts that expired
  while the sink was down: commit and lake still agree), when the lake reaches past the topic's end (recreated, DL8), and when
  `lives.json` names another topic id, or two files hold different records at one offset (two lives mixed in one directory).
- **A file's offsets are contiguous** (DL4) only because `rotate.interval.ms` is on: the connector then closes its files whenever a
  record's day differs from the one before. Pinned by `LakeSinkConfigTests` and shown by `Sink_DaysInterleaved_KeepsOffsetsContiguous`.
- **Unpaired or uneven files** are passed over by the reader (their records come again, F4b) instead of stopping it as section 3 said;
  a record that did not come again is a hole, which the check names. The check also names the file once it is older than two rotations: as a note when other files hold its first record (a killed sink leaves it for good), as a problem otherwise.
- **DL8, what the runbook cannot save:** until the sink is stopped, a file of the new life with the same day and start offset as one of
  the old life replaces it. `TopicRecreated_TheRunbook_KeepsTheNewLifeWhole` runs the steps against the real sink.
- Alerts `LakeSinkDown`, `LakeSinkStuck`, `LakeLagHigh`; `FactTopicRecreated` carries DL8's steps. Dashboard `data_lake.json`;
  Prometheus jobs `kafka-connect` and `seaweedfs`.
- **Tests** (`tests/Rpg.Hosting.Tests/Lake/`): the 6.2 set, the golden `tests/fixtures/lake/object-1.*` (written by the real connector),
  and 6.4 against the real sink. The fixture rotates every 5 s instead of 60, only to save waiting.
- **On the dev stack (2026-12-18):** the first `tools/dev_stack.sh start` with the lake copied the topics' whole history; about two minutes
  after the stack was up `tools/lake.sh check` said complete (1,690 facts, 5 topics, nothing to come).
- Not in PR 1: `RestoreBatchSize`, the restore (PR 2), `expire` (PR 3).

### 9.3 PR 2, the restore (`feat/data-lake-restore`)
- `Rpg.Hosting/Lake/`: `LakeRestore<THandler>` (DL9's loop for one group), `LakeRestoreCommand` (settings, empty database, the groups in
  turn, then the offsets), `LakeKafka` (the admin calls it shares with the check); `Rpg.Analytics --restore-from-lake` (`AnalyticsRestore`)
  uses the service's own registrations without starting its host. Exit 0 restored, 1 stopped on the way (the database holds a part), 2
  refused before anything was written.
- **Offsets are committed only after all three groups are through**, so a hole in the last topic leaves none committed (F7).
- **Empty** means every table, not only `processed_events` (its rows expire after 7 days); `view_refreshes`, seeded by a migration, aside.
- **Beyond DL9 it also stops** when the lake reaches past the topic's end, has a partition the topic lacks, holds two different records
  at one offset, or `lives.json` names another topic id (each: the topic was recreated, DL8).
- A fact the handler cannot read is parked as in the live loop, **without its dead-letter copy** (DL9: never writes to Kafka). A database
  or store that goes down ends the restore; it does not wait, since the next try needs a fresh database anyway.
- **Left out: the two restore metrics of section 5.** The restore is a command that exits, so nothing could scrape them; its summary prints
  facts, results, repeats dropped and seconds per topic instead.
- `tools/analytics_rebuild.sh`: before it stops or drops anything, `--from-lake` needs `tools/lake.sh check` to pass, and without it a
  topic that lost its first facts (or whose first offset Kafka does not tell) refuses (F11). With `--from-lake` it builds
  `Rpg.Analytics` into `build/analytics-restore` first: an older build would ignore the option and start as the service, and a running
  one locks the usual output. The groups are reset to the earliest offset **before** the drop (it fails while an instance is still a
  member, waiting out a killed one's session), so a restore that stops never leaves the old, higher offsets behind. Fixed on the way: the
  script did not recognise the dev stack's own Analytics (`<db>@<realm>` since `--realm`) and left it running. Analytics is built again
  (the container: its image) before it starts, so it is never older than the build that migrated the database.
- **The check (PR 1) changed:** a topic that does not exist and has nothing in the lake is a note, not a problem (a stack without
  Challenges), unless none of the five exists.
- **Tests:** `LakeRestoreTests` (6.3, against the real process; the proof compares every table as well as every view), the handover
  rule and the repeats in `LakeReaderTests`, the script's refusals in `tools/e2e.sh --check` against a stand-in for docker (6.6).
- **E2E `lake_rebuild` (6.5):** a scenario of its own database and topic prefix with `#! lake`, not the dev stack's own data: the proof deletes
  facts from its topics. It writes `lake/proven.json` (time, commit) to the stack's lake. Passed 2026-12-18 (169 s):
  53 facts restored after the first half of every topic was deleted, every view equal.
- **On the dev stack (2026-12-18):** `tools/analytics_rebuild.sh --from-lake` stopped, restored (1,690 facts) and restarted Analytics in 42 s;
  every table and materialized view equal, but for `consumer_offsets.topic_id`, empty in five old rows before and now set. The
  same with Analytics as a container (31 s, everything equal); its image is built and started with `--no-deps`, so Kafka is never
  recreated on the way.
- **Deferred to slice 8 (user, 2026-12-18):** the restore's time at volume, read from the seconds per topic that the command prints.

### 9.4 PR 3, the retention (`feat/data-lake-retention`)
- **`Kafka:FactRetention`** (empty: forever; not positive: refused): `JobTopic.Facts` gives it to the five fact topics when Runs, Economy or
  Challenges create them. **`tools/dev_stack.sh` never sets it** (DL14 said it would): new topics would
  expire before the checks of DL13 passed, so there the 30 days come from `expire` alone, once per stack. Compose's `economy` and `challenges` take
  `KAFKA_FACT_RETENTION` from `infra/.env` (there is no env file per profile, as DL14 assumed). e2e and the tests set nothing.
- **`tools/lake.sh expire`** (DL13, DL14): besides the passing check and the marker it needs the sink's tasks running (a quiet stack
  without a sink passes the check). Reads every change back; a topic that does not exist is skipped, and one that has the 30 days already is
  left alone, so it can be run again.
- **The hold (user, 2026-12-18 and 19):** `tools/lake.sh hold` sets every fact topic of every stack on the broker back to forever.
  `dev_stack.sh start` runs it **first**, as soon as Kafka is healthy, so a start that fails, hangs or leaves something out loses nothing.
  `hold` notes what it took the 30 days from (`build/dev-stack/lake-held`); once everything is up, `start` runs `expire` if this stack's
  topics are noted there (up to six tries). Without the lake, the Inbox, Challenges or Analytics, or after a failed start, they stay on
  hold until the next full start. Topics that never had the 30 days are left alone. `stop --keep-infra` and
  `analytics_rebuild.sh` (a replay from Kafka; `hold --own`, this stack's topics only) hold too. A start on a stack whose readers all
  run (the load baseline replacing a worker) does not hold. Rejected: only a warning (nobody gets the alerts locally); refusing to start.
- **`expire` also asks the readers:** every group of Economy, Challenges, the Inbox and Analytics on the fact topics must run and have read
  every fact; one that Kafka does not know is refused too (its offsets may have expired while its service was away). Analytics could be
  rebuilt from the lake, but would skip the gap without a word.
- **Not covered:** what happens while the stack runs. A lake that dies: the alerts name `hold`, and the 30 days cover it. Settlement or the
  grants switched off for more than 30 days: run `hold` first, or the oldest unread battles are never paid (the alert
  `EconomyPaymentsPausedLong` says so after a day). Nor Kafka started by a plain `docker compose up` (compose's header and the README say so).
- **The broker's first cleanup** (F8b): `KAFKA_LOG_INITIAL_TASK_DELAY_MS` 15 minutes in compose. Measured on 4.4.0: a fact past its
  retention was gone between 31 and 37 s after a restart; with a delay of 90 s, between 91 and 96 s. It delays the retention of every topic
  and compaction alike, after a start only.
- **30 days for every topic (user, 2026-12-19):** `JobTopic.Kept`, for the job, retry, verdict and dead-letter topics (7, 1, 7 and 14 or 30
  days before) and `lake.sh expire`. Services never change a topic that exists: the older ones are altered once with `kafka-configs.sh`.
  The broker now remembers a group's offsets for 35 days (`KAFKA_OFFSETS_RETENTION_MINUTES`; 7 by default): with less than the topics
  keep, a service that was away for a week would reread a month of facts or jobs. The processed rows still go after 7 days (DR5): the
  watermark, not they, guards against an older repeat.
- The size panel stays on the Overview: a retention in days has no line on a chart of bytes, so its description names it.
- **Tests:** `FactRetentionTests` (the setting, the five topics, the scripts' 30 days, the broker's delay), the created topics' real
  `retention.ms` in `RunFactTests`, `expire`'s refusals and `hold` in `tools/e2e.sh --check`; `lake_rebuild` ends with `expire` on its own topics.
- **Run for real (2026-12-19):** `lake_rebuild` (now with the Inbox) ends with its five topics at 30 days. On a throwaway stack
  (`DEV_STACK_DB`), with the 7 days it had until later that day: new topics keep everything; `expire` gives the retention; `stop --keep-infra`, `--no-inbox` and `--no-lake` hold them, the
  next full start gives it back; `expire` with the services stopped is refused. After the merge `expire` ran on the dev stack: the lake
  complete (1,690 facts), its five topics at 30 days, no fact deleted yet.
