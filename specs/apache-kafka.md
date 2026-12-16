# Spec: apache-kafka: the broker becomes Apache Kafka (KRaft) instead of Redpanda

Slice 7b2 (roadmap "Next up" 1; added 2026-12-15, user, roadmap PR #181). Status: **done**: merged 2026-12-16 (PR #183), synced to the code 2026-12-16 (spec reviewed 2026-12-15: AK3, AK6 and Q1-Q3 decided by the user, review fixes 1-4 applied); the spike's and the checks' results are section 9.
Builds on `kafka-jobs` (4i: Kafka in, K1 "Redpanda for now, kept switchable"), `game-analytics` (4b: the fact topics, the
schema-registry check G11, the console G21), `economy-split` (4h: Kafka transactions, E6), `observability` (6: the
"Stores and broker" row, O11), `data-retention` (7b: topic sizes, the consumers' watermark DR6 / F12).
Comes before 7c `data-lake`, which may then use Kafka's own tiered storage (3.9 and later, free with an S3 plugin) instead of
a custom lake; 7c's spec decides that. Slice 8 `load-and-chaos` then measures the real broker.

**No service code changes.** Every service already speaks the Kafka protocol through Confluent.Kafka (librdkafka). The work
is the broker in compose, the test containers, the scripts that call `rpk`, the broker's metrics, the schema registry the CI
check uses, and the docs.

## 0. Decisions for review

| # | Decision | Recommendation | Why |
|---|---|---|---|
| AK1 | Broker and version | **Apache Kafka, the official `apache/kafka` image (JVM), the latest 4.x patch release at implement time, pinned by tag.** One node in **KRaft combined mode** (broker and controller in one process), node id 1 | 4.x is KRaft only (no ZooKeeper to run) and has production tiered storage (3.9+), which 7c needs. The official image is what a production team runs. **`apache/kafka-native`** (GraalVM, starts in about a second) is not for production by Apache's own label and cannot load a Java agent (AK5); it is only a fallback for the tests if the spike (6.1) shows the JVM image's startup hurts the suites (AK4) |
| AK2 | Single-node settings | Service **`kafka`** (was `redpanda`), volume **`kafkadata`**. Listeners: `INTERNAL://kafka:9092` (the services in compose), `EXTERNAL://127.0.0.1:19092` (the host; **same port as today, so no appsettings change**), `CONTROLLER://:9093` (not published). `auto.create.topics.enable=false` (as today: a misspelt topic is an error). Internal topics at replication 1 (`offsets.topic.replication.factor`, `transaction.state.log.replication.factor`, `transaction.state.log.min.isr`, `share.coordinator.state.topic.*` if the version has it). **`group.initial.rebalance.delay.ms=0`** (Redpanda's `dev-container` mode did the same; Kafka's default 3 s would slow every consumer start and test). **Heap 1 GB for the broker only** (Redpanda ran with `--memory 1G`). **The broker's JVM flags reach the broker process only (review fix 1):** the heap and the JMX agent (AK5) are not set as container-wide `KAFKA_HEAP_OPTS` / `KAFKA_OPTS`, which every `kafka-*.sh` started by `docker compose exec` and by the healthcheck would inherit (each CLI JVM would reserve 1 GB and try to bind the agent's port 9404, for every healthcheck; built: every 10 s, every 1 s while starting). Instead `infra/kafka/Dockerfile` adds a small entrypoint wrapper that exports them from its own variables (`RPG_BROKER_HEAP`, `RPG_BROKER_AGENT`) and then runs the image's own start script. As a second guard, the healthcheck and every script's CLI wrapper run with `KAFKA_OPTS=` and `KAFKA_HEAP_OPTS=-Xmx256m`. Healthcheck: `kafka-broker-api-versions.sh --bootstrap-server localhost:9092` | Same shape as today's broker, so nothing that connects to it changes. The heap is set, not left to the JVM's share of the machine, and only the broker gets it |
| AK3 | Switching the dev stack | **Decided (user, 2026-12-15): a fresh dev stack; no old data is kept.** The switch removes the broker's and the services' data volumes: `redpandadata`, `pgdata` (Runs), `analyticsdata`, `economydata`, `inboxdata`, `challengesdata`. Kept: `keycloakdata` (accounts sign in as before; Economy makes a new wallet on first use), `grafanadata`, `tempodata`. A step in the PR's instructions (`docker compose down` and `docker volume rm` of those six, after a confirmation), not a script. **No drain, no watermark copy, no cutover script.** Rollback is `main` with a fresh stack again | The user does not need the old runs, wallets or facts (slice 8 generates plenty). A fresh stack has nothing to reconcile: no topic history to lose half of, no watermark holding the old broker's offsets (data-retention F12 never sees a gap), no pending step whose job was on the old broker. The rejected alternative (drain every consumer group, including the verifier's and Runs' `verify.verdicts` consumer, to lag 0, then switch and clear the four watermark tables, keeping the old volume and a COPY of the watermarks for rollback) keeps the databases, at the cost of a one-time script and its checks |
| AK4 | Test containers | **`Testcontainers.Kafka` (4.16.0, as the other Testcontainers packages) replaces `Testcontainers.Redpanda`** with the same pinned image, in KRaft mode, `auto.create.topics.enable=false`, `group.initial.rebalance.delay.ms=0`, and **`offsets.topic.num.partitions=1` and `transaction.state.log.num.partitions=1`** (so a fixture does not create 50 partitions on first use; review fix 3), set by environment at start (today an `rpk cluster config set` after start). **One constant, `StackFixture.KafkaImage`**, used by `StackFixture` (shared by link by six of the seven Docker test projects), `KafkaRecoveryTests` and the verifier's own `Stack.cs` (which today repeats the Redpanda tag; it references the constant through a link of `StackFixture.cs` or a shared constants file, decided at implement time; built: the shared file `TestKafka.cs` with `TestKafka.Image` and the builder, 6.2). The shared broker also gets **a listener other containers on a Testcontainers network can reach** (AK6). If the module cannot run the `apache/kafka` image in KRaft mode on 4.16.0, a plain `ContainerBuilder` does it (spike, 6.1) | One broker definition for the seven Docker test projects (Analytics, Challenges, EconomyApi, GameServerApi, Hosting, Inbox, VerifierWorker). Tests do not need the metrics agent, so they use the base image |
| AK5 | Broker metrics | **The Prometheus JMX exporter as a Java agent in the broker** (`prometheus/jmx_exporter`, Apache 2.0, version pinned). A small image **`infra/kafka/Dockerfile`**: `FROM` the pinned `apache/kafka`, the agent jar added with `ADD --checksum=sha256:…`, the entrypoint wrapper of AK2 that starts the broker with `-javaagent:…=9404:/etc/kafka/jmx-exporter.yml` (broker only). **The rules file `infra/kafka/jmx-exporter.yml` is an allowlist** of four families (section 5); port 9404 is not published. Prometheus job **`kafka`** replaces the jobs `redpanda` and `redpanda-storage` | Apache Kafka has no Prometheus endpoint; the agent is the standard way. An allowlist keeps the scrape small (Kafka exposes thousands of MBeans). The image is also where 7c adds the tiered-storage plugin. Rejected: a standalone JMX exporter container over remote JMX (needs JMX ports and RMI settings opened); `kafka-exporter` (lag and offsets only, no broker or disk metrics) |
| AK6 | Schema registry (G11's CI check) | **Decided (user, 2026-12-15).** Redpanda's built-in registry goes, and none comes into compose. G11's Docker test starts **its own Confluent Schema Registry** (`confluentinc/cp-schema-registry`, pinned) on a Testcontainers network with the shared Kafka (its storage is a `_schemas` topic, so the shared broker needs a listener reachable from other containers: AK4, checked in the spike). The test's requests stay as they are (the same Confluent API). **Fallback: Apicurio Registry** (Apache 2.0, in-memory storage, no Kafka, Confluent-compatible API under `/apis/ccompat/v7`), provided it still refuses the test's breaking change | Producers and consumers never call the registry (G11), so the only user is the CI check; a compose container would sit idle. Confluent's is the reference implementation of the API the test speaks, and the one most companies run (Confluent Community License: free to use, not open source; fine for local and CI use). The test's last case, "a new required field is refused", is what proves any choice really checks |
| AK7 | The topic console (G21) | **Keep Redpanda Console** (it works with any Kafka), pointed at `kafka:9092`, with its schema-registry settings removed (AK6). Same port 127.0.0.1:8088, `observability` profile | Least change; it is a client UI, not the broker. Alternative: Kafbat UI (Apache 2.0, the former kafka-ui) |
| AK8 | The scripts' broker tools | **Admin: the Kafka CLI shipped in the image** (`/opt/kafka/bin/kafka-topics.sh`, `kafka-consumer-groups.sh`, `kafka-broker-api-versions.sh`), run with `docker compose exec -T -e KAFKA_OPTS= -e KAFKA_HEAP_OPTS=-Xmx256m kafka`; each script keeps its one wrapper function (e2e.sh's `rpk()` becomes `kafka_cli()`). **Reads that must stop at the end of a topic** (e2e.sh's golden-stream capture, today `rpk topic consume … -o :end` at line 763, and its `economy.facts` header check at line 678): `kafka-console-consumer.sh` has no "stop at the end", only an idle `--timeout-ms`, which is slower and timing-dependent (review fix 2). **The spike compares two real options and picks one:** (a) **kcat** (`-e` exits at the end of each partition; native, no JVM per call; `-J` gives JSON), pinned image run on the compose network; (b) the Kafka CLI made deterministic: `kafka-get-offsets.sh` first, then `kafka-console-consumer.sh --max-messages <count>` per topic. **Leaning to kcat** if its image runs pinned and its output holds the headers. Either way **the capture keeps its JSON line shape** (`topic`, `partition`, `offset`, `key`, `value`, `headers: [{key, value}]`) through a small converter `tools/kafka_capture.py` (run with `python -I`), so `tests/fixtures/analytics/stream-1.jsonl` and `GoldenStreamTests.Load` stay as they are | kcat cannot delete topics or groups or move a group's offsets, so the admin calls stay on the Kafka CLI. Admin calls start a JVM each (about 1-2 s, measured in the spike); e2e makes a handful per scenario, which is acceptable |
| AK9 | Delivery | **A spike first, then one PR `feat/apache-kafka`.** The spike (6.1) answers AK1, AK4, AK6 and AK8's open points and records its numbers in this spec (section 9) before the PR is opened | It is one swap: a half-switched state (compose on Kafka, tests on Redpanda) would test a broker nobody runs |

## 1. Purpose & enterprise mapping

The broker becomes the one most companies run: Apache Kafka, in KRaft mode. Redpanda served the Kafka API well (4i, 4b,
4h), but its tiered storage needs an Enterprise license, while Apache Kafka's is free; 7c wants it. The services, the
topics, the messages, the outboxes, the consumers, the transactions and every guarantee stay exactly as they are. This
slice proves that "kept switchable" (kafka-jobs K1) was true: the whole suite and the Kafka e2e scenarios pass on the new
broker with no service change.

**Components used:** the broker in `infra/docker-compose.yml`; Testcontainers in the seven Docker test projects;
Prometheus, the Overview dashboard and the alerts' text; the scripts `tools/e2e.sh`, `tools/dev_stack.sh`,
`tools/analytics_rebuild.sh`, `tools/load_baseline.sh`. Not used: Postgres and Redis (the dev stack starts fresh, AK3),
the Godot client, any service's code, any contract.

**Enterprise mapping:** a broker swap behind a client that was kept switchable (the production migration path is
described, not built, in `specs/design/target-architecture.md`), the broker's JMX metrics
exported to Prometheus, a schema registry as a CI gate, the same broker version pinned across dev, CI and (later)
production images.

### 1.1 What changes, file by file

| Area | Files | Change |
|---|---|---|
| Compose | `infra/docker-compose.yml`, new `infra/kafka/Dockerfile`, `infra/kafka/jmx-exporter.yml` | `redpanda` → `kafka` (AK1, AK2, AK5); every `Kafka__BootstrapServers: redpanda:9092` → `kafka:9092` and every `depends_on: redpanda` → `kafka`; console (AK7); comments; the header's service list |
| Tests | `Directory.Packages.props`; the 7 Docker test `.csproj`; new `Infrastructure/TestKafka.cs` (linked into the seven); `StackFixture.cs`, `KafkaRecoveryTests.cs`, `VerifierWorker.Tests/Infrastructure/Stack.cs`; `RunFactTests.cs` (G11, AK6); new `KafkaPinTests.cs` and `TopicNameTests.cs` in `Rpg.Contracts.Tests` (6.2); `OutboxTests.cs`, `StepConsumerTests.cs` (they pause the container by id: only the property name changes); `KafkaTransactionSpikeTests.cs` (its doc names the broker) | AK4, AK6. `OutboxTests.TheOutbox_RefusesARedpandaRow` and `MigrationTests`' `redpanda` outbox destination stay: that is a historic column value, not the broker |
| Metrics | `infra/prometheus/prometheus.yml`, `infra/grafana/provisioning/dashboards/overview.json`, `tests/Rpg.Hosting.Tests/Observability/SpikeScrape.cs`; `infra/prometheus/alerts.yml` and `alerts.test.yml` (only text: "Check Redpanda" → "Check Kafka", and the topic-missing alert's `rpk topic create` → `kafka-topics.sh --create`, which the no-`rpk` pin test requires) | Section 5 |
| Scripts | `tools/e2e.sh`, `tools/dev_stack.sh`, `tools/analytics_rebuild.sh`, `tools/load_baseline.sh` (container `rpg-kafka-1`), new `tools/kafka_capture.py` | AK8 |
| Godot dev | `client-godot/game/dev/commands/e2e.gd` (help text), `client-godot/tests/e2e/*_kafka_down.txt`, `economy_split.txt` (comments) | Wording only |
| Docs | root `CLAUDE.md` (the `infra/` row and "Kafka (Redpanda locally)"), `README.md`, `specs/design/system-map.md`, `specs/design/target-architecture.md` (the K1 line; the migration paragraph is in the spec PR), `specs/roadmap.md`, `.claude/commands/spec.md` and `sync-spec.md` ("Redpanda topic schemas" → "Kafka topic schemas"), `src/Rpg.GameServerApi/Program.cs` and other code comments | Truthful names. **Specs of done slices keep their history** (they say what was built then) |

## 2. Sequence flow

The game's flow does not change: Godot client → `Rpg.GameServerApi` → Postgres (steps, outbox) → the relay → Kafka
(`verify.steps`, fact topics) → the verifier and the fact consumers. Only the broker behind `kafka:9092` /
`127.0.0.1:19092` is new. Two flows are new:

### 2.1 Stack start (compose and `tools/dev_stack.sh`)
1. `docker compose up -d … kafka …` builds `infra/kafka/Dockerfile` the first time (base image + agent jar, checksum checked).
2. Kafka formats its KRaft log directory on the first start (cluster id from `CLUSTER_ID` in compose, fixed), then serves
   9092 / 19092; the healthcheck turns healthy when `kafka-broker-api-versions.sh` answers.
3. The services, `depends_on: kafka: service_healthy`, start and create their topics as today (`EnsureTopicsAsync`, the
   relays' and consumers' topic checks). Prometheus scrapes `kafka:9404`.

### 2.2 The switch on the dev stack (once, AK3)
1. `tools/dev_stack.sh stop`; `docker compose down`.
2. `docker volume rm` of `redpandadata`, `pgdata`, `analyticsdata`, `economydata`, `inboxdata`, `challengesdata` (a delete:
   done by the user, or by Claude after the user's OK).
3. The game's server-mode saves (`user://saves/<player>/run.json`, one folder per account) are deleted too: each holds a
   run the new Runs database does not know. Local-mode saves (`user://saves/local/`) stay.
4. `tools/dev_stack.sh start` on the branch: Kafka formats a new log, every service migrates an empty database and creates
   its topics. Sign-in works with the kept Keycloak accounts; Economy creates an account's row and wallet on first use
   (`CardSql`, `ON CONFLICT DO NOTHING`), so cards and gems start from zero. Redis has no volume, so `docker compose down`
   already empties it (no stale leaderboard or cache entries).

**All or none:** the broker and the five service databases go together. Removing only some would leave data that points
at deleted data (a watermark at an old offset, a run lock or payout with no run, an Analytics projection of runs Runs no
longer has).

## 3. Data contracts

**No change.** No record in `src/Rpg.Contracts/`, no topic, partition count, retention, key, header or schema changes:
`verify.steps` and its retry and dead-letter topics (kafka-jobs), `verify.verdicts`, `run.actions`, `run.facts`,
`run.verified`, `analytics.dlq` (game-analytics), `economy.facts`, `challenge.facts` and the other topics are created by
the same code with the same settings. No Redis key changes.

**Configuration:** `Kafka__BootstrapServers` in compose becomes `kafka:9092`; the host default `127.0.0.1:19092`
(`KafkaOptions`, every `appsettings.Development.json`) stays.

**Broker configuration (compose environment, AK2):** `KAFKA_NODE_ID=1`, `KAFKA_PROCESS_ROLES=broker,controller`,
`KAFKA_CONTROLLER_QUORUM_VOTERS=1@kafka:9093`, the three listeners and their security map, `KAFKA_INTER_BROKER_LISTENER_NAME=INTERNAL`,
`KAFKA_AUTO_CREATE_TOPICS_ENABLE=false`, `KAFKA_GROUP_INITIAL_REBALANCE_DELAY_MS=0`, the replication-1 settings,
`RPG_BROKER_HEAP=-Xms1g -Xmx1g` and `RPG_BROKER_AGENT` (read only by the entrypoint wrapper, AK2; **no container-wide
`KAFKA_OPTS` or `KAFKA_HEAP_OPTS`**), `CLUSTER_ID` (fixed), log dir on `kafkadata`. The tests add
`KAFKA_OFFSETS_TOPIC_NUM_PARTITIONS=1` and `KAFKA_TRANSACTION_STATE_LOG_NUM_PARTITIONS=1` (AK4).

## 4. Failure modes

This slice adds no behaviour; it moves every existing guarantee onto a new broker and must prove each still holds.

| # | Failure | Handling | Test |
|---|---|---|---|
| F1 | Worker killed mid-job, before its Kafka transaction commits (**acceptance scenario 2**) | Unchanged: one Kafka transaction per job (E6); the job is redelivered, no double verdict or reward. Apache Kafka's transaction coordinator replaces Redpanda's | `KafkaTransactionSpikeTests` (E6's spike, re-run as is on Kafka), `StepConsumerTests`, `PayoutConsumer_KilledAfterCommit` (Economy) |
| F2 | Kafka down during uploads (**acceptance scenario 3**) | Unchanged: steps commit, jobs and facts wait in the outboxes, every step is verified and settled once when it returns | `KafkaRecoveryTests`, `OutboxTests` (pause), `StepConsumerTests` (pause); e2e `outbox_kafka_down`, `completion_kafka_down`, `inbox_kafka_down`, `challenges_kafka_down` (each run alone) |
| F3 | A consumer starts while the group forms | `group.initial.rebalance.delay.ms=0` in compose and the tests, so a lone consumer is assigned at once (Kafka's default 3 s wait would slow every start and some test timeouts) | The suites' timings (the spike compares them with Redpanda's, 6.1) |
| F4 | Topic deletion is asynchronous on Kafka | The API never recreates a topic (kafka-jobs F15); the tests that delete one (`rpg_kafka_partitions` == 0) wait for the metadata to say it is gone, as they wait today | The F15 tests on Kafka |
| F5 | Topic names that collide after `.` → `_` (Kafka refuses the second: their metric names would be equal) | No topic of ours differs from another only by `.` and `_`; test prefixes are a GUID or `e2e_<stamp>_<scenario>.` | A pure test over `FactTopics`, `VerifyKafka` and the services' topic constants: no two names collide after the replacement |
| F6 | The CLI started by the healthcheck or a script inherits the broker's JVM flags | AK2: the flags are set by the entrypoint wrapper for the broker only; the healthcheck and the wrappers also clear them | `KafkaPinTests.TheComposeFile_SetsNoContainerWideKafkaOpts` (6.2); spike: a CLI call binds no 9404 and starts with a small heap |
| F7 | The broker's metrics are missing (agent not loaded, rule wrong) | The Overview's broker panels go empty; no alert depends on them (the outbox-age and lag alerts read the services' own metrics) | Manual check in the PR (6.4): Prometheus target `kafka` up and the four families present |
| F8 | The schema registry's check | AK6: the same requests on the new registry (reaching the shared broker over the test network); a new required field must still be refused | `TheCommittedSchemas_AreBackwardCompatible_InTheSchemaRegistry` |
| F9 | The heap is too small under slice 8's load | `RPG_BROKER_HEAP` 1 GB (the broker only, AK2), as Redpanda's memory; slice 8 measures it (the exporter's JVM metrics are scraped, no panel) | Slice 8 |

Replay mismatches (2002) are untouched: verification and its verdicts do not change. Acceptance scenarios 1, 4 and 5 do not
involve the broker's implementation; their tests run in the suites as usual.

## 5. Observability

**No new `rpg_*` metric.** The broker's own metrics change source: Redpanda's `/public_metrics` and `/metrics` become the
JMX exporter on `kafka:9404` (job `kafka`). The allowlist (`infra/kafka/jmx-exporter.yml`) exports:

| Metric (after the rules) | From (MBean) | Used by |
|---|---|---|
| `kafka_server_brokertopicmetrics_bytesin_total{topic}` | `kafka.server:type=BrokerTopicMetrics,name=BytesInPerSec,topic=*` | Overview "Kafka: produce and fetch bytes per second", series *produce*: `sum(rate(…_bytesin_total{topic!=""}[1m]))` |
| `kafka_server_brokertopicmetrics_bytesout_total{topic}` | `…name=BytesOutPerSec,topic=*` | Same panel, series *fetch* |
| `kafka_server_replicamanager_underreplicatedpartitions` | `kafka.server:type=ReplicaManager,name=UnderReplicatedPartitions` | Overview "Kafka: under-replicated partitions" (always 0 on one broker; was `redpanda_kafka_under_replicated_replicas`) |
| `kafka_log_log_size{topic,partition}` | `kafka.log:type=Log,name=Size,topic=*,partition=*` | Overview "Kafka: topic sizes", `sum by (topic) (kafka_log_log_size{topic!~"_.*"})` (data-retention DR10; was `vectorized_storage_log_partition_size`) |

The agent also exports its JVM metrics (`jvm_*`) by default; they are kept (slice 8, F9) with no panel. Labels are topics
and partitions only, as before (bounded: no item, character or player ids). Panel titles lose "Redpanda:". `SpikeScrape`
gets the same series under the new names, so `DashboardTests` keeps checking every Overview query. No alert changes its
expression; two descriptions change their wording.

## 6. Test plan

### 6.1 The spike (before the PR; results into section 9)
On the pinned `apache/kafka` 4.x and Confluent.Kafka 2.16.0:
- **Startup:** compose `kafka` from `up` to healthy, cold (first format) and warm; a Testcontainers start in `StackFixture`;
  both against today's Redpanda (same machine). The JVM image is kept if a suite's fixture start grows by under ~10 s;
  otherwise `apache/kafka-native` for the tests only (AK1).
- **Testcontainers.Kafka 4.16.0** runs the `apache/kafka` image in KRaft mode with our settings (AK4, including the
  one-partition internal topics), or the plain `ContainerBuilder` is used; **the shared broker has a listener another
  container on a Testcontainers network can reach** (AK6).
- **`KafkaTransactionSpikeTests`** pass unchanged (E6 on the new transaction coordinator).
- **The registry** (AK6): G11's test passes on Confluent Schema Registry beside the shared broker, including the refusal
  case; else Apicurio.
- **Topic ids** (for 7b3): Confluent.Kafka 2.16.0's `DescribeTopicsAsync` returns a topic id from the pinned Kafka 4.x,
  and the id changes when the topic is deleted and recreated.
- **The JVM flags** (AK2, F6): inside the running `kafka` container `KAFKA_OPTS` and `KAFKA_HEAP_OPTS` are empty; a
  `kafka-topics.sh` started by `docker compose exec` binds no port 9404; the broker's heap is 1 GB and its agent serves.
- **The tools** (AK8): one `kafka-topics.sh --list` through `docker compose exec`, timed. The two end-of-topic reads both
  ways: kcat (`-e`, `-J`) and the CLI with `kafka-get-offsets.sh` + `--max-messages`; time, determinism (ten runs give the
  same lines) and the headers. The chosen capture through `tools/kafka_capture.py` on one e2e `analytics` scenario gives
  lines that `GoldenStreamTests.Load` reads.
- **The agent** (AK5): the four families appear on `:9404` with the expected names and labels.

### 6.2 Suites
`tools/dotnet_test.sh` (all projects; the seven Docker projects now on Kafka, two at a time as usual) and
`tools/godot_tests.sh` (unchanged, must pass). New pure tests in `tests/Rpg.Contracts.Tests`:
- **`KafkaPinTests.TheComposeImage_AndTheTestImage_AreTheSameKafka`**: the `FROM` tag of `infra/kafka/Dockerfile` equals
  the tests' image constant (read as text from the linked file). Built: AK4's "shared constants file" option, `TestKafka.Image`
  in `tests/Rpg.GameServerApi.Tests/Infrastructure/TestKafka.cs` (with the builder and its settings), linked into all seven
  Docker test projects; the verifier's `Stack.cs` could not link `StackFixture.cs` (two collections named `stack`).
- **`KafkaPinTests.NoScriptOrTest_CallsRpk_OrRunsRedpanda`**: no tracked file under `tools/`, `infra/`, `tests/`, `src/`
  calls `rpk` or names the `redpandadata/redpanda` image (the console image is allowed by name).
- **`KafkaPinTests.TheComposeFile_SetsNoContainerWideKafkaOpts`** (F6): the `kafka` service in compose sets neither
  `KAFKA_OPTS` nor `KAFKA_HEAP_OPTS`, and its healthcheck clears both.
- **`TopicNameTests.NoTwoTopics_CollideAfterDotToUnderscore`** (F5).

### 6.3 Observability tests
`DashboardTests` (every Overview query parses and returns series on `SpikeScrape`'s new names) and the promtool alert
tests (`alerts.test.yml`, wording only) pass.

### 6.4 End to end and manual checks
- Targeted e2e (`tools/e2e.sh`): the four `*_kafka_down` scenarios alone (F2), `economy_split` (the `economy.facts` header
  check through the new consumer), `analytics` (the capture, AK8), and one plain run scenario.
- Manual, in the PR: Prometheus target `kafka` up with the four families; the Overview's broker row drawn; Redpanda
  Console lists the topics and groups on Kafka; `tools/analytics_rebuild.sh` resets a group; the
  dev stack switched as in 2.2 and a run played through to its payout (by the smart bot, section 9).

## 7. Delivery
One branch `feat/apache-kafka` after the spike (AK9): compose and image, tests, metrics, scripts, docs, the roadmap row.
Commit `feat:`; the docs in the same PR (CLAUDE.md rows it makes stale are fixed in it).

## 8. Answered questions (user, 2026-12-15)
- **Q1, version:** the latest Apache Kafka 4.x patch release at implement time, pinned by tag. No reason for an older line.
- **Q2, topic ids** (closing data-retention F12's known limit, a topic recreated and refilled while its consumer was down):
  **not here and not in slice 8: its own slice 7b3 `topic-ids`**, right after this one and before 7c (roadmap). This slice
  stays free of service code; its spike only checks that Confluent.Kafka 2.16.0 gets a topic id from the pinned broker (6.1).
- **Q3, a production migration:** described, not built, in `specs/design/target-architecture.md` (MirrorMaker 2 with
  checkpoint-based offset translation, or a drain-and-cutover window). Not on the README.

## 9. Spike results
Run 2026-12-15 on this machine (Docker 29.8.2), Confluent.Kafka 2.16.0, Testcontainers 4.16.0.

| Question | Result | Decision |
|---|---|---|
| Version (AK1, Q1) | Latest 4.x on Docker Hub: **`apache/kafka:4.4.0`** (JDK 25). `apache/kafka-native:4.4.0` exists too | 4.4.0, pinned in `infra/kafka/Dockerfile` and `TestKafka.Image` |
| Test fixture start (AK4) | Testcontainers start to ready: Redpanda (start + `rpk cluster config set`) **2.9 s**, `apache/kafka:4.4.0` **4.9-5.2 s** (three runs each), `apache/kafka-native:4.4.0` 2.9 s | JVM image kept: +2 s per fixture, far under the 10 s bar; kafka-native not used |
| Testcontainers.Kafka 4.16.0 (AK4) | Runs the `apache/kafka` image in KRaft (vendor detected from the image name); environment settings applied, read back from the broker: `auto.create.topics.enable=false`, `group.initial.rebalance.delay.ms=0`, `offsets.topic.num.partitions=1`, `transaction.state.log.num.partitions=1`, replication 1, min ISR 1. A produce to a missing topic fails (no auto-create). `GetBootstrapAddress()` returns `plaintext://127.0.0.1:<port>/`, so `TestKafka.Bootstrap` builds `host:port` itself | Module used, no plain `ContainerBuilder` |
| A listener for other containers (AK4, AK6) | `WithListener("kafka:19094")` adds a `TC-0` listener and the network alias `kafka`; a container on the fixture's network reaches the broker there | `StackFixture.Network` and `StackFixture.KafkaNetworkAddress` |
| Transactions (F1) | `KafkaTransactionSpikeTests`: 3 of 3 pass unchanged on Kafka. The first `InitTransactions` logs one "Coordinator load in progress: retrying" and succeeds (1.2 s) | No change |
| The registry (AK6) | `confluentinc/cp-schema-registry:8.4.1` on the fixture's network, store on `kafka:19094`: ready in **3.7 s**; JSON schema registered; a new required field answers `is_compatible: false`. G11's test passes (with the recovery test: 2 tests in 34 s) | Confluent; Apicurio not needed |
| Topic ids (7b3) | `DescribeTopicsAsync` returns a topic id from Kafka 4.4.0; deleted and recreated, the topic gets a new id | 7b3 can build on it |
| Compose start (2.1) | Built image, `docker compose up -d --wait` to healthy: **5.5 s cold** (first format), **4.8 s warm** (restart). The healthcheck runs every 1 s while starting (`start_interval`), then every 10 s (a JVM per check) | As in compose |
| JVM flags (AK2, F6) | In the running container `KAFKA_OPTS` and `KAFKA_HEAP_OPTS` are empty; the broker process runs with `-Xms1g -Xmx1g` and the agent; a `kafka-topics.sh` started by `docker compose exec` runs with `-Xmx256m` and no agent. The image's one-off storage setup step (`KafkaDockerWrapper setup`, before the broker, same process tree) also gets the two flags; it exits before the broker starts, so nothing holds 9404. The agent makes the JVM print a harmless class-data-sharing warning (`jdk.module.addmods` differs from the archive's) at start | As built; the warning is accepted |
| The tools (AK8) | One `kafka-topics.sh --list` through `docker compose exec`: **1.5 s**. End-of-topic read: **kcat 1.0 s** per call, ten runs byte-identical, headers present (`-J`: a flat `[k, v, ...]` array); the CLI way (`kafka-get-offsets.sh`, then `kafka-console-consumer.sh --max-messages`) **3.8 s**, headers only as text. A missing topic: kcat exits 1 at once. The Kafka CLI exits 0 even when it refuses (a missing or non-empty group, a failed reset): the scripts read its output. Git Bash turns `/opt/kafka/...` arguments into Windows paths: the wrappers set `MSYS2_ARG_CONV_EXCL=/opt/kafka/` | **kcat** (`edenhill/kcat:1.7.1`) through `tools/kafka_capture.py`; admin on the CLI |
| The agent (AK5) | `prometheus/jmx_exporter` 1.7.0 (jar sha256 `0ad84326…b3a9`, checked by `ADD --checksum`). On :9404: `kafka_server_brokertopicmetrics_bytesin_total{topic}`, `…_bytesout_total{topic}` (once something fetched), `kafka_server_replicamanager_underreplicatedpartitions`, `kafka_log_log_size{topic,partition}`, plus 94 `jvm_*` lines; about 200 lines in all | As section 5 |

**Dev stack switched and 6.4 checked 2026-12-16** (the user's OK): `docker compose down`, the six volumes removed, the
real accounts' server-mode `run.json` removed (`Hodain`, `dev`, `buildcheck`; the e2e and load test accounts' saves kept,
their scenarios run on throwaway databases). `tools/dev_stack.sh start --observability`: every service up, 19 topics
created; Prometheus target `kafka` up, the three broker panels' queries return data (17 topics in log size); Redpanda
Console connects ("kafka_version v4.4", 19 topics). E2e on the core stack: `economy_split`, `analytics` (78 facts
captured by kcat), `upload_plain` pass together; `outbox_kafka_down`, `completion_kafka_down`, `challenges_kafka_down`,
`inbox_kafka_down` pass, each alone. `tools/analytics_rebuild.sh --yes` passes (three groups reset; the dev groups had no
committed offsets yet, and `AutoOffsetReset.Earliest` replays them). **A run to its payout, by the bot** (instead of a
manual play): `dev_run.tscn --server` with the smart bot on The Descent (real content; Warrior, Cleric, Arcanist, Bard, a
fresh account `kafka-demo`): **won**, 115 battles, every verdict Verified, the run final (`final_fact` verified); Economy
paid 56 completion marks (1080 gems) and 33 challenge grants (3300 gems); Analytics, Challenges and the Inbox (47
prompts, 0 parked) consumed it. Every consumer group at lag 0 except `rpg-runs-verdicts` at 1: the transaction commit
marker that ends `verify.verdicts` (Kafka counts it in the end offset; a read-committed consumer never receives it).

**Suites and reviews (PR #183):** `tools/dotnet_test.sh`: 1739 / 1739; `tools/godot_tests.sh` (run at the sync,
2026-12-16, on `main` after the merge): 1605 / 1605. security-review: no findings; code-review (high) round 1: one
finding fixed (`analytics_rebuild.sh` also treats "does not exist" as a missing group, so it never stops after dropping
the database), round 2: none.
