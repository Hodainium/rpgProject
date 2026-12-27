# Spec: game-analytics: Analytics as its own service, fed by the first Kafka fact topics

> **Changed 2026-12-26 by `read-optimization` RS15:** the leaderboards are no longer in Redis but the materialized view `agg_leaderboards`,
> current at each refresh. That replaces G9, G17's writes, 2.x's board steps, 3.7, F4 and `rpg_analytics_redis_errors_total` below; the boards, their ranking and the endpoint are unchanged.

Status: **draft 2026-12-05, revised the same day after a review** (RunEnded ids per status, G19; live tiles as a view,
G9; leaderboard entries on any verifying fact, G17; best-effort order stated, G6 and 3.1; a throttled backfill with
derived epochs, G12 and 3.2a; the poison rule, G8; the verified-prefix invariants, G14; the refresher's lock, G20); then one Kafka message per action
from one outbox row per upload (G4, user's choice) with batched consumer transactions (G8); then a second review (the
backfill's cutover, G12 and 3.2a; RunEnded column precedence and no Verifying, G19; rebalance and down rules, G8; the
end action reported, G10; the leaderboard race, G17); G12 decided (user): the backfill with the cutover; G16 decided (user): the review flags are built now; G17 (user): no wall-clock board, boards from verified data, win streaks in this slice; G2 (user): a separate Postgres container; G21 (user): Redpanda Console in compose; G22 (user): the verified stream; a third and a fourth review (live battles only in PartyMoves; streaks may go down, the backfill's run and verified-action cutoff, one moves definition, wording),
**awaiting the user's review.** Roadmap slice 4b. Design intent:
`specs/design/target-architecture.md` (sections 4, 5, 9, 10), `specs/design/kafka-decision.md` ("Kafka returns with the
service split"), `specs/design/game-design.md` section 10 (what to measure). Builds on 4i `kafka-jobs` (the broker, the
outbox's Kafka sink, the lag monitor technique) and 4f `player-auth` (realm roles). Changes `specs/settlement-outbox.md`
(the outbox carries facts again, 2.1) and `specs/kafka-jobs.md` (the sink knows more than one topic). No Godot change, no
ruleset change, no wire change for the game.

## 0. Decisions for review

| # | Decision | Recommendation | Why |
|---|---|---|---|
| G1 | Service shape | **A new ASP.NET Core 10 service `src/Rpg.Analytics` on :5200**: the fact consumer, the read API, the view refresher and the lag monitor in one process. Owns nothing in the Runs database and never connects to it | The target architecture's Analytics service: its own deploy, its own store. One process is enough at demo volume; consumer and API can split later without a contract change (they share only the analytics database). |
| G2 | Store | **Decided (user, 2026-12-05): a separate container.** **Its own Postgres 16 container `analytics-postgres`** (as Keycloak has `keycloak-postgres`), database `rpg_analytics`, migrations embedded in `Rpg.Analytics` (same runner as the API) | Closes the roadmap's open question. A separate container makes the isolation claim true: a heavy analytics query never touches the Runs primary, and Analytics down never stops a run (F6, F7). **Considered: a schema in the main Postgres** (cheapest, but the same CPU and disk as gameplay writes, and the target architecture already ruled the main database out). **Considered: ClickHouse** (the right tool for billions of rows and wide scans; here the whole history is a few hundred thousand rows, and it adds a technology, a client and a SQL dialect for no measured need). Revisit when a query is slow on Postgres with the right indexes. |
| G3 | Topics | **`run.actions`** (accepted actions, high volume, read by Analytics), **`run.verified`** (G22) and **`run.facts`** (`RunStarted`, `PrefixAdvanced`, `FloorVerified`, `RunRolledBack`, `RunEnded`; low volume; later read by Economy, Inbox and 4j). All three **keyed by player id, 12 partitions each, fixed up front**, `cleanup.policy=delete` with **`retention.ms=-1`** (kept forever; since spec `tiered-storage`, 30 days on the broker's disk and all of it in S3) | The target architecture's two run topics, plus the verified stream (G22). Separate topics because their readers differ: a future Inbox or Economy consumer should not read every action to find five fact types. Keyed by player for per-player order within a topic (target architecture 5). Unlike `verify.steps` (K2), adding partitions later would reorder a player's facts, so the count is chosen now; 12 is above any consumer count this project will run. Retention forever because "rebuild by replaying from offset 0" (G7) needs the whole log; the volume is small (section 5.3 measures it) and 7b `data-retention` revisits it (tiered storage or a compacted snapshot). |
| G4 | Granularity of `run.actions` | **One outbox row per accepted upload batch, split by the sink into one Kafka message per action** (`RunActionAccepted`, id `action:{run}:{epoch}:{seq}`). The row's payload is the batch's ready-made envelopes, in seq order; the sink produces each one as its own message (same key, so one partition, in order) and marks the row published only when **every** delivery report is in. A relay that crashes or fails partway republishes the whole row; the per-action ids absorb the duplicates (F12) | The outbox cost stays one row per upload, which was the reason to batch: the relay is shared with the step jobs (F11). On Kafka the action is the unit, because it is analytics' unit: every projection row is keyed by `(run, epoch, seq)` and nothing uses the upload batch. So dedupe by id is exact for the live path, the backfill and republishes alike; a poison message parks one action, not up to 50; no message can approach the broker's size limit; and later readers (4j kill counts, Inbox, Economy) read "an action happened" without unpacking a list. The cost is about 50x more Kafka messages (trivial at this volume) and 50x more consumer work per upload, which G8's batched transactions absorb. **Considered: one message per batch** (fewer messages, but dedupe leaned on natural keys, the backfill's chunks never matched the live ones, a poison batch parked 50 actions, and an oversized batch needed splitting). **Considered: one outbox row per action** (simplest sink, 50x the relay's rows: rejected for F11). |
| G5 | Event ids | **Deterministic**: a name-based UUID (version 5, our own namespace) of a natural key per fact (3.2). The outbox insert of a fact is `ON CONFLICT (id) DO NOTHING` | The same fact written twice (a retried upload, the backfill (G12) over a run the live path already reported, an aggregator pass run again) gets the same id, so it is one outbox row and one processed event. Random ids would need a second dedupe key. |
| G6 | Projection semantics | **Order-insensitive within a run:** the consumer stores each fact as it is (idempotent by event id **and** by natural key); whether an action is live (not voided by a rollback) and verified (inside the verified prefix) is derived at read time from the stored rollbacks and the run's verified seq (3.5). **Per-player order on the topics is best effort, and the fact contract says so:** no consumer (Analytics now, Inbox, Economy and 4j later) may rely on strict per-player order | The relay publishes a key's rows in insert order, but the three topics are read independently, a parked outbox row lets later rows of its key go ahead, and the backfill and redrives re-deliver old facts late. So a `RunRolledBack` can be consumed before the actions it voids, or a `PrefixAdvanced` after the `RunEnded` it completes. A projection that does not care about order makes all of these safe without extra rules. The cost: aggregates are views, not counters bumped on consume (G7). |
| G7 | Aggregates | **Materialized views, one per area of game-design 10, bucketed by UTC day and split by `verified`**, refreshed `CONCURRENTLY` every `Analytics:RefreshInterval` (60 s) by a `BackgroundService` holding a Postgres advisory lock (one refresher among replicas). The read API reads only the views | A view over order-insensitive tables is identical however the facts arrived, which is exactly the "wiped and rebuilt by replay gives identical aggregates" test (target architecture 10). A day bucket lets the API sum any window. Fresh to within a minute, which the dashboard (7) needs, the live tiles included (`agg_live_hourly`, G9). |
| G8 | Consumer | **One consumer group `rpg-analytics`** subscribed to all three fact topics, **`AutoOffsetReset = Earliest`** (a new group, or one reset by the rebuild, reads every fact still on the topics; the default, latest, would silently skip everything published between PR 1's deploy and the consumer's first start, section 7) (`ActionVerified` messages are not projected: Analytics' verified split is its own derivation, G22; they are acknowledged and counted `result="unused"`; harmless at this volume, and if it ever shows in lag they move to a separate consumer group, or are skipped by their `fact-type` header before deserializing); **one Postgres transaction per poll batch**: the messages one poll loop gathers (up to `Analytics:MaxBatch`, 500, or what arrived within `Analytics:BatchWait`, 100 ms) are projected together, each with its own `processed_events` row, and **the offsets of every partition in the batch are committed after that commit** (manual commit, as K6). A batch that fails for a **down** reason is retried whole once its dependency is back; a batch that fails for **any other** reason is retried **message by message**, each in its own transaction, so only the poison one is parked and the rest commit; cooperative-sticky, dynamic membership. A message that fails **for its content** is **parked**: a row in `parked_events` plus a copy on **`analytics.dlq`**, its offset committed, the partition moves on. A message that fails **because a dependency is down** is never parked: the consumer pauses the partition and retries with backoff (1 s doubling to 30 s). **The rule, by exception (`FactFailure.Classify`):** <br>• **Poison at once** (deterministic, retrying cannot help): `JsonException` / `NotSupportedException` while reading the envelope or payload, a missing `message-id` / `fact-type` header, a known type with an unknown `schemaVersion`. <br>• **Poison after `Analytics:MaxAttempts` (3)**: `PostgresException` with SQLSTATE class `22` (data exception) or `23` (integrity constraint), and any exception not listed here. <br>• **Down, never parked, attempts not counted**: `NpgsqlException` with `IsTransient`, `PostgresException` of class `08` (connection), `40` (serialization failure, deadlock), `53` (insufficient resources), `57P` (shutdown, cancel), `TimeoutException`, `SocketException`, `OperationCanceledException` not from the service's own stop. <br>**Backstop:** parking itself writes `parked_events` to Postgres, so during a real outage parking fails, and the message is treated as down. <br>**Down: hold, pause all, retry.** A down failure **pauses every partition the consumer holds** (they all write to the same database), and the batch is **kept in memory** and retried whole after the backoff; pausing alone would not re-deliver what was already fetched. The loop keeps polling while paused (heartbeats, rebalances; paused partitions return nothing) and resumes all partitions once the retry commits. <br>**Rebalance.** One thread owns the consumer and processes a batch between polls, so a revoke (delivered inside a poll) never interrupts a projection transaction. On **revoke** (cooperative: only the moved partitions), the loop drops from the batch it is gathering or holding every message of a revoked partition; nothing of theirs was committed, and the next owner reads them from the last committed offset. Offsets are committed only for partitions still assigned. On **lost** partitions (session timeout), the projection may already have committed while the offset commit fails: the next owner projects those messages again and `processed_events` drops them; `rpg_kafka_commit_failures_total` counts it. | Target architecture 5's rules. Postgres is the record of parked events, so the redrive (`POST /api/v1/analytics/admin/redrive`) reads Postgres, as K5 does for steps; the topic is for inspection and the alert. Telling "poison" from "down" apart is what keeps a database outage from parking a whole backlog (F7). Each class gets a test (6.3). Batching is what keeps G4's per-action messages from becoming 50x the commits; the one-by-one fallback keeps its blast radius at one message. |
| G9 | Redis | **Leaderboards only** (sorted sets, verified runs only; `ZADD LT` / `GT` for the per-run boards and clears, a plain `ZADD` of a recomputed value for streak, so a repeated write is harmless, G17). Same Redis as the API, keys prefixed `analytics:`; any key can be lost (F4). **The live tiles are not Redis counters:** they are an hourly materialized view (`agg_live_hourly`), refreshed with the others (G7) | The roadmap's Redis plan placed live counters here, but `HINCRBY` on consume double-counts on every path that re-delivers a fact under a new id (backfill) or replays it (rebuild), and needs a healing job. With views fresh to a minute, an hourly view gives the same tiles with nothing to heal. The roadmap's Redis plan row is updated by this slice. |
| G10 | Who writes facts | **Every change that a fact reports writes it through the outbox in its own transaction**: the upload (`RunActionAccepted`, one outbox row per batch, G4), run start and abandon (`RunStarted`, `RunEnded`), the end endpoint (`RunActionAccepted` for the `end` action it stores, Won or Lost; `RunEnded` for a Lost run), the verified stream (`ActionVerified`, `RunVerified`, G22), and `RunAggregator` wherever it runs (upload path and worker: `PrefixAdvanced`, `FloorVerified`, `RunRolledBack`, `RunEnded` for Won and Rejected). One writer, `RunFacts` in `Rpg.Verification` (referenced by the API, the worker and `Rpg.Economy`) | Target architecture 2: each service publishes only through its own outbox, in the transaction of the change. The worker writes into the Runs outbox as it writes the rest of the step today (until 4h makes it stateless). |
| G11 | Schemas | **Versioned envelopes** (`type`, `schemaVersion`) in `src/Rpg.Contracts/Facts/`, plain JSON with `RpgJson`; **JSON Schemas generated from the records** (`JsonSchemaExporter`) and committed under `src/Rpg.Contracts/Facts/schemas/<type>.v<n>.json`; a **CI compatibility check** in two parts: a pure test (the generated schema equals the committed one, and every committed golden of every version still deserializes) and a Docker test that registers each committed version and then the current one in **Redpanda's built-in schema registry** with `BACKWARD` compatibility. Producers and consumers do not call the registry at runtime | The roadmap's "schema registry with a compatibility check in CI". Redpanda ships the registry, so it costs no container. Keeping it out of the runtime path keeps messages plain JSON (no Confluent wire header) and the registry off the availability path; the CI check is what stops a breaking change. Additive optional fields only within a version; anything else is a new version, and consumers read every version still on the topic (forever, under G3). **Two limits, stated:** (1) `RunActionAccepted` embeds the game's wire record `RunAction` (and `BattleSubmission`), so **a change to the client's wire that is not purely additive is now also a breaking fact change** and needs a `RunActionAccepted` version bump; the CI check fails until it gets one. (2) `FloorVerified.Digest` is a `JsonElement`, which exports as "any value", so the registry check protects nothing inside it; the guard there is G15's golden-digest test. |
| G12 | History before this slice | **Removed (user, 2026-12-15; spec `data-retention` section 10, deviation 12): runs from before the fact writers are not sent to Analytics; the job, its endpoint, `BackfillStatus` and the tables `fact_backfill` and `fact_cutover` are gone (migration 0027). What follows is the original decision.** **Decided (user, 2026-12-05): the backfill, with the cutover.** **A one-time, throttled backfill**: `POST /api/v1/admin/analytics/backfill` (`ops-admin`) on the API starts (or resumes) a background job that writes the facts of every run started before the cutover (plus its margin; later runs are told whole by the live path), from its tables, through the same writer and the same deterministic ids (G5), so it can be re-run and can overlap the live path. **Throttled, because it goes through the relay verification shares (F11):** one batch of `Backfill:BatchRuns` (20) runs, then a pause of `Backfill:Interval` (2 s); before each batch it waits while the oldest unpublished outbox row is older than `Backfill:MaxOutboxAge` (5 s) or more than `Backfill:MaxUnpublished` (2,000) rows wait. `GET` on the same path reports progress (runs done, rows written, last run id, paused or not). Actions' epochs and receipt times come from the tables (3.2a). **Only actions from before the cutover:** the migration that turns facts on records the moment (`fact_cutover.enabled_at`); the backfill sends an action only if its `received_at` is before `enabled_at` + `Backfill:CutoverMargin` (10 min). Later actions came through the live path already. The margin is **added**, not subtracted, because during a rolling deploy an instance still on the old build accepts uploads after the migration without writing facts; the actions inside the margin that the live path did report are sent twice and dropped by their ids. A run that spans the cutover gets its older actions from the backfill and its newer ones from the live path. Run-level facts (a handful per run) are sent for every run started before the cutover; their ids match the live ones, so the outbox skips those already written | 7b's rule (no history is purged before analytics has read it) needs analytics to cover the history. Deterministic ids make the backfill and the live path converge. The throttle keeps the history from becoming the load F11 worries about: verification always goes first. **Considered: count from the slice on** (as 4j decided for challenges, with a `runs.facts` flag so no run appears half-told); simpler, but then analytics never covers the old runs and 7b would have to archive them before purging (its rule accepts aggregates or an archive). Rejected by the user. |
| G13 | Read API access | **New realm role `analytics-reader`** for the aggregates and the live tiles (also granted by `ops-admin`); **leaderboards for any signed-in player**; admin calls (`redrive`) for `ops-admin` | The dashboard (7) needs a reader that cannot change economy rules or redrive jobs. Leaderboards are player-facing (shown in 7, maybe in the game later). **Known gap:** entries carry raw player ids to every signed-in player; display names need a lookup (Keycloak's `preferred_username`, which Analytics does not hold) when a screen shows them, decided with that screen (7). |
| G14 | What "verified" means here | An **action** is verified when it is live (G6) and its seq is at or below the run's verified seq. A **run** is verified when it is `Won`, or `Lost` / `Abandoned` with its verified seq at its last seq. A **battle's outcome** is its log's claimed outcome, which a verified action proves (the replay matched it). **Invariants this rests on** (from `RunAggregator`, each with a test in 6.2): **(I1)** a run's `verified_seq` never decreases, in any epoch (`UPDATE … WHERE verified_seq < $2`; a rollback does not touch it); **(I2)** every rollback goes back exactly to the run's `verified_seq` at that moment (`rollback_to_seq` = the prefix; 0 for a rejected start); **(I3)** a run that is verified (every action inside the prefix) has no pending step left, so it can never be rejected afterwards. I1 and I2 make `verified_seq = GREATEST(old, new)` correct without the epoch: no rollback can cut below a prefix already reported, so an old-epoch action at or below `verified_seq` is never one a rollback voided. I3 makes a leaderboard entry permanent. **A verified Lost run proves the death (user, 2026-12-05):** its `end` closes a final step (spec `run-verify` 2.6), which covers the end only when the verifier's replay ended the run Lost, so battle, event and field deaths are verified alike | Every aggregate has a `verified` split (game-design 10: "filterable to verified runs"). No verdict fact is needed: the prefix already says which battles the replay accepted. Note the prefix advances over contiguous verified steps; steps themselves are verified in parallel and out of order. |
| G15 | Event decisions | **From the verified floor digest**: `FloorVerified` carries the floor's digest (the read model the verifier already writes to `run_floors.digest`), whose rooms name their event and encounter; a `choose` action's cell is looked up there. A `choose` on a floor not yet verified counts under event `unknown` in the unverified split. **A choice at the rest stop** between floors (the one event the game opens outside a room: its `choose` has cell `-1`, so no digest names it) counts under event **`rest-stop`**, in both splits (migration `0006_rest_stop.sql`, 2026-12-14; it was `unknown` before) | The `choose` action carries cell, page and choice, not the event id, and changing the client's wire is a ruleset change. The digest is opaque to Runs but its shape is GDScript-owned data the verifier produces; Analytics depends on three of its keys (`rooms[].cell`, `.event`, `.encounter`), pinned by a golden digest from the Godot tests (6.1). |
| G16 | Anomaly flags | **Decided (user, 2026-12-05): built in this slice.** **One view `review_flags`** (per player, last 7 days): abandon rate, rollbacks per run, and actions whose `playedAt` gaps are below a human floor (configurable, 150 ms). Read-only at `GET /api/v1/analytics/flags` (`ops-admin`); no action is taken | The roadmap's "anomaly flags feed a delayed review queue, not instant bans". `playedAt` is the client's clock, so the timing flag is a hint for a person, never evidence (`kafka-decision.md`: client-reported signals). A review queue with states is out of scope. |
| G17 | Leaderboards | **Decided (user, 2026-12-05): no wall-clock board; every board is built from what the replay verified.** Four boards, each with scope `all` or a character id (a character in the run's party): <br>• **`fewest-moves`**: a verified Won run's `RunVerified.PartyMoves`: party decisions only, One More actions and ult interrupts included, over the battles of the run's live actions (voided battles excluded, so a rolled-back and replayed stretch counts once). These are the entries of those battles' action logs; the log records only party decisions, because enemy turns are re-simulated and never logged. **lower is better**; ties go to the earlier verified win. <br>• **`deepest-floor`**: the floor reached by a verified ended run (Won, Lost or Abandoned), higher is better. <br>• **`clears`**: per player, the number of verified Won runs (in scope: with that character in the party), higher is better; one entry per player. <br>• **`streak`**: per player, the **best** run of consecutive verified wins ever (one entry per player), from the view `player_streaks` (3.5). A player's runs are ordered by `started_at`. A verified **Won** extends a streak; **Lost** (verified or not: the player declared it), **Rejected** and **Abandoned** (including a run abandoned by starting a new one) break it, so abandoning a losing run never protects a streak. A run **not yet ended** (Active, or a claimed win still verifying, which analytics shows as Active) neither extends nor breaks: it splits the sequence until it resolves, and when it resolves to Won the segments join. **A streak can go down:** Analytics only knows the runs it has received, and a run's facts can arrive late (a parked outbox row, a parked analytics event, a redrive, the backfill); a Lost run that turns up between two joined stretches correctly splits them again (4 becomes 2, because there really was a loss in between). The guarantee is only this: **once every fact has arrived, the streak equals what in-order delivery gives.** In a character's scope, only the player's runs with that character in the party are in the sequence; runs without the character are skipped, not breaks. <br>**Entries are written on `RunVerified` (G22):** the consumer stores it in `verified_runs` and, after the commit, writes the run's fewest-moves and deepest-floor entries from the fact's own fields and the player's clears count from `verified_runs`. Streaks still read `run_facts` (an unverified Lost or Abandoned run breaks a streak, and the verified stream never carries those), recomputed on every `RunStarted`, `RunEnded` and `RunVerified` | **Why not fastest clear:** in a turn-based run, wall-clock time measures thinking time and how long the game was left open, not play; patching it (server receipt times) still rewards staying online. Moves are what the verifier replayed, so they cannot be faked and do not depend on breaks or offline play; they are the turn-based form of speed. **Considered: fewest actions to clear** (the run's last seq): simpler, but it counts shop and event clicks, so it rewards skipping content. **Streak rules, why:** abandoning must break (or it becomes the way to dodge a loss); a pending run must not break (a win waiting for its replay is not a loss), so it only splits the sequence until it resolves; that keeps a pending win from counting as a loss. Runs decides when a run is verified (G22), so the board never has to infer it from facts that can arrive out of order. Every write is idempotent: `ZADD LT` (fewest-moves), `ZADD GT` (deepest-floor, and clears with the count recomputed from Postgres in the transaction, never `ZINCRBY`); **streak is written with a plain `ZADD`** of the value recomputed from `player_streaks` (it may go down, see above), whenever any run fact of the player is projected (`RunStarted`, `RunEnded`, `RunVerified`). **Accepted race:** a player's `run.facts` and `run.verified` partitions can be held by different Analytics replicas, each computing the streak in its own transaction, so the later Redis write can carry the older value; the next refresh corrects it within 60 s, as for the rebuild race below. A lost Redis write (a crash after the commit, Redis briefly down) is healed by the refresher, which rebuilds every board from Postgres on each refresh (the boards are small: top `Analytics:LeaderboardSize`, 100, per scope); the write on verify only makes a board current between refreshes. **Accepted race:** a `ZADD` landing between a rebuild's Postgres read and its `RENAME` is overwritten, so a new entry can be missing for up to one refresh interval (60 s), never longer. |
| G18 | Economy facts | **Out of this slice.** Packs, dust and crafts join when Economy publishes its facts (4h `economy-split`; the Inbox, 4e, needs them first) | The roadmap scopes 4b to `run.actions` and run facts. Publishing economy facts from the monolith now would be redone when Economy gets its own database and outbox. |
| G19 | Run end statuses | **A run can end twice:** `Lost` or `Abandoned` first (the player's end), then `Rejected` when a step of its still-verifying tail is rejected (`RunAggregator` verifies an ended run's remaining steps and, for a run no longer Active or Verifying, rolls back terminally). Hence the `RunEnded` id includes the status (`ended:{runId}:{status}`), and the projection's rule is a precedence, not "first wins": `Active` < `Lost` = `Abandoned` = `Won` < `Rejected`, and it covers **the end columns too**: a `RunEnded` writes `status`, `last_seq`, `floor_reached` and `ended_at` only when its status ranks at or above the stored one (equal rank is the same fact again, or Lost and Abandoned, which never both happen); a fact never lowers a status. So a Rejected run keeps the Rejected fact's `LastSeq` (cut back to its prefix) whichever arrived first. `Won` → `Rejected` cannot happen (I3). **No fact reports `Verifying`:** a run whose win is claimed but not yet verified shows as Active in analytics until its `RunEnded` Won arrives (the claimed end is visible as its `end` action) | Found in review: with `ended:{runId}` the later `Rejected` fact would get the earlier fact's id and be dropped by the outbox's conflict skip. |
| G20 | The refresher's lock | **A session-level advisory lock held on a dedicated connection** (opened outside the pool, `Pooling=false`, kept for the service's life), never on a pooled connection. If that connection drops, the refresher stops refreshing and tries to take the lock again | A session lock on a pooled connection is released or leaked unpredictably when the connection returns to the pool. |
| G21 | Inspecting topics | **Decided (user, 2026-12-05): Redpanda Console joins the compose file**, service `redpanda-console` (image `docker.redpanda.com/redpandadata/console`, version pinned at implement time) under the **`observability`** profile, on **127.0.0.1:8088** (Keycloak holds 8080), pointed at `redpanda:9092` and at Redpanda's built-in schema registry (`http://redpanda:8081`, the one G11's CI check uses). Read-only use by convention: topics, messages with their headers, consumer groups and their lag, the registered schemas. No auth (bound to localhost, like Grafana and Prometheus) | The fact topics, `analytics.dlq` and the `rpg-analytics` group's lag are what an operator looks at when F5, F7 or F14 fire; `rpk` alone makes that slow. Closes the open question carried since `kafka-jobs` (its section 7). The observability profile keeps it out of the default stack and of the tests. |
| G22 | The verified stream | **Decided (user, 2026-12-05): a third topic `run.verified`**, carrying **`ActionVerified`** (one message per action that entered the verified prefix) and **`RunVerified`** (once, when a run becomes verified, G14). **Since spec `economy-split` PR 3 (E19), also `RunRejected`** (reason `Replay` or `Operator`): every run that ends gets exactly one final fact here, `RunVerified` or `RunRejected`, written once through the guarded column `runs.final_fact`; Economy pays from this stream (its `ActionVerified`), and Challenges (4j) will count it. Keyed by player, 12 partitions, kept forever, like G3. **Written by Runs in the transaction that decides it:** when the aggregator moves the prefix from 40 to 60 it reads actions 41-60 (and their battles) and writes **one outbox row**, which the sink splits into one message per action (as G4), ids `verified:{run}:{seq}`. `RunVerified` (id `run-verified:{run}`) comes from **one shared check**, `RunFacts.RunVerifiedIfComplete` (the run is Won, or Lost / Abandoned with its verified seq at its last seq), called wherever a run's status or prefix changes: the aggregator, the abandon endpoint, the abandon done by starting a new run, and the Lost end (there the end action always adds a step, so the aggregator is what fires; the call costs nothing and the id makes it idempotent). **`RunVerified` carries what the boards need**: status, floor reached, party, party moves and verified time, so a consumer never joins it with the accepted stream. Party moves are party decisions only, One More actions and ult interrupts included, over the battles of the run's live actions; voided battles are excluded. Runs reads them from `battle_sessions`, which holds live battles only: a rollback moves the voided tail's battles to `battle_sessions_voided`. **Consumers:** 4j challenges and later Economy count `ActionVerified` / `RunVerified` with dedupe by id and **no rollback logic**. Analytics uses `RunVerified` for the leaderboards (G17) and keeps its own derivation (G6, G14) for the verified split of the aggregates; a test checks the two agree exactly (F21) | Verified data is final: rollbacks only cut above the prefix (I1, I2) and a verified run is never rejected (I3), so a verified fact never has to be taken back and a consumer can count it. Runs already knows the answer in the aggregator's transaction; publishing it there moves the trickiest logic of this spec into the one place that owns it, instead of every consumer rebuilding it from accepted actions and rollbacks. Payload fields instead of joins, because `RunVerified` and the accepted actions travel on different topics: a board built from Analytics' own tables at that moment could be missing moves not yet consumed. Counting log entries is reading data, not a game rule. Analytics keeps its derivation for the split so the verified and unverified numbers come from the same tables and always reconcile. **Cost:** every action is published twice (accepted, then verified), and the forever retention roughly doubles; trivial at this volume (5.3 measures it). The worker's verdict transaction also reads the newly verified actions (about 20 rows per advance; 5.3 measures the added time). Covers the `BattleVerified` idea for 4j: a battle is an `ActionVerified` of type `battle`. |

**Not in this slice:** economy facts (G18), the web dashboard (7), Locust profiles (8), CDC with Debezium (an optional
comparison in the roadmap; the polling outbox stays), a review queue with states (G16), retention of the fact topics and
of the Runs tables (7b), Inbox and Economy consumers (4e, 4h).

## 1. Purpose & enterprise mapping

**What.** Analytics answers how the game is played (game-design 10): most played characters and parties, most used moves,
most picked-up items and who took them, event decisions, how far runs get and where they end, encounter wins and losses,
each with a verified-only filter; plus leaderboards, live tiles and review flags. It becomes **its own service with its
own store**, so it cannot read the Runs tables: Runs publishes what Analytics needs as **facts on Kafka**, through its
outbox, in the transaction of each change. These are the first fact topics, and the first time a fact has independent
readers planned (Analytics now; Inbox, Economy and 4j later), which is the reason Kafka returned (`kafka-decision.md`).

**Components this slice uses** (see `README.md`):

| Component | Role here |
|---|---|
| `src/Rpg.GameServerApi` (Runs) | Writes `RunActionAccepted` (one outbox row per upload, G4), `RunStarted`, `RunEnded` (Lost, Abandoned) and `RunVerified` (via the shared check, G22) in the transactions of upload, start, end and abandon; the relay publishes fact rows on all three topics; the backfill endpoint |
| `src/Rpg.VerifierWorker` | Through `RunAggregator`: `PrefixAdvanced`, `FloorVerified`, `RunRolledBack`, `RunEnded` (Won, Rejected), and on `run.verified` `ActionVerified` (one row per prefix advance) and `RunVerified`, in the step's transaction |
| `src/Rpg.Verification` | `RunFacts` (the one writer), `FactIds`, the outbox insert with conflict skip, the fact topic definitions |
| `src/Rpg.Contracts` | `Facts/`: the envelope, the eight fact records, topic names, committed schemas; `Analytics/`: the read API DTOs |
| **Kafka (Redpanda)** | Three new fact topics, a dead-letter topic, the schema registry used by CI; **Redpanda Console** (G21) to inspect them |
| **`src/Rpg.Analytics`** (new) | Consumer, projections, views, refresher, read API, lag monitor, metrics |
| **`analytics-postgres`** (new container) | The analytics store: projection tables, `processed_events`, `parked_events`, materialized views |
| **Redis** | Leaderboards (`analytics:` prefix) |
| **Keycloak** | Realm role `analytics-reader`; tokens checked against the JWKS as in every service |
| **Prometheus / Grafana** | Consumer lag, processed and parked counts, end-to-end delay, view freshness; a new dashboard and alerts |
| Godot client | **Unchanged** |

## 2. Sequence flow

### 2.1 An upload becomes analytics

```
Godot ──POST /runs/{id}/actions (batch seq 41-60)──▶ Rpg.GameServerApi
  BEGIN
    lock the run row; check epoch and seqs (unchanged)
    INSERT run_actions 41-60, battle_sessions; the step and its outbox job (unchanged)
    RunFacts.ActionsAccepted(run, epoch, newly stored 41-60)      ─┐ one outbox row, id = FactIds("actions:{run}:{epoch}:41"),
      → outbox (destination kafka, topic run.actions, key playerId,  │ payload = 20 RunActionAccepted envelopes, ids
        type RunActionAccepted)  ON CONFLICT (id) DO NOTHING        ─┘ action:{run}:{epoch}:41 … :60; no snapshots or hashes
    RunAggregator (when the upload stores seq 1): may add PrefixAdvanced
  COMMIT ──▶ 200 RunActionAck (unchanged)

OutboxRelay (API) ── leases rows in seq order per key ──▶ KafkaOutboxSink
  run.facts and RunVerified rows: one message per row. run.actions and run.verified's ActionVerified rows: one message
  per envelope in the row (G4, G22), produced in order, the row marked published after every delivery report. Key = row.Key (player id); headers message-id (the envelope's id),
  fact-type, schema-version, occurred-at, traceparent; acks=all, idempotent producer (unchanged settings)

Rpg.Analytics consumer (group rpg-analytics) ── poll loop ──▶ a batch (≤ 500 messages or 100 ms, G8)
  BEGIN (analytics-postgres)
    per message: INSERT processed_events (event_id) ON CONFLICT DO NOTHING → 0 rows: duplicate, skip it
                 project: actions / offers / battles / moves rows (ON CONFLICT (run_id, epoch, seq …) DO NOTHING)
    RunVerified: a verified_runs row (G17)
  COMMIT   (a non-down failure: retry the batch one message per transaction, park the poison one)
  RunVerified newly processed: ZADD its leaderboard entries (best effort)
  commit the offsets of every partition in the batch
```

### 2.2 Verification moves the prefix

```
Verifier worker: step verdict transaction (unchanged) ─▶ RunAggregator.RunAsync
  verified seq 40 → 60: RunFacts.PrefixAdvanced(run, epoch, 60)       id "prefix:{run}:{epoch}:60"
                        RunFacts.ActionsVerified(run, 41-60): one outbox row on run.verified, messages
                        "verified:{run}:41" … ":60" (G22)
  floor 2 verified:     RunFacts.FloorVerified(run, epoch, 2, digest)  id "floor:{run}:2"
  win verified:         RunFacts.RunEnded(run, Won, …)                id "ended:{run}:Won"
  any change:           RunFacts.RunVerifiedIfComplete(run)          id "run-verified:{run}" (once)
  rejected step:        RunFacts.RunRolledBack(run, newEpoch, toSeq…)  id "rollback:{run}:{newEpoch}"
                        (+ RunEnded Rejected when terminal, id "ended:{run}:Rejected";
                         also for a run already Lost or Abandoned, G19)
  COMMIT, then the Kafka offset of the step job (unchanged)
Analytics: runs.verified_seq = GREATEST(old, 60) (I1, I2); floors / floor_rooms rows; rollbacks row; runs.status by
precedence (G19); on RunVerified, the run's leaderboard entries (G17)
```

### 2.3 Start, end, abandon (API)

- `POST /runs`: `RunStarted` (id `started:{run}`); when it abandons the player's previous Active run, also `RunEnded`
  (Abandoned) for that run and `RunVerifiedIfComplete` for it, in the same transaction.
- `POST /runs/{id}/end`: the `end` action it stores is reported as a `RunActionAccepted` (one row, one message), Won or
  Lost. With Lost also `RunEnded` (Lost). With Won the run becomes `Verifying` in Runs and its `RunEnded` comes from the
  aggregator once the end step is verified (2.2); analytics shows it as Active until then (G19). Lost also calls
  `RunVerifiedIfComplete` (G22).
- `POST /runs/{id}/abandon`: `RunEnded` (Abandoned) and `RunVerifiedIfComplete` (G22).

### 2.4 Reads

```
Dashboard / tools ──GET /api/v1/analytics/characters?verified=true&from=…&to=… (Bearer, analytics-reader)──▶ Rpg.Analytics
  SELECT … FROM agg_characters WHERE day BETWEEN … AND verified = … GROUP BY character_id
  ◀── AnalyticsPage<CharacterStat> { asOf = last refresh, … }
Leaderboards: ZRANGE analytics:lb:{board}:{scope} (miss → rebuild from Postgres, then serve)
Live tiles:   SELECT … FROM agg_live_hourly WHERE hour >= now() - 24 h
```

### 2.5 Rebuild and redrive (operations)

- **Rebuild** (`tools/analytics_rebuild.sh`; since spec `tiered-storage` section 10 the old database is kept until the new one has all of it, and put back otherwise): stop `Rpg.Analytics`, drop and recreate `rpg_analytics`, reset the group's
  offsets to the earliest (`rpk group seek rpg-analytics --to start`), start it. The consumer replays all three topics from
  offset 0; the views come out identical (6.3). The script also deletes `analytics:lb:*`, so no board outlives the data it
  came from; the first refresh rebuilds them.
- **Redrive**: `POST /api/v1/analytics/admin/redrive` (`ops-admin`, optional `eventId`) re-processes parked events from
  `parked_events` in their original order; a success deletes the row (G8).
- **Backfill** (once, G12): `POST /api/v1/admin/analytics/backfill` on the API starts or resumes the throttled background
  job (it records the last run id it finished, so a restart resumes); `GET` on the same path reports its progress.

## 3. Data contracts

### 3.1 Facts (`src/Rpg.Contracts/Facts/`)

```csharp
namespace Rpg.Contracts.Facts;

/// <summary>Fact topics and headers (spec game-analytics G3). Unprefixed: Kafka:TopicPrefix is added by the sink.</summary>
public static class FactTopics
{
    public const string RunActions = "run.actions";
    public const string RunFacts = "run.facts";
    public const string RunVerified = "run.verified";       // G22
    public const string AnalyticsDeadLetter = "analytics.dlq";
    public const string MessageIdHeader = "message-id";      // = EventId
    public const string TypeHeader = "fact-type";
    public const string SchemaVersionHeader = "schema-version";
    public const string OccurredAtHeader = "occurred-at";    // unix ms, for the end-to-end delay metric
    public const string ReasonHeader = "x-reason";           // dead letters only
}

/// <summary>Every fact type, by name: a small fixed set, so it is also a metric label.</summary>
public static class FactTypes
{
    public const string RunActionAccepted = "RunActionAccepted";     // run.actions
    public const string RunStarted = "RunStarted";                   // run.facts from here on
    public const string PrefixAdvanced = "PrefixAdvanced";
    public const string FloorVerified = "FloorVerified";
    public const string RunRolledBack = "RunRolledBack";
    public const string RunEnded = "RunEnded";
    public const string ActionVerified = "ActionVerified";         // run.verified
    public const string RunVerified = "RunVerified";               // run.verified
}

/// <summary>The message value on every fact topic. Payload is the record named by Type at SchemaVersion.</summary>
public sealed record FactEnvelope<T>(Guid EventId, string Type, int SchemaVersion, DateTimeOffset OccurredAt,
    Guid PlayerId, Guid RunId, T Payload);

/// <summary>v1. One action the server stored (G4: one message per action; one outbox row carries an upload's actions).
/// Snapshots and state hashes are not carried.</summary>
/// <param name="Epoch">The run's epoch when the action was accepted.</param>
/// <param name="Action">As uploaded, battle included (conditions and action log); <c>RunAction</c> from Contracts.Runs.</param>
/// <param name="PlayedAt">The client's clock (hints only, G16).</param>
/// <param name="ReceivedAt">The server's receipt time (the live tiles and the day buckets use it).</param>
public sealed record RunActionAccepted(int Epoch, int Seq, int Floor, RunAction Action, DateTimeOffset PlayedAt,
    DateTimeOffset ReceivedAt);

/// <summary>v1.</summary>
public sealed record RunStarted(string RulesetVersion, string RunStructureId, IReadOnlyList<string> CharacterIds,
    DateTimeOffset StartedAt);

/// <summary>v1. The run's verified prefix reached VerifiedSeq (never lower than an earlier one).</summary>
public sealed record PrefixAdvanced(int Epoch, int VerifiedSeq);

/// <param name="Digest">The verified floor read model, opaque to Runs (G15).</param>
public sealed record FloorVerified(int Epoch, int Floor, int EndSeq, DateTimeOffset VerifiedAt, JsonElement Digest);

/// <summary>v1. What run_rollbacks records. Epoch is the run's epoch after the rollback.</summary>
public sealed record RunRolledBack(int Epoch, int RollbackToSeq, int RejectedStepNo, string Reason, int VoidedActions,
    int VoidedBattles, bool Terminal, DateTimeOffset RolledBackAt);

/// <summary>v1. Status is Won, Lost, Abandoned or Rejected. A run can have two: Lost or Abandoned, then Rejected (G19).</summary>
public sealed record RunEnded(RunStatus Status, int Epoch, int LastSeq, int VerifiedSeq, int FloorReached,
    DateTimeOffset EndedAt);

/// <summary>v1 (G22). An action inside the verified prefix: final, never taken back. The same action fields as
/// RunActionAccepted, plus when the prefix reached it.</summary>
public sealed record ActionVerified(int Epoch, int Seq, int Floor, RunAction Action, DateTimeOffset PlayedAt,
    DateTimeOffset ReceivedAt, DateTimeOffset VerifiedAt);

/// <summary>v1 (G22). The run is verified (G14): Won, or Lost / Abandoned with every action verified. Final.</summary>
/// <param name="PartyMoves">Party decisions only, One More actions and ult interrupts included, over the battles of the
/// run's live actions (voided battles excluded; read from battle_sessions, which holds live battles only). They are the
/// action-log entries: the log records only party decisions (fewest-moves, G17).</param>
public sealed record RunVerified(RunStatus Status, string RulesetVersion, IReadOnlyList<string> CharacterIds,
    int LastSeq, int FloorReached, long PartyMoves, DateTimeOffset StartedAt, DateTimeOffset VerifiedAt);
```

All with `RpgJson`; nulls omitted as in the run contracts. Golden JSON per type in `tests/Rpg.Contracts.Tests`.

**Ordering contract** (in the XML docs of `FactTopics`, for every future consumer): facts of one player are published in
the order their outbox rows were inserted, **best effort**. Across the three topics there is no order at all, a parked
outbox row lets later facts of its player go ahead, and the backfill and redrives deliver old facts late. **A consumer
must not rely on strict per-player order**; it must be idempotent by `EventId` and correct in any order (as G6).

### 3.2 Event ids and keys (`Rpg.Verification.FactIds`)

`FactIds.Of(name)` = UUID version 5 (SHA-1, RFC 9562) of the UTF-8 `name` in the namespace
`3b0f6c3e-4b1d-4a63-9e1c-6a2f0c4b8d10` (fixed in code, a golden vector in the tests). Names:

| Fact | Name | Kafka key |
|---|---|---|
| `RunActionAccepted` | `action:{runId}:{epoch}:{seq}` (the Kafka message); its outbox row's id is `actions:{runId}:{epoch}:{firstSeq}`, which never reaches Kafka | player id |
| `RunStarted` | `started:{runId}` | player id |
| `PrefixAdvanced` | `prefix:{runId}:{epoch}:{verifiedSeq}` | player id |
| `FloorVerified` | `floor:{runId}:{floor}` | player id |
| `RunRolledBack` | `rollback:{runId}:{epoch}` | player id |
| `RunEnded` | `ended:{runId}:{status}` (G19) | player id |
| `ActionVerified` | `verified:{runId}:{seq}` (the message); its outbox row's id is `verified-actions:{runId}:{fromSeq}:{toSeq}` | player id |
| `RunVerified` | `run-verified:{runId}` | player id |

Run and player ids lowercase `D` format. The outbox row's `key` is the player id, so the relay publishes a player's facts
in insert order on each topic (its advisory lock, `OutboxWriter`); 3.1 says why that is only best effort.

### 3.2a What the backfill reads (G12)

**The cutover.** Migration `0016_fact_cutover.sql` (Runs database) creates `fact_cutover (id int PRIMARY KEY CHECK (id = 1),
enabled_at timestamptz NOT NULL DEFAULT now())` and inserts its one row; the API and the worker of this build write facts
from then on. Deploy note (as for 0012 and 0014): restart the API and the worker together, which keeps the margin's
window short. Actions are backfilled only with `received_at < enabled_at + Backfill:CutoverMargin` (G12).

From the Runs tables only, per run: `runs` (start, status, epoch, last and verified seq, `current_floor`),
`run_actions` (seq, floor, the action, `played_at`, **`received_at`**: stored since 0002), `battle_sessions` (the battle
of a `battle` action, put back into its `RunAction` as uploaded), `run_floors` (verified floors and their digests),
`run_rollbacks`. Voided actions (`run_actions_voided`) are not sent: the live rule (3.5) would exclude them anyway.

**The epoch of a stored action is derived**, because `run_actions` has no epoch column: the action at seq `s` was
accepted in the epoch of the latest rollback that cut below it, `max(r.epoch where r.rollback_to_seq < s)` over
`run_rollbacks`, or 0 when none did. This is the epoch the live path stamped on it (an upload carries the run's current
epoch, and every later rollback that did not void it went back to a seq at or above it), so backfilled rows land on
the same `(run_id, epoch, seq)` keys and the same message ids `action:{run}:{epoch}:{seq}` as live ones, and never count
twice (F15). Actions go in outbox rows of up to 50 per (run, epoch), as uploads do; the rows' ids need not match the live
path's, because the messages' ids do. Then `RunStarted`, each `FloorVerified`, each
`RunRolledBack`, one `PrefixAdvanced` (the current prefix), and `RunEnded` for an ended run; on `run.verified`, an
`ActionVerified` for every action up to the run's verified seq and `RunVerified` for a verified run (G22).
**Which runs and actions:** only runs started before `enabled_at` + margin (later runs are told whole by the live path;
their run-level facts would only be skipped in the outbox anyway), and in those, accepted **and** verified actions only
if received before `enabled_at` + margin. What goes out twice is then truly bounded: the actions received inside the
margin that the live path also reported, and the actions received before the cutover but verified after it (the
live path publishes them when the prefix passes them). Their ids absorb both. Legacy runs (before
run-verify, never verified) no longer exist (`run-verify` decision 14).

### 3.3 Outbox and relay (Runs database)

- No new migration column: fact rows use `destination = 'kafka'`, `topic` = a fact topic, `key` = player id, `type` = the
  fact type. `OutboxWriter.InsertAsync` gains `skipIfExists` (`ON CONFLICT (id) DO NOTHING`), used by `RunFacts`.
- `KafkaOutboxSink` routes by topic: `verify.steps` as today; `run.facts` publishes the payload unchanged (one envelope);
  `run.actions` and `run.verified`'s action rows read the payload as a JSON array of envelopes and produces **one message per element, in order** (G4),
  each with its own `message-id`, then awaits every delivery report before the relay marks the row; any failure leaves the
  row unpublished and it is republished whole (F12). Key `row.Key`, the headers of 3.1. An unknown topic or an
  unreadable array stays a permanent failure (parked in the outbox).
- `VerifyKafka.EnsureTopicsAsync` creates the fact topics (12 partitions, `retention.ms=-1`) and `analytics.dlq`
  (4 partitions, 30 days). `Kafka:FactPartitions` (12) configures the count at creation only.

### 3.4 Analytics store (`rpg_analytics`, migrations `src/Rpg.Analytics/Migrations/`)

```sql
-- 0001_projections.sql
CREATE TABLE processed_events (event_id uuid PRIMARY KEY, topic text NOT NULL, type text NOT NULL,
  partition int NOT NULL, "offset" bigint NOT NULL, processed_at timestamptz NOT NULL DEFAULT now());

CREATE TABLE runs (run_id uuid PRIMARY KEY, player_id uuid NOT NULL, ruleset_version text, run_structure_id text,
  character_ids text[], party_key text,          -- the character ids sorted by String, joined with ','
  started_at timestamptz, status text NOT NULL DEFAULT 'Active', ended_at timestamptz, epoch int NOT NULL DEFAULT 0,
  last_seq int, verified_seq int NOT NULL DEFAULT 0, floor_reached int);
-- A RunEnded or PrefixAdvanced may arrive before RunStarted (G6): every write is an upsert that fills only its own columns;
-- verified_seq = GREATEST (I1, I2: correct without the epoch). The end columns (status, last_seq, floor_reached, ended_at)
-- are written together, only by a RunEnded whose status ranks at or above the stored one (G19).

CREATE TABLE actions (run_id uuid, epoch int, seq int, player_id uuid NOT NULL, floor int NOT NULL, type text NOT NULL,
  cell int, page int, choice int, item_id text, kind text, character_id text, price int, chapter text,
  played_at timestamptz NOT NULL, received_at timestamptz NOT NULL, PRIMARY KEY (run_id, epoch, seq));
CREATE TABLE offers (run_id uuid, epoch int, seq int, placement int, item_id text NOT NULL, kind text NOT NULL,
  source text NOT NULL, price int NOT NULL, PRIMARY KEY (run_id, epoch, seq, placement, source));
CREATE TABLE battles (run_id uuid, epoch int, seq int, battle_id text NOT NULL, encounter_id text NOT NULL, floor int,
  depth int, party_unit_ids text[] NOT NULL, claimed_outcome text NOT NULL, PRIMARY KEY (run_id, epoch, seq));
CREATE TABLE moves (run_id uuid, epoch int, seq int, ordinal int, unit_id text NOT NULL, ability text NOT NULL,
  extra boolean NOT NULL, interrupt boolean NOT NULL, PRIMARY KEY (run_id, epoch, seq, ordinal));
  -- unit_id: the actor P{slot} resolved through the battle's conditions (Party[slot].UnitDefId): data, not a rule
CREATE TABLE floors (run_id uuid, floor int, chapter text, end_seq int, verified_at timestamptz, digest jsonb,
  PRIMARY KEY (run_id, floor));
CREATE TABLE floor_rooms (run_id uuid, floor int, cell int, kind text, encounter_id text, event_id text,
  PRIMARY KEY (run_id, floor, cell));
CREATE TABLE verified_runs (run_id uuid PRIMARY KEY, player_id uuid NOT NULL, status text NOT NULL,
  character_ids text[] NOT NULL, floor_reached int NOT NULL, party_moves bigint NOT NULL, started_at timestamptz NOT NULL,
  verified_at timestamptz NOT NULL);   -- G22: RunVerified as received; the leaderboards' source
CREATE TABLE rollbacks (run_id uuid, epoch int, rollback_to_seq int NOT NULL, reason text NOT NULL, terminal boolean NOT NULL,
  rolled_back_at timestamptz NOT NULL, PRIMARY KEY (run_id, epoch));

CREATE TABLE parked_events (event_id uuid PRIMARY KEY, topic text NOT NULL, partition int NOT NULL, "offset" bigint NOT NULL,
  type text, key text, value bytea NOT NULL, headers jsonb NOT NULL, reason text NOT NULL, attempts int NOT NULL,
  parked_at timestamptz NOT NULL DEFAULT now());
  -- event_id: the message-id header, or FactIds.Of("unreadable:{topic}:{partition}:{offset}") when it has none
```

`0002_views.sql`: the derived views (3.5), then the materialized views, each with a unique index for `CONCURRENTLY`.

### 3.5 Derivations and aggregates

```sql
CREATE VIEW live_actions AS            -- G6: not voided by any later rollback of its run
SELECT a.* FROM actions a WHERE NOT EXISTS (
  SELECT 1 FROM rollbacks r WHERE r.run_id = a.run_id AND r.epoch > a.epoch AND a.seq > r.rollback_to_seq);
CREATE VIEW action_facts AS            -- G14: + verified, + the UTC day
SELECT a.*, a.seq <= r.verified_seq AS verified, (a.received_at AT TIME ZONE 'UTC')::date AS day
FROM live_actions a JOIN runs r USING (run_id);
CREATE VIEW run_facts AS               -- G14
SELECT r.*, (r.status = 'Won' OR (r.status IN ('Lost','Abandoned') AND r.verified_seq >= r.last_seq)) AS verified,
       (r.started_at AT TIME ZONE 'UTC')::date AS day FROM runs r;
```

Battles and moves join `live_actions` on `(run_id, epoch, seq)` the same way. Materialized views (dimension, `day`,
`verified`, counts):

| View | Rows | game-design 10 |
|---|---|---|
| `agg_characters` | character id: runs, wins, sum of floors reached, ended runs | Characters |
| `agg_parties` | party key: runs, wins, sum of floors reached | Parties |
| `agg_moves` | unit id, ability: uses, of which extra, of which interrupt | Moves |
| `agg_items` | item id, kind, source, receiving character: offered, taken (take / buy), bought, coins spent | Items |
| `agg_events` | event id (G15), page, choice: times chosen | Events |
| `agg_runs` | run structure, status, floor reached: runs; plus the median run length | Runs |
| `agg_encounters` | encounter id, claimed outcome: battles; elite appearances from `floor_rooms` | Encounters |
| `agg_live_hourly` | UTC hour (last 48 h only): runs started, runs won, battles, items taken; both splits | Live tiles (G9) |
| `player_streaks` (plain view) | player id, scope (`all` or a character id): best streak and its last win; a gaps-and-islands query over `run_facts` ordered by `started_at`, where every run that is not a verified win (pending runs included) ends an island, and a pending run's island boundary disappears once it resolves to Won (G17) | Leaderboards |
| `review_flags` (plain view) | player id, over runs started in the last 7 days: runs, abandoned runs, rollbacks, fast-gap actions (a live action whose `played_at` is less than `Analytics:FastGapMs` after the previous live action of its run). Only players with at least one abandoned run, rollback or fast-gap action; ordered by fast-gap actions, then rollbacks, then abandoned, descending (G16) | Anomalies |

### 3.6 Read API (`src/Rpg.Contracts/Analytics/`, served by `Rpg.Analytics`)

| Endpoint | Role | Answer |
|---|---|---|
| `GET /api/v1/analytics/{area}?verified=&from=&to=&limit=` (`characters`, `parties`, `moves`, `items`, `events`, `runs`, `encounters`) | `analytics-reader` or `ops-admin` | `AnalyticsPage<TRow>` |
| `GET /api/v1/analytics/leaderboards/{board}?scope=&limit=` (`fewest-moves`, `deepest-floor`, `clears`, `streak`; scope `all` or a character id, G17) | any signed-in player | `LeaderboardResponse` |
| `GET /api/v1/analytics/live?hours=24` | `analytics-reader` or `ops-admin` | `LiveTilesResponse` |
| `GET /api/v1/analytics/flags?limit=` | `ops-admin` | `AnalyticsPage<ReviewFlagRow>` |
| `POST /api/v1/analytics/admin/redrive` | `ops-admin` | `RedriveResponse(int Processed, int StillParked)` |
| `GET /health/live`, `/health/ready`, `/metrics` | none | as the other services |

`verified` defaults to `true`; `from` / `to` are UTC dates (default the last 30 days, at most 366 days); `limit` 1-500
(default 50). A bad parameter is 400 with the existing `ApiErrors` shape; no token 401, wrong role 403 `1302` (as the API).

```csharp
namespace Rpg.Contracts.Analytics;

/// <param name="AsOf">When the views were last refreshed (G7).</param>
public sealed record AnalyticsPage<TRow>(DateTimeOffset AsOf, bool VerifiedOnly, DateOnly From, DateOnly To,
    IReadOnlyList<TRow> Rows);

public sealed record CharacterStat(string CharacterId, long Runs, long Wins, long EndedRuns, long FloorsReachedSum);
public sealed record PartyStat(IReadOnlyList<string> CharacterIds, long Runs, long Wins, long FloorsReachedSum);
public sealed record MoveStat(string UnitId, string Ability, long Uses, long Extra, long Interrupts);
public sealed record ItemStat(string ItemId, string Kind, string Source, string? CharacterId, long Offered, long Taken,
    long Bought, long CoinsSpent);
public sealed record EventDecisionStat(string EventId, int Page, int Choice, long Chosen);
public sealed record RunDepthStat(string RunStructureId, string Status, int FloorReached, long Runs);
public sealed record EncounterStat(string EncounterId, string Outcome, long Battles);
public sealed record ReviewFlagRow(Guid PlayerId, long Runs, long Abandoned, long Rollbacks, long FastGapActions);

public sealed record LeaderboardResponse(string Board, string Scope, IReadOnlyList<LeaderboardEntry> Entries);
/// <param name="Value">fewest-moves: party moves; deepest-floor: the floor reached (0-based, as RunEnded); clears: verified wins; streak: the best streak.</param>
/// <param name="RunId">The run that set the value; for clears, the player's latest verified win; for streak, the last win of the best streak.</param>
public sealed record LeaderboardEntry(int Rank, Guid PlayerId, Guid RunId, long Value, DateTimeOffset AchievedAt);

public sealed record LiveTilesResponse(DateTimeOffset AsOf, IReadOnlyList<LiveBucket> Hours);
public sealed record LiveBucket(DateTimeOffset Hour, long RunsStarted, long RunsWon, long Battles, long ItemsTaken);
```

Rates (win rate, average floor) are computed by the reader from the sums, so every row adds up across days.
`Rpg.Client` gains `AnalyticsClient` (same bearer handling) for tools, tests and the dashboard's typed calls.

### 3.7 Redis keys

| Key | Type | Written | TTL | Rebuilt |
|---|---|---|---|---|
| `analytics:lb:fewest-moves:{scope}` | sorted set, member `{playerId}:{runId}`, score party moves | when a Won run becomes verified (G17): `ZADD LT` | none | on every refresh and on a miss, from `verified_runs` (and `player_streaks` for streak): written to a temporary key, then `RENAME`d into place |
| `analytics:lb:deepest-floor:{scope}` | sorted set, member `{playerId}:{runId}`, score floor reached | when an ended run becomes verified (G17): `ZADD GT` | none | as above |
| `analytics:lb:clears:{scope}` | sorted set, member `{playerId}`, score verified wins | when a Won run becomes verified: `ZADD GT` with the count read from Postgres in that transaction | none | as above |
| `analytics:lb:streak:{scope}` | sorted set, member `{playerId}`, score best streak | on any `RunStarted`, `RunEnded` or `RunVerified` of the player: a plain `ZADD` of the best streak read from `player_streaks` in that transaction (it can go down when a late fact arrives, G17) | none | as above |

`scope` is `all` or a character id. For `fewest-moves` and `deepest-floor` the member is `{playerId}:{runId}` (a run counts once per scope); for `clears`
and `streak` it is `{playerId}` (one entry per player). Ids in Redis keys are
fine; they never become Prometheus labels.

### 3.8 Configuration

`Rpg.Analytics`: `ConnectionStrings:Analytics`, `ConnectionStrings:Redis`, `Kafka:*` (the shared `KafkaOptions`, incl.
`TopicPrefix`), `Analytics:RefreshInterval` (60 s), `Analytics:MaxAttempts` (3), `Analytics:FastGapMs` (150),
`Analytics:LeaderboardSize` (100), the API's `Backfill:BatchRuns` / `Interval` / `MaxOutboxAge` / `MaxUnpublished` /
`CutoverMargin` (G12),
`Auth:*` (as the API). Compose: `redpanda-console` on 127.0.0.1:8088 under `observability` (G21); `analytics-postgres` (volume `analyticsdata`) and `analytics` (port 5200) under a new
profile `analytics`; `tools/dev_stack.sh` starts both; Prometheus scrapes :5200; `infra/.env.example` gains
`ANALYTICS_POSTGRES_PASSWORD`. Keycloak realms `rpg` and `rpg-test` gain the role `analytics-reader`.

## 4. Failure modes

Replay mismatches are untouched: a rejected step is a verdict with `errorCode` 2002; this slice only reports its
consequence (`RunRolledBack`, reason = the `StepMismatchReason` category).

| # | Failure | Behaviour | Test |
|---|---|---|---|
| F1 | A fact delivered twice (relay retry after a lost delivery report, a partial row republished (F12), a rebalance, a redrive, the backfill over a run the live path reported) | Every action has one id however it was sent (G4), so `processed_events` finds it: nothing projected, offset committed. The natural keys (`ON CONFLICT DO NOTHING`) stay as a backstop | `Duplicate_delivery_projects_once` (scenario 1) |
| F2 | Consumer killed after the Postgres commit, before the offset commit | Redelivered on restart; `processed_events` makes it a no-op. A leaderboard write it never made is restored by the next refresh (G17) | `Killed_after_commit_before_offset_is_a_no_op` (scenario 2) |
| F3 | Kafka down while players upload | Uploads, verification and payouts are unaffected (Postgres decides); fact rows wait in the outbox with the step jobs and drain in per-key order when it returns; Analytics falls behind, lag shows it, then catches up | `Kafka_down_facts_wait_in_outbox_then_drain_once` (scenario 3) |
| F4 | Redis flushed | Leaderboards rebuilt from Postgres on the next read or refresh, whichever comes first; nothing else reads Redis (live tiles are a view, G9) | `Redis_flushed_leaderboards_rebuild` (scenario 4) |
| F5 | A poison fact (unparseable, unknown schema version of a known type, a constraint the data breaks) | 3 attempts, then a `parked_events` row and a copy on `analytics.dlq` (header `x-reason`), offset committed, the partition moves on; `rpg_analytics_events_total{result="parked"}` and the alert. Redrive later; G6 makes a late projection correct | `Poison_fact_is_parked_and_partition_moves_on`, `Redrive_projects_parked_fact` |
| F6 | `Rpg.Analytics` down | Runs and verification never notice (no call goes to it); the group's offsets wait; lag alerts; on restart it catches up | `Runs_unaffected_when_analytics_is_down` |
| F7 | `analytics-postgres` down | Not poison (G8): the partition is paused and retried with backoff (1 s → 30 s); nothing is parked or skipped; `/health/ready` reports it | `Analytics_db_down_pauses_without_parking` |
| F8 | Facts of one run arrive in another order across the topics (a rollback before the actions it voids; `RunEnded` before `RunStarted`) | G6: views are the same in any order | `Projection_is_order_insensitive` (every permutation of a recorded run's facts, property test) |
| F9 | A tampered log (scenario 5) | The step is rejected (2002), the run rolled back: `RunRolledBack` voids the tail; the verified split never contains it; the replayed tail is counted from the new epoch | `Rolled_back_tail_leaves_verified_aggregates` |
| F10 | A transaction that fails after writing a fact row (upload refused late, aggregator throws) | The row rolls back with it; no fact is published for a change that did not happen | `Fact_rows_roll_back_with_their_change` |
| F11 | Fact rows slow the step jobs in the shared relay | G4 keeps it one row per upload (the split into messages happens in the sink, one produce burst per row); the relay already leases per key, so facts (key = player) never wait behind a step job's key or the reverse; measured in 5.3, and if verification pickup delay rises, a second relay loop per destination topic is the fix (not built unless measured). **Accepted cost (user, 2026-12-05):** fact rows and step jobs share the relay's breaker (3 failures in a row end the pass), so while a fact partition has no leader (a broker restart, a leader move) each fact row at the head of a pass waits out the delivery timeout (10 s) and three of them hand the rest of the pass, step jobs included, to the next pass: step jobs can wait **up to about 30 s** more for pickup for as long as it lasts. A missing topic does not cost this (F14 parks its rows). **Cheap partial fix, for later (not built):** publish a pass's step-job rows before its fact rows, so verification never queues behind facts | `tools/load_baseline.sh` rerun (5.3: no measurable cost at profile A, section 9) |
| F12 | The sink fails or the relay dies partway through an actions row (some of its messages published) | The row is not marked published, so it is leased and published again **whole**; the consumer sees the first messages twice and drops them by id (`processed_events`). The row's order holds within the partition (same key, idempotent producer). A permanent failure of one message (it cannot be serialised) parks the whole row in the outbox and alerts, as today; no single action approaches the broker's size limit (a battle is about 2 KB), so the size case of the batch design is gone | `Partial_row_publish_is_republished_and_deduped` |
| F13 | An unknown fact type (a newer producer) | Skipped, counted `result="ignored"`, offset committed: a consumer reads what it knows; never parked | `Unknown_fact_type_is_ignored` |
| F14 | A fact topic deleted after startup | The relay's publish fails permanently for that topic, the rows park; `rpg_kafka_partitions{topic}` shows 0 and `VerifyTopicMissing` fires (extended to the fact topics); an operator recreates it and redrives. Rebuild needs the topic's history: F14 on a fact topic loses the replay source, so the backfill (G12) is the recovery | `Missing_fact_topic_parks_rows` |
| F15 | Backfill runs while players play | Only runs started before the cutover plus its margin are backfilled, and in them accepted and verified actions only if received before it (G12, 3.2a): the twice-sent set is bounded to the margin and to actions received before but verified after the cutover. Ids drop what goes out twice; run-level facts carry the live path's ids, so the outbox skips them; each action's epoch is derived as the live path stamped it (3.2a); the throttle keeps the backfill behind verification (G12) | `Backfill_overlapping_live_path_counts_once`, `Backfill_sends_only_actions_before_cutover`, `Backfill_epoch_matches_live_epoch`, `Backfill_waits_while_outbox_is_behind` |
| F16 | Two `Rpg.Analytics` replicas | Kafka gives each partition to one member; the refresher runs on the one holding the advisory lock; the read API is stateless | `Second_refresher_waits_for_the_lock` |
| F17 | A ruleset change while a run is open (scenario 6) | Not this slice's concern: facts carry the run's `rulesetVersion` from `RunStarted`, so later aggregates can be split by it | — |
| F18 | Load spike (scenario 7) | Consumer lag and end-to-end delay rise and recover on the Grafana dashboard; verification is unaffected | Shown in slice 8; lag panel tested here (`Lag_metric_reflects_unconsumed_facts`) |
| F19 | A Lost or Abandoned run whose tail is rejected later | A second `RunEnded` (Rejected), with its own id (G19); the projection raises the status to Rejected whichever arrives first; the run leaves the verified split (it was never in it: its prefix had not reached its last seq, I3) | `Lost_run_rejected_later_ends_rejected` (both orders) |
| F20 | A run already fully verified when it is ended or abandoned | No later prefix advance would fire, so the end, abandon and start paths call `RunVerifiedIfComplete` themselves (G22); the id makes a second call a no-op | `Abandoned_fully_verified_run_emits_RunVerified_once` |
| F21 | Analytics' derivation and the verified stream disagree | The dashboard's verified split and 4j's counts would silently differ. Guarded by a test, not at runtime: the set of actions and runs the derivation (3.5) calls verified must equal exactly the set `run.verified` carries | `Derived_verified_equals_verified_stream` |

Acceptance scenarios covered: **1** (F1), **2** (F2), **3** (F3), **4** (F4), **5** (F9, the analytics side), **7**
(F18, the panels; the run is slice 8). Scenario 6 is untouched (F17).

## 5. Observability

### 5.1 Metrics (no player, run, item, character, move or encounter id in any label)

| Metric | Type | Where | Labels | Meaning |
|---|---|---|---|---|
| `rpg_facts_written_total` | counter | API, worker | `type` (8 values) | Facts written to the outbox, one per action for `RunActionAccepted` (skipped duplicates not counted) |
| `rpg_fact_rows_written_total` | counter | API, worker | `type` | Outbox rows those facts took (one per upload for actions): the relay's share, F11 |
| `rpg_fact_messages_published_total` | counter | API relay | `type` | Kafka messages the sink produced, republishes included (F12) |
| `rpg_facts_skipped_total` | counter | API, worker | `type` | Inserts skipped by `ON CONFLICT` (G5): retries and backfill overlaps |
| `rpg_analytics_events_total` | counter | Analytics | `topic`, `type`, `result` = `processed` \| `duplicate` \| `parked` \| `ignored` \| `unused` | Every consumed message |
| `rpg_analytics_process_seconds` | histogram [0.005 … 5] | Analytics | `mode` = `batch` \| `single` | One projection transaction: a poll batch, or one message of a batch being retried one by one (G8) |
| `rpg_analytics_batch_size` | histogram [1, 10, 50, 100, 250, 500] | Analytics | — | Messages per poll batch |
| `rpg_analytics_end_to_end_seconds` | histogram [0.1, 0.25, 0.5, 1, 2, 5, 10, 30, 60, 300, 1800] | Analytics | `topic` | `occurred-at` header (the change's commit time) to the projection commit: outbox + relay + broker + consumer |
| `rpg_analytics_consumer_lag` | gauge | Analytics monitor | `topic` | End offset minus the group's committed offset, summed over partitions (the K9 technique, no `ListConsumerGroupOffsets`) |
| `rpg_analytics_parked_events` | gauge | Analytics | — | Rows in `parked_events` |
| `rpg_analytics_refresh_seconds` | histogram [0.05 … 30] | Analytics | `view` (8 values: the `agg_*` views; `player_streaks` and `review_flags` are plain views) | One `REFRESH MATERIALIZED VIEW CONCURRENTLY` |
| `rpg_analytics_refresh_age_seconds` | gauge | Analytics | — | Since the last complete refresh (the API's `asOf`) |
| `rpg_analytics_redis_errors_total` | counter | Analytics | `op` = `write` \| `rebuild` | Leaderboard writes to Redis that failed |
| `rpg_kafka_partitions` | gauge (existing) | API monitor | `topic` | Now includes the fact topics and `analytics.dlq` |

Existing `rpg_outbox_*` metrics now include fact rows (same destination); `rpg_outbox_oldest_unpublished_age` keeps
covering both, which is wanted: a stuck relay stops both.

### 5.2 Grafana and alerts

New dashboard `infra/grafana/dashboards/analytics_pipeline.json`: facts written per type, consumer lag per topic,
end-to-end delay p50/p99, processed / duplicate / parked rates, refresh age and durations, and one panel with
verification pickup delay beside fact volume (F11). Alerts (group `analytics` in `infra/prometheus/alerts.yml`):
- `AnalyticsLagGrowing`: `rpg_analytics_consumer_lag > 1000` and rising for 10 m, or `rpg_analytics_end_to_end_seconds`
  p99 > 300 s for 10 m.
- `AnalyticsParkedEvents`: `rpg_analytics_parked_events > 0` for 5 m.
- `AnalyticsRefreshStale`: `rpg_analytics_refresh_age_seconds > 600`.
- `VerifyTopicMissing` extended to the fact topics.

**Traces.** The `traceparent` of the change rides the fact's headers (as for jobs): upload → `outbox.publish` →
`analytics.project` (consumer span) → Npgsql on `analytics-postgres`, one trace.

### 5.3 Measured at implement time (written back here)

- Fact volume: outbox rows, messages and bytes per run on all three topics (the verified stream doubling the actions),
  the verdict transaction's added time for reading the newly verified actions (G22), the largest `RunActionAccepted`, and the topic size
  per 1,000 runs (G3's forever retention).
- `tools/load_baseline.sh` again with facts on: verification pickup delay p50/p99 and outbox age against spec
  `kafka-jobs` 5.4 (F11). A rise beyond noise is reported before the PR, with the second relay loop as the proposal.
- End-to-end delay and refresh durations on the same workload, and **the refresh duration against history size** (10k,
  100k, 1M generated actions): `REFRESH CONCURRENTLY` recomputes everything each time and `live_actions` is a `NOT EXISTS`
  per action, so this is the number to watch. **G2's revisit trigger:** a full refresh above 10 s (a sixth of the interval)
  at the measured volume; the first answers are incremental rollups by day and indexes, before any change of store.

## 6. Test plan

### 6.1 Contracts (`tests/Rpg.Contracts.Tests`, pure)
- Golden JSON for each fact type v1 and each read DTO; round trip with `RpgJson`.
- `FactIds` golden vectors (fixed names → fixed UUIDs) and the namespace; the same name twice → the same id.
- Schemas: the schema generated from each record equals its committed file; every committed golden of every version
  deserializes into the current record (G11).
- Purity: `Rpg.Contracts` still holds no logic (existing guard covers the new folders).
- The digest dependency (G15): the golden floor digest from the Godot tests (`tests/fixtures/`) parses into the three keys
  Analytics reads; the Godot side gets a test that `floor_digest()` keeps `rooms[].cell`, `.event`, `.encounter`.

### 6.2 Runs side (`tests/Rpg.GameServerApi.Tests`, `tests/Rpg.VerifierWorker.Tests`, Testcontainers)
- Upload → one outbox row whose envelopes are exactly the newly stored actions (`RunActionAccepted`, ids
  `action:{run}:{epoch}:{seq}`), no snapshot, key = player id; a retried
  identical batch → no new row; a batch overlapping stored seqs → a row with only the new ones.
- Start → `RunStarted`; start abandoning a previous run → also `RunEnded` Abandoned for it; abandon endpoint; Lost end.
- Invariants of G14 (`RunAggregatorInvariantTests`): over random step verdict orders with rejections, `verified_seq`
  never decreases (I1), every `run_rollbacks.rollback_to_seq` equals `verified_seq` at that moment (I2), and a run whose
  prefix reached its last seq never gets a later rollback (I3).
- G22: prefix 40 → 60 → one outbox row on `run.verified` whose messages are actions 41-60 (`verified:{run}:{seq}`);
  a second aggregator pass writes nothing; a prefix advance in the same pass as a rollback publishes only the advanced
  part; `RunVerified` exactly once per verified run from each source (aggregator win, a Lost run's last step, abandon
  of a fully verified run, start abandoning one), never for a Rejected run.
- `PartyMoves`: it equals the number of action-log entries over the run's live battles, extra and interrupt entries
  included. In a run rolled back after two battles and then replayed, the voided battles are not counted; the replayed
  ones are, once.
- Aggregator: prefix advance → `PrefixAdvanced`; floor verified → `FloorVerified` with the digest; verified win →
  `RunEnded` Won; rejected step → `RunRolledBack` (and `RunEnded` Rejected when terminal); a second aggregator pass → no
  new rows (F10's sibling: idempotent writes).
- End endpoint: Won and Lost each write a `RunActionAccepted` for the stored `end` action.
- Backfill cutover: runs started after `enabled_at` + margin are not backfilled at all; in older runs, accepted and verified
  actions received after it are not sent; a run spanning the cutover has every action once in the projection.
- G19: a Lost run, then a rejected step in its tail → two outbox rows, `RunEnded` Lost and `RunEnded` Rejected, distinct
  ids; the same for an Abandoned run.
- F10: an upload refused after writing (forced failure) leaves no fact row.
- The sink: fact topics published with the right key and headers; an actions row becomes one message per action in seq
  order on one partition; a delivery failure on the 7th of 20 leaves the row unpublished and the retry publishes all 20
  (F12); an unknown topic or an unreadable array still parks.
- Backfill: a seeded history (runs in every status, a rollback, a verified floor) → the expected fact rows; run twice →
  no new rows (F15).

### 6.3 Analytics (`tests/Rpg.Analytics.Tests`, new; Testcontainers Postgres, Redpanda, Redis)
- **Golden stream**: `tests/fixtures/analytics/stream-1.jsonl` (the facts of a recorded server-mode bot run with one
  rollback, one Lost run and one abandoned run, captured from the dev stack at implement time) projected → the views
  equal `tests/fixtures/analytics/stream-1.expected.json` (every area, both splits).
- Earliest offset (G8): facts published before the `rpg-analytics` group ever existed are all projected when it starts
  (a fresh group on a topic already holding the golden stream gives the same views as live delivery).
- Rebalance and down (G8): a revoke while a batch is gathered or held drops the revoked partitions' messages and commits
  no offset for them; a down failure pauses every assigned partition, holds the batch, retries it whole and resumes; a
  lost partition whose offset commit fails is projected once by the next owner.
- G19 columns: a Lost run then Rejected, in both orders → status Rejected with the Rejected fact's `last_seq`,
  `floor_reached` and `ended_at`.
- Batching (G8): a batch of 500 across several partitions commits once and commits every partition's offset; a poison
  message in a batch → the batch is retried one by one, only that message parks, the other 499 project; a down failure
  mid-batch retries the whole batch later with nothing parked; the same action id twice inside one batch projects once.
- F1, F2, F5, F7, F8 (all permutations of a short run's facts, plus random shuffles of the golden stream), F13, F16 as
  named in section 4.
- **Rebuild**: project the golden stream, record the views; drop the database, reset offsets to the start, replay →
  identical views (target architecture 10).
- Leaderboards: only verified runs enter; `ZADD LT/GT` keeps the best; Redis flushed → rebuilt identical (F4).
  `fewest-moves` equals the golden stream's counted party moves (extra and interrupt moves included) and ignores voided
  battles; `clears` counts a redelivered win once; a run counts under each character in its party.
- Streaks (G17): W W L W W W → best 3; W W A W → 2 (abandon breaks); W W R W → 2; W W [pending] W → 2, then the pending
  run resolves to Won → 4, resolves to Lost → stays 2; a character scope skips runs without the character (W W [other] W → 3);
  a Lost run whose facts arrive late between two joined stretches splits them again (W W [late L] W W → 2) and the Redis
  board follows (plain `ZADD`; with two replicas, within one refresh); in every permutation of a recorded player's facts, the streak after the last fact
  equals the in-order result (F8's property test, extended).
- Live tiles: `agg_live_hourly` after the golden stream, after a duplicate delivery, after a backfill over the same runs and
  after a rebuild: always the same numbers (the double counts found in review cannot occur: no counters exist).
- Leaderboards: a board deleted in Redis or holding a wrong entry is corrected by the next refresh.
- G8's classification: one test per class (a malformed payload parks at once; a class `23` violation parks after 3
  attempts; a stopped Postgres container pauses the partition, counts no attempt, parks nothing, and the message projects
  once Postgres is back); parking during an outage fails and leaves the message unparked.
- **Agreement (F21):** project the golden stream; the actions and runs `action_facts` / `run_facts` call verified equal
  exactly the `ActionVerified` and `RunVerified` sets of the same stream (compared by `(run, seq)` for actions and by run for runs: the ids differ by construction), including after its rollback.
- Leaderboards from `RunVerified` alone: a `RunVerified` consumed before any of its run's accepted actions still gives
  the right fewest-moves and deepest-floor entries.
- Review flags (G16): a seeded set (a player with three abandoned runs, one with a rollback, one whose actions arrive 50 ms
  apart, one clean) → `/flags` lists the first three in the stated order and not the clean one; voided actions and runs
  older than 7 days do not count; 403 `1302` without `ops-admin`.
- G20: the refresher's lock is held on its dedicated connection; killing that connection lets a second instance take over.
- Read API: each area with `verified`, `from`, `to`, `limit`; 400 on a bad window; 401 without a token; 403 `1302`
  without `analytics-reader`; leaderboards for a plain player; `asOf` equals the last refresh.
- Isolation (F6): with `Rpg.Analytics` stopped, a run uploads, verifies and pays out; facts wait; on start it catches up.

### 6.4 End to end (`tools/e2e.sh`, new scenario `analytics`)
The dev stack with the `analytics` profile; the bot plays one server-mode run to the end; within 90 s the run appears in
`/api/v1/analytics/runs` (verified split), its party in `/parties`, its moves in `/moves`; the Kafka-down variant of
scenario 3 (stop Redpanda mid-run, restart) ends with the same aggregates as an uninterrupted run.

### 6.5 Suites
`docker compose --profile observability --profile analytics config` validates (the new services), and with the
observability profile up, Redpanda Console answers on 127.0.0.1:8088 and lists the fact topics (a manual check, G21).
`dotnet build` and `dotnet test` from the root (the new test project in `Rpg.slnx`), `tools/godot_tests.sh` (the one
digest test), `RepoDocsTests` (`CLAUDE.md` under 24 KB after its row changes: `src/Rpg.Analytics/` gets a row,
`infra/docker-compose.yml` names `analytics-postgres`).

## 7. Delivery: three pull requests (user, 2026-12-05)

`/implement` builds this slice in three branches, each merged through its own pull request in this order. Each one passes
`dotnet build`, `dotnet test` and `tools/godot_tests.sh` on its own, and leaves the system working. **What merges ships;
nothing waits half-built behind a flag.**

| # | Branch | Contents | Safe to merge alone because |
|---|---|---|---|
| 1 | `feat/game-analytics-facts` | Runs side: `Rpg.Contracts/Facts/` (envelope, eight records, topics, committed schemas, goldens), `FactIds`, `RunFacts` and its calls (upload, start, end, abandon, `RunAggregator`, `RunVerifiedIfComplete`, `PartyMoves`), the outbox conflict skip, the sink's per-action splitting, the three topics and `analytics.dlq` in `EnsureTopicsAsync`, migration `0016_fact_cutover.sql`, the fact metrics, the schema-registry CI check, the G14 invariant tests, and the 5.3 rerun of `tools/load_baseline.sh` (F11) | Topics are kept forever, so the facts wait there until PR 2 consumes them from offset 0; nothing reads them yet. The cutover is recorded on this deploy, which is the moment the backfill (PR 3) counts from |
| 2 | `feat/game-analytics-service` | `src/Rpg.Analytics`: consumer (G8 batching, poison rule, rebalance and down handling), projections incl. `verified_runs`, views and the refresher (G20), the read API with `analytics-reader` (G13), review flags (G16), lag monitor, metrics, alerts, the Grafana dashboard; `analytics-postgres` and the `analytics` profile in compose, `dev_stack.sh`; `Rpg.Analytics.Tests` with the golden stream, rebuild and F21 agreement tests; e2e scenario `analytics`; `CLAUDE.md` row | Reads only what PR 1 publishes, from the earliest offset (G8), so nothing published since PR 1's deploy is skipped. Leaderboard endpoints are not there yet |
| 3 | `feat/game-analytics-boards` | Redis leaderboards (G17: fewest-moves, deepest-floor, clears, streak; rebuild on refresh), their endpoints and tests; the throttled backfill job and its endpoints (G12, 3.2a); Redpanda Console in compose (G21); the roadmap's Redis plan row and slice status | Builds on the projections of PR 2; the backfill only adds facts the consumer already handles idempotently |

Spec sync (`/sync-spec game-analytics`) runs after PR 3, with any deviations raised before each PR.

## 8. Open questions

- 4j `challenges` counts verified kills from `run.verified` (G22: a battle is an `ActionVerified` of type `battle`); how
  it turns a battle into kills (the battle's facts, which only the replay knows) is decided in the 4j spec.

## 9. As built: PR 1, the Runs side (2026-12-05, `feat/game-analytics-facts`)

**Code.** `src/Rpg.Contracts/Facts/Facts.cs` (topics, headers, types and `FactTypes.TopicOf`, the envelope, the eight v1
records; the ordering contract in the `FactTopics` docs); `src/Rpg.Contracts/Facts/schemas/<type>.v1.json` (generated with
`JsonSchemaExporter` from `RpgJson.Options`, LF, committed); `Rpg.Verification`: `FactIds` (UUID v5, 3.2), `RunFacts` (the one
writer: actions rows, `RunStarted`, `PrefixAdvanced`, `FloorsVerifiedAtAsync`, `RunRolledBack` read from `run_rollbacks`,
`RunEnded` from the run row, `ActionsVerified`, `RunVerifiedIfCompleteAsync` with `PartyMoves`, the shared action read with the
derived epoch of 3.2a), `FactMetrics` (meter `Rpg.Facts`, exported by the API and the worker), `OutboxWriter.InsertAsync(...,
skipIfExists)` (returns whether it inserted); calls in `RunStore` (start, abandon, upload, end) and `RunAggregator.RunAsync`,
now a wrapper: it locks the run, runs the unchanged aggregation (`RunCoreAsync`) and writes the facts of what changed by
comparing the run before and after (`WriteFactsAsync`), so every return path is covered; `KafkaOutboxSink.PublishFactsAsync`
(the split, headers, F14); `VerifyKafka.Topics` creates the fact topics (`Kafka:FactPartitions` 12,
`Kafka:FactDeadLetterPartitions` 4; the tests use 2 and 1); migration `0016_fact_cutover.sql`; the `VerifyTopicMissing` alert's
text covers the fact topics (its expression already did).

**Decided at implement time (raised for review):**
- **An empty abandoned run** (no action uploaded, `verified_seq = last_seq = 0`) is a verified run only once its genesis step
  is Verified (review finding: the genesis replay could still be rejected, ending the run Rejected after a `RunVerified`, which
  breaks I3). The worker voids the genesis of a run that ended with no upload (`run_gone`), so such a run normally never gets
  `RunVerified`; only an abandon during the genesis replay can, when the replay then verifies (the aggregator writes it then,
  in its no-change branch, which checks only runs with `last_seq = 0`).
  Its `RunEnded` (Abandoned) is unaffected.
- **F14** parks a fact row once its topic has been missing for 10 s (`KafkaConnection.MissingFor`, over several 2 s metadata
  checks; `KafkaOutboxSink.MissingTopicGrace`): a deleted fact topic must not cost the relay a 10 s timeout per row and end
  its pass for the step jobs (F11), and one metadata answer with an error (a leader election) must not park anything. Only
  checks that reached the broker count: a failed check clears the record, so a broker restart parks nothing. A row with any
  message over the broker's size limit parks, whichever of its messages failed first.
- **The fact topics are ensured apart from the job topics** (`VerifyKafka.FactTopicList`, `EnsureFactTopicsAsync`, by the API
  only, after the job topics, in a task of its own off the health loop, retried until it works once, its error logged when
  it changes; `KafkaConnection.FactTopicsReady`, which the tests wait for): a broker that refuses them (a policy against
  `retention.ms=-1`, a quota) never holds up readiness or the worker, which ensures the job topics alone. `AllTopics` is what
  the API watches (`Missing`, the partition gauge).
- **A start abandons the previous run only while it is still Active** (`... AND status = 'Active'`): see "Fix: the start no
  longer overwrites a run awaiting its verdict" below.
- **Action times in `RunActionAccepted`** are written as Postgres stores them (UTC, microseconds: `RunFacts.AsStored`), so they
  equal what `ActionVerified` and the backfill read back.
- **`OccurredAt` / `occurred-at`** is the time of the change as the request or verdict took it, before its transaction (not
  the commit time 3.1 named): the end-to-end metric includes the transaction's own run time, lock waits included.
- **Start order:** a start that abandons the previous run writes that run's `RunEnded` before the new `RunStarted` (one key,
  so they are published in that order).
- **`FloorVerified`** is written for the floors whose `verified_at` is the pass's own time; `RunRolledBack` comes from the
  `run_rollbacks` row of the new epoch; the epoch of `PrefixAdvanced` is the epoch the pass started in.
- **The fact counters** count inserts inside the writer's transaction: a transaction that then fails to commit still counted,
  so `rpg_facts_written_total` and `rpg_facts_skipped_total` are an upper bound (documented on `FactMetrics`).
- The JSON Schemas follow `RpgJson`'s web defaults, so an integer field reads `"type": ["string", "integer"]` (numbers in
  strings are accepted on read). Redpanda's registry (v26.2.7) accepts them and enforces BACKWARD (a new required field is
  refused: tested).

**Fix: the start no longer overwrites a run awaiting its verdict; the race now gets the existing 1101 answer** (accepted
by the user 2026-12-05). The start reads the player's Active-or-Verifying run without locking it, then abandons it. Between
the two, `EndAsync` (a win: Verifying) or the verifier (Rejected) can end that run. Before this fix the abandon overwrote the
ended run as Abandoned and the start went on: **a won run awaiting its verdict was silently thrown away**, and a rejected run
was relabelled Abandoned (with this slice, also reported as a verified run: I3). The abandon now changes the run only while
it is still Active (`... AND status = 'Active'`):
- **Ended as a win (Verifying):** the start answers as it already does when it sees a Verifying run: 409, `errorCode` 1101
  (`RunNotActive`), "A run is being verified". No new code or response shape; the client shows it as its usual start-refusal
  dialog (`GameMain._start_server_run`). The win is kept.
- **Ended Rejected or Lost:** the run is left as it is and the start goes on (a new run, as before).
Evidence and regression test: `RunFactTests.AStartRacingThePreviousRunsEnd_NeverOverwritesIt` (API; both outcomes) holds the
previous run's end in an open transaction, waits until the start's abandon waits on the row lock (`pg_stat_activity`), then
commits. With the guard removed it fails both ways (the win overwritten, the rejected run relabelled).

**Tests.** `tests/Rpg.Contracts.Tests/FactContractTests.cs` (goldens `golden/fact-*.v1.json` incl. a battle action, round
trips, every type covered, names pinned, `FactIds` against Python's `uuid.uuid5` vectors incl. a non-ASCII name, the generated
schema equals the committed one, every committed golden still deserializes); `tests/Rpg.GameServerApi.Tests/RunFactTests.cs`
(upload rows, retry and overlap, F10, start / abandon / end, the sink's split, headers and whole-row republish with the same ids,
F12 itself (`AnActionsRow_ThatFailsOnTheSeventhOfTwenty_IsRepublishedWhole_WithTheSameIds`: the 7th of 20 deliveries times out
through `KafkaProducerHook`, an optional wrapper of the API's producer that only tests register, and the row is republished
whole), unreadable rows park, F14, the start race, the topics, the schema-registry check); `tests/Rpg.VerifierWorker.Tests/RunFactTests.cs` (the verified stream, a rollback in the same
pass, a won run with `PartyMoves` incl. One More and interrupt entries, voided battles left out, G19 Lost then Rejected, a Lost
run verified once, never for Rejected / unfinished runs (legacy runs too, until they were removed), the empty-abandon window both ways, and the G14 invariants
over six random verdict orders). Five existing tests were narrowed to the step jobs they are about (the start now also writes
`RunStarted`), and the migration test lists `fact_cutover`.

**5.3 measured (2026-12-05, F11):** `DEV_STACK_DB=rpg_load_facts tools/load_baseline.sh --profile A --runs 4 --parallel 2
--repeat 3 --transport kafka`, the same workload and machine as kafka-jobs 5.4, with every fact written and published:

| Pass | Steps | Pickup p50 / p95 | Verdict p50 / p95 | Steps/min | Step mean | Run wall p50 |
|---|---|---|---|---|---|---|
| 1 | 921 | 26.5 / 99.1 s | 28.0 / 76.7 s | 46.6 | 2.32 s | 603 s |
| 2 | 872 | 23.2 / 73.3 s | 25.7 / 66.5 s | 45.9 | 2.34 s | 568 s |
| 3 | 856 | 25.3 / 80.5 s | 27.3 / 65.9 s | 45.5 | 2.32 s | 572 s |
| 5.4 Kafka A (no facts) | | 25 s (p50) | 27 / 66 s | 48.8 | 2.24-2.31 s | 563 s |

Every step decided, none retried, none dead-lettered. Steps/min is 5-7 % under 5.4, but the Godot step mean is higher in
these passes too: against its own ceiling (2 slots x 60 / step mean, about 51.5/min) the worker reaches 88-90 %, inside 5.4's
Kafka range (87-93 %). Pickup and verdict times match 5.4. So the fact rows cost no measurable verification throughput at this
load, and F11's separate fact loop is not needed now (the shared breaker stays open for a broker failure, review round 2).

**Not yet:** the digest test of 6.1 (G15) goes with PR 2, which reads the digest.

## 10. As built: PR 2, the Analytics service (2026-12-05, `feat/game-analytics-service`)

**Code.** `src/Rpg.Contracts/Analytics/Analytics.cs` (areas, `AnalyticsPage<TRow>`, the eight row records, live tiles,
redrive; goldens `golden/analytics-*.json`). `src/Rpg.Hosting` (new shared library, user 2026-12-05): `EmbeddedMigrationRunner`
and `StartupMigration<T>` (moved from the API, which keeps a thin `MigrationRunner` subclass with its lock key) and
`PlayerAuth` (moved; `IAuthMetrics` so each service counts its own rejections; `AnalyticsReaderRole`, `IsAnalyticsReader()`
= analytics-reader or ops-admin). The API's `MapAuthEndpoints` moved to `Auth/AuthEndpoints.cs`. `src/Rpg.Analytics` (web
SDK, :5200):
- `Migrations/0001_projections.sql` (3.4 plus `status_rank()` for G19), `0002_views.sql` (derived views `live_actions`,
  `action_facts`, `run_facts`; materialized `agg_characters`, `agg_parties`, `agg_moves`, `agg_items`, `agg_events`,
  `agg_runs`, `agg_encounters`, `agg_live_hourly`, each with a unique index, by UTC day and verified split; `view_refreshes`;
  the function `review_flags(fast_gap_ms)`).
- `FactConsumer` (G8: group `rpg-analytics`, earliest, manual commit, cooperative-sticky; one transaction per poll batch,
  then message by message on failure; poison at once for unreadable JSON and unsupported content, after
  `Analytics:MaxAttempts` (3) for class 22/23 and unknown errors; down (08, 40, 53, 57P, transient Npgsql, timeout, socket,
  a cancellation not from stopping) pauses every partition and holds the batch with a backoff of 1-30 s; revoked or lost
  partitions leave the batch uncommitted). `FactFailure.Classify` is the table.
- `FactProjector` (idempotent per `processed_events`, natural keys with `ON CONFLICT DO NOTHING`, `verified_seq` by
  `GREATEST`, end columns by G19 precedence; moves resolve the actor slot to the party's unit; the floor digest read
  leniently). `FactParking` (row, then a best-effort copy on `analytics.dlq` with `x-reason`). `FactRedrive`
  (`FOR UPDATE SKIP LOCKED`, a savepoint per event).
- `ViewRefresher` (G20: a session advisory lock on a dedicated unpooled connection, `REFRESH ... CONCURRENTLY`; a replica
  without the lock skips). `AnalyticsMonitor` (lag per topic by ListOffsets and `Committed()` on a never-subscribed consumer,
  the parked count, refresh age). `AnalyticsMetrics` (meter `Rpg.Analytics`; 5.1, plus `rpg_analytics_dlq_failures`).
  `AnalyticsEndpoints`, `AnalyticsHealth` (ready is Degraded while the consumer is paused, unhealthy when the database or the
  broker is unreachable), `Program`.
`src/Rpg.Client/AnalyticsClient.cs` (typed client of 3.6). Infra: `analytics-postgres` (127.0.0.1:5433, volume
`analyticsdata`) and `analytics` (:5200, `infra/analytics/Dockerfile`) under the compose profile `analytics`,
`ANALYTICS_POSTGRES_PASSWORD` in `.env.example` (optional at interpolation so the default stack starts without it), the
Prometheus job `rpg-analytics`, the alert group `analytics` (AnalyticsLagGrowing, AnalyticsParkedEvents,
AnalyticsRefreshStale), `infra/grafana/provisioning/dashboards/analytics_pipeline.json` (where the other dashboards are
provisioned), the realm role `analytics-reader` in `rpg` and `rpg-test` (and `TestAccounts.ManagedRoles`),
`tools/dev_stack.sh` (`--no-analytics`; runs it on the host on :5200 when the password is set; `logs analytics`).

**Decided at implement time (raised for review):**
- `review_flags` is a SQL function, not a view: it takes `Analytics:FastGapMs` (150).
- `agg_runs` has no median run length and `agg_encounters` no elite appearances: the 3.6 rows carry no field for them.
- `/live` takes `verified` too (default true), like the areas.
- A take or buy is credited to the source of the latest earlier offer of the same item in the run (else Shop for a buy,
  Other for a take): actions carry no placement column. A choice at a rest stop counts as `unknown`.
- `run_facts` counts a Lost or Abandoned run as verified only when `last_seq > 0`, so F21 agrees with PR 1's empty-abandon rule.
- A `RunEnded` with status Active or Verifying is unsupported content (poison).
- Review rounds: SQLSTATE class 28 (authentication) and `3D000` (no database) count as down too; a park that fails for any
  reason holds the partition (logged as an error), so no exception leaves the loop; the DLQ copy is produced without waiting
  (a delivery report counts a failure); the message-by-message fallback pauses the partitions and polls between messages
  (it stays inside `max.poll.interval.ms`); the refresh-age gauge counts from the start while never refreshed, so the
  stale alert fires; a missing topic's lag reads 0; the `type` label is limited to the known fact types. Deadlocks (class
  40) stay down, as G8 lists them.
- The unit tests build their fact stream in code (`Infrastructure/FactStream.cs`, `Scenario.cs`); the golden stream is a real
  capture (below). Leaderboards and `player_streaks` stay in PR 3.
- The e2e checks read the analytics database's views and tables (`.analytics-sql`) rather than the HTTP read API, whose
  every route `ReadApiTests` covers against the same views: a bash harness has no analytics-reader token.

**Godot step (2026-12-05, after the user's OK).**
- `client-godot/tests/game/test_floor_digest.gd` (G15, 6.1): `floor_digest()` keeps `chapter` and per room a numeric `cell`,
  `kind`, `encounter` and `event`; it writes `client-godot/tests/fixtures/golden/game/floor_digest.json`, which
  `AnalyticsContractTests.TheGodotFloorDigest_HasTheKeysAnalyticsReads` reads the way `FactProjector.Floor` does.
- `tools/e2e.sh`: `#! analytics`, `.analytics-sql`, `facts.jsonl`, the control actions `analytics-stop` / `analytics-start`
  (spec `dev-tools` E2).
- Scenario `analytics` (6.4): one player; the titan's run with a tampered battle (rolled back, rebuilt, Won, its boss paid)
  while Analytics is stopped (F6: the run verifies and pays, the facts wait), Analytics started again, a medic alone who dies
  on floor 0 (Lost), a knight's run abandoned at once. Its `.analytics-sql` checks the three runs, the rollback, the
  verified split, floors and rooms, the aggregates, nothing parked and F21. `outbox_kafka_down` runs Analytics too (the
  Kafka-down variant): the run lands in the views once the broker is back.
- **The golden stream** `tests/fixtures/analytics/stream-1.jsonl` is that scenario's `facts.jsonl` (80 facts: 30 accepted
  actions of which 3 were voided by the rollback, 27 verified, 3 `RunVerified`), and `stream-1.expected.json` its views
  (written with `RPG_WRITE_GOLDENS=1` and reviewed: 3 verified runs Won / Lost / Abandoned, 8 titan and 4 medic moves equal to
  the `partyMoves` of their `RunVerified`, 7 live battles). `GoldenStreamTests`: the expected views, three shuffled orders
  (F8), and F21 on the real stream.
- **Found by the scenario, fixed on the Runs side in PRs of their own, merged before this one (user, 2026-12-05):** a real
  Lost run never became a verified run. The client sends a death's `end` with its actions and no snapshot, so no step
  covered it and `verified_seq` stopped short of `last_seq`; PR 1's worker tests had modelled a Lost end covered by a step.
  #113 covered such an end when the replayed state at the checkpoint before it was Lost, which left event and field deaths
  unverified. The follow-up fix replaced that: every queued `end` closes a final step from the last checkpoint, and the
  step that reaches a Lost run's end covers it only when the verifier's replay ended the run Lost (spec `run-verify` 2.6),
  so battle, event and field deaths are verified alike and the verified split has no death bias. The upload counts
  `rpg_genesis_claims_total` only when seq 1 arrived (`AppendResult.AnchorStored`).
- **The abandoned flag (G16) is not dodged by that fix (user, 2026-12-05):** the flag counts by status, and a player could
  already send `end` Lost at a checkpoint before it; now such an end is rejected. The flag stays as it is.
- `tools/lost_runs_report.sh [days]` counts Lost runs by verification state (verified, still verifying, an unverified tail by
  the action before the end). Lost runs started after the fix show no unverified tail; older dev runs stay unverified.
- **PR 1 left 14 e2e scenarios failing:** fixed in #113. Their check that the outbox holds only step
  jobs now allows the fact topics, and `outbox_kafka_down` counts step jobs only.

**Tests** (`tests/Rpg.Analytics.Tests`, 33): `GoldenStreamTests` (3, above); `ProjectionTests` (expected aggregates in both splits, F21 agreement, five
shuffles of the stream, all 720 orders of a short run, G19 both ways, duplicates in and across batches, live tiles after a
redelivery and a rebuild, review-flag order, unknown and unused types, poison, the classification table);
`ConsumerTests` (a group starting late reads everything and a redelivery and a rebuild are identical; poison parks with the
DLQ copy and redrive; a down failure pauses and holds without parking; the real database paused (F7) with readiness 503;
a rebalance while a batch is held; the refresher's lock taken over after `pg_terminate_backend` (G20, F16); the lag gauge);
`ReadApiTests` (every area through `AnalyticsClient`, `asOf`, windows, limit, 400s, 401, 403 1302, 404, flags for
ops-admin). `AnalyticsContractTests` (goldens, area names) and `RealmFileTests` (the role) in `Rpg.Contracts.Tests`.

## 11. As built: PR 3, boards and backfill (2026-12-06, `feat/game-analytics-boards`)

**The backfill was removed on 2026-12-15** (G12; spec `data-retention` deviation 12). The boards stay.

**Code.** `src/Rpg.Contracts/Analytics/Analytics.cs`: `LeaderboardBoards` (the four names and the `all` scope, pinned by a
test), `LeaderboardResponse`, `LeaderboardEntry` (3.6), and `BackfillStatus` / `BackfillStates` for the API's backfill
endpoint (goldens `analytics-leaderboard.json`, `analytics-backfill.json`). `src/Rpg.Client/AnalyticsClient.cs`:
`GetLeaderboardAsync`. `src/Rpg.Analytics`:
- `Migrations/0003_leaderboards.sql`: the plain view `player_streaks` (3.5, G17: gaps and islands over `run_facts` by
  `started_at`; a win is a run with a `RunVerified` Won in `verified_runs`, as the other boards read; every other run ends
  an island; runs whose `RunStarted` has not arrived wait), the table `known_characters` (the scopes, below) and an index on
  `verified_runs (player_id)`. `run_facts` is PR 2's, unchanged.
- `Leaderboards.cs`: Postgres decides (`EntriesAsync`: one query per board over `verified_runs` and `player_streaks`, per
  scope `all` and each character of the party, best first); `FactProjector` collects what a transaction touched
  (`LeaderboardTouches`: each newly processed `RunVerified`, and the players of every newly processed `RunStarted`, `RunEnded`
  and `RunVerified`); after the commit and before the offsets (2.1) it reads the board values and writes them to Redis:
  `ZADD LT` for fewest-moves, deepest-floor and clears (every board is stored lower-is-better, below), a plain `ZADD` for
  streak (3.7). The redrive does the same. `ViewRefresher` rebuilds every board after each refresh (one replica, under its
  lock): a temporary key, then `RENAME`. A read on a missing key rebuilds that board first (F4).
- `AnalyticsRedis.cs` (the multiplexer, background connect, as the API's), `AnalyticsRedisCheck` (readiness Degraded, never
  Unhealthy), `GET /api/v1/analytics/leaderboards/{board}?scope=&limit=` for any signed-in player (404 unknown board, 400 an
  unknown scope or a limit outside 1 to `Analytics:LeaderboardSize`), options `Analytics:LeaderboardSize` (100),
  `Analytics:LeaderboardTtl` (1 day) and `Analytics:RedisKeyPrefix` (`analytics:`), the counter
  `rpg_analytics_redis_errors_total{op}` with `op` = `write`, `rebuild` or `read`.
`src/Rpg.Verification`: `RunFacts.BackfillRunAsync` (3.2a, below), its writers now report whether they wrote a row,
`FactIds.BackfillActionsRow` / `BackfillVerifiedRow`. `src/Rpg.GameServerApi`: `Ops/FactBackfill.cs` (`FactBackfill`, a
`BackgroundService` on every instance; `BackfillOptions` = section `Backfill` of 3.8 plus `Enabled` and `IdlePoll` (5 s);
`BackfillEndpoints`: `POST` (`?force=true` refused since `data-retention` DR4) and `GET /api/v1/admin/analytics/backfill`, `ops-admin`), migration
`0017_fact_backfill.sql` (one row: state, last run id, counts, paused, times). `tools/analytics_rebuild.sh` (2.5). Compose:
`redpanda-console` (v3.15.0) under `observability` on 127.0.0.1:8088 (G21); the `analytics` service gets
`ConnectionStrings__Redis` and waits for Redis. `tools/e2e.sh` and `tools/dev_stack.sh` give each Analytics instance its own
`Analytics__RedisKeyPrefix` (the scenario's prefix, or `DEV_STACK_DB`), as the tests do. Roadmap: the Redis plan's
live-counters row is gone and the leaderboards row names the four boards.

**Decisions (user, 2026-12-06):**
- **Scores and ties.** Every board is stored so that a lower score is better and read ascending: the score is the value
  (negated on deepest-floor, clears and streak) plus `t` = unix seconds / 10^10, so a tie goes to the entry achieved in the
  earlier second (G17 asks it of fewest-moves; every board follows it). Entries of the same value in the same second share
  a score: Redis orders those by member (`{player}:{run}` or `{player}`), and Postgres orders by the same keys (value, whole
  second, player id, run id), so a board reads the same whether Redis is up or down. Exact while a value stays below 10^5.
  Clears and streak entries are dated by their run's verified time (clears: the latest win; streak: the streak's last win).
- **The ranking comes from Redis; run ids and times from Postgres.** The `clears` and `streak` members are player ids
  (3.7), so a read takes the page's members from the sorted set and reads their details in one query. A member Postgres no
  longer knows is left out until the next refresh.
- **Redis unavailable:** a board is served from Postgres alone (counted `op=read`), and writes are skipped (`op=write`;
  the next refresh rebuilds).
- **`limit` above `Analytics:LeaderboardSize` is a 400** (a board holds no more), never capped silently.
- **Scopes:** `all`, or a character that was ever in a party: `known_characters`, filled by the projector from
  `RunStarted` and `RunVerified` (whichever arrives first). Analytics has no content catalog; anything else is a 400, so a
  made-up scope never reaches a board query or a Redis key.
- **A TTL on every board key** (`Analytics:LeaderboardTtl`, 1 day), set on the temporary key before the `RENAME` (which
  carries it over), so each rebuild renews it. It removes a board whose scope no longer has entries in Postgres (a rebuilt
  or replaced analytics database), which a rebuild never rewrites. A character removed from the content keeps its board
  while its verified runs exist.
- **Legacy runs** (`legacy`, before run-verify: test data, never verified) were skipped whole by the backfill, so a claimed
  win that was never replayed never reached a consumer. `run_facts` keeps PR 2's rule (a Won run is verified: Runs ends a
  run Won only once the replay verified it up to its end, so its `verified_seq` equals its `last_seq`). The follow-up
  `fix/drop-legacy-runs` removed legacy runs and every code path for them, and this skip with them
  (`run-verify` decision 14).
- **The backfill's own outbox row ids** (`backfill-actions:{run}:{epoch}:{firstSeq}`, `backfill-verified:{run}:{from}:{to}`):
  a backfill row with the live naming could collide with a live row holding other actions and be skipped whole by the
  conflict skip. The messages inside carry the live ids (3.2a allows it). The row ids are deterministic (the cutoff is
  fixed), so a rerun over the same tables inserts nothing; it would publish again only rows deleted from the outbox
  (retention, 7b) or rows whose boundaries moved because a later rollback voided an action before the cutoff, and those
  messages keep their live ids, so consumers drop them as duplicates.
- **The job:** `POST` starts it, or resumes it after a restart (running: no change); on a finished job it answers 409 with
  the status, ~~and `?force=true` runs it again from the first run (writing only what is missing, above)~~ (since spec
  `data-retention` DR4 `?force=true` is refused with 400: sent outbox rows are deleted, so a rerun would send every fact again). Each batch holds
  the job row `FOR UPDATE SKIP LOCKED` and commits its facts with its progress, so instances never run the same batch and a
  restart resumes after the last run. The job waits (Throttled, status Paused) until the cutover plus its margin has passed:
  the margin covers old-build instances that still accept uploads without facts.
- **Backfill times:** `occurred-at` is the backfill's time; a backfilled `ActionVerified.VerifiedAt` is too (no per-action
  verify time is stored); `RunVerified.VerifiedAt` is the run's last verified step (`run_steps.verified_at`), else its
  `ended_at`, so old runs keep their place on the boards. `PrefixAdvanced` carries the run's current epoch: for a run rolled
  back after its last advance, it arrives twice under two ids (the projection keeps the highest prefix; accepted).
- **Review fixes:** a write goes only into a board that exists (a Lua script: `EXISTS`, then `ZADD`), since after a flush or
  an eviction it would otherwise create a board holding only the batch's entries; a missing board is rebuilt whole by the
  next read. The board values are read after the projection commits, outside its transaction, so a failing board query is
  logged and never fails, holds or parks a fact. An empty board has no sorted set, so a marker `{board key}:empty` (TTL one
  refresh interval) keeps its reads off Postgres; a write into the scope or a rebuild with entries removes it.
- **Accepted limits:** a write racing a rebuild (read from Postgres, then `RENAME`) can be lost until the next refresh; a
  stale scope's board stays until its TTL expires.
- **Later:** a Grafana panel for `rpg_analytics_redis_errors_total` (the counter is exported).
- **CLAUDE.md:** this slice changes four rows of the "Current state" table (API, Analytics, tests, compose), an exception
  to the one-row rule accepted by the user.

**Tests.** `tests/Rpg.Analytics.Tests/LeaderboardTests.cs` (29): each board from the scenario stream (only verified runs;
fewest-moves equals the live party moves and leaves the voided battle out; a run counts under each character; clears once
after a redelivery), the writes on consume into a board that exists, a missing board not created by a write and rebuilt
on read, a `RunVerified` alone, on every board a tie to the earlier entry and a same-second tie to the lower player id,
each from Redis and from Postgres, ordering, F4 (Redis keys deleted: every board rebuilt identical; a wrong and a missing
entry corrected by the next refresh), Redis down (served from Postgres, projection unaffected), the streak rules of 6.3
(W W L W W W → 3, abandon and Rejected break, pending W W [P] W → 2, then 4 or 2, a `RunEnded` Won without its `RunVerified`
no streak win yet but in the verified split at once, a character scope, a late loss splitting a joined streak with the
board following on consume, and four orders of a twelve-run stream equal to the in-order result), the endpoint's access,
limit and scope checks, and the score encoding. `tests/Rpg.GameServerApi.Tests/BackfillTests.cs` (9): ops-admin only; over
runs the live path told (a rollback, an abandon by a new start, a Lost end) the backfill writes exactly the live messages
and the rollback, each action with its live epoch, a `POST` on the finished job is a 409, and a forced rerun inserts
nothing (F15); only runs and actions before the cutover; a verified run's verified facts dated by its step, nothing for a
legacy run; the throttle by age and by count; the wait for the cutover margin; `SKIP LOCKED` between instances.
`AnalyticsContractTests`: the two goldens and the board names. `MigrationTests` lists `fact_backfill`.
`tools/analytics_rebuild.sh` was run against the local stack on a throwaway `DEV_STACK_DB` (database recreated, group
reset, board keys deleted).
