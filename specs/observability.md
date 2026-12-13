# Spec: observability (slice 6): one trace per battle across every service, and dashboards that tell the story

Status: **PR 1 (traces) merged (#155, 2026-12-13); PR 2 (dashboards, exporters, service graph, alerts) built on
`feat/observability-dashboards` (2026-12-13), not yet reviewed by the user; PR 3 (the `TracesNotExported` alert) built on
`feat/observability-trace-alert` (2026-12-13).** What each PR decided on the way is section 9 (PR 1), section 10 (PR 2)
and section 11 (PR 3). Reviewed 2026-12-12: all six questions answered (section 8). Roadmap **6**, first in
Next up (user, 2026-12-12, after 5k). No game code, no wire contract, no table.

## 0. Decisions

What already exists (surveyed 2026-12-12, so this slice builds only the gaps):
- **Traces are emitted but go nowhere.** All six services use OpenTelemetry .NET 1.20 (ASP.NET Core, HttpClient, Npgsql,
  Redis in the API, our own sources: `outbox.publish`, `verify.step`, the fact consumers' spans) and export OTLP **only when
  `OTEL_EXPORTER_OTLP_ENDPOINT` is set**; nothing sets it and compose has no trace backend (`Program.cs`: "No trace backend
  in compose yet (slice 6)").
- **`traceparent` rides every hop but two:** the outbox stores it (`OutboxWriter`), the relay continues it, Kafka headers
  carry it, the worker continues it into `verify.verdicts`, `FactConsumerHost` continues it, the YARP proxies forward it.
  **Gaps:** (a) the worker's retry and dead-letter messages are built with `VerifyKafka.Headers(...)`, which has no
  `traceparent`, so a retried step starts a **new root trace**; (b) `FactConsumerHost.StartSpan` parents a batch span to
  `batch[0]` only, so every other message of a batch loses its trace (Economy's payouts, the Inbox, Challenges,
  Analytics, Runs' verdict apply).
- **Metrics:** ~180 instrument names; Prometheus scrapes the six services and Keycloak; 29 alerts, unit tested with
  promtool (`AlertRuleTests`); five provisioned dashboards (Run verification, Verification workers and settlement,
  Analytics pipeline, Identity; the Inbox and gifts as a row of the second). Every `rpg_*` name a panel or alert reads
  exists in code, but **about 70 instruments are on no panel and no alert**, and three are **dead** (declared, never
  recorded since run-verify: `rpg_verify_jobs_total`, `rpg_verify_latency_seconds`, `rpg_verify_replay_duration_seconds`;
  the panel "Godot replay time (p95, by result)" reads the last one and is always empty).
- **Owed panels from earlier slices:** the Challenges row (`challenges` 5), the Card economy row (`card-collection` 5),
  `rpg_run_final_delay_seconds` beside the stairs gate (`run-completion` 5), `rpg_analytics_redis_errors_total`
  (`game-analytics` 9), the Inbox's `rpg-inbox-challenges` lag (only the economy group is graphed).
- **No alert** says the API, the verifier or the Runs outbox is in trouble (`up` alerts exist for Economy, Inbox,
  Challenges and Keycloak only; outbox alerts for Economy and Challenges dead letters only).
- **`error_code="2002"`** (root `CLAUDE.md`: "use code 2002 in … metric labels") is on no metric.

| # | Decision | Chosen | Why |
|---|---|---|---|
| O1 | Trace backend | **Grafana Tempo** (user, 2026-12-12) (single-binary, local storage, pinned at implement time) under the `observability` profile, OTLP on 127.0.0.1:4317 (gRPC) and 4318 (HTTP), its API on 127.0.0.1:3200; a provisioned Grafana Tempo datasource. Jaeger v2 was the alternative. Q1 | Tempo lives inside the Grafana we already run: one UI for metrics and traces, exemplar click-through (O4), trace-to-metrics links, TraceQL search by `rpg.run_id`. |
| O2 | How services reach it | **Direct OTLP from each service, no OpenTelemetry Collector.** `OTEL_EXPORTER_OTLP_ENDPOINT` set by `tools/dev_stack.sh --observability` for the services it starts on the host and in compose for the containerized ones (`http://tempo:4317`); unset = no export, as today | A collector adds a hop and a config for nothing we need yet (no tail sampling, no second backend). The env var is the OTel standard, so adding one later changes no code. |
| O3 | Sampling | **Parent-based, always on** (the SDK default). The standard `OTEL_TRACES_SAMPLER` / `OTEL_TRACES_SAMPLER_ARG` env vars work unchanged; slice 8 measures whether Tempo keeps up under Locust and lowers the ratio there if not | Every battle traced is the demo; a dev stack makes few traces. Parent-based keeps a trace whole across services. |
| O4 | Metrics ↔ traces | **Exemplars:** Prometheus `--enable-feature=exemplar-storage`, the services' exporters set `ExemplarFilter` trace-based, the Prometheus datasource links an exemplar's `trace_id` to Tempo. Applied to the latency histograms on the Overview (O7). **Verify first** on the pinned packages (`OpenTelemetry.Exporter.Prometheus.AspNetCore` emits exemplars only in OpenMetrics; memory rule "verify documented claims"): if it does not, the panels link to a TraceQL search instead and section 9 records it | A slow point on the verification p95 opens the trace that made it. |
| O5 | Fix the two trace gaps | (a) **Retry and dead-letter messages carry the job's `traceparent`** (`VerifyKafka.Headers` gains it; `RetryRelay` already passes headers through). (b) **A batch span links every message's trace:** `FactConsumerHost.StartSpan` keeps `batch[0]` as parent (unchanged) and adds an `ActivityLink` for each other message's `traceparent`; a single-message retry (the poison path) is already one parent. The outbox rows a batch writes keep `Activity.Current` (the batch span) | A retried step stays in its battle's trace (with its attempt as a span attribute); a payout batched with nine others is still findable from its own upload. Links are the OTel answer for fan-in; one consumer span per message would cost a span per fact. |
| O6 | Trace ids in logs | **Console logs only for now** (user, 2026-12-12): the console logger includes scopes (`ActivityTrackingOptions` TraceId, SpanId), so every log line written inside a span shows its trace id; no log backend (Loki later, if wanted). Q2 | Find a trace from an error log and the other way round, at no infrastructure cost. Loki is a later choice, not needed for the demo. |
| O7 | Dashboards | **Reorganise** (user, 2026-12-12): one new **Overview** dashboard (Grafana home): the roadmap's "battles per minute against server load" (O8), each service's up / request rate / 5xx rate / p95 (from the ASP.NET `http_server_request_duration_seconds`), verification end to end, step queue age, outbox lag of all three outboxes, consumer lag of every group, 2002 rejections, players online and in battle, run final delay; each tile links to its drill-down. Drill-downs **one per owning team** (the target-architecture premise): **Runs and verification** (today's Run verification plus the worker panels of "Verification workers and settlement"), **Economy** (payouts, gifts, grants, the run-start call and breaker, and the owed Card economy row), **Inbox**, **Challenges** (the owed row), **Analytics pipeline** and **Identity** unchanged. Existing dashboard uids kept where a dashboard survives; "Verification workers and settlement" is split up and removed. Q3 | One screen answers "is the system healthy and is it keeping up"; each team owns one page. The current split (economy and inbox inside a "verification" dashboard) predates the service split. |
| O8 | "Battles per minute against server load" | **One panel, two axes, plus a strip** (user, 2026-12-12): left, battles started and verified per minute; right, CPU cores of the API and of all verifier workers. Directly under it, three thin panels on the same time axis (shared crosshair): memory, API p95, step queue age. Q4 | Four units on one panel is unreadable; two axes keep the roadmap's one-panel story (throughput against load), the strip shows the rest at the same instant. |
| O9 | Battles verified per minute needs a `kind` | **`rpg_step_jobs_total` gains `kind`** (`genesis`, `segment`, `battle`, `end`; the job already knows it, as `rpg_step_duration_seconds` does) | Today "battles verified" cannot be told from segments. Four values, bounded. |
| O10 | `error_code="2002"` | **`rpg_step_mismatches_total` and `rpg_battle_rejections_total` gain `error_code="2002"`** (every rejection is 2002, root `CLAUDE.md`); the Overview's rejection tile reads `sum(rate(rpg_step_mismatches_total{error_code="2002"}[5m]))` | The root contract asks for the code on metric labels; one constant value costs nothing and lets a future second code fit. |
| O11 | Infra metrics | **All three** (user, 2026-12-12): scrape **Redpanda's built-in `/public_metrics`** (no new container), add **`postgres-exporter` for the Runs Postgres** and **`redis-exporter`**, both pinned, under `observability`; no cAdvisor or node-exporter (Docker Desktop on Windows hides the host; process CPU and memory come from each service's `System.Runtime` meter). The Overview gets a "Stores and broker" row: Postgres connections, transactions/s, slowest query age; Redis hit ratio and memory; Redpanda produce/fetch rate and under-replicated partitions. Q5 | "Server load" in a distributed system is the stores too, and slice 8 needs to see which saturates first (the 4i baseline found the Postgres primary). The other four Postgres servers are quiet; add them when a load test shows a reason. |
| O12 | Tempo service graph | **Yes** (user, 2026-12-12): Tempo's metrics generator (service graphs and span metrics) remote-writes to Prometheus (`--web.enable-remote-write-receiver`); the Overview gets a **node graph** of the services, edges labelled with request rate and error rate, built from the traces. Q6 | A live map of the architecture drawn from real traffic: the strongest single picture for the demo, and it checks the target architecture against what actually calls what. |
| O13 | Missing alerts | **Add:** `RunsApiDown` (`up{job="rpg-game-server-api"} == 0` for 1m), `VerifierDown` (`up{job="rpg-verifier-worker"} == 0` for 2m, critical only while `rpg_steps_pending > 0`), `RunsOutboxLagging` (`rpg_outbox_oldest_unpublished_age_seconds{job="rpg-game-server-api"} > 60` for 5m), `RunsOutboxDeadLettered` (`> 0`), `ApiErrorRate` (5xx over 5% of requests for 5m, per job), `TracesNotExported` (only with O1: the OTel exporter's dropped-span count rising, if the SDK exposes one on the pinned version; else dropped). Each with a promtool unit test in `alerts.test.yml` | The two services every battle passes through have no alert of their own. |
| O14 | Metric hygiene | **Remove the three dead instruments** (`rpg.verify_jobs`, `rpg.verify_latency`, `rpg.verify_replay_duration` and their `WorkerMetrics` methods) and the panel that reads one. **Every instrument is on a panel or an alert, or listed in `infra/grafana/not_graphed.md` with one line why** (checked by a test, 6.1). Before removing, check that `rpg_battles_unverified` / `rpg_battle_oldest_unverified_age_seconds` / `rpg_battles_submitted` still mean something since run-verify (battle sessions are still stored at upload; if so they stay and are graphed) | A dashboard that reads a dead metric shows "all quiet" during an outage. The test keeps panels and code in step from now on. |
| O15 | Godot client | **Out:** traces start at the API. The client sends no `traceparent` and keeps no spans | The game has no exporter and needs none; the server side is the distributed system. A client-made trace id in the dev console for bug reports is a possible later item. |
| O16 | Scaling the verifier scrape | **Out (slice 8):** with several worker containers, Prometheus needs DNS service discovery on `verifier`; today one worker on host port 5100 is scraped | Slice 8 is where replicas appear; changing the scrape now would double-count the single worker through its published port. |

## 1. Purpose & enterprise mapping

Make the system explain itself: a battle uploaded by the game can be followed as **one trace** through every service it
touches, and two or three screens answer "is it healthy, is it keeping up, where is the time going". Slice 8 (load and
chaos) is the demo of this slice: its spike, backpressure and recovery (acceptance scenario 7) must be visible on the
Overview without opening anything else.

Components used: the six .NET services (OpenTelemetry configuration, two trace fixes, three label changes, three removed
instruments), `Rpg.Hosting` (`FactConsumerHost`, the outbox relay), `Rpg.Verification` (`VerifyKafka.Headers`),
Prometheus (config, rules, exemplars, remote write), Grafana (datasources, dashboards), and new compose services under the
`observability` profile: Tempo, `postgres-exporter`, `redis-exporter`. **Not touched:** the Godot client, `Rpg.Contracts`,
`Rpg.Client`, any table, topic, endpoint or Redis key.

Mapping: the three pillars on an event-driven system: distributed tracing across synchronous HTTP and asynchronous Kafka
hops with W3C trace context (including fan-in, which naive tracing loses), RED metrics per service and USE metrics for the
stores, SLO-style alerts with tested rules, exemplars joining a metric to the trace behind it, and dashboards as code with
a test that the code and the dashboards agree.

## 2. Sequence flow

### 2.1 One battle, one trace (what Tempo shows after this slice)

```
Godot ──POST /runs/{id}/actions──► rpg-game-server-api
                                    span  POST /api/v1/runs/{runId}/actions   (rpg.run_id)
                                      ├─ Npgsql INSERT run_actions, run_steps, outbox (traceparent stored)
                                      └─ Redis
                                   outbox.publish (producer)  ──► Kafka verify.steps  [header traceparent]
rpg-verifier-worker                verify.step (consumer; rpg.step_no, rpg.step_kind, attempt)
                                      ├─ GET /internal/runs/{id}/steps/{n} ──► rpg-game-server-api span + Npgsql
                                      ├─ godot.replay (child span: the headless process, its wall time)   [new, small]
                                      └─ Kafka txn: verify.verdicts [traceparent]   | retry topic [traceparent, O5a]
rpg-game-server-api                verdict.apply (consumer batch span, links O5b)
                                      ├─ Npgsql UPDATE run_steps, runs; outbox ActionVerified / RunVerified
                                   outbox.publish ──► run.verified / run.facts / run.actions
rpg-economy                        payout batch span ──► Npgsql ledger; outbox economy.facts ──► outbox.publish
rpg-challenges                     count batch span   ──► outbox challenge.facts ──► outbox.publish
rpg-inbox                          prompt batch span (economy.facts, challenge.facts)
rpg-analytics                      projection batch span
```

A retried step's second attempt appears in the same trace as a second `verify.step` span (`attempt=1`), after the retry
topic's hold. The `godot.replay` child span is the one new span: it separates Godot's wall time from the worker's own work
(today only a histogram tells them apart, `rpg_step_outside_godot_seconds`).

### 2.2 From a dashboard to a trace

```
Overview: "Verification end to end p95" spikes
  └─ exemplar dot on the spike (O4) ──► Tempo: that step's trace ──► the slow span (queue wait? Godot? verdict apply?)
Overview: node graph (O12) ──► click an edge ──► TraceQL search of spans on that edge with errors
Log line with TraceId=… (O6) ──► Tempo search by trace id
```

### 2.3 The run start and the proxies (unchanged, now visible)

`POST /runs` → the API's HttpClient span → Economy's run-start endpoint (and Challenges' start call) in the same trace; a
proxied economy, inbox or challenge request → YARP forwards `traceparent` → the service's ASP.NET span.

## 3. Data contracts

**`src/Rpg.Contracts`: N/A**, no DTO changes. Header and attribute names that change or are added (all outside
Contracts):

| Where | Change |
|---|---|
| `Rpg.Verification` `VerifyKafka.Headers(messageId, attempt, …, traceParent)` | Gains `traceParent`; retry (`verify.steps.retry.*`) and dead-letter (`verify.steps.dlq`) messages carry the job's `traceparent` header (`VerifyTopics.TraceParentHeader`, existing name) |
| `Rpg.Hosting` `FactConsumerHost` | Batch span links: one `ActivityLink` per message after the first whose `traceparent` parses |
| Span attributes (new) | `verify.step`: `rpg.run_id`, `rpg.epoch` (added in PR 1's review), `rpg.step_no`, `rpg.step_kind`, `rpg.attempt`, `rpg.result`; `godot.replay`: `rpg.exit_code`, `rpg.timed_out`; consumer batch spans: `messaging.batch.message_count`, `messaging.destination.name`. **Ids are span attributes, never metric labels** (root `CLAUDE.md`) |
| Metric labels | `rpg_step_jobs_total` + `kind`; `rpg_step_mismatches_total` and `rpg_battle_rejections_total` + `error_code` (`"2002"`) |

**Kafka topics: N/A** (no new topic; headers above). **Redis: N/A.** **RabbitMQ: N/A** (gone since `kafka-jobs`).

Configuration (compose and `dev_stack.sh`, not wire contracts): `OTEL_EXPORTER_OTLP_ENDPOINT` (unset = no export),
`OTEL_EXPORTER_OTLP_PROTOCOL` (`grpc`), `OTEL_TRACES_SAMPLER` (unset = parent-based always on). New files:
`infra/tempo/tempo.yml`, `infra/grafana/provisioning/datasources/tempo.yml` (and the Prometheus datasource's exemplar link),
`infra/grafana/provisioning/dashboards/{overview,runs_verification,economy,inbox,challenges}.json`,
`infra/grafana/not_graphed.md`.

## 4. Failure modes

| # | Failure | Behaviour | Test |
|---|---|---|---|
| F1 | Tempo down or not started | The OTLP exporter's batch processor drops spans after its queue fills; requests, jobs and facts are unaffected (export is off the request path). No retry storm: the SDK's default exporter timeout and queue size | `Services_run_without_a_trace_backend`: each service's test host with `OTEL_EXPORTER_OTLP_ENDPOINT` pointing at a closed port serves a request and handles a job normally |
| F2 | Prometheus down | Nothing changes for the system; alerts do not fire (Prometheus is the alert evaluator). Known, documented: no meta-monitoring in a dev stack | N/A (documented) |
| F3 | A message with a missing or malformed `traceparent` | The consumer starts a new root span, as today (`ActivityContext.TryParse` false); a malformed link is skipped | `Batch_span_links_each_message_trace` includes one message without a header and one with garbage |
| F4 | A retried step | Same trace as the first attempt (O5a); the retry hold shows as the gap between the two `verify.step` spans | `Retry_and_dead_letter_keep_the_traceparent` |
| F5 | Exemplars not supported by the pinned exporter | Panels fall back to a TraceQL link; nothing else changes (O4) | Checked once at implement time; recorded in section 9 |
| F6 | A dashboard reads a metric that no longer exists | Caught in CI, not in an outage | `Every_dashboard_metric_exists` (6.1) |
| F7 | An exporter (Postgres, Redis) down | Its `up` is 0; the stores row shows no data; no alert (dev stack, the store itself has its own health in `rpg_dependency_health`) | promtool not needed |
| F8 | Trace volume under load (slice 8) | Measured there; lower `OTEL_TRACES_SAMPLER_ARG` if Tempo falls behind (O3) | Slice 8 |

**Idempotency, retries and dead letters:** no new queue or consumer. O5 changes only headers and spans, never what is
published, committed or applied; the step guards, processed-events tables and Kafka transactions are unchanged.

**Acceptance scenarios (root `CLAUDE.md`) this slice serves:** it does not implement a scenario's behaviour; it makes them
**visible**, which scenario 7 requires:
- **7 (load spike → queue age, backpressure and recovery in Grafana):** the Overview shows battles started vs verified,
  step queue age, consumer lag, the stairs gate's blocked rate and the stores' load on one screen. The spike itself is
  slice 8; here a test proves the panels' queries return data for a synthetic spike (`Overview_queries_return_series`, 6.2).
- **2 and 3:** a redelivered or outbox-delayed step is one trace with two `verify.step` spans or a long gap before
  `outbox.publish` (F4; e2e check in 6.3).
- **5 (tampered log → 2002):** the rejection is counted with `error_code="2002"` (O10) and its trace carries
  `rpg.result=rejected` (6.1).

## 5. Observability

This slice **is** the observability; the metrics it adds or changes:

| Metric | Service | Type | Change |
|---|---|---|---|
| `rpg_step_jobs_total` | worker | counter | + `kind` (O9) |
| `rpg_step_mismatches_total`, `rpg_battle_rejections_total` | worker | counter | + `error_code="2002"` (O10) |
| `rpg_verify_jobs_total`, `rpg_verify_latency_seconds`, `rpg_verify_replay_duration_seconds` | worker | — | **removed** (dead, O14) |
| Tempo span metrics `traces_spanmetrics_*`, `traces_service_graph_*` | Tempo (remote write) | counter / histogram | new with O12; labels are service, span name, status: bounded (span names are fixed strings; routes are templates, never ids) |
| `pg_*` (postgres-exporter), `redis_*` (redis-exporter), `redpanda_*` (`/public_metrics`) | infra | — | new scrapes with O11 |

**Never an id as a label** (root `CLAUDE.md`): run, step, player, item, card and challenge ids are span attributes only.
Tempo's span metrics are configured with no extra dimensions beyond service, span name, kind and status for that reason.

**Panels** (O7; the full list goes into the dashboards, here what each new one must answer):
- **Overview:** O8's panel and strip; per service up / rps / 5xx % / p95; verification end to end p50/p95 (exemplars);
  step queue age and consumer lag (all groups); outbox lag (Runs, Economy, Challenges); 2002 rejections per minute;
  players online / in battle; run final delay p50/p95; stores and broker row (O11); the node graph (O12).
- **Runs and verification:** today's Run verification panels, plus the worker panels moved from "Verification workers and
  settlement" (CPU, memory, Godot CPU and peak memory, busy slots, slot idle and handback, step input, watchdog trips),
  run final delay beside the stairs gate (owed, 5k), run starts and floor seeds by result, cache reads and errors, rate
  limited, upload refused.
- **Economy:** payouts, delay, lag of its three groups, parked; gifts; grants; run-start calls and the breaker
  (`rpg_economy_breaker_open`, `rpg_economy_call_seconds`); fences and orphan checks; **Card economy row** (owed: packs
  bought/opened, pity triggers, dust in/out ratio, crafts, refunds, refusals).
- **Inbox:** lag of both groups (`rpg-inbox-economy`, `rpg-inbox-challenges`), parked, fact-to-prompt delay, prompts and mail.
- **Challenges:** the owed row (`challenges` 5): both lags, counted-to-paid delay p95, completions per tab, parked on both sides.
- **Analytics pipeline:** + `rpg_analytics_redis_errors_total` (owed).

**Alerts:** O13, each with its promtool test.

## 6. Test plan

### 6.1 Unit and integration (.NET)
- `Retry_and_dead_letter_keep_the_traceparent` (`Rpg.VerifierWorker.Tests`): a job with a `traceparent` decided Retry and
  DeadLetter produces messages whose header equals the job's; `RetryRelay` keeps it when moving the message back.
- `Step_span_has_its_attributes_and_a_godot_child` (`Rpg.VerifierWorker.Tests`, in-memory exporter, fake runner):
  `verify.step` continues the header's trace, carries `rpg.step_kind`, `rpg.attempt`, `rpg.result`; a rejected step has
  `rpg.result=rejected`; `godot.replay` is its child.
- `Batch_span_links_each_message_trace` (`Rpg.Hosting.Tests`): a batch of three facts with three trace ids → one span whose
  parent is the first and whose links are the other two; a missing and a malformed header add no link (F3).
- `Outbox_written_in_a_batch_keeps_the_batch_span` (`Rpg.Hosting.Tests`): a row written by a handler carries the batch
  span's id.
- `Step_metrics_carry_kind_and_error_code` (`Rpg.VerifierWorker.Tests`, `MeterListener`): `rpg.step_jobs` has `kind`;
  `rpg.step_mismatches` and `rpg.battle_rejections` have `error_code="2002"`.
- `Services_run_without_a_trace_backend` (F1): one per service test project that already boots a host.
- **Dashboards as code** (`DashboardTests`, in the test project that can reference every service's metrics class; placement
  decided at implement time):
  - `Every_dashboard_parses_and_has_a_unique_uid` (JSON, uid, title, no duplicate panel ids).
  - `Every_dashboard_metric_exists`: every `rpg_*` name in a dashboard or `alerts.yml` maps to an instrument the services
    publish. Instruments are collected with a `MeterListener` over each service's metrics class (not by grepping source),
    and mapped to Prometheus names the way the exporter does (dots to underscores, counters `_total`, unit `s` → `_seconds`,
    `By` → `_bytes`).
  - `Every_instrument_is_graphed_or_listed`: the reverse; every instrument is on a panel or alert or in
    `infra/grafana/not_graphed.md` (O14).
  - `Every_query_parses`: each panel expression is sent to a Testcontainers Prometheus of the pinned image
    (`/api/v1/query` at a fixed time over an empty TSDB: a syntax error is a 400, an empty result is fine). Same container
    pattern as `AlertRuleTests`.
- **Alerts:** `alerts.test.yml` gains a test per O13 rule (fires, and does not fire on the healthy series); `AlertRuleTests`
  runs it unchanged.

### 6.2 Golden vectors
- **Trace shape golden** (`tests/fixtures/traces/battle_trace.json`, .NET): the expected span tree of one battle step from
  upload to verdict apply in the API and worker test hosts with in-memory exporters (span names, kinds, parent relations,
  attribute keys; never timings or ids). `Battle_trace_matches_golden` compares a normalised tree; an intended change
  re-records it with an env var (`RPG_UPDATE_TRACE_GOLDEN=1`; the .NET suite has no update switch today, checked at
  implement time against the contract goldens in `Rpg.Contracts.Tests`).
- `Overview_queries_return_series`: the Prometheus container is fed a synthetic scrape fixture
  (`tests/fixtures/metrics/spike.prom`, a spike and recovery of the metrics O8 reads) and every Overview query returns at
  least one series.

### 6.3 End to end (`tools/e2e.sh`, opt-in like `#! inbox`)
- New scenario **`#! traces`** (needs `--observability`): one server-mode bot floor with a boss; then TraceQL
  `{ span.rpg.run_id = "<run>" }` on Tempo finds the upload traces, and the boss battle's trace contains spans from
  `rpg-game-server-api`, `rpg-verifier-worker`, `rpg-economy`, `rpg-challenges`, `rpg-inbox` and `rpg-analytics`.
- `traces_worker_kill`: as `verify_worker_kill` (acceptance scenario 2: the worker is killed with a job in flight and the
  job is redelivered), then the step's trace holds both `verify.step` spans, the killed one unfinished or absent and the
  redelivered one with the verdict. The retry-topic path (O5a) is covered by the unit test, not e2e: no scenario forces a
  retryable failure today.
- Manual, once (recorded in section 9): Grafana home is the Overview; a click on an exemplar opens a trace; the node graph
  shows the services.

## 7. Delivery

| PR | Branch | Content |
|---|---|---|
| 1 | `feat/observability-traces` | Tempo in compose, datasource, `OTEL_*` wiring in compose and `dev_stack.sh`, O5 fixes, the new span attributes and `godot.replay`, O6 log scopes, exemplars (O4) if verified, trace tests and golden, `#! traces` e2e |
| 2 | `feat/observability-dashboards` | O9, O10, O14 code changes; exporters (O11); Tempo metrics generator (O12); the dashboards (O7, O8), owed panels, `not_graphed.md`, `DashboardTests`; alerts O13 with promtool tests; `CLAUDE.md` row for `infra/docker-compose.yml` and the roadmap |
| 3 | `feat/observability-trace-alert` | `TracesNotExported` (D11, added 2026-12-13): the `rpg_trace_export_enabled` gauge in the shared telemetry setup, the rule, its promtool tests, a live check with Tempo stopped (section 11) |

Each PR runs `tools/dotnet_test.sh` (Docker up) and, for PR 1, the targeted e2e scenarios; the Godot suite is untouched
(no client change) but runs once as the gate requires.

## 8. Questions (all answered by the user, 2026-12-12)

| # | Question | Answer |
|---|---|---|
| Q1 | Trace backend: Tempo (in Grafana) or Jaeger (own UI)? | **Tempo** (O1) |
| Q2 | Trace ids in console logs only, or also a log backend (Loki) now? | **Console logs only for now** (O6) |
| Q3 | Reorganise dashboards one per owning team plus an Overview, retiring "Verification workers and settlement"? | **Reorganise** (O7) |
| Q4 | "Battles per minute against server load": two axes plus a strip under it, or everything on one panel? | **Two axes plus the strip** (O8) |
| Q5 | Infra exporters: Redpanda's built-in metrics, postgres-exporter for the Runs DB, redis-exporter? | **All three** (O11) |
| Q6 | Tempo's metrics generator for a live service graph (Prometheus remote write on)? | **Yes** (O12) |

## 9. As built: PR 1, traces (`feat/observability-traces`, 2026-12-12)

What was built: Tempo 2.10.11 in compose (`infra/tempo/tempo.yml`, volume `tempodata`, 127.0.0.1:3200/4317/4318, profile
`observability`); Grafana datasources (`tempo`, and `prometheus` with a fixed uid and the exemplar link); Prometheus runs with
`--enable-feature=exemplar-storage`; `OTEL_EXPORTER_OTLP_ENDPOINT` from `tools/dev_stack.sh --observability` (host services) and
`RPG_OTLP_ENDPOINT` in compose (`infra/.env.example`, empty = no export); the two trace fixes (O5); the `verify.step`
attributes and the `godot.replay` span; trace ids in console logs (O6, `Rpg.Hosting.Telemetry.TraceLogging`); exemplars on
every service (O4); **one shared telemetry setup, `Rpg.Hosting.Telemetry.RpgTelemetry.AddRpgTelemetry`**, that all six services
call with their own meters and sources (added in the review, user 2026-12-12); the tests of 6.1 to 6.3 below.

Departures from sections 0 to 6, for the user's review:

| # | Spec said | Built | Why |
|---|---|---|---|
| D1 | O5a: retry and dead-letter messages have no `traceparent` | The gap was narrower: `VerifyKafka.Headers` already took `Activity.Current`, so the trace broke only when the worker records no spans (tracing off, or a test host without a listener). Fixed as a **fallback**: the current span, else the job's own `traceparent` | Found reading `StepConsumer`; the fix covers the case that remained. |
| D2 | (not in the spec) | **A verdict's `traceparent` is the deciding attempt's span** (`ResultHeaders`: current span first, the job's header as fallback; before, the job's header first). `verdict.apply` is now the child of the `verify.step` that decided, not of an earlier, retried one | Seen in the trace golden: after a retry, `verdict.apply` hung off the failed attempt. |
| D3 | O5b: one link per other message | **One link per other trace**: links are de-duplicated and none points at the parent's own trace (`FactSpans.StartBatchSpan`) | The e2e showed batches whose facts all came from one upload, each repeating the same link. |
| D4 | `godot.replay` attributes `rpg.exit_code`, `rpg.timed_out` | **`rpg.replay_status`** (`Completed`, `RunnerError`, `TimedOut`) and an error status when not completed | `StepRun` carries the runner's status, not the exit code; the status says the same. |
| D5 | Trace golden `tests/fixtures/traces/battle_trace.json`, one battle step, `RPG_UPDATE_TRACE_GOLDEN=1` | **`tests/Rpg.VerifierWorker.Tests/golden/step_trace.json`**, the genesis step with one retried attempt, regenerated with the suite's existing **`RPG_UPDATE_GOLDENS=1`** | `tests/fixtures/` is the Godot suite's; the worker suite already keeps its goldens beside it with that variable. A retried genesis covers more of the tree (two attempts, the retry's parent, the deciding attempt) than a plain battle; the tree does not depend on the step kind. |
| D6 | Tests named `Retry_and_dead_letter_keep_the_traceparent`, `Step_span_has_its_attributes_and_a_godot_child`, `Batch_span_links_each_message_trace`, `Outbox_written_in_a_batch_keeps_the_batch_span`, `Services_run_without_a_trace_backend` (one per service) | `TraceTests` (worker, real broker): `Retry_keeps_the_jobs_traceparent`, `Dead_letter_keeps_the_jobs_traceparent`, `Step_trace_matches_golden` (the attributes, the `godot.replay` child and the golden in one); `BatchSpanTests` (hosting, no Docker): `Batch_span_links_each_message_trace`, `A_batch_of_one_has_no_links_and_a_mixed_batch_no_destination`, `Outbox_written_in_a_batch_keeps_the_batch_span` (through `OutboxWriter.TraceParentOf`, extracted for it); `TraceExportTests.Services_run_without_a_trace_backend` **for the API only**, and `TelemetrySetupTests.Every_service_uses_the_shared_telemetry_setup` (hosting: every service's `Program.cs` calls `AddRpgTelemetry` and none builds its own pipeline) | All six run the same `AddRpgTelemetry` (review, user 2026-12-12: the first build only repeated the pattern in each `Program.cs`, so the API's test did not cover the others' code); the API's test proves it, and that the endpoint is read (a broken backend sees connections). `ApiFactory` passes `OTEL_*` settings as host settings, the only ones `Program` sees before `Build()`. |
| D7 | `#! traces` e2e checks spans of the boss battle's one trace | **`.traces` check files** read by `tools/trace_check.py`: TraceQL search by `rpg.run_id`, linked traces followed one hop, lines `<service.name> <span name> [>= <n or steps>[+k]]` (`steps` = the scenario's verified steps). `traces` requires all six services' spans, **`verified-steps >= steps`** (distinct run, epoch and step with a `verify.step` whose `rpg.result` is `verified`; review, user 2026-12-12: a total span count was met by retried and postponed attempts while a step had none) and a `godot.replay` per verified step; `traces_worker_kill` the same for the steps after the kill. `verdict.apply` is required without a count: it is one span per consumed batch | Downstream consumers batch facts of several uploads, so "one trace" is the run's set of traces plus their links. Tempo's search leaves leading zeros out of trace ids; the checker pads them. The Godot suite's e2e lint (`test_e2e_tools`) accepts `#! traces` and wants it beside a `.traces` file. |
| D8 | O4: verify exemplars first | **Verified 2026-12-12** on the pinned `OpenTelemetry.Exporter.Prometheus.AspNetCore` 1.20.0-beta.1 and Prometheus 2.53: the OpenMetrics scrape carries `# {trace_id=…,span_id=…}`, `query_exemplars` returns them, and the trace id opens in Tempo | No fallback needed. |
| D9 | O1: Tempo, version pinned at implement time | **2.10.11**, the latest 2.x, run as root (`user: "0"`: a fresh named volume is root-owned) | 3.x reworked Tempo's ingestion; its single-binary local setup was not tried. **Decided (user, 2026-12-13): stay on 2.10.11**, PR 2 included (its metrics generator, O12, runs on it); evaluate 3.x only if slice 8's load runs need it or 2.x loses support (3.0's monolithic mode needs no Kafka: mostly an image tag and `tempo-cli migrate config`). |

Results: see the PR body (the .NET suite, `BatchSpanTests`, `TraceTests` twice with the golden stable, `TraceExportTests`, the e2e
`traces` and `traces_worker_kill`).

## 10. As built: PR 2, dashboards (`feat/observability-dashboards`, 2026-12-13)

What was built: the worker's label changes and removals (O9, O10, O14); `postgres-exporter` v0.21.1 and `redis_exporter` v1.100.0
under `observability` (not published on the host) and Prometheus scraping them and Redpanda's `redpanda:9644/public_metrics`
(O11; `tools/dev_stack.sh --observability` starts the exporters); Tempo's metrics generator (service graphs and span metrics,
remote write to Prometheus, which runs with `--web.enable-remote-write-receiver`; O12); five new alert rules with promtool tests
(O13); the dashboards (O7, O8): **Overview** (uid `rpg-overview`, Grafana's home through `GF_DASHBOARDS_DEFAULT_HOME_DASHBOARD_PATH`),
**Runs and verification** (`runs_verification.json`, uid `rpg-run-verification` kept), **Economy**, **Inbox**, **Challenges**, and
**Analytics pipeline** and **Identity** kept; "Verification workers and settlement" (`verification.json`) is gone, its panels
moved to the team that owns them; every dashboard has a shared crosshair and a menu of the others; `infra/grafana/not_graphed.md`;
`DashboardTests` (6.1, 6.2).

Departures from sections 0 to 6, for the user's review:

| # | Spec said | Built | Why |
|---|---|---|---|
| D10 | O9: `rpg_step_jobs_total` gains `kind`, "the job already knows it" | The job does not (`VerifyStepJob` has no kind): it comes with Runs' input. A decision made before the input (`not_found`, `duplicate`, `superseded`, `run_gone`, `postponed`, `dead_letter` for an unreadable input, a poison message, an unexpected error, a refused verdict's dead letter) carries **`kind="unknown"`**. The ruleset check now runs after the kind is read (no other change), so a `ruleset` dead letter has its kind | Five values, still bounded. "Battles verified" (`kind="battle",result="verified"`) is exact; only answers without an input are unknown. Runs and verification's "Step jobs by result and kind" groups by both, so a rise in unknown shows beside the result that caused it (user, 2026-12-13). |
| D11 | O13: `VerifierDown`, "critical only while `rpg_steps_pending > 0`"; `TracesNotExported` if the SDK exposes a dropped-span count | **Two rules named `VerifierDown`**: critical with `and on() (max(rpg_steps_pending) > 0)`, warning with `unless` the same; exactly one fires. "Down for 2 minutes" is `max_over_time(up[2m]) == 0` with no `for`, and the target scraped before that window (`present_over_time(up[2m] offset 2m)`, so a fresh Prometheus does not fire at once) (review): with `for`, the hand-over from warning to critical left 2 minutes with neither. **`TracesNotExported` dropped**: OpenTelemetry .NET 1.20 publishes no exporter or dropped-span metric. **Next, in its own PR 3 of this slice (user, 2026-12-13):** a traffic-gated rule from Tempo's side, `info`: a service's request rate (probes left out) above zero while its `traces_spanmetrics_calls_total` stays flat for 10 minutes, only for services that export (a new gauge `rpg_trace_export_enabled` from the shared `AddRpgTelemetry`, since export is opt-in); known false positive: a broken metrics generator. promtool tests (fires, idle, export off) and a live check with Tempo stopped. No Alertmanager inhibit rule for the two `VerifierDown` rules: they cannot fire together, and compose has no Alertmanager | Alertmanager labels are static, so one rule cannot change its severity. Spec O13 already said "else dropped". |
| D12 | 6.1/6.2: `DashboardTests` placement open; fixture `tests/fixtures/metrics/spike.prom`; `Every_query_parses` over an empty TSDB | In **`Rpg.Hosting.Tests`** (beside `AlertRuleTests`; it now references the six services, for their metrics classes only). The spike is **generated in code** (`Observability/SpikeScrape.cs`: a baseline, five times the load from minute 10 to 20, recovery) and backfilled with `promtool tsdb create-blocks-from openmetrics` into the Prometheus container before it starts; both query tests use that container. **Added:** `Every_panel_link_opens_a_provisioned_dashboard` (O7's tile links) | `tests/fixtures/` is the Godot suite's (as D5); a 3 MB generated file says less than the 100 lines that make it, and a new Overview series is one line. Parsing against data is as strict as against an empty TSDB. |
| D13 | O7: Runs and verification file `runs_verification.json` | `run_verification.json` **renamed** to it, uid kept; the dead panel "Godot replay time" removed (O14); the Overview's step queue age shows the oldest pending step with the `verify.steps` lag | Section 3's file name; links and bookmarks use the uid. |
| D14 | O11: "slowest query age" | **The longest open transaction**, `pg_stat_activity_max_tx_duration` (the exporter's default collectors have no per-query age) | Same signal for a stuck or slow transaction, no custom exporter query. |
| D15 | O8: "CPU cores of all verifier workers" | The worker's .NET process **plus its Godot replays** (`rate(rpg_verify_godot_cpu_time_seconds_sum)`, counted when a replay ends) | Godot runs outside the .NET process and is most of a worker's CPU; without it the panel shows an idle worker. |
| D16 | O7: per service rps / 5xx / p95 from `http_server_request_duration_seconds` | The Overview's panels leave the health probes out (`http_route!~"/health.*"`); `ApiErrorRate` counts every request, as written | A probe every few seconds is most of an idle service's traffic and hides real latency; the alert's 5% is of all requests, as decided. The worker's `/health/live` and `/health/ready` now leave the request metrics like every other service's (`DisableHttpMetrics`; review): a worker not ready yet answers its probes 503 and would have fired `ApiErrorRate`. |
| D17 | (not in the spec) | **The Docker CLI no longer exports spans:** `tools/dev_stack.sh` and `tools/e2e.sh` call `docker` through a function that blanks `OTEL_EXPORTER_OTLP_ENDPOINT` | Found in the span metrics: with the variable exported for our services, `docker compose` sent its own spans (service `compose`), their names carrying container ids: unbounded series in `traces_spanmetrics_*`. An empty value turns it off (checked). |
| D18 | O12: span metrics with the default dimensions only | As written. **Known:** in the dev stack the service graph draws every Postgres and Redis edge to one node `127.0.0.1` (Tempo 2.10 names a store by its server address; the services run on the host and reach every store there). In compose each service reaches its own host (`economy-postgres`, …), one node each. Setting `peer_attributes` was tried and changed nothing (reverted). Also known: Npgsql's `CONNECT <database>` span names carry the database, so each `#! traces` e2e run (its own database) adds a few span-metric series; bounded in the dev stack | A dev-stack artifact, not worth a Tempo patch; slice 8's containerized workers will show it. |
| D19 | (not in the spec) | **Analytics pipeline** also graphs its consumer failures and the facts' rows written and skipped; **Identity** unchanged but for the shared crosshair and menu | Instruments the "graphed or listed" test found on no panel; graphing them was cheaper than a reason each. |
| D20 | O13: `ApiErrorRate`, 5xx over 5% of requests for 5m | **And at least 5 server errors in the 5-minute window** (review) | With the probes out of the request metrics, a quiet service's share swings on one or two errors. **Trade-off (user, 2026-12-13):** a service with under 5 requests in 5 minutes never fires, even failing every one; the Down alerts and the Overview's 5xx tile cover it. |

Checked live on the dev stack (2026-12-13): the exporters' and Redpanda's metric names; the `traces` e2e (passed) filled
`traces_service_graph_*` and `traces_spanmetrics_*`; Grafana provisions every dashboard with no new error and its home is the
Overview. **Open (manual, 6.3, for the user):** an exemplar click opens its trace; the node graph shows the services.


## 11. As built: PR 3, the trace export alert (`feat/observability-trace-alert`, 2026-12-13)

What was built (D11's next step): **`rpg_trace_export_enabled`** (`Rpg.Hosting/Telemetry/TraceExportMetrics.cs`, meter
`Rpg.Hosting.Telemetry`), a gauge that is 1 when the service exports spans over OTLP and 0 when it does not, created by the shared
`AddRpgTelemetry` as metrics instrumentation, so all six services publish it with no change of their own; **`TracesNotExported`**
(`info`, group `services` in `alerts.yml`): a job's request rate (probes left out) above zero, unless Tempo's
`traces_spanmetrics_calls_total` for the same service (`label_replace` of `service` into `job`: the scrape jobs and the service
names are the same strings) has a rate above zero, and only where the gauge is 1. A missing span-metric series counts as flat
(`unless`), so it fires for Tempo stopped as well as for a service whose spans stop arriving. Tests: promtool (`alerts.test.yml`:
fires for spans gone flat and for spans never seen, quiet for a healthy service, an idle one, one with export off, and probe-only
traffic), the API's `TraceExportTests` reads the gauge from `/metrics` (1 with an endpoint, 0 with it blank), and `DashboardTests`
lists the new meter (the alert reads the gauge, so it is graphed).

| # | Spec said | Built | Why |
|---|---|---|---|
| D21 | D11: "flat for 10 minutes" | Both rates over `[5m]`, held `for: 5m`: no span for 5 minutes, then 5 more | A `for` covers the start of Prometheus or Tempo, when a fresh series has too few samples for a rate; a single `[10m]` window with no `for` would fire on that gap. **Accepted (user, 2026-12-13).** |
| D22 | D11: "a service's request rate" | As written, so **the verifier worker never fires it**: its work comes from Kafka, and its only HTTP is the probes and the scrape, which leave the request metrics (D16) | Its `verify.step` spans are children of the API's traces, so a Tempo outage still fires for the API first. **Accepted (user, 2026-12-13), with D21.** The Kafka variant (`rate(rpg_step_jobs_total[5m]) > 0` against `rpg-verifier-worker`'s span metrics) is **deferred to slice 8, together with O16**: today one host worker exports with the API, so it adds nothing; slice 8's compose replicas take their endpoint from `RPG_OTLP_ENDPOINT` and can miss it alone, and per-replica scraping and whether span metrics carry the replica (cardinality) are slice 8's choices. |

Checked live on the dev stack (2026-12-13): every service reports `rpg_trace_export_enabled` 1 under `--observability`; with API
traffic and Tempo up the rule stays inactive; with Tempo stopped (`docker stop rpg-tempo-1`) it went pending after 6 minutes and fired after 11,
for `rpg-game-server-api` only (the one service with traffic; the idle five stayed quiet), and resolved 2 minutes after Tempo was
started again.
