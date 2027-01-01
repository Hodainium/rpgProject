# Spec: economy-split (slice 4h): Economy as its own service, payouts from verified facts, stateless verifiers

Status: **draft for review (2026-12-06), revised the same day** (user: a synchronous run start with Economy as a hard
dependency, the client blocks dusting a running pool, one final fact per run, Kafka transactions for the stateless
worker; every question answered). Built first in the order of 2026-12-06
(user: 4h whole, then 4j `challenges`, then 4e `player-inbox`). Design intent: `specs/design/target-architecture.md`
sections 4, 5, 7 and 9; roadmap entry 4h. Builds on 4i `kafka-jobs` (the job transport), 4b `game-analytics` (the fact
topics, the outbox-to-Kafka path, the consumer loop, `run.verified`: G22), 4f `player-auth` (Keycloak tokens), and the
economy specs it moves without changing their rules: `economy-rewards`, `economy-challenges`, `run-verify` 2.5,
`card-collection`, `pack-shop`, `account-session`.

**The slice is large, so it ships as six pull requests** (section 7), each green on both suites on its own and each
leaving the system working: (1) shared hosting, behaviour-neutral; (2) stateless verifiers and `verify.verdicts`; (3)
payouts from verified facts and one final fact per run, still inside the monolith's database; (4) the Economy service,
its own database and the run-start call; (5) economy facts on Kafka; (6) the contract step (Runs drops the economy
tables) and the measurement. One risk at a time: the transport and code moves first, the payout semantics second, the
database boundary third.

> **Replaced by `specs/remove-run-lock.md` (7e2, 2027-01-01):** E8 (the dust lock, its orphan check and consumer `rpg-economy-locks`), E18 (the client's block) and the lock half of
> E7 are gone, with `run_locks`, Runs' `GET /internal/v1/runs/{runId}`, the client `rpg-economy` and the role `runs-status`. The run-start call
> stays and stores nothing. What follows describes the lock as it was built.

## 0. Decisions

Rows marked **⚠ deviation** differ from `specs/design/target-architecture.md`, an earlier spec or the roadmap text; the user agreed to
them on 2026-12-06 (section 8).

| # | Decision | Chosen | Why |
|---|---|---|---|
| E1 | Service shape | **A new ASP.NET Core 10 service `src/Rpg.EconomyApi` on :5400** (endpoints, seeders, consumer, internal API, outbox relay) over the existing domain library `src/Rpg.Economy`, with **its own Postgres 16 container `economy-postgres`**, database `rpg_economy`, compose profile `economy`. It never connects to the Runs database, and Runs never connects to it | The premise of the target architecture: one team per service, each with its own data. Same template as Analytics (:5200) and Challenges (:5300, 4j). |
| E2 | How the game reaches Economy | **Through the API: `Rpg.GameServerApi` forwards the economy paths to the service with YARP** (`/api/v1/wallet`, `/api/v1/cards/**`, `/api/v1/packs/**`, `/api/v1/account/**`, `/api/v1/admin/reward-rules/**`, `/api/v1/admin/reward-cycles/**`, `/api/v1/admin/cards/**`, `/api/v1/admin/packs/**`). The bearer token is forwarded unchanged and Economy validates it itself (`Rpg.Hosting` `PlayerAuth`). Economy unreachable → 503 `errorCode` 1501 on those paths only | The game keeps one base URL, one token and the API's per-player rate limits. The same choice as Challenges J13, which reuses this proxy. |
| E3 | Payouts | **⚠ deviation. Economy pays only from final facts: a battle's reward is paid when its `ActionVerified` arrives on `run.verified`, which gains the battle's replay facts (`Facts`, `Outcome`). No pending gems, no release, no void.** `PendingGems` and the pending settlement are deleted | A rollback only ever voids the tail **after** the verified prefix (`RunAggregator.RollBackCoreAsync` voids `> verified`), so an action inside the prefix is final (G22, I1-I3). Paying from the verified stream gives the same money at the same moment (today a row is released exactly when the prefix reaches it) with **no compensation and no state machine across a service boundary**: a rolled-back battle never reaches `run.verified`. The cost: the wallet's ledger no longer shows *pending* rows (the game does not read them). |
| E4 | Stateless verifiers: how a worker gets its input | **Claim check.** The job on `verify.steps` stays a small pointer (`VerifyStepJob`, unchanged); the worker fetches the `StepRequest` from Runs over HTTP (`GET /internal/v1/runs/{runId}/steps/{epoch}/{stepNo}/input`), runs Godot, and **publishes the result on `verify.verdicts`**. The worker has no Postgres and no Redis | Target-architecture 4 says "Runs builds the `StepRequest` and puts it on the job". It cannot be built at upload time: a step's start is the *verifier's own* end state of the previous step when it exists (hash-id-lists H12) and step 1 starts from the genesis snapshot the genesis job writes, so the input is only known when the job runs. Runs still builds it (the same code, moved); the worker asks at run time. **Considered: carry the request in the job** (forces Runs to delay jobs until their inputs exist, and loses H12's verified start), **the relay builds it at publish time** (puts run logic in the relay). |
| E5 | Applying verdicts | **Runs consumes `verify.verdicts` (group `rpg-runs-verdicts`, keyed by run id) and applies each in one transaction**: the guarded step update (`WHERE status = 'Pending'`), the battle verdicts, the genesis or verified snapshot, `RunAggregator`, the run facts, then the Redis invalidations; idempotent by step (the guard) | Verdicts change run state (the stairs gate 1107, rollback epochs, a win becoming Won) and only Runs may decide those (target-architecture 4). Keyed by run so one run's verdicts are applied by one consumer at a time; order still does not matter (the aggregator accepts any order). |
| E6 | Exactly once, worker side | **⚠ deviation (spec `kafka-jobs` committed offsets after a Postgres commit; the worker no longer has one). Kafka transactions** (user, 2026-12-06). The stateless worker is consume → produce: **after** Godot finishes it begins a transaction, produces the result to `verify.verdicts` (or the job to its next retry topic, or to `verify.steps.dlq` with the dead-letter result), adds the job's offset with `SendOffsetsToTransaction` and the consumer's group metadata, and commits. `RetryRelay` (retry topics → `verify.steps`) does the same. One transactional producer per worker process, `transactional.id` = `verifier-{workerId}`; finished slots commit one after another through it. **Every consumer of these topics reads `isolation.level = read_committed`** (pinned in config, not left to the default). **Runs keeps its step guard** | The textbook case for Kafka's exactly-once: read from Kafka, write to Kafka, commit the input offset in the same transaction, so a crash between publish and commit can no longer show a verdict twice, and a zombie worker of an older group generation is fenced by the coordinator. The transaction is short (opened after the replay, milliseconds against seconds of Godot). It covers Kafka to Kafka only: Runs writes the verdict into Postgres, which no Kafka transaction can include, so the guard (`WHERE status = 'Pending'`) stays as the idempotent-consumer pattern at that boundary. One pattern per boundary: the outbox for Postgres → Kafka, transactions for Kafka → Kafka, idempotent consumers for Kafka → Postgres. **Dead-letter copies (user 2026-12-07, PR 3 review):** a fact consumer (`FactConsumerHost`: Analytics, Runs' verdicts, Economy's payouts) parks a message in its own table in the same transaction as its offset handling and also copies it to its `.dlq` topic directly, not through the outbox. That is not a publication: the parked row is the record, the copy is for inspection only and may be lost or duplicated, and every redrive and every alert reads the parked tables (`parked_events`, `parked_verdicts`, `economy_parked_events`, open dead-lettered `run_steps`), never a `.dlq` topic. **Spike first (PR 2):** prove on the pinned Redpanda and `Confluent.Kafka` versions that offsets sent with group metadata commit and abort with the transaction and that a fenced producer is refused; if not, the worker falls back to at-least-once with the guard, which is already correct. |
| E7 | Run start | **Synchronous: Economy is a hard dependency of starting a server run** (user, 2026-12-06). Runs calls `POST /internal/v1/accounts/{playerId}/run-start` with the new run id, the session and the party **before it inserts the run**. In one Economy transaction under its account lock: the session fence (1412), the ownership check (1409), the card pool snapshot, and **the run lock** (`run_locks`, E8). Runs then commits its run with that pool. Timeout 3 s, behind a circuit breaker | Target-architecture 5: a synchronous call when the answer decides the request. Ownership is a **precondition** of the run (it decides the party, the item pool the floors are generated from and the pool the verifier replays against), not a consequence, so it is answered before the run exists; the consequences (payouts) stay asynchronous. **Considered and dropped the same day: an optimistic start confirmed later by Economy** (no dependency, but a client-claimed pool, confirm and refuse facts back to Runs, final facts held until confirmation, end-before-start tombstones and runs rejected several floors in). |
| E8 | The dust lock (**removed by 7e2**) | **⚠ deviation (target-architecture 7 offered a fact-driven view or a call per dust). Taken by the run-start call (E7) in its transaction, released by that run's `RunEnded`** from `run.facts` (only when the run id matches). A dust of a card acquired at or before the lock's time is refused 1403 naming the run, as today. **Orphans:** if Runs fails after Economy answered, the lock names a run that does not exist. **One lock per run** (user 2026-12-07, PR 4b; was one per player): a start adds its run's lock and never replaces another, so a start Runs never wrote leaves the previous run's lock holding; a card acquired at or before any open lock is held (the newest open lock is the run named). A lock whose `RunStarted` has not arrived within **2 minutes** (`Runs:OrphanAfter`; 10 until user 2026-12-07) is **checked on demand** when a dust meets it: `GET /internal/v1/runs/{runId}` on Runs, 404 → the lock is dropped and the dust goes on; Runs unreachable → the dust is refused 503 1501 (the safe side: a 1403 would name a run that may not exist). Younger, it holds (1403): its run may still be committing. The grace is safe by construction: **Runs bounds its start transaction** by `Economy:RunWriteTimeout` (20 s) once Economy has answered; past it the transaction is cancelled, nothing is written and the start is 503 1501, so no run can commit after its lock is dropped. Only *unconfirmed* locks are dropped on a 404 (a confirmed lock's run exists). **A run that just ended** (user 2026-12-07, PR 4b): every other open lock that would refuse a dust is asked about the same way and released early only when Runs reports a status of `RunEndedStatuses` (the one list Runs writes `RunEnded` from, in `Rpg.Contracts`), so Cancel run then the same dust goes through before the run's `RunEnded` has come through Kafka; that late fact is then a no-op (the lock's run id matches, it is already released); Runs unreachable keeps the lock (the usual 1403); counted in `rpg_economy_orphan_checks_total` as `released_ended` / `ended_check_kept` / `ended_check_unavailable` | Economy orders one account's actions under its account lock, so a dust and a start are ordered there: dust first → the card leaves the pool; start first → the card is locked. **No window at the start.** A late `RunEnded` only keeps the lock longer (the safe direction). **Accepted (4b):** after a start Runs never wrote, the orphan lock is the newest, so for up to 2 minutes the collection names a run Runs does not have (a cancel of it is 404) and the cards stay locked until a dust's check drops it: over-locking, never under-locking. Released rows are kept (pruning with 7b). The on-demand check replaces the first draft's background sweeper: the rare case is handled where it matters, with no periodic calls. |
| E9 | Economy down | **Server run starts are refused: 503, `errorCode` 1501, `Retry-After: 5`**, fast once the circuit breaker is open. **Runs already in progress keep playing, uploading and verifying**; their payouts wait and catch up. The game offers its existing **Go offline** (a local run, nothing rewarded). Card, pack and wallet screens answer 503 1501 (E2) | The user's choice. The outage cost is stated plainly: new server runs wait for Economy; play in progress does not. A core-classes-only run was considered (target-architecture 11) and not chosen: a second pool rule and client mode for an outage case. |
| E10 | Run abandon's session fence | **Runs calls `POST /internal/v1/accounts/{playerId}/fence` (session only) before it abandons.** Economy down → 503 1501. **Known race, documented:** the check and the abandon are two transactions in two services, so a session replaced in that window (milliseconds) lets the stale device's abandon through; nothing is paid or lost | The session belongs to Economy (account-session). Runs never reads Economy's facts, so the dependency stays one-way: Runs calls Economy, Economy reads Runs' facts. Today one lock closes the window; closing it across services would need a lease or 2PC, not worth it for this case. |
| E11 | Service-to-service auth | **Keycloak client credentials.** Confidential clients `rpg-runs` (role `economy-internal`), `rpg-economy` (role `runs-internal`, E8's check) and `rpg-verifier` (role `runs-internal`, E4) in realm `rpg`; `/internal/**` requires the role; the proxy never forwards `/internal/**` | Tokens checked locally against the JWKS, as for players (4f). No shared secrets in config besides each client's own. |
| E12 | Moving the data | **Expand, copy, contract.** PR 4 creates the Economy database and a one-time copy command (`Rpg.EconomyApi --copy-from <runs connection>`), run at the cutover with the API and workers stopped; it refuses a non-empty target. PR 6 drops the economy tables from the Runs database (migration `0023`; 0022 went to PR 5's outbox index), **guarded** (user, 2026-12-07): 0023 runs by itself at the API's start and its drop cannot be undone, so it refuses (SQLSTATE `RPG01`, and the API stops with the hint) while anything it drops that Economy would not seed again has rows (every player table, `players.account_session` other than 0, the challenge resets, rule and rate versions not written by the seeders) and no `economy_copy_marker` row confirms Economy's copy, or an operator's decision to discard (`Rpg.EconomyApi --mark-discarded --yes-discard <the Runs database's name>`). The copy writes the marker after its commit; `Rpg.EconomyApi --mark-copied` writes it for a database copied before the marker existed, once Runs still matches Economy's `economy_cutover` record (every copied table's count with the copy's filters, and the gems, dust and ledger sums; `players` and the run locks left out). The marker's table is **a one-time cutover tool's, created in Runs by the copy command**, not by a Runs migration. Empty tables need no marker | The pattern of run-verify decision 14 (the legacy column): every PR deploys on its own, and nothing is dropped before the new home has been running. A stop-the-world cutover is fine for a demo; the spec says so instead of pretending to an online migration. |
| E13 | What stays in Runs | **`players` (id and display name), runs, floors, actions, battle sessions, steps, rollbacks, its outbox, the fact backfill.** `players.account_session` moves to Economy's `accounts` | Each table has one owner (target-architecture 4). |
| E14 | Shared code (Challenges J14) | **`Rpg.Hosting` gains `FactConsumerHost<THandler>`** (4b's loop: batching, `FactFailure.Classify`, pause on down, retry, parking, redrive) **and the outbox** (`OutboxRelay`, `OutboxStore`, the Kafka sink, the writer from `Rpg.Verification/Outbox.cs`), each configured per service (table name, consumer group, topics, parking topic). Analytics, Runs and Economy use them; Challenges will | Two outboxes and four consumers would otherwise be copies of the hardest code in the backend. PR 1 is behaviour-neutral: the Analytics and API suites pass unchanged. |
| E15 | Economy facts | **Topic `economy.facts`** keyed by account, through Economy's own outbox in the transaction of each change: `GemsCredited`, `PackBought`, `PackOpened`, `PackRefunded`, `CardDusted`, `CardCrafted`, `PlayerSessionStarted`. No consumer in this slice (the Inbox in 4e, Analytics' pack and dust figures later). **`GemsVoided` is not built** (E3: nothing is voided any more) | Target-architecture 5's list, minus the one fact E3 removes. Each fact comes from the service that owns it (target-architecture 2). |
| E16 | Where the run-side code goes | **`RunAggregator` and `RunVerifyOptions` move from `Rpg.Economy` to `Rpg.GameServerApi/Runs/`; `StepStore.BuildAsync` and the verdict writes move to `Rpg.GameServerApi/Runs/Steps/`.** `Rpg.Economy` keeps only economy code; `Rpg.Verification` keeps what the API and the worker still share (topics, Kafka settings, `StoredBattle`) | The aggregator is run authority that lived in the economy module because settlement and the prefix shared a transaction; E3 ends that. |
| E17 | Redis | *(Replaced 2026-12-26 by `read-optimization` RS1, RS3: Economy has its own Redis, for the catalogs only.)* **Economy keeps its caches in the same Redis container under the prefix `economy:`** (the catalog `economy:catalog:*`, the wallet `economy:wallet:{playerId}`, 60 s TTL as today). The verifier's verdict and run-summary invalidations move to Runs' verdict consumer | Redis is a cache, never the source of correctness (root `CLAUDE.md`); a separate container per service adds nothing to the demo. The prefix keeps the boundary visible and splittable. |
| E18 | Dusting a card the active run uses (**removed by 7e2**) | **The client blocks it:** on the collection screen, a card in the active run's pool (the pool the run start returned) shows the existing "in a run" lock and its Dust button is disabled; the existing pop-up offers to cancel the run. It holds offline and with Economy down. **The server stays the authority** (E8) | The user's choice (2026-12-06). Saves a pointless round trip and a 1403 for an honest player; a dust that reaches the server is still checked. |
| E19 | One final fact per run | **Every run that ends gets exactly one final fact on `run.verified`: `RunVerified` or the new `RunRejected`** (reason `Replay` or `Operator`). Runs writes it through a guarded column (`UPDATE runs SET final_fact = $2 WHERE final_fact IS NULL`), so it is written once whatever path gets there first. A run whose step is dead-lettered stays undecided until it is redriven or an operator rejects it (`POST /api/v1/admin/runs/{id}/reject`, `ops-admin`, new). Runs left Active for good get no final fact until the next start abandons them. **The startup backfill of `RunRejected` for runs rejected before PR 3 (`FinalFactBackfill`, table `final_fact_backfill`) was removed** (user 2026-12-15, spec `data-retention` deviation 12, migration 0027) | The user's choice (2026-12-06). Consumers of `run.verified` (Economy, Challenges, Analytics' boards) can close a run on its one final fact instead of combining `RunEnded` statuses (G19). Verified facts stay final (I3: a verified run is never rejected). |

## 1. Purpose & enterprise mapping

**What the feature does.** It finishes the target architecture's split for the money side. Wallets, gem and dust
ledgers, reward rules and cycles, completion marks, the card catalog and collection, packs, pity, pack refunds and the
account session move out of the run database into an Economy service with its own database and outbox. A run start asks
Economy for the account's cards and locks them; a verified battle pays out because Economy consumes the fact that it was
verified, not because the verifier wrote to the wallet. The verifier workers become stateless: they read a job, fetch its
input from Runs, replay in Godot and publish a verdict; Runs applies it. Players see no change, except that a card used
by the active run can no longer be dusted from the collection screen (E18) and a server run cannot start while Economy is
down (E9).

**Enterprise mapping (what a reviewer should notice):** database per service with an expand-copy-contract migration;
synchronous calls only where the answer decides the request (the run start, with a timeout and a circuit breaker) and
asynchronous facts for every consequence; the transactional outbox on two producers; Kafka transactions where a
worker reads from Kafka and writes to Kafka (exactly-once, zombie fencing); idempotent consumers with
processed-event tables; a consumer that reads only final facts, so no saga or compensation is needed; one terminal fact
per aggregate; the claim-check pattern for job payloads; service-to-service OAuth2 client credentials; an edge proxy
(YARP) that hides topology from the client; consumer lag per group; the acceptance scenarios proven again across the new
boundary; the load test re-run against the 4i baseline.

**Components used:**
- **Runs (`Rpg.GameServerApi`):** the YARP proxy (E2), the internal step-input and run-status endpoints (E4, E8), the
  verdict consumer (E5), the calls to Economy at run start and abandon (E7, E10), `ActionVerified` with battle facts (E3),
  the final facts and the operator reject (E19).
- **Economy (`Rpg.EconomyApi` + `Rpg.Economy`):** every economy endpoint, the seeders (catalog, card economy, reward
  rules), the internal run-start and fence endpoints, the run-facts consumer `rpg-economy-runs` (payouts and lock
  release), its outbox and relay.
- **Verifier worker (`Rpg.VerifierWorker`):** loses `StepStore`, `VerdictStore`, `VerifierRedis` and its connection
  strings; gains an HTTP client to Runs and a producer for `verify.verdicts`.
- **Postgres:** the Runs database (unchanged owner) and the new `economy-postgres`.
- **Kafka (Redpanda):** new `verify.verdicts`, `verify.verdicts.dlq`, `economy.facts`, `economy-runs.dlq`.
- **Redis:** Economy's caches (E17); Runs' invalidations.
- **Keycloak:** three confidential clients and two roles (E11).
- **Prometheus / Grafana:** the new groups' lag, the call, apply and payout histograms (section 5).
- **Godot client:** the dust block (E18); the 1501 at run start uses the existing unavailable path with Go offline.
  **Godot verifier:** no change (`step_main.tscn` reads the same request).

## 2. Sequence flow

### 2.1 A step is verified (PR 2 onward)
```
Upload (unchanged)       Runs tx: actions, run_steps (Pending), outbox row → relay → verify.steps  (VerifyStepJob, key runId:stepNo)
Worker (stateless)       poll verify.steps (one job per partition, paused while Godot runs, as 4i)
                         GET /internal/v1/runs/{runId}/steps/{epoch}/{stepNo}/input     (token: rpg-verifier, role runs-internal)
                           Runs: counts the attempt (run_steps.attempts + 1), builds StepRequest (StepStore.BuildAsync, moved)
                           200 StepRequest │ 425 not ready (genesis pending) → retry tier │ 409 decided/voided → drop │ 404 → drop
                         Godot step_main.tscn --in request → StepVerdict
                         Kafka tx: produce verify.verdicts VerifyStepResult{Kind: Verdict} (key runId)
                                   + SendOffsetsToTransaction(job offset, group metadata) → commit   (E6)
Runs verdict consumer    group rpg-runs-verdicts, via FactConsumerHost
                         one tx: UPDATE run_steps … WHERE status='Pending' (0 rows → duplicate, done)
                                 genesis snapshot / verified_snapshot (H12), battle_sessions verdicts (guarded 'Submitted')
                                 RunAggregator.RunAsync → prefix, floors, rollback, end, run facts and the final fact (outbox)
                         commit; then Redis: battle:session, battle:verdict, run summary, floors (fail open)
```
A job that exhausts its retry tiers is parked on `verify.steps.dlq` as today, and the worker also publishes
`VerifyStepResult{Kind: DeadLettered, Reason}` so Runs records `dead_lettered_at` (the worker can no longer write it).
**Requeue generation** (user, 2026-12-06): `run_steps.requeue_gen` (0 at first) goes up by one at each operator redrive
(`POST /api/v1/admin/steps/redrive`: in one transaction it selects the dead-lettered steps, increments the generation,
clears `dead_lettered_at` and writes a new job through the outbox; the stale-step sweeper writes a lost job again with the
step's own generation). The job carries it (`VerifyStepJob.RequeueGen`) and the result echoes it. A `DeadLettered` result is
applied only `WHERE requeue_gen = $gen` (and while the step is not dead-lettered yet): one of an older generation is a
counted no-op (`stale`), so a copy of the old job still in a retry tier can never re-mark a step the operator just redrove.
Verdicts need no such check: the same input replays to the same verdict, and the step guard drops a second one. A job older
than the step's generation is answered 409 `Pending`/`requeued` by the input endpoint and never runs Godot. Redrive reads
Postgres, never `verify.steps.dlq` (kept for inspection only), so it also brings back the steps Runs dead-letters itself
(`input_error`, `genesis_missing`); a redrive before Runs has applied the result finds nothing to redrive yet.
A step whose epoch is older than the run's is voided by Runs when its input is asked for, and answered 409.

### 2.2 A verified battle pays out (PR 3 in the monolith, PR 4 in Economy)
```
Runs, aggregator tx      the prefix reaches seq S → RunFacts.ActionsVerifiedAsync writes ActionVerified per action;
                         a battle action now carries Facts (from battle_sessions.verdict) and Outcome          (outbox)
relay → run.verified     key account
Economy consumer         group rpg-economy-runs on run.verified + run.facts, via FactConsumerHost
                         ActionVerified with Outcome = Victory and Facts → one tx in Economy's database:
                           economy_processed_events (event id; present → skip)
                           ChallengeSettlement.SettleAsync(pending: false): for each challenge reached and each party
                             character: rule lookup at CycleAt = ReceivedAt (+ dev clock offset), completion_marks
                             (ON CONFLICT DO NOTHING) → wallet_ledger (key mark:{battleId}:{char}:{challenge}) → wallets
                           economy_outbox: GemsCredited per grant (PR 5)
                         commit; offset commit; Redis economy:wallet:{player} deleted
                         RunStarted → run_locks.started_seen_at ; RunEnded → run_locks.ended_at WHERE run_id matches
```
A rollback voids actions after the verified prefix only, so a rolled-back battle never has an `ActionVerified` and is
never paid; its legitimate replay in the new epoch (the same deterministic battle id) pays once when verified. A run's
payouts always come after its start: the lock and the pool exist in Economy before the run exists in Runs.

### 2.3 A run starts (PR 4)
```
Client → API  POST /api/v1/runs {session, party, ruleset, structure}                                     (unchanged)
Runs          runId = UUIDv7 ; if Cards:Enabled:
              POST economy /internal/v1/accounts/{playerId}/run-start {runId, session, characterIds}   (rpg-runs token)
                Economy tx: account advisory lock acct:<id> → fence (1412) → ownership (1409) → pool snapshot
                            → INSERT run_locks(player_id, run_id, locked_at = now) (one per run, E8) → commit
                200 RunPool │ 409 1412 │ 400 1409 │ unreachable / 5xx / 3 s timeout / breaker open → 503 1501, Retry-After 5
              Runs tx (unchanged otherwise): player row lock, abandon the previous Active run, insert run with the pool,
                floor 0, genesis step and job, RunEnded (previous) + RunStarted facts → commit → 201 with the pool
```
Dust (`POST /api/v1/cards/{id}/dust` through the proxy): Economy reads the player's open `run_locks` rows under its account
lock: a card acquired at or before the newest open `locked_at` is refused with 1403 naming the run, as today; an orphan is handled as E8.
The collection's `LockedByRun` reads the same (newest open) row. The client blocks the dust before it is sent (E18).

### 2.4 Abandon (PR 4)
Runs calls `POST /internal/v1/accounts/{playerId}/fence {session}` first (204 or 409 1412; unreachable → 503 1501), then
abandons in its own transaction as today; `RunEnded` releases Economy's lock.

### 2.5 Session start and every card action (PR 4)
Unchanged behaviour, now served by Economy behind the proxy: `POST /api/v1/account/session` bumps
`accounts.account_session` and returns the collection; packs, dust and craft are fenced by it (account-session). PR 5
adds `PlayerSessionStarted`.

### 2.6 Cutover (once, between PR 3 and PR 4 going live)
`tools/dev_stack.sh stop` → `dotnet run --project src/Rpg.EconomyApi -- --copy-from "<runs connection>"` (copies
section 3.5's tables, verifies row counts and sums of `wallets.gems`, `wallets.dust`, `wallet_ledger.delta`, writes a
`run_locks` row for each Active or Verifying run with its `started_at` and `started_seen_at` set, and writes
`economy_cutover`) → start everything with the proxy on. The Runs copies stay, unread, until PR 6.

## 3. Data contracts

### 3.1 Additive fact fields and the final fact (`src/Rpg.Contracts/Facts/Facts.cs`; schema versions unchanged, G11)
```csharp
// ActionVerified gains (omitted when null; set only on battle actions whose battle has a verdict):
//   BattleFacts? Facts = null        // the stored replay facts (BossIds, PartyCharacterIds, Completions; 4j adds Kills)
//   BattleOutcome? Outcome = null    // Victory │ Defeat │ … from the stored verdict

/// <summary>v1, on run.verified (E19). The run's one final fact when it is not verified. Final.</summary>
/// <param name="Reason">Replay (a 2002 verdict ended it) │ Operator.</param>
public sealed record RunRejected(string Reason, int LastVerifiedSeq, DateTimeOffset StartedAt, DateTimeOffset RejectedAt);
```
`FactTypes` gains `RunRejected` (topic `run.verified`, id `run-rejected:{runId}`). Challenges (spec `challenges` 3.1)
adds `Milestones` and `RunStartedAt` to `ActionVerified` later; `Facts` is the field it already names, defined here
first. The committed JSON Schemas are regenerated; the registry check proves BACKWARD compatibility. The cycle time stays
the battle's server receipt: `ActionVerified.ReceivedAt` equals `battle_sessions.submitted_at` (both are the upload's
`now`; a Runs test pins it).

### 3.2 Verification results (`src/Rpg.Contracts/Runs/RunSteps.cs`, `Battle/VerifyTopics.cs`)
```csharp
public static class VerifyTopics
{
    // existing: Steps, retry tiers, DeadLetter …
    public const string Verdicts = "verify.verdicts";             // NEW: key runId
    public const string VerdictsDeadLetter = "verify.verdicts.dlq"; // NEW: Runs' parked results
}

public enum StepResultKind { Verdict, DeadLettered }

/// <summary>The message value on verify.verdicts (spec economy-split E5). Idempotent by (RunId, Epoch, StepNo).</summary>
/// <param name="Attempt">The job's attempt as the retry headers carry it (1-based).</param>
/// <param name="Verdict">Set when Kind = Verdict: what step_main returned, unchanged.</param>
/// <param name="DeadLetterReason">Set when Kind = DeadLettered.</param>
public sealed record VerifyStepResult(Guid RunId, int Epoch, int StepNo, int Attempt, StepResultKind Kind,
    StepVerdict? Verdict, string? DeadLetterReason, string WorkerId, DateTimeOffset At, int RequeueGen = 0);
```
`StepRequest` is unchanged; `VerifyStepJob` and `VerifyStepResult` gain `int RequeueGen = 0` (2.1; left out of the JSON at 0,
so a job written before the change reads as generation 0). Headers on `verify.verdicts`: `message-id` (UUIDv5 of
`runId:epoch:stepNo:kind:gen`: two copies of one result share it, a redriven job's result gets a new one; never the attempt
or the time), `traceparent` (the job's trace continues), `schema-version` 1.

### 3.3 Internal contracts (`src/Rpg.Contracts/Internal/`, service to service, never the game client)
```csharp
namespace Rpg.Contracts.Internal;

/// <summary>POST /internal/v1/accounts/{playerId}/run-start (Economy; role economy-internal). E7.
/// Idempotent by RunId: a retry with the same run id returns the same pool.</summary>
public sealed record RunStartCheckRequest(Guid RunId, long Session, IReadOnlyList<string> CharacterIds,
    string? DisplayName = null);   // the token's name, for Economy's account row (E13; built in 4a)
// 200 (built in 4a; no RunPool record existed in the contracts):
public sealed record RunStartCheckResponse(Guid RunId, IReadOnlyList<string>? UnlockedCharacterIds,
    IReadOnlyList<string>? CardPool, DateTimeOffset LockedAt);   // both lists null: no catalog yet
// │ 409 1412 (extension currentSession) │ 400 1409 │ 503 1501 while the catalog is still being seeded │ 403 1306

/// <summary>POST /internal/v1/accounts/{playerId}/fence (Economy; role economy-internal). E10. 204 │ 409 1412.</summary>
public sealed record SessionFenceRequest(long Session);

/// <summary>GET /internal/v1/runs/{runId} (Runs; role runs-status). E8's orphan check. 404 when the run does not exist.</summary>
public sealed record RunStatusResponse(Guid RunId, Guid PlayerId, RunStatus Status, DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt);

// GET /internal/v1/runs/{runId}/steps/{epoch}/{stepNo}/input (Runs; role runs-internal). E4.
// 200: Rpg.Contracts.Runs.StepRequest (existing) │ 425 not ready │ 409 {status} decided or voided │ 404
// POST /api/v1/admin/runs/{runId}/reject {reason} (Runs; ops-admin). E19. 204 │ 409 already final │ 404
```
`ApiErrors` gains `ServiceUnavailable = 1501` (503 + `Retry-After`: a service the request needs is down; E2, E9, E10) and
(built in 4a) `EconomyInternalRequired = 1306` (403: an Economy `/internal/**` call without the `economy-internal` role; 1305
stays Runs': `runs-internal` for step inputs, `runs-status` for the run-status read, review 4a), and `RunStartSuperseded = 1414`. Runs' 404 on `GET /internal/v1/runs/{runId}` is a problem whose `runId` extension names the run,
so Economy tells it from a bare 404 (a wrong address), which never drops a lock.

### 3.4 Economy facts (`src/Rpg.Contracts/Facts/EconomyFacts.cs`, PR 5)
```csharp
public static class EconomyFactTopics { public const string EconomyFacts = "economy.facts"; }
// Types (also a metric label): GemsCredited, PackBought, PackOpened, PackRefunded, CardDusted, CardCrafted, PlayerSessionStarted.
// Envelope: the existing FactEnvelope<T>; RunId = Guid.Empty for facts not about a run. Ids: UUIDv5 of the change's own
// idempotency key (the ledger row's key, the account request's key), so a retried change writes the same fact once.

// AccountVersion (PR 5 review): wallets.account_version after the change (one up on every wallet change); every *After field is
// "as of this version", so a consumer drops a fact older than the newest it has seen (a redriven fact arrives after newer ones).
public sealed record GemsCredited(int Amount, long BalanceAfter, string Reason, string? ChallengeId, string? CharacterId,
    string? BattleId, string? CycleKey, int? RuleVersion, long AccountVersion);
    // Reason: completion_mark │ challenge_grant (4j) │ refund │ admin_grant (the Development-only grant, never in a deployment)
public sealed record PackBought(string PackId, int PackVersion, int Count, int PriceEach, long GemsAfter, long AccountVersion);
public sealed record PackOpened(Guid OpeningId, string PackId, int PackVersion, IReadOnlyList<PackCardFact> Cards, long DustAfter,
    long AccountVersion);                                         // OpeningId: its pack_openings row (draw seed, catalog version)
public sealed record PackCardFact(string CardId, string Rarity, bool AutoDusted, int DustGained, bool Pity);
public sealed record PackRefunded(string PackId, int Count, int Gems, int PackVersion);   // no balance: its gems' GemsCredited has it
public sealed record CardDusted(string CardId, string Rarity, int Dust, long DustAfter, long AccountVersion);
public sealed record CardCrafted(string CardId, string Rarity, int Cost, long DustAfter, long AccountVersion);
public sealed record PlayerSessionStarted(long Session);      // ordered by its own Session
```
Every payload is v1, pinned by a golden; JSON Schemas committed with the registry check (G11).

### 3.5 Economy's database (`rpg_economy`, migrations embedded in `Rpg.EconomyApi`, runner from `Rpg.Hosting`)
- **Copied from Runs (same shape, PR 4):** `wallets`, `wallet_ledger`, `completion_marks`, `reward_rules`,
  `reward_cycle_resets`, `catalog_versions`, `cards`, `card_holdings`, `card_ledger`, `card_rates`, `pack_types`,
  `pack_pity`, `pack_openings`, `pack_inventory`, `pack_ledger`, `account_requests`.
- **New:** `accounts (player_id PK, display_name, account_session bigint, created_at)` (from `players`, E13);
  `run_locks (player_id, run_id, locked_at, started_seen_at NULL, ended_at NULL, PK (player_id, run_id))` (E8: one row per
  run since 4b's migration 0002, never replaced; a lock is open while `ended_at` is NULL); `economy_processed_events (event_id PK, group_name,
  processed_at)` and `economy_parked_events` (the shared host's tables; Challenges' grant consumer reuses them);
  `economy_outbox` (the shared outbox shape, PR 5); `economy_cutover (id = 1, copied_at, source_counts jsonb)`.
- **Dropped in the copy:** `wallet_ledger` rows with `status = 'pending'` (E3: their battles are paid by `ActionVerified`
  when verified; in PR 3 a migration voids them as `superseded` and frees their keys first, F6).

### 3.6 Runs' database
- **PR 3 (`0021_final_facts.sql`; 0020 is PR 2's verdict parking):** voids the remaining `pending` ledger rows (`void_reason = 'superseded'`, key
  suffixed `#voided:<id>` as a rollback does); adds `runs.final_fact text NULL` (`verified` │ `rejected`), filled for
  ended runs from the facts already written (a run with `RunVerified` → `verified`, a `Rejected` run → `rejected`).
- **PR 6 (`0023_drop_economy_tables.sql`; 0022 is PR 5's `outbox_stats` index):** drops 3.5's copied tables, PR 3's `economy_processed_events` / `economy_parked_events`, and `players.account_session`.

### 3.7 Kafka
| Topic | Producer → consumers | Key | Partitions | Retention |
|---|---|---|---|---|
| `verify.verdicts` | workers → `rpg-runs-verdicts` | runId | 16 | 30 days (7 until 2026-12-19) |
| `verify.verdicts.dlq` | Runs' parked results | runId | 1 | 30 days |
| `run.facts`, `run.verified` (existing; `RunRejected` added) | Runs → + `rpg-economy-runs` | account | as G3 | forever |
| `economy.facts` | Economy (outbox) → none yet (4e, Analytics later) | account | 12 | forever (as G3) |
| `economy-runs.dlq` | Economy's parked run facts | account | 1 | 30 days |

`rpg-economy-runs` starts from the earliest offset: old `ActionVerified` without `Facts` pay nothing, facts already paid
before the cutover hit the copied marks and ledger keys, and old `RunEnded` facts match no open lock, so a full replay is
harmless (F5).

### 3.8 Redis
| Key | Owner | TTL | Notes |
|---|---|---|---|
| `economy:catalog:cards:{scope}`, `economy:catalog:packs:{scope}`, `economy:catalog:gen:{scope}` | Economy | as today | renamed from `catalog:*` (cold start, harmless) |
| `economy:wallet:{playerId}` | Economy | 60 s | deleted after a payout or a card action |
| `battle:session:*`, `battle:verdict:*`, run summary, floor digests | Runs | as today | now invalidated by the verdict consumer, not the worker |
No locks: the step guard and Postgres advisory locks decide, as today.

### 3.9 Godot client (PR 4)
- Collection screen (`game/cards/`): a card in the active run's pool (the pool the run start returned, kept in the run
  record) shows the existing "in a run" lock; its Dust button opens the existing cancel-run pop-up (user 2026-12-07: kept
  rather than disabled, since the pop-up is what offers Cancel run) (E18). Test: `test_card_ui`'s collection model gains the
  block (offline, the detail's Dust already needs a server).
- A 1501 on the run start is handled like any unreachable server: the existing wait with **Go offline**. Test: the
  start's 503 path in `test_account_session` (fake bridge).

### 3.10 Configuration and infrastructure
- `infra/docker-compose.yml`: `economy-postgres` and `economy` (profile `economy`, :5400, health `/health/ready`);
  `infra/economy/Dockerfile`; the verifier loses its Postgres and Redis connection strings and gains `Runs:BaseUrl` and its
  Keycloak client. The card and reward seed files stay in `infra/economy/` and are read by Economy.
- Keycloak realm JSON: clients `rpg-runs`, `rpg-economy`, `rpg-verifier`, roles `economy-internal`, `runs-internal`.
- API: `ReverseProxy` routes (E2), `Economy:BaseUrl`, `Economy:Timeout` (3 s), the circuit breaker (opens after 5
  consecutive failures, half-open after 10 s); `tools/dev_stack.sh` and `tools/e2e.sh` start Economy;
  `tools/release_check.sh` unaffected.

## 4. Failure modes

| # | Case | Behaviour | Test |
|---|---|---|---|
| F1 | Worker killed after producing the verdict, before its transaction commits | the transaction aborts; a `read_committed` consumer never sees that verdict; the job is re-run and its verdict published once. If a duplicate still arrives (the fallback of E6, or a redrive), the step guard drops it, counted `duplicate` | `Worker_KilledMidTransaction_NoVisibleVerdict`, `Verdicts_DuplicateIsNoOp` (scenario 1) |
| F1b | A zombie worker (an older group generation) commits after a rebalance | fenced by the coordinator: its transaction is refused; the new owner's result counts | `Worker_Zombie_Fenced` |
| F2 | Runs' verdict consumer killed after its commit, before its offset commit | redelivered; the guard drops it | `VerdictConsumer_KilledAfterCommit` (scenario 2) |
| F3 | An `ActionVerified` delivered twice to Economy | `economy_processed_events` skips it; even without it, the mark and the ledger key pay once | `Payout_DuplicateFact_PaysOnce` (scenario 1) |
| F4 | Economy's consumer killed after its commit, before its offset commit | redelivered, skipped | `PayoutConsumer_KilledAfterCommit` (scenario 2) |
| F5 | `rpg-economy-runs` replays the whole history after the cutover | battles already paid hit the copied marks and keys; pre-4h facts have no `Facts` | `Payout_ReplayFromZero_NoDoublePay` |
| F6 | Pending rows at the PR 3 deploy | migration 0021 frees their keys; their `ActionVerified` (written later, with `Facts`) pays them once | `Pending_Superseded_PaidOnceByFact` |
| F7 | Kafka down during uploads | steps, their jobs and the run facts wait in Runs' outbox; verdicts wait (workers can't consume); payouts wait; once back every step is verified and paid once | e2e `economy_kafka_down` (scenario 3) |
| F8 | A rollback after a battle was verified | cannot unpay: the rollback starts after the verified prefix; the rolled-back battles were never `ActionVerified` | `Rollback_NeverTouchesPaidBattles` |
| F9 | A rejected battle (tampered log) | verdict 2002 through `verify.verdicts`; never in the prefix; nothing paid; the run's one final fact is `RunRejected` (Replay) | e2e `tamper` (scenario 5, re-run) |
| F10 | Economy down at run start | 503 1501 + `Retry-After`; nothing written in Runs; the game offers Go offline; with the breaker open, refused without waiting | `RunStart_EconomyDown_503`, `RunStart_BreakerOpen_FailsFast` |
| F11 | Economy down during a run | the run plays, uploads and is verified; its payouts wait and are made after restart | e2e `economy_down` |
| F12 | Economy answers, then Runs' transaction fails | an orphan lock; replaced by the next start, or dropped by a dust's on-demand check (404 from Runs) | `Lock_Orphan_DroppedOnDust`, `Lock_Orphan_ReplacedByNextStart` |
| F13 | An orphan check while Runs is down | the dust is refused (the safe side) | `Lock_OrphanCheck_RunsDown_Refuses` |
| F14 | `RunEnded` arrives late | the lock lasts longer (safe direction); a dust in between gets 1403 | `Lock_ReleasedByRunEnded` |
| F15 | Dust racing a run start | Economy's account lock orders them: the card is either out of the pool or locked | `Dust_RacingRunStart` |
| F16 | Session replaced between the fence call and the abandon | documented race (E10): the abandon goes through; nothing paid or lost | `Abandon_FenceCall` (the fence itself) |
| F17 | Runs down while a worker needs input | the input call fails → the job goes to the next retry tier; lag alerts | `Worker_RunsDown_Retries` |
| F18 | Step not ready (genesis not verified yet) | 425 → retry tier, as today's "not ready" | `StepInput_NotReady_425` |
| F19 | A stale-epoch step | Runs voids it on the input call and answers 409; the worker drops the job | `StepInput_StaleEpoch_Voided` |
| F20 | A poison verdict or fact (unreadable, unknown version) | parked on its group's dead-letter topic by the shared host; the partition moves on; alert; redrive | `Parking_*` (shared host suite) |
| F21 | Economy's database down | its consumer pauses (down classification), nothing parked; economy paths and run starts 503; runs in progress continue | `PayoutConsumer_DbDown_Pauses` |
| F22 | Redis flushed | Economy rebuilds the catalog and wallet from Postgres; Runs rebuilds sessions and verdicts (scenario 4) | `Economy_RedisFlushed`, existing Runs tests |
| F23 | The copy run twice or against a non-empty target | refused; nothing written | `Copy_RefusesNonEmpty` |
| F24 | `/internal/**` from the game's token, or through the proxy | 403 (no role) / 404 (not routed) | `Internal_RequiresRole`, `Proxy_DoesNotRouteInternal` |
| F25 | Two paths reach a run's final fact at once | the guarded `final_fact` column lets one write; exactly one final fact | `FinalFact_ExactlyOnce` |
| F26 | A step dead-lettered for good | the run stays undecided (no final fact) and is listed for ops; a redrive or `POST /admin/runs/{id}/reject` closes it | `FinalFact_OperatorReject` |
| F27 | Economy's outbox relay down (PR 5) | facts wait in `economy_outbox`; balances are already right | `EconomyOutbox_Drains` |

Acceptance scenarios covered: **1** (F1, F3), **2** (F2, F4), **3** (F7), **4** (F22), **5** (F9). **6** stays slice 9.
**7**: the load workload re-run in PR 6 (section 5).

## 5. Observability

| Metric | Where | Type | Labels |
|---|---|---|---|
| `rpg_verdict_apply_seconds` | Runs | histogram | `result` (the aggregator's: advanced, waiting, rolled_back, rejected, won, noop, duplicate, dead_lettered) |
| `rpg_verify_end_to_end_seconds` | Runs | histogram | `kind` (step kind): job created → verdict applied |
| `rpg_step_input_requests_total` | Runs | counter | `outcome` (ok, not_ready, gone, not_found) |
| `rpg_step_input_seconds` | worker | histogram | `outcome` |
| `rpg_worker_transactions_total` | worker | counter | `outcome` (committed, aborted, fenced) |
| `rpg_worker_transaction_seconds` | worker | histogram | — (begin → commit) |
| `rpg_verdict_duplicates_total` | Runs | counter | — (results the guard dropped; expected 0 with transactions) |
| `rpg_economy_call_seconds` | Runs | histogram | `call` (run_start, fence), `outcome` (ok, refused, unavailable, breaker_open) |
| `rpg_economy_breaker_open` | Runs | gauge | — (1 while open) |
| `rpg_final_facts_total` | Runs | counter | `fact` (verified, rejected), `reason` (replay, operator) |
| `rpg_economy_payouts_total` | Economy | counter | `result` (granted, already_marked, no_rule, retired, expired, bad_id, no_facts) |
| `rpg_economy_gems_paid_total` | Economy | counter | — |
| `rpg_economy_payout_delay_seconds` | Economy | histogram | — (`occurred-at` of the `ActionVerified` → payout commit) |
| `rpg_economy_run_locks` | Economy | gauge | — (open locks) |
| `rpg_economy_orphan_checks_total` | Economy | counter | `outcome` (kept, dropped, runs_unavailable) |
| `rpg_proxy_requests_total` | API | counter | `route` (economy), `status_class` |
| `rpg_consumer_*`, `rpg_outbox_*` (shared, E14) | all | as 4b and the relay | `group` / `service` |
| consumer lag | lag monitor | gauge | gains groups `rpg-runs-verdicts`, `rpg-economy-runs` |

The settlement metrics leave the worker (they move to `rpg_economy_payouts_total`); `rpg_fanin_total` stays in Runs.
Grafana: an "Economy" row (payouts, delay, lag, locks, run-start calls and the breaker) and the verification row gains
apply time and end-to-end latency. Alerts: lag of either new group over 60 s for 5 minutes; anything on the two new
dead-letter topics; the breaker open for over 1 minute (run starts are being refused). No player, card, item or challenge
id as a label. Traces: one trace spans upload → job → worker → verdict apply → `ActionVerified` → payout, and run start →
Economy call (the `traceparent` header on every hop). **Measurement (PR 6):** `tools/load_baseline.sh` again, compared
with the 4i numbers (spec `kafka-jobs` 5.4): p50/p99 end-to-end verification, run-start latency with the Economy call,
payout delay, lag in the spike, recovery time.

## 6. Test plan

- **Contracts (pure):** goldens for `VerifyStepResult`, `RunRejected`, the internal records, every economy fact,
  `ActionVerified` with and without the new fields (the old golden byte-identical); regenerated JSON Schemas; `ApiErrors`
  1501 pinned; the topic names pinned.
- **PR 1, shared hosting:** the Analytics and API suites unchanged and green; `FactConsumerHost` unit tests moved with it
  (batching, classify, pause, park, redrive) and run against a second, dummy handler.
- **PR 2, Runs (Testcontainers Postgres + Redpanda):** F1, F2, F17-F19; the input endpoint returns byte-identical
  `StepRequest` JSON to the old `StepStore.BuildAsync` for every step of a recorded run (golden run fixture); the verdict
  apply writes what the worker wrote (a table-state comparison on a recorded run). **Worker:** a fake Runs (HTTP) and
  Redpanda: the verdict and the job offset commit or abort together; retry and dead-letter moves are transactional;
  `RetryRelay` likewise; a fenced producer is refused; no `ConnectionStrings` read. **The spike (E6) runs first** and its
  result is recorded in this spec.
- **PR 3, payouts and final facts in the monolith:** F3-F6, F8, F25, F26; `ActionVerified.Facts` from the stored
  verdict; a boss win pays the same amounts as the old pending path on the same recorded runs (both paths run on one
  fixture before the old is deleted); every ended run of a recorded set has exactly one final fact.
- **PR 4, Economy service (`tests/Rpg.EconomyApi.Tests`, new):** every existing card, pack, wallet, reward-rule and
  account-session test moved from `Rpg.GameServerApi.Tests` and passing against the service (through the proxy for a
  subset); F10-F16, F21-F24; the run-start call idempotent by run id; the copy (counts, sums, locks; F23). **Godot:** the
  dust block (E18) and the start's 503 path.
- **PR 5:** one test per economy fact (written in the change's transaction, id stable under retry), F27.
- **e2e (`tools/e2e.sh`):** the existing scenarios re-run with Economy and stateless workers; new `economy_split` (a bot
  run in server mode: boss win → gems in the wallet through Economy; from PR 5 it also reads `economy.facts` and checks
  the run's `GemsCredited` and the session's `PlayerSessionStarted` arrived, since nothing consumes them yet), `economy_kafka_down` (F7), `economy_down` (F10 and
  F11: a start refused while Economy is stopped, a run in progress verified and paid after restart),
  `worker_crash_mid_transaction` (F1 end to end: the worker killed between produce and commit; `rpg_verdict_duplicates_total`
  stays 0).
- Both suites green on every PR; the balance gate is not affected (no game rule changes).

## 7. Delivery: six pull requests

| PR | Branch | Contents | Done when |
|---|---|---|---|
| 1 | `feat/economy-split-hosting` | E14: `FactConsumerHost<THandler>` and the outbox (relay, store, sink, writer) into `Rpg.Hosting`; Analytics and the API switched to them | both suites unchanged and green |
| 2 | `feat/economy-split-verdicts` | E4-E6, E16: the transactions spike first, then the input endpoint, `verify.verdicts`, Runs' verdict consumer (still running today's pending settlement, same database), the aggregator moved, the worker without Postgres and Redis, the dead-letter result, Keycloak `rpg-verifier` | F1, F1b, F2, F17-F19; e2e green |
| 3 | `feat/economy-split-payouts` | E3, E19: `ActionVerified.Facts` / `Outcome`, `RunRejected` and the guarded final fact, the operator reject, the `rpg-economy-runs` consumer hosted in the API process for now, migration 0021, `PendingGems` and pending settlement deleted; the recorded-run fixture and its table diff (moved from PR 2, user 2026-12-06) | F3-F6, F8, F25, F26; same payouts on the fixture |
| 4 | `feat/economy-split-service` | E1, E2, E7-E13, E17, E18: `Rpg.EconomyApi`, its database and compose profile, the proxy, the run-start and fence calls with the breaker, `run_locks` and the orphan check, the copy command, the consumer moved into Economy, Keycloak `rpg-runs` and `rpg-economy`, the client's dust block | F10-F16, F21-F24; e2e `economy_split`, `economy_down` |
| 5 | `feat/economy-split-facts` | E15: Economy's outbox and relay, `economy.facts`, schemas | F27; every fact tested |
| 6 | `feat/economy-split-contract` | E12: migration 0023, the load measurement (first: does `tools/load_baseline.sh` use the compose verifier? then fix its route to the API, see PR 2's record), docs (target architecture: 4h built, the run start's dependency and the dust lock as decided here; game-analytics G22 gains `RunRejected`; roadmap; system map; root `CLAUDE.md` rows for `Rpg.EconomyApi`, the worker and the API) | measurement recorded in this spec |

PRs 1-3 change no service boundary and can each be reverted alone; PR 4 is the one with a cutover (2.6). PR 3's
migration keeps `pending` in the ledger's status check and its index for that (a reverted PR 3 writes pending rows again);
Economy's own `wallet_ledger` (PR 4) is created with `released | voided` only, and Runs' copy is dropped in PR 6. One
loss on a revert of PR 3: a battle pending at its deploy and not yet paid from its fact stays unpaid (0021 voided its row,
and PR 2's code releases only pending rows).

**PR 4 is delivered as two pull requests (user, 2026-12-07)**, because it is far larger than PRs 1-3:
- **4a `feat/economy-split-service`: the service alone.** `Rpg.EconomyApi` with its own database and migrations, every
  economy endpoint, the seeders, the internal run-start and fence endpoints, `run_locks` with the on-demand orphan check
  (Runs' `GET /internal/v1/runs/{runId}` is added here too), the payout and lock consumer on `run.verified` + `run.facts`,
  the Redis `economy:` keys, the copy command, the contracts (3.3, 1501) and `tests/Rpg.EconomyApi.Tests`. The API is
  unchanged and still serves everything; Economy is not deployed (it must not run beside the API's payout consumer: both
  are the group `rpg-economy-runs` over two databases). Done when: both suites green, F12-F15, F21-F23 and the run-start
  idempotency tested against the service alone.
- **4b `feat/economy-split-cutover`: the cutover.** The proxy (E2), Runs' run-start and fence calls with the breaker
  (E7, E9, E10), the API's economy code, tables' readers and tests removed (moved to 4a's suite), the worker suite's payout
  tests rewired to Economy, Keycloak `rpg-runs` / `rpg-economy`, compose, `dev_stack.sh`, `e2e.sh` (`economy_split`,
  `economy_down`), the Godot dust block (E18) and the start's 503 path, and the Development-only admin gem grant (carried
  from PR 2). Done when: F10, F11, F16, F24 and section 6's PR 4 rows.

**The run status Economy reports (user, 2026-12-07):** Economy learns about runs only from the run-start call and
`RunStarted` / `RunEnded`, so it cannot tell an Active run from a Verifying one. An open lock is reported as **`Active`**
(the collection's `activeRunStatus`, the 1403's `runStatus`). While a win waits for its verdict, the client offers Cancel
run and the abandon answers 409 1410, which it already shows as "being verified".

**PR 4 checklist (carried from PR 3, user 2026-12-07):**
- The payout consumer adds `run.facts` (`RunStarted` / `RunEnded` for `run_locks`, 2.2); PR 3 reads `run.verified` only.
- The copy command handles Runs' `economy_parked_events`: it refuses to run while any remain (redrive or resolve them
  first), or copies them; and it copies `economy_processed_events`, so no paid fact is paid again in Economy.
- `wallet_ledger` in Economy's database: status `released | voided` only (the tightening PR 3 left out, section 7).

## 8. Questions

**Answered (user, 2026-12-06):**
- **Q1 (E3):** pay from `run.verified` (final facts); no pending, released or voided states.
- **Q2 (E8):** the dust lock taken by the run-start call and released by the run's end; orphans checked on demand.
- **Q5 (E7, E9):** Economy is a hard dependency of starting a server run; runs in progress and their verification never
  wait for it, and payouts catch up. An optimistic start confirmed later was designed and dropped (card ownership is a
  precondition of the run). The client blocks dusting the running pool (E18); every ended run has exactly one final fact
  (E19). No session copy in Runs: abandon calls Economy's fence (E10).

- **Q3 (E15):** `economy.facts` is published with no consumer in this slice; each consumer is built with the feature
  that uses it: the Inbox in 4e, and Analytics' pack, dust, gem and challenge figures in the new slice **4k
  `analytics-economy`** (roadmap, after 4j and 4e). Until then the e2e scenario `economy_split` reads the topic directly
  and checks that the expected facts arrived.
- **Q4:** the seasonal **login reward** named in the roadmap's 4h entry is not part of this slice: it is a new game
  feature (a daily cycle the reward rules do not have) and gets its own small slice; the session start already has the
  transaction it would use. The roadmap's 4h entry is updated with PR 6.

- **Q6 (E6):** Kafka transactions for the worker and the retry relay (the textbook consume → produce case), with
  `read_committed` consumers; Runs keeps its guard for the Kafka → Postgres boundary. A spike on the pinned versions
  comes first in PR 2.
- **Q7:** dropped. "A new login ends active runs from older sessions" would end the player's own saved run on every
  restart and reconnect (a session starts on each sign-in, Go online, "Use it here" and after a give-up; resume carries
  the run's epoch, never the session; account-session row 12c needs a run played offline to sync after a new session).
  The start and abandon fences already stop a stale device.

**Still open:** none.

## 9. Build record

### PR 1, shared hosting (built 2026-12-06, `feat/economy-split-hosting`)
What moved into `Rpg.Hosting` (E14), each piece configured per service, behaviour unchanged:
- **`Kafka/`:** `KafkaOptions` and `KafkaClients` (the producer, consumer and admin settings, from `VerifyKafka`).
  `Rpg.Verification` now references `Rpg.Hosting`; `VerifyKafka` keeps the job topics, their ensure, the job body and headers.
- **`Outbox/`:** `OutboxWriter` (a `table` argument, Runs' `outbox` by default), `OutboxStore` (the table is given in code,
  never in configuration, since Runs' own SQL names `outbox`; the advisory locks are named after the table, so Runs'
  stay `outbox:…`), `OutboxRelay` (instruments through `IOutboxMetrics`), `KafkaOutboxSink` over `IOutboxKafka` and a
  `KafkaOutboxRouting` (fact topics, and a message builder per job topic; a builder's own exception dead-letters the row).
  Runs' routing is `Rpg.GameServerApi/Outbox/RunsOutbox.cs`; its `OutboxMonitor` and redrive stay in the API.
- **`Facts/`:** `FactConsumerHost<THandler>` (4b's loop, unchanged), `IFactHandler`, `FactConsumerSettings<THandler>`,
  `AddFactConsumer`, `FactParking<T>` (the service's parked table and dead-letter topic), `FactRedrive<T>` (a handler's
  after-commit work is best effort: it never fails a redrive that committed), `FactMessage`, `FactFailure`, `FactResults`,
  `DeterministicIds` (the UUIDv5 namespace; `FactIds.Of` delegates to it), `FactMetrics`. `SqlName` checks and quotes
  configured table names. Analytics registers its projector as the handler and no longer references `Rpg.Verification`.
- **Tests:** both suites unchanged in substance (namespace and type-name updates only); new `tests/Rpg.Hosting.Tests`: a dummy
  ledger service with its own tables and topics (batches over two topics, a replay all duplicates, poison parked into its
  own table and dead-letter topic with the partition moving on, the redrive with a failing after-commit step, a database that
  is down pausing without parking, its own outbox table and routing, a missing fact topic, a builder that throws, table names).

**Differences from the text above, for the user to confirm (raised 2026-12-06):**
- Section 5 lists shared `rpg_consumer_*` / `rpg_outbox_*` metrics with `group` / `service` labels. PR 1 keeps each
  service's own names (`rpg_analytics_*`, `rpg_outbox_*`) behind `IFactConsumerMetrics` / `IOutboxMetrics`, so no
  dashboard or alert changed; shared names would be decided when Economy gets its consumer (PR 3/4).
- The relay's trace source is now `Rpg.Hosting.Outbox` (was `Rpg.GameServerApi.Outbox`); the span name `outbox.publish` is
  unchanged.

### PR 2, stateless verifiers (built 2026-12-06, `feat/economy-split-verdicts`)
**Spike (E6), first:** `tests/Rpg.VerifierWorker.Tests/KafkaTransactionSpikeTests.cs`, raw Confluent clients on the pinned
Redpanda v26.2.7 and `Confluent.Kafka` 2.16.0, all three pass: offsets sent with the consumer's group metadata commit with the
transaction and are gone with an abort; an open transaction is invisible to a `read_committed` reader, and a new producer with
the same `transactional.id` aborts it and fences the old one; offsets sent with group metadata from before a rebalance are
refused by the coordinator. So the worker is transactional, not the at-least-once fallback.

What was built:
- **Contracts:** `VerifyStepResult`, `StepResultKind` (`Runs/RunSteps.cs`); `VerifyTopics.Verdicts`, `VerdictsDeadLetter`,
  `VerdictsGroup` (`rpg-runs-verdicts`), `ResultKindHeader`, `SchemaVersionHeader`; `Internal/StepInput.cs`:
  `StepInputConflict(Status, Reason)` and `StepInputReasons` (duplicate, superseded, run_gone, genesis_missing). Pinned in
  `RunVerifyContractTests` and `VerifyTopicsTests`.
- **Hosting / verification:** `KafkaClients.Consumer` pins `read_committed`; `KafkaClients.TransactionalProducer`;
  `KafkaOptions.VerdictPartitions` (16); `VerifyKafka` ensures `verify.verdicts` (30 days since 2026-12-19) and `verify.verdicts.dlq` (30 days)
  and builds a result's key, body and headers (`message-id` = UUIDv5 of `runId:epoch:stepNo:kind:gen`, `fact-type`,
  `schema-version` 1, `traceparent`); `PlayerAuth.RunsInternalRole` / `IsRunsInternal()`.
- **Runs (E4, E5, E16):** `RunAggregator` moved to `Rpg.GameServerApi/Runs/`; the worker's `StepStore`, `VerdictStore` (now
  `BattleVerdicts`) and `VerifierRedis` (now `VerdictCache`, over the API's `RedisConnection`) moved to `Runs/Steps/`.
  `StepInputs` + `InternalStepEndpoints`: `GET /internal/v1/runs/{runId}/steps/{epoch}/{stepNo}/input` (role
  `runs-internal`, else 403 1302): 200 the `StepRequest` as `BuildAsync` built it (one attempt counted), 425 genesis pending,
  409 `StepInputConflict` (decided, voided, a stale epoch voided on the call (F19), a finished run, or a step 1 whose genesis
  can never come, dead-lettered there), 404. `VerdictApplier` applies one result per transaction (the guarded step update,
  the pending settlement as before, the aggregator), then the Redis work and metrics after the commit; a `DeadLettered`
  result sets `dead_lettered_at`. `VerdictConsumer` is a `FactConsumerHost` handler (parked table `parked_verdicts`,
  migration 0020, dead-letter topic `verify.verdicts.dlq`); `POST /api/v1/admin/verdicts/redrive` (ops-admin) re-applies
  parked results. Registered by `AddStepVerification()`. The lag monitor gains the `verdicts` group.
- **Worker:** no Postgres, no Redis, no `Rpg.Economy`. `HttpStepInputSource` asks Runs with a client-credentials token
  (`ServiceTokens`, client `rpg-verifier`, cached, dropped on a 401/403); `StepProcessor` decides from the answer and the
  replay (Runs unavailable or 425: postponed on a retry tier, the attempt kept; 409/404: dropped; runner error: attempts from
  `x-attempt` + 1, dead letter at `MaxAttempts`). `WorkerKafka` holds one transactional producer (`verifier-{instanceId}`),
  created at startup so a restart aborts what the previous process left open; each finished job is one transaction (its
  verdict, retry or dead letter + result, and its offset), and so is each retry the relay moves. Fenced or aborted: the job is
  read again. Settings: `Runs:BaseUrl`, `Runs:Timeout`, `Runs:TokenEndpoint`, `Runs:ClientId`, `Runs:ClientSecret`.
- **Metrics:** Runs (`Rpg.GameServerApi`) took the moved instruments under their old names (fanin, floor_verified,
  run_verdicts, ledger_transitions, settlements, completion_marks, reward_rule_lookups, step_queue_wait, step_pickup_delay)
  and adds section 5's `rpg_verdict_apply_seconds`, `rpg_verify_end_to_end_seconds`, `rpg_step_input_requests_total`,
  `rpg_verdict_duplicates_total`, the verdict consumer's `rpg_verdict_consumer_*` and `rpg_verdicts_parked`; the worker adds
  `rpg_step_input_seconds`, `rpg_worker_transactions_total`, `rpg_worker_transaction_seconds`. Grafana: two panels in "Run
  verification" (end to end and apply; transactions, inputs and duplicates); alert `VerdictsParked`.
- **Keycloak:** role `runs-internal` and client `rpg-verifier` (confidential, client credentials only, audience `rpg-api`,
  realm roles as `roles`) with its service account in both realms; `rpg-test` has the fixed non-production secret, `rpg` none
  (Keycloak generates it). `tools/keycloak_reimport.sh --add-missing` adds them to a running Keycloak without deleting a realm.
- **Infra and tools:** the compose verifier, `tools/dev_stack.sh` and `tools/e2e.sh` give the worker the Runs settings instead
  of connection strings; settlement settings are the API's (`reward_clock_offset` sets its offset with `#! env`); e2e deletes
  the scenario's `rpg-runs-verdicts` group too.
- **Tests:** the worker suite runs the real Runs classes in process (`StepPipeline`: processor, then applier), so its existing
  assertions on tables, wallets and metrics now check the moved apply path. New: F1 `Worker_KilledMidTransaction_NoVisibleVerdict`,
  F1b `Worker_Zombie_Fenced`, F2 `VerdictConsumer_KilledAfterCommit`, `Verdicts_DuplicateIsNoOp`, F17 `Worker_RunsDown_Retries`,
  `AFailedTransaction_RereadsTheJob_AndPublishesOnce`, `TheRetryRelay_MovesADueJob_InATransaction`, the input source and token
  tests, `TheWorker_ReferencesNoDatabase_NoRedis_AndNoEconomy`; API: `StepInputTests` (F18 `StepInput_NotReady_425`, F19
  `StepInput_StaleEpoch_Voided`, F24 `Internal_RequiresRole`, byte-for-byte input), `KeycloakAuthTests`' real `rpg-verifier`
  token; realm file tests for the new client; `VerdictRedrive_AppliesParkedResults_AndKeepsTheUnreadable`.
- **From the review (2026-12-06):** a verdict Kafka refuses for good (larger than `message.max.bytes`) is a `refused`
  transaction, and the step loop commits the job's dead letter instead (reason `verdict_too_large`), so it is never run for
  ever (`AVerdictTooLarge_IsRefused_AndTheProducerStaysUsable`); an input Runs cannot build from what it stored (not a
  database or timeout error) dead-letters the step on the call (409 `DeadLettered`, reason `input_error`,
  `StepInput_Unbuildable_DeadLettersTheStep`) instead of a 500 retried for ever; Runs' 404 carries
  `{status: Unknown, reason: unknown_step}` and the worker drops a job only on that body (a bare 404, a wrong base address or
  an API without the route, is `unavailable`); the ruleset is checked after Runs' answer, so a late duplicate of a decided
  step is acked, not parked; the verdict cache's invalidations go through the API's Redis client (queued over a short
  reconnect) was tried and reverted (round 2: with Redis down it stalls the verdict consumer 5 s per call; fail fast kept).
  Round 2: the stale-step sweeper (F20) counts a partition quiet when a `read_committed` reader finds nothing left in it
  (`KafkaConnection.Drained`): the workers' commit markers keep the group's offset one behind the end for ever, so the old
  `Work == 0` test never saw a transactionally written partition quiet again (`APartitionEndingInACommitMarker_IsQuiet`); it
  also waits for the run's `verify.verdicts` partition (a result Runs has not applied yet, `AResultWaitingForRuns_IsLeftAlone`)
  and leaves runs with a parked result alone; a token endpoint the HTTP client cannot use postpones the job instead of
  dead-lettering it.
- **e2e (2026-12-06):** the worker-side metric lines of six scenarios moved to their server `.metrics` files (settlement,
  fan-in, rollbacks, anti-cheat and ledger instruments are Runs' now; checked against the run's server metrics). Each
  scenario's `verify.verdicts` has 4 partitions (`Kafka__VerdictPartitions=4`, like its job topics): at the default 16 the
  parallel scenarios ran Redpanda (`--memory 1G`) out of partition memory. `verify_worker_kill`'s first `worker-start` kills
  the worker at its first busy slot, polled from the launch (`start_worker_kill_first`), and `worker-stop` reports that kill:
  the stateless worker verified floor 0's waiting steps before a later control step saw one in flight. All 36 scenarios
  green (the two that stop a shared container run alone).

**Differences from the text above, decided by the user (raised and accepted 2026-12-06):**
- **Migration 0020 is `0020_verdict_parking.sql`** (the verdict consumer's parked table, and since the review
  `run_steps.requeue_gen`): PR 3's migration is 0021 and PR 6's 0022 (3.6, E12, F6 and the PR table updated; 2.6 names no
  number). Accepted.
- **The 409 body** is `{status, reason}` and also covers a dead-lettered step (`status: DeadLettered`, reason
  `genesis_missing`: a step 1 whose genesis can never be verified is dead-lettered by Runs on the call, as the worker did),
  and a job older than the step's last redrive (`status: Pending`, reason `requeued`). Accepted.
- **New admin endpoint** `POST /api/v1/admin/verdicts/redrive` (ops-admin), for F20's "redrive" of parked results; results
  also carry `fact-type` (the result kind), which the shared host reads. Accepted.
- **Measured where:** the pickup delay is recorded by Runs when it serves the input (its first/retry label from the step's
  attempts); the worker counts mismatches and rejections when it publishes. Section 5's input outcome labels gain
  `not_found` on the worker side (`unavailable` too) and the apply result labels gain `unknown_step` and `stale`. Accepted.
  **Attempts:** the job's `x-attempt` header is the count that decides a dead letter (runner errors so far, kept over a
  postponement); `run_steps.attempts` is informational and can drift from it (it counts every input Runs served with 200).
- **A job for an unknown step is dropped** (404 with Runs' `unknown_step` body), where the worker used to dead-letter it as
  poison; the alert `VerifyJobsForUnknownSteps` (`rpg_step_input_seconds_count{outcome="not_found"}` above 0 over 10 minutes)
  shows it (revisit with step retention, roadmap 7b). Two new reasons: `input_error` (Runs dead-letters a step whose input it
  cannot build) and `verdict_too_large` (the worker dead-letters a job whose verdict Kafka refuses); the transaction outcome
  label gains `refused`. Accepted. The refused job counts under its verdict label and again as `dead_letter` (so
  `VerifyDeadLetters` fires); panel 1 of `run_verification.json` is one series per result and says not to add them up.
- **The player realm** now holds the service client and its service account (spec player-auth A6 updated). Accepted on
  conditions, all built: the API refuses a `runs-internal` token 403 (code 1304, `ServiceAccountNotAPlayer`) everywhere but
  `/internal/**`, so a service account never gets or creates a players row (`AServiceToken_IsNoPlayer`; the real token in
  `VerifierServiceToken_OpensTheInternalEndpoint_APlayersDoesNot`); `runs-internal` is in no default role, composite or group
  and held by the verifier alone (`RunsInternal_IsHeldByTheVerifierAlone`); the generated secret of realm `rpg` reaches the
  worker as player-auth 3.4 says (read from Keycloak at deploy, `VERIFIER_CLIENT_SECRET` from the deployment's secret store).
  Before this, every player endpoint took the service token for a player (its `sub` is a uuid).
- **Not built from section 6, deferred:** the e2e scenario `worker_crash_mid_transaction` (it needs a way to kill the worker
  between produce and commit in a real process; F1 is covered by the Testcontainers test,
  `KafkaJobTests`/`KafkaTransactionSpikeTests`). The recorded-run table comparison moves to PR 3: one recorded-run fixture,
  the tables dumped and diffed (ids and timestamps excluded) between the old and the new path, built so it also serves PR 3's
  "same payouts on the fixture".
- **Compose verifier** (`--profile workers`) cannot reach a dev API bound to 127.0.0.1 (the dev stack runs the worker on the
  host, which is unaffected). Accepted for now; before PR 6's load measurement, check whether `tools/load_baseline.sh` uses
  the compose verifier, and if it does add `extra_hosts: host.docker.internal:host-gateway` or bind the dev API to 0.0.0.0.

**From the review decisions (user, 2026-12-06), built in PR 2:**
- **Requeue generation** (2.1, 3.2): `run_steps.requeue_gen` (migration 0020); `VerifyStepJob.RequeueGen` and
  `VerifyStepResult.RequeueGen` (left out of the JSON at 0; the user chose an optional job field over outbox row headers,
  which would have reopened `Rpg.Hosting`); the step redrive increments it in its transaction and writes the job with it,
  the sweeper writes a lost job with the step's own; the worker sends it as `?gen=` (only above 0) and echoes it; a
  `DeadLettered` result marks only `WHERE requeue_gen = $gen` and while not dead-lettered yet, else `stale` (or `duplicate`
  for a second copy, now counted: the old update re-marked a dead-lettered step); a job older than the step's generation is
  answered 409 `requeued` and never runs Godot. Message-id: UUIDv5 of `runId:epoch:stepNo:kind:gen`. Tests:
  `StepRedrive_NewGeneration_AStaleDeadLetterResultMarksNothing`, `StepInput_OlderGeneration_IsRequeued`,
  `ResultId_NamesTheStepKindAndGeneration`, the JSON pins, the worker's `?gen=2` path.
- **Redis:** the verdict consumer's own `VerdictRedisConnection` (1 s connect, sync and async timeouts, client name
  `rpg-game-server-api-verdicts`) and a per-batch breaker in `VerdictCache` (the first Redis error of a batch skips the
  rest of its cache work; `BeginBatch` at each batch). Every key it deletes has a TTL (summary, current run and floors
  30 min, wallet 60 s, Submitted session 10 s, verdict 30 min, tombstones 2 min): a skipped delete is stale for at most
  that long; a skipped rollback invalidation can serve a voided battle's cached verdict up to 30 min. `VerdictCacheTests`.
- **Gauges:** `rpg_verify_dlq_messages` counts undecided steps with `dead_lettered_at` set (Postgres), not the topic's
  offsets; `rpg_verify_consumer_lag` peeks partitions with a lag of 2 or less with a `read_committed` reader
  (`KafkaConnection.Drained`, one call per pass) and counts 0 where only markers are left; larger lags are reported as they
  are (they can still count a marker per transaction; the alerts read Postgres). `Monitor_ACommitMarkerIsNoLag`, the
  updated `Monitor_ExportsTheConsumerLag_AndTheDeadLetters`. Dashboards: the DLQ panel is "Dead-lettered steps waiting for
  a redrive".
- **Sweeper:** the candidates and every Kafka read come before its transaction; the rewrite runs in a short one under the
  advisory lock, through the guarded update, which now also re-checks the outbox and parked rules.
- **Verdict size:** the largest legitimate result measured 2026-12-06 over 14,838 stored verdicts (dev and load-test
  databases) is about 34 KB (a segment step whose verified snapshot is 29.7 KB): far under the producer's 1,000,000
  bytes, so the topic keeps the broker default. Pinned as `golden/step_verdict_largest_measured.json` in
  `TheLargestMeasuredResult_IsFarUnderTheMessageLimit` (at least 8x headroom). Re-measure with
  `SELECT max(octet_length(verified_snapshot::text)) FROM run_actions` when content grows.
- **CLAUDE.md:** the `Rpg.Economy` and API rows, the "Exactly-once effects" and "Outbox" decisions (one pattern per
  boundary; the verifier is the outbox's one exception) and acceptance scenario 2. Spec `kafka-jobs` K5 and its gauge row.
- **Review round after the decisions (code-review high, 2026-12-06):** fixed: `rpg_verify_dlq_messages` counts only what a
  redrive can clear (the current epoch of an Active or Verifying run), so an ended run's dead letter no longer holds it above
  0; results carry `occurred-at` (their `At`), so `rpg_verdict_consumer_delay` records; the verdict breaker also closes for a
  single-message apply (the host's retry, the redrive); a 200 whose body the worker cannot read is `unreadable` and
  dead-lettered (`input_error`) instead of postponed for ever (`StepInputAnswer.Unreadable`); a missing `runs-internal` role
  is 403 code 1305 (`RunsInternalRequired`), not the economy-admin code 1302. Rejected: the multi-row CLAUDE.md edit (the
  user's decision 6).
- **One service-token guard (user, 2026-12-06):** the security review found that Analytics also took the verifier's token for
  a player's. The API's own guard became `Rpg.Hosting`'s `UseServiceTokenGuard()`, used by the API and Analytics: an
  allowlist on `azp` (`AuthOptions.PlayerClients`: `rpg-game`, and in the test realm `rpg-dev-tools`, the client the test
  accounts sign in through), not a list of service roles, so a new service client is refused by default; 403 1304 outside
  `/internal/**` (`StartsWithSegments`). Test tokens carry `azp`. Tests: `ServiceTokenGuardTests` (Hosting),
  `AServiceClientsToken_IsRefusedEverywhere` (Analytics, a signed token: its suite has no Keycloak), the real token in the
  API's `KeycloakAuthTests`. Gap noted in player-auth A6: `rpg-dev-tools`' own service account (test realm only).
- **e2e tools:** a scenario's `.sql` line is retried until it returns t or 30 s pass (like `.analytics-sql`): `wait verdict
  all` waits for battles, not every step, and Runs applies verdicts one hop later (`card_pack_bloodmoon` read a step still
  Pending once). The old `worker-stop` probe stripped every newline from the metrics (`tr -d` of a literal line break), so
  its awk never saw the busy-slots line; `busy_slots` strips `\r` only. `tools/dotnet_test.sh` idles out after 600 s, not
  300 s: run one project at a time (`--max-parallel-test-modules 1`), the worker suite prints nothing for about 5.5 minutes.
  The two e2e scenarios that need the bot to win are logged in the roadmap's open issues (fix planned for PR 3 or 4).

### PR 3, payouts from final facts (built 2026-12-06, `feat/economy-split-payouts`)
What was built:
- **Contracts:** `ActionVerified` gains `Facts` and `Outcome` (left out of the JSON when null; schema v1 regenerated, additive,
  BACKWARD-compatible with the committed v1 in Redpanda's registry, checked by hand against the old file and by
  `TheCommittedSchemas_AreBackwardCompatible_InTheSchemaRegistry`); `RunRejected` (`FactTypes.All`, topic `run.verified`,
  schema `RunRejected.v1.json`), `RunRejectedReasons` (Replay, Operator), `EconomyRunFacts` (group `rpg-economy-runs`,
  dead letter `economy-runs.dlq`); `FactIds.RunRejected` (`run-rejected:{runId}`); `ApiErrors.RunAlreadyFinal` 1109. Goldens
  `fact-action-verified-battle-facts.v1.json`, `fact-run-rejected.v1.json`.
- **Runs:** `RunFacts.VerifiedRowAsync` reads each Verified battle's stored verdict (`battle_sessions.verdict`: `facts`,
  `outcome`) into its `ActionVerified`; the one-time backfill (G12) writes them without (its history was paid by the old
  path; F5's "pre-4h facts"). The final fact (E19): `runs.final_fact`, claimed by `ClaimFinalAsync` (`UPDATE ... WHERE final_fact IS
  NULL`, new / again / taken) before `RunVerified` or `RunRejected` is written; `RunRejectedIfRejectedAsync` from the
  aggregator (reason Replay) and the operator endpoint (Operator); `RejectedAt` is the rejection time. `RunAggregator` no
  longer settles or voids anything (F8: the rollback starts after the prefix); `BattleVerdicts.CommitInTransactionAsync` and
  `StepStore.CommitInAsync` only commit verdicts. `Ops/RunRejectEndpoints.cs`: `POST /api/v1/admin/runs/{runId}/reject
  {reason}` (ops-admin): under the run row lock, 404 unknown, 409 1109 (`finalFact`, `status`) when the run has its final fact
  or is complete (the shared check's rule: Won, or Lost / Abandoned verified to its end, with a Verified genesis step when
  nothing was uploaded), else the verifier's own terminal rollback
  (`RunAggregator.RejectByOperatorAsync`: the tail after the verified prefix archived, epoch + 1, a `run_rollbacks` row and
  `rollback_reason` `Operator`, so the client is told 1108) with its facts (`RunRolledBack`, `RunEnded` Rejected, `RunRejected`
  Operator), a Pending genesis step voided, the run's and the archived battles' caches cleared (`RunSummaryCache.VoidBattlesAsync`),
  204.
- **Economy (hosted by the API):** `Economy/RunPayouts.cs`, a `FactConsumerHost` handler in `rpg-economy-runs` on
  `run.verified` (parked in `economy_parked_events`, dead letters on `economy-runs.dlq`); a battle's `ActionVerified` with
  `Outcome = Victory` and `Facts` is paid in one transaction with `economy_processed_events` through
  `ChallengeSettlement.SettleAsync` (no `pending`, no ruleset in `SettlementContext`; the cycle at `ReceivedAt` + the dev
  offset). A fact of another type or schema version, or without a player or run, is parked, never paid. `PendingGems.cs`
  is deleted. `ChallengeSettlement` checks the battle's ledger key before claiming the mark, so a mark is never claimed
  without its payment. `POST /api/v1/admin/economy-runs/redrive` (ops-admin). The wallet key is invalidated after the commit.
- **Migration `0021_final_facts.sql`:** pending ledger rows voided (`superseded`, key suffixed `#voided:<id>`); the status
  check and the `wallet_ledger_pending` index stay, so PR 3 reverts alone (section 7; user 2026-12-07); `runs.final_fact`
  filled from the outbox's `RunVerified` rows and from Rejected runs; `economy_processed_events`, `economy_parked_events`,
  `final_fact_backfill` (one marker row). **No deploy step:** at startup `Ops/FinalFactBackfill.cs` (a one-shot hosted job,
  the marker row taken `FOR UPDATE SKIP LOCKED`, 200 Rejected runs per transaction in `run_id` order, `done_at` once none
  is left) writes each Rejected run's `RunRejected` through the normal writer (`RunFacts.RunRejectedBackfillAsync`, the
  claim is "again"): reason `Operator` when `rollback_reason` says so, else `Replay`; `RejectedAt` its `ended_at`;
  idempotent by fact id. The analytics backfill (`RunFacts.BackfillRunAsync`) writes it too for a Rejected run from
  before the cutover.
- **Settlement switched off pauses the payouts** (user 2026-12-07): `Settlement:Enabled` false stops the payout consumer
  (`EconomyRunsOptions.Runs`); the facts wait on `run.verified` and are paid once it is back on, each decided at its
  battle's `ReceivedAt`, so a late payout is the same payout. The lag grows meanwhile (`EconomyPayoutsLagging` fires, as it
  should). The economy redrive is refused (409) while paused; a redriven fact's age is not recorded as a payout delay; an
  `ActionVerified` without its payload, action or battle is parked, never committed as unused (review round 4).
- **Fact counters after the commit** (user 2026-12-07): `FactMetrics`' written, skipped and final-fact counters record into
  a `FactTally` (Rpg.Hosting, an `AsyncLocal`) that each fact-writing transaction opens and commits after its own commit
  (`RunStore` start / end / actions / resume, `VerdictApplier`, `FactBackfill`, the operator reject, `FactRedrive`, which
  discards what a failed handle rolled back to its savepoint); a rolled-back transaction counts nothing.
- **Observability:** `rpg_economy_payouts_total{result}`, `rpg_economy_gems_paid_total`, `rpg_economy_payout_delay_seconds`,
  `rpg_economy_consumer_*`, `rpg_economy_runs_parked`, `rpg_final_facts_total{fact, reason}`; the lag monitor reads
  `rpg-economy-runs` (`rpg_verify_consumer_lag{topic="economy-runs"}`) and counts both parked tables every pass
  (`RunStore.ParkedAsync`: `rpg_verdicts_parked` was only set on a redrive since PR 2, so `VerdictsParked` could not fire). Gone: `rpg_settlements_total`,
  `rpg_ledger_transitions_total`, `rpg_gems_pending`. Grafana: the settlements panel reads the payouts, a new delay / lag /
  parked panel, the pending-gems panel shows gems paid and final facts. Alerts `EconomyPayoutsLagging` (p99 delay over 60 s
  or a growing backlog, 5 minutes) and `EconomyPayoutsParked`. Analytics reads `RunRejected` as `unused` (it has the
  rejection from `RunEnded`).
- **Tests:** worker suite (Runs' classes in process; `DrainPayoutsAsync` hands the outbox's `ActionVerified` rows to the
  production consumer after each step, `AutoPay` off for the broker test): `PayoutTests` (F3 `Payout_DuplicateFact_PaysOnce`,
  F4 `PayoutConsumer_KilledAfterCommit` on Redpanda, F5 `Payout_ReplayFromZero_NoDoublePay`, F6
  `Pending_Superseded_PaidOnceByFact` from a 0020 database, F8 `Rollback_NeverTouchesPaidBattles`, the facts and outcome
  on `ActionVerified`, an unknown version refused); `RecordedRunPayoutTests`: one recorded fixture (two players, four runs,
  a flawless completion, a rejected and replayed battle, a rejected run, a defeat, a boss without a rule) whose
  `wallets`, `completion_marks` and released ledger rows are dumped (ids and times replaced) to
  `golden/recorded_run_payouts.json`, written from the old pending path before it was deleted and matched unchanged by the
  new one. API: `FinalFactTests` (F25 `FinalFact_ExactlyOnce`, F26 `FinalFact_OperatorReject`, a complete run refused, the
  `received_at = submitted_at` pin on the real upload), `Monitor_CountsTheParkedResultsAndFacts`,
  `TheBackfill_WritesNoFacts_SoItPaysNothing`, `TheBackfill_WritesARejectedRunsRunRejected`, `AtStartup_EveryRejectedRun_GetsItsRunRejected_Once`,
  `OperatorReject_NeverTouchesTheVerifiedPrefix`, `RunAlreadyFinal_Is1109` (Contracts),
  `UnreadableVerdictFacts_AreCounted_AndPayNothing`, `RunsAwaitingFinalFact_AreCounted_AndListedOldestFirst`,
  `SettlementSwitchedOff_PausesThePayouts_AndTheBattleIsPaidOnceItIsBackOn`, `FactTallyTests` (Hosting); Analytics reads
  `RunRejected` as unused. The settlement tests assert the new
  metric and no pending or voided rows.
- **e2e:** the reward scenarios' metric lines read `rpg_economy_payouts_total`; `verify_battle` checks
  `rpg_economy_consumer_events_total{type="ActionVerified"}` where it checked pending transitions. All 36 green on 2026-12-07
  (the batch of 34 at `-j 4`, then `auth_keycloak_down` and `outbox_kafka_down` alone), with the e2e partition change below.

- **From the review, decided by the user 2026-12-07:**
  - **Unreadable verdict facts:** Runs logs an error (battle, run, seq) and counts `rpg_verdict_facts_unreadable_total` when a
    Verified battle's stored verdict has facts that do not read; its `ActionVerified` goes out without `Facts` (the run is
    not held for a server bug) and pays nothing. Alert `VerdictFactsUnreadable`. Runbook below.
  - **The payout consumer's wallet invalidation** uses the API's short-timeout Redis client (`VerdictRedisConnection`, 1 s),
    one delete per batch, skipped at once when it is not connected; a copy left behind expires with its 60 s TTL.
  - **Runs awaiting their final fact (F26):** gauge `rpg_runs_awaiting_final_fact` (Lost or Abandoned, no final fact, a step
    of the current epoch dead-lettered for good; counted by `BattleVerifyMonitor`), alert `RunsAwaitingFinalFact` (above 0
    for 15 minutes), and `GET /api/v1/admin/runs/awaiting-final-fact?limit=&after=` (ops-admin; oldest end first, limit
    1..500, default 100, `next` cursor `{ticks}.{runId:N}`; each run with its oldest dead-lettered step and reason).
  - **Dead-letter copies** are not publications (E6, root `CLAUDE.md`): the parked tables are the record, and every
    dead-letter alert reads them. `VerifyDeadLetters` now reads `rpg_verify_dlq_messages` (open dead-lettered steps in
    Postgres) instead of the worker's `rpg_step_jobs_total{result="dead_letter"}`.
  - **e2e:** `tools/e2e.sh` gives each scenario's fact topics 2 partitions and the dead-letter topics 1: at `-j 4` with
    the production 12 / 4 (and PR 3's `economy-runs.dlq`) the dev broker (`--memory 1G`) refused to create topics.

- **Review round 5 (fixed):** `VerdictFactsUnreadable` also fires on a series new in the last 10 minutes (the counter
  first appears at 1, where `increase()` reads 0); any deserialization failure is treated as unreadable, and its log line
  is written once the transaction commits (`FactTally.OnCommit`), so log and counter agree; `FinalFactBackfill` pauses 1 s
  between batches (the shared relay); the economy redrive is refused whenever the consumer is off (`EconomyRunsOptions.Runs`);
  the operator reject counts `rpg_run_verdicts_total{result="rejected_operator"}`, not a replay rejection; 0021 adds the
  partial index `runs_awaiting_final_fact`; the e2e worker gets the same small fact partitions.

**Runbook: unreadable verdict facts** (alert `VerdictFactsUnreadable`)
1. Find the battles: the API log line "its stored verdict's facts do not read" names each battle, run and seq; the counter
   says how many. Fix the cause (the verdict writer's and reader's `BattleFacts` contract) first.
2. For each battle, read what it earned from its stored verdict (`battle_sessions.verdict -> 'facts'`, by hand) and the
   rules in force at its `submitted_at` (`reward_rules`), as `ChallengeSettlement` would.
3. Credit each (character, challenge) in **one transaction** with all three rows the payout writes, never the ledger row
   alone:
   - `completion_marks` (player, character, challenge, cycle key from the battle's `submitted_at`, battle id): without it
     a later battle in the same cycle pays that challenge again;
   - `wallet_ledger` with `idempotency_key = 'mark:{battleId}:{character}:{challengeId}'`, `reason = 'completion_mark'`,
     status `released`, `released_at` now: the payout checks this key first, so a later automatic payout of the same
     battle (a re-emitted fact) pays nothing;
   - the wallet (`gems + amount`, `account_version + 1`).
4. Say so to the player: any other consumer of `Facts` never saw those completions either (Challenges' progress, 4j, when
   it exists, and Analytics' completion views). There is no tool for this; it should never be needed.

**Differences from the text above, to confirm with the user:**
- **The consumer reads `run.verified` only.** 2.2 also subscribes `run.facts` (for `run_locks`), which arrive with PR 4.
- **Payout labels:** section 5's set plus `no_reward` (a verified battle that is not a victory or reaches nothing).
- **`economy_processed_events` and `economy_parked_events` live in Runs' database (0021)** while the consumer is hosted by
  the API; they move to `rpg_economy` with PR 4 (3.5 names them there).
- **Old Rejected runs** get `final_fact = 'rejected'` from 0021 and their `RunRejected` from the startup job
  `FinalFactBackfill`; no deploy step (decided by the user 2026-12-07).
- **The operator reject also refuses a complete run without its final fact** (409, `status` in the body) and is the
  verifier's terminal rollback with reason `Operator` (a `run_rollbacks` row whose `reason` is `Operator`, not a
  `StepMismatchReason`; no anti-cheat event), both from the review. F26's "listed for ops" is the awaiting-final-fact gauge,
  alert and list (above).
- **Settlement switched off pauses the payouts** instead of skipping them as the old path did (decided by the user
  2026-12-07).
- **`rpg_final_facts_total` lives in `FactMetrics`** (both services write facts), reason `none` for `RunVerified`. It and
  every other fact counter count after the commit (`FactTally`, decided by the user 2026-12-07; before, they counted
  inside the transaction).

### PR 4a, the Economy service alone (built 2026-12-07, `feat/economy-split-service`)
What was built (the API unchanged and still serving everything; Economy not deployed, see section 7):
- **Contracts:** `Internal/EconomyCalls.cs` (`RunStartCheckRequest` with `DisplayName`, `RunStartCheckResponse`,
  `SessionFenceRequest`, `RunStatusResponse`), `ApiErrors.ServiceUnavailable` 1501 and `EconomyInternalRequired` 1306; JSON
  pinned by `TheEconomyCalls_Json_IsPinned`.
- **Shared code:** `Rpg.Hosting/Auth/ClientCredentialsTokens.cs` (the worker's token cache, moved: the worker's `ServiceTokens`
  and Economy's `RunsTokens` derive from it; `TokenException` moved with it); `PlayerAuth.EconomyInternalRole`. In
  `Rpg.Economy`, the seam `Cards/AccountSchema.cs`: the account table and "the run that holds the cards" are a schema object,
  `AccountSchema.RunsDatabase` (the monolith's `players` and `runs`, the default, so the API is unchanged) or Economy's
  `EconomyAccounts` (`accounts` and `run_locks`). `CardFailure.ServiceUnavailable` (503 1501). The dust asks for the lock with the
  orphan check only when the lock would hold its card (acquired at or before the lock).
- **`src/Rpg.EconomyApi` (:5400):** migration `0001_economy.sql` (3.5's tables over `accounts`, no battle foreign key,
  `wallet_ledger` status `released | voided` only, every id an identity; `run_locks` with `unlocked_characters` and `card_pool`;
  `economy_processed_events`, `economy_parked_events`, `economy_cutover`), runner lock key `rpg-econ`. Every economy endpoint at
  the API's paths (cards, packs, refunds, session, wallet, reward rules and cycle reset, pack types and card rates, the economy-runs
  redrive), the seeders, pack refunds, the gauges (`EconomyMonitor`: cards, packs, open run locks, parked facts). Internal:
  `POST /internal/v1/accounts/{playerId}/run-start` and `/fence` (role `economy-internal`, else 403 1306) in `RunLocks.cs`:
  the account lock, the replay by run id (before the fence: a retry answers what the first call locked), the session fence,
  `SnapshotForRunAsync`, one lock per player upserted at `clock_timestamp()`. **Late starts (user 2026-12-07):** run ids are
  UUIDv7 made by Runs (`Guid.CreateVersion7`), and Postgres compares uuids byte by byte, so a greater id is a later start. A
  call for a run older than the locked one is 409 1414 (`RunStartSuperseded`; in 4b Runs treats it as a stale start) and never
  replaces the newer lock (checked after the replay, and again in the upsert's `WHERE`); the same id is a retry (the same pool,
  the same party, else 1407). Assumption: Runs' hosts keep their clocks within NTP tolerance and one player's two starts are
  further apart than that; a host clock far ahead would make that player's next starts superseded until real time passes it. Until the card seeder's first pass the run start is
  503 1501 (a run started before the catalog would hold no pool). `RunFactsHandler` in
  `rpg-economy-runs` on `run.verified` (PR 3's payouts ported, the account row made if missing) and, **deviation (review,
  approved by the user 2026-12-07)**, the same handling in a second group `rpg-economy-locks` on `run.facts` (`RunLockFactsHandler`;
  `RunStarted` sets `started_seen_at`, `RunEnded` sets `ended_at`, each only for that run id; a lock fact of another version
  or a malformed one is parked): one group on both topics, as 3.7 says, would stop releasing locks whenever
  `Settlement:Enabled` pauses the payouts. Both handle every type, so a redrive from the shared parked table is right; while
  the payouts are paused it takes only a row parked from `run.facts` (the parked row's topic names the group that parked it).
  **Lag:** `EconomyLagMonitor` reads `rpg_economy_consumer_lag{group}` for both groups every `Monitors:Interval` (end offsets
  minus each group's committed offsets, as Analytics does). The alerts come with the deployment in 4b: `rpg-economy-locks`
  always alerts; only `rpg-economy-runs` is excused while settlement pauses it. Caches `economy:wallet:{id}` and
  `economy:catalog:{cards|packs}:{db}` (generation key per database). Postgres unreachable answers 503 1501 with a Retry-After
  (`PostgresUnavailableHandler`); readiness: Postgres required, Redis degrades. Metrics keep the API's names
  (`rpg_economy_payouts_total`, ...) plus `rpg_economy_run_starts_total{result}`, `rpg_economy_run_start_duration`,
  `rpg_economy_fences_total{result}`, `rpg_economy_orphan_checks_total{outcome}`, `rpg_economy_run_lock_facts_total{type,result}`,
  `rpg_economy_run_locks`. The copy: `Rpg.EconomyApi --copy-from` with `ConnectionStrings__CopySource` set (or the connection inline, which puts the password on the command line; `CopyCommand.cs`).
- **Runs (API):** `GET /internal/v1/runs/{runId}` (role `runs-status`, else 403 1305; `InternalStepEndpoints.cs`).
- **The orphan check (E8):** before a dust takes the account lock (review: never inside its transaction, so no row lock and no
  payout batch waits on Runs), `EconomyAccounts.CheckOrphanAsync` looks for a lock with no `RunStarted` after
  `Runs:OrphanAfter` (2 min since 4b, was 10) that would hold the card. Runs' own 404, or the run found ended (Won, Lost, Abandoned, Rejected:
  its `RunEnded` is only late), releases it; the run found in progress sets `started_seen_at` (asked once); anything else (a bare
  404, a 200 for another run, 5xx, timeout, token failure) refuses the dust 503 1501. Each write is one autocommit statement
  guarded by the run id. Inside the dust's transaction the lock is only read; one still unconfirmed there simply holds
  (`AccountSchema.HeldRunAsync` is a read, never a call to another service). Only a dust from the account's current session
  asks (a replaced one gets the fence's 1412, never a Runs call or a 503). Economy's token for it carries **`runs-status`**,
  a role of its own for `GET /internal/v1/runs/{runId}` (review: `runs-internal` would also let Economy read step inputs,
  each read a verify attempt); the verifier's `runs-internal` is refused there. 4b adds the role and the `rpg-economy`
  client to the realms.
- **The copy (2.6, E12):** refuses a non-empty target (F23) and a source with parked run facts; copies from one repeatable-read
  snapshot in one target transaction (`players` → `accounts`; the ledger without `pending` rows; `economy_processed_events`
  too, F5); a `run_locks` row per Active or Verifying run (its start as `locked_at` and `started_seen_at`, its pool); the
  identities set past the copied ids; every table's count and the sums of gems, dust and the ledger checked, recorded in
  `economy_cutover`, any difference rolls it all back.

Decisions made while building (for review):
- **Tests:** `tests/Rpg.EconomyApi.Tests` (61: run locks F12-F15, the run start's idempotency, late starts and UUIDv7 order in
  Postgres, roles and fence; endpoints over Economy's tables, F21, F22; payouts F3-F5, poison, the consumer on a broker incl. F4
  and F21's pause, the lag per group; the Runs client; the copy incl. F23, tested against a source built by the API's own
  migration scripts; `CardRuleTests`, 15 of the API's card-rule tests ported as they are: replays, request keys, concurrency,
  duplicates, pity, the stored draw seed, pack inventory, refunds, dust, craft, the admin's versioning, isolation). **The rest
  of the API suite's ~130 card, pack, wallet, reward-rule and session tests move in 4b** (user 2026-12-07: a shared fixture
  over both hosts was weighed and dropped, the two services' global `Program` classes and the tests' API-only services make it
  a rewrite; 4b ports the rest and deletes the API's copies).
- The run start's display name is kept only when Economy makes the account row (as the API's `EnsurePlayer`).
- Review round 2: a missing or unreadable `Cards:CatalogFile` / `Cards:SeedFile` stops the host (it would refuse every run
  start for good), and readiness has a `catalog` check (not ready until the seeder's first pass); the lock-fact counters and
  the orphan-check counters are recorded after their commit; while payouts are paused the redrive takes a parked `RunStarted`
  or `RunEnded` named by its `eventId` (nothing that can pay); `--copy-from=<connection>` is understood; the API maps
  `CardFailure.ServiceUnavailable` to 503 1501 too (latent there).
- `ClientCredentialsTokens` refuses a 200 without an `access_token` (`TokenException`, never cached), for the worker too.
- `Rpg.EconomyApi --copy-from` reads the source from `ConnectionStrings:CopySource` when no value follows (the password stays
  off the command line).
- Review round 3: cache invalidations wait for Redis' first connect (2 s at most) instead of being dropped while it connects,
  and every (re)connect bumps the catalog generation; the run start's replay must ask for the same party (stored in
  `run_locks.party`, sorted), else 409 1407; the orphan check counts a misconfigured client or an unexpected body as Runs
  unavailable (503, never 500) and `Runs:TokenEndpoint` must be empty or absolute; the API's 503 1501 carries its Retry-After.
- Review round 3's late-start finding: decided (user 2026-12-07) and built in 4a, Economy only, by UUIDv7 order (above).
  **Superseded in 4b** by one lock per run (PR 4b record, below): Economy no longer orders starts.
- Open for 4b: a start Runs refuses because the previous run is still Verifying would leave an orphan lock that unlocks the
  verifying run's cards early; Runs checks Active/Verifying before calling Economy (2.3's order). **Closed in 4b** by one lock
  per run: the verifying run's own lock holds.


### PR 4b, the cutover (built 2026-12-07, `feat/economy-split-cutover`; the Godot part below)
What was built:
- **Contracts and client:** `AdminGemGrantRequest(RequestKey, Gems, PlayerId?)` / `AdminGemGrantResponse(PlayerId, Gems,
  Replayed)` in `Economy/Wallet.cs`; `GameServerClient.GrantGemsAsync`.
- **Runs (API), `Economy/EconomyLink.cs`:** `EconomyOptions` (section `Economy`: `BaseUrl`, `Timeout` 3 s, `BreakerFailures` 5,
  `BreakerOpenFor` 10 s, `TokenEndpoint`, `ClientId` `rpg-runs`, `ClientSecret`, `ProxyTimeout` 30 s), `EconomyTokens`
  (client credentials, forgotten on a 401/403), `EconomyBreaker` (consecutive failures, open window, one half-open trial; a
  trial whose caller went away is released; open = refusing now, so the gauge closes past the window), `EconomyClient`
  (`run-start`, `fence`; 409 1412 with `currentSession` and 400 1409 are refusals; Economy's own quick 503 is unavailable
  but no breaker failure; anything else, a timeout or a token failure is unavailable and a breaker failure).
- **Run start (2.3, E7):** validation and the ruleset, then Runs' own pre-check (a Verifying previous run is 409 1101 without
  asking for a lock; a replaced session still hears 1412 first, from the fence), then the run id (`Guid.CreateVersion7`),
  Economy's run-start (refusals passed on; unavailable or breaker open 503 1501 with Retry-After 5, nothing written), then
  Runs' transaction with Economy's pool. **Review:** under the player row lock, a stored run of the player with a greater id
  makes this start 409 1414 (`StartOutcome.Superseded`): the older start must not abandon the newer run (the lock it added in
  Economy is an orphan the dust's check drops; kept after per-run locks, user 2026-12-07). `RunStore` lost the `acct:` lock, the fence and the snapshot (Economy's now).
- **Abandon (2.4, E10):** Runs' status first (404 for another player's or a missing run, 204 for a retried cancel, 409 1410
  for a Verifying run, 409 1101 for an ended one, none of them asking Economy), then Economy's fence (1412 passed on,
  unavailable 503 1501), then Runs' transaction. Once Economy has accepted a start, Runs' transaction is not cancelled by the
  client going away (review round 2).
- **The proxy (E2, `Economy/EconomyProxy.cs`):** YARP direct forwarding (`IHttpForwarder`), one endpoint per economy path, so the
  API's auth and the per-player `actions` rate limit apply before forwarding: GET `/wallet`, `/cards/catalog`,
  `/cards/collection`, `/packs`; POST `/account/session`, `/packs/refunds`, `/packs/{packId}/buy|open`,
  `/cards/{cardId}/dust|craft`; the admin `/admin/reward-rules`, `/admin/reward-cycles/reset`, `/admin/pack-types`,
  `/admin/card-rates`, `/admin/economy-runs/redrive`, `/admin/gems/grant` (roles checked by Economy). `/internal/**` is never
  routed (F24). Unreachable or too slow: 503 1501 with Retry-After; a client that went away is not counted.
- **Removed from the API:** the card, pack, wallet, reward-rule and refund endpoints, the catalog cache and seeders, the payout
  consumer (`RunPayouts`) and its settlement options, the economy metrics (`rpg.completion_marks` and
  `rpg.reward_rule_lookups` too), the economy-runs redrive (forwarded to Economy now), `Cards:*` and `Economy:Seed*`; the
  reference to `Rpg.Economy`. The Runs database keeps its economy tables (no migration drops them in 4b); nothing reads them.
- **Metrics:** `rpg_economy_call_seconds{call,outcome}`, `rpg_economy_breaker_open`, `rpg_proxy_requests_total{route,status_class}`
  on the API; `rpg_economy_payouts_paused` on Economy (the lag alert's excuse).
- **Economy:** `GemGrants.cs`, `POST /api/v1/admin/gems/grant`, mapped only in Development, role `economy-admin` (else 403 1302):
  one transaction under the key's then the account's advisory lock, ledger row `admin_grant` keyed `admin-grant:{key}`, the
  wallet and its account version; a replay answers `Replayed: true`, the key for another player or amount 409 1408.
  `SettlementRegistration.AddSettlementOptions` (the clock-offset rule, shared with the worker suite's harness).
- **Keycloak:** `rpg-runs` (role `economy-internal`) and `rpg-economy` (role `runs-status`) in both realms, shaped as
  `rpg-verifier`; the test realm's fixed secrets `rpg-runs-secret-not-for-production` / `rpg-economy-secret-not-for-production`,
  the player realm none. Each service role has exactly one holder (`RealmFileTests`).
- **Infra:** compose `economy-postgres` (:5434) and `economy` (:5400, profile `economy`, `infra/economy/Dockerfile` with the seed
  files); `ECONOMY_POSTGRES_PASSWORD`; Prometheus scrapes `rpg-economy`; alerts `EconomyPayoutsLagging` (now Economy's lag, excused
  while `rpg_economy_payouts_paused`), `EconomyRunLocksLagging` (never excused), `EconomyUnreachable` (breaker open 1 min,
  critical; fires on calls that fail without any success too, review round 2) and `EconomyDown` (`up{job="rpg-economy"}`); the
  verification dashboard's payout panel reads Economy's two lag groups. `dev_stack.sh` starts Economy before the API (always: the API needs it), with the seed files; the services'
  Development settings name the test realm's token endpoint and secrets. `e2e.sh`: every scenario runs its own Economy (port
  5400 + index, its own database on economy-postgres, the scenario's prefix); `#! env` lines go to both; `.economy-sql` and
  `.economy-metrics` checks; `e2e economy-stop` / `economy-start`. The scenarios' economy checks moved to those files (one
  translation: `players.account_session` is `accounts.account_session`).
- **Tests:** `EconomyLinkTests` (API, Economy faked by `FakeEconomy` behind the named HttpClient): F10 (down, breaker open, fast
  fail, half-open, the gauge), the pool stored, 1412 / 1409 / 1414 passed on, Economy's own 503, the Verifying pre-check and
  1412 precedence, the older start superseded, F16 (the fence: replaced, down, retried cancel, not found), the proxy (forwarding,
  passing through, 503 1501, rate limits), F24. The API's card, session, wallet, reward-rule and pack-drawer tests moved to
  `tests/Rpg.EconomyApi.Tests` (the run start played by `RunCalls`: the internal call with Runs' token; assertions on Runs' rows
  became `run_locks`); the Runs-only ones stayed (migration 0004 in `MigrationTests`, the outbox trace parent in `OutboxTests`,
  the abandon's own answers in `EconomyLinkTests`); `RunStart_WithCardsOff` was dropped with the API's switch. Economy's
  `GemGrantTests` (grant, replay, key reuse incl. two players at once, role, validation, 404 outside Development; the wallet's
  voided rows). The worker suite pays through Economy's `RunFactsHandler` into a second database per harness (accounts made as
  the run start would; `SettlementTests.CrashBeforeTheCommit` now fails inside Runs' verdict transaction: one transaction over
  both databases no longer exists, a payout failing after Runs' commit is redelivery's, covered by the consumer tests;
  `PayoutTests.Pending_Superseded` copies the migrated Runs database with the production `CopyCommand`).

Decisions made while building (for review):
- **Runs always asks Economy at a run start;** the API's `Cards:Enabled` is gone (2.3 says "if `Cards:Enabled`"): Economy decides
  the pool (none without a catalog), and the session fence stays on.
- The proxy's admin routes are the paths that exist (`/admin/pack-types`, `/admin/card-rates`, ...), not E2's `/admin/cards/**`;
  the breaker guards the internal calls only (the proxy answers 503 per request).
- 1414 is Runs' own answer now (a start older than a stored run); Economy no longer orders starts (per-run locks, below).
- Five e2e checks are now true by construction (Economy's ledger holds no `pending` and, for these scenarios, no voided rows):
  `verify_tampered`, `verify_fabricated_conditions` (two), `outbox_kafka_down` (two halves); kept.
- An account a payout or the grant made first has no display name; the first run start fills an empty one (review round 2).
- Review round 3: the run-start call to Economy is bounded by `Economy:Timeout` only (never the client's cancellation), as
  Runs' write after it; only the half-open trial reopens the breaker (a call in flight from before it opened fails late without
  letting a second trial out); `Economy:TokenEndpoint` and `ClientSecret` are required in Production and Staging (the API
  suite's factory answers tokens from a stand-in endpoint); `EconomyUnreachable`'s failure clause needs five failed calls in
  5 minutes; the API starts before Economy in `dev_stack.sh` and `e2e.sh` (it creates the topics Economy's consumers read, a
  fresh prefix's too); the compose container's environment is `${ECONOMY_ENVIRONMENT:-Development}` (a deployment sets
  Production: no gem grant, no clock offset).
- **One lock per run (review rounds 1-3, decided by the user 2026-12-07):** Economy used to move the player's single lock to
  the new run before Runs' transaction, so a start Runs then never wrote (the previous run turned Verifying in between, a
  database error) left the run in play unlocked. Now each run has its own lock (migration 0002, PK `(player_id, run_id)`):
  the start inserts, each lock is released only by its own run's `RunEnded` or the orphan check (which now checks every
  unconfirmed old lock that holds the card), and the 4a guard by UUIDv7 order (Economy's 1414) is gone, since a late start
  only adds an orphan. Tests: `Lock_AStartRunsNeverWrote_LeavesThePreviousRunsLockHolding`,
  `Lock_ALateStartOfAnOlderRun_AddsAnOrphan_AndBsLockHolds`, `Lock_ANormalStart_ReleasesThePreviousLock_ByItsRunEnded`
  (replacing `Lock_Orphan_ReplacedByNextStart` and `Lock_LateStartOfAnOlderRun_IsSuperseded`). Review (4b, Godot round): the
  run Economy **names** (the collection's `activeRunId`, the 1403's run) is the newest *confirmed* open lock (its `RunStarted`
  arrived), an unconfirmed one only when none is confirmed; the hold time stays the newest open lock's. So an orphan is never
  shown as the player's run; for the seconds before a new run's `RunStarted` the previous run is named. Runs' superseded
  check (1414) counts only runs still in progress, so an ended run with a greater id (a host clock that stepped back) never
  blocks a start.
- **The dust right after Cancel run (e2e `card_ui_run_lock`, decided by the user 2026-12-07):** the lock is released by the run's
  `RunEnded` over Kafka, so the same dust sent at once used to be refused 1403. Economy now asks Runs about any open lock that
  would refuse a dust (E8) and releases it when the run has ended. Tests: `Dust_RightAfterTheRunEnded_GoesThrough_BeforeItsRunEnded`
  (the late `RunEnded` changes nothing), `Dust_ALockWhoseRunIsInPlay_OrRunsDown_Is1403`; no client retry.
- **A refused start's lock after a grace (decided by the user 2026-12-07; was the 4b open item "release call on Runs'
  refusals"):** no new endpoint. Runs' start transaction is bounded by `Economy:RunWriteTimeout` (20 s, `RunEndpoints`):
  held up past it, it is cancelled, nothing is written, the start answers 503 1501 with a Retry-After and counts
  `rpg_run_starts_total{result="write_timeout"}`. Economy's `Runs:OrphanAfter` drops from 10 minutes to 2, well above that
  bound, so a lock whose run Runs does not know (404) is dropped at the next dust once it is 2 minutes old, and never while its
  run could still commit. Tests: `EconomyLinkTests.RunStart_AWriteHeldUpPastTheLimit_Is503_AndWritesNothing` (the player's
  row held by another transaction), `RunLockTests.Lock_ARefusedStartsLock_HoldsWithinTheGrace_AndIsDroppedPastIt`,
  `Lock_ARunCommittedDuringTheGrace_KeepsItsLock`, and the existing `Lock_OrphanCheck_RunsDown_Refuses` (503).
- **Alert unit tests (user 2026-12-07):** `infra/prometheus/alerts.test.yml` (promtool `test rules`) checks
  `EconomyUnreachable` (fires on the open breaker and clears; fires on calls that only fail; not while other calls succeed; not
  on one slow start), `VerifyDeadLetters` and `RunsAwaitingFinalFact` (fire and clear), and both Economy lag alerts
  (`EconomyPayoutsLagging` silent while settlement is paused, `EconomyRunLocksLagging` alerting either way). Each expected
  alert carries the rule's own annotations. Run by `Rpg.Hosting.Tests.AlertRuleTests` in the Prometheus image of
  `docker-compose.yml` (a Docker suite; `Rpg.Contracts.Tests` stays Docker-free).

Godot part (2026-12-07, the user's OK for the two `presentation/` lines):
- **The start's 503 path (3.9):** `ServerLink.start_run` asks a 503 again (its Retry-After, else backoff to
  `retry_max_seconds`) until the server answers otherwise, when started from the main menu; elsewhere (Play again on the run-end
  screen, where Go offline is not offered) it gives up after `start_unavailable_attempts` (5) and shows the 1501 (review).
  The wait key is `ServerLink.START_WAIT_KEY`; the connecting pop-up (`presentation/demo/ui/connecting_popup.gd`) offers
  Go offline under it, which retires the link (its retry loop parks). Tests: `test_account_session`
  `test_a_run_start_economy_refuses_503_waits_and_starts_once_it_answers`, `..._offers_go_offline` and
  `test_a_run_start_away_from_the_menu_gives_up_on_503`.
- **The dust block (E18):** `CollectionModel.entries(..., run_pool)` locks an owned card in the active run's pool even when the
  collection does not say so; `ServerLink.active_run_card_pool()` / `GameMain.active_run_card_pool()` give the linked run's
  pool while it is Active; `presentation/demo/ui/cards/collection.gd` passes it. Test:
  `test_card_ui.test_collection_model_locks_the_active_run_s_pool`.
- **The gem grant from the console:** `server gems <amount> [player=me|<id>]` (a new request key per call) through
  `ServerBridge.GrantGems` (debug builds only). Test: `test_e2e_tools.test_server_gems_command`.
- **e2e:** `economy_split` (the titan's won run paid by Economy, read through the proxy; Runs' own economy tables stay empty;
  one lock, confirmed and released) and `economy_down` (Economy stopped mid-run: the run is still verified; a start meanwhile
  waits under the pop-up and goes through once Economy is back; the payouts and the first run's lock release follow).
  `card_pack` and `card_ui_run_lock` get their 100 gems from `server gems` (roadmap 2026-12-06: no win needed;
  `card_pack` still replays its pooled run and accepts Won or Lost).

### PR 5, economy facts (built 2026-12-07, `feat/economy-split-facts`)
What was built:
- **Contracts:** `Facts/EconomyFacts.cs`: `EconomyFactTopics.EconomyFacts` (`economy.facts`), `EconomyFactTypes` (the seven of 3.4),
  `GemsCreditedReasons`, the seven v1 records of 3.4 unchanged. Goldens `tests/Rpg.Contracts.Tests/golden/economy-fact-*.v1.json`
  (`EconomyFactContractTests`: byte for byte, round trip, every type, names pinned, no type shared with the run facts) and the
  schemas `Facts/schemas/<Type>.v1.json` beside the run facts' (one folder: the known-type check reads both lists); the API suite's
  schema-registry BACKWARD test registers them too.
- **Writer (`Rpg.Economy/EconomyFactWriter.cs`):** `EconomyFactWriter.WriteAsync` inserts one envelope (v1, `RunId` empty unless the
  fact is a battle's payout) into `economy_outbox` through the shared `OutboxWriter` with the conflict skip, keyed by the player, in
  the caller's transaction. `EconomyFactIds`: UUIDv5 in the system namespace of `gems-credited:{ledger key}`,
  `pack-bought|pack-opened|card-dusted|card-crafted:{player}:{request key}`, `pack-refunded:{player}:{refund key}`,
  `session-started:{player}:{session}` (Python `uuid5` vectors pinned). A replayed request is answered before any write, so it adds
  no fact; a redelivered payout finds its marks and writes none.
- **Where:** `CardStore` (session start, buy, open, dust, craft, refund: `PackRefunded`, plus `GemsCredited` reason `refund` when gems
  were paid), only when `AccountSchema.FactsOutbox` names a table (Economy's `EconomyAccounts`; the monolith's schema, used by the copy's
  tests, has none); `RunFactsHandler.PayBattleAsync` one `GemsCredited` (reason `completion_mark`) per grant, `Grant` gaining
  `CycleKey` and `LedgerKey`; `GemGrants` (see below).
- **Economy service:** migration `0003_economy_outbox.sql` (Runs' outbox shape, `destination = 'kafka'` only); `EconomyOutbox.cs`
  (`Routing`: the one fact topic, no jobs; `EconomyKafka`: Economy's idempotent producer and the creator of `economy.facts`,
  `Kafka:FactPartitions` partitions, kept forever, never recreated once deleted (rows park after the sink's 10 s grace, as F14),
  disposed as Runs' `KafkaConnection`); the shared `OutboxStore` over `economy_outbox`, `KafkaOutboxSink`, `OutboxRelay` (section
  `Outbox`); `EconomyMetrics` is the relay's `IOutboxMetrics` (`rpg_outbox_published_total`, `rpg_outbox_publish_duration_seconds`)
  and `EconomyMonitor` sets `rpg_outbox_pending`, `rpg_outbox_oldest_unpublished_age_seconds`, `rpg_outbox_dead_lettered` (Runs'
  names; the `job` label tells them apart); meter `Rpg.Facts` exported (`rpg_fact_messages_published_total`); the relay's spans.
  Readiness does not wait on Kafka (F27).
- **Grafana and alerts:** the verification dashboard's outbox panels are split by `job`, and the analytics pipeline's F11 panel reads
  Runs' fact messages only (review: Economy's were summed into Runs'). Alert `EconomyFactsDeadLettered`
  (`rpg_outbox_dead_lettered{job="rpg-economy"} > 0`, review round 2: a deleted `economy.facts` dead-letters every fact after 10 s and
  nothing else showed it), unit tested in `alerts.test.yml`.
- **e2e:** `.economy-facts` files (`<FactType> <n>`: at least n messages on the scenario's `economy.facts`, read with `rpk`, bounded
  by `timeout 15`, retried for 30 s); `economy_split` expects a `GemsCredited` and a `PlayerSessionStarted`.
- **Tests:** `EconomyFactTests` (every account action's fact once, a refused action none, a refund's two facts, a payout's fact per
  grant and none on redelivery, a payout rolled back leaves no fact, the admin grant's, the id vectors, F27 `EconomyOutbox_Drains`:
  relay off → facts wait, balances right, the gauge shows 2; Economy back → the topic is created and both facts arrive with their
  headers).

Decisions (agreed with the user 2026-12-07, after review):
- **`GemsCredited` for the Development-only admin gem grant, reason `admin_grant`** (added to 3.4): every gem credit has its fact, so
  a consumer that follows balances from the facts stays right on dev and e2e data. Outside Development the grant does not exist
  (`GemGrantTests.TheGrant_DoesNotExist_OutsideDevelopment`).
- **Ordering by `AccountVersion`** (3.4): a dead-lettered row does not hold back its player's later facts (the shared relay's rule,
  Runs' too), so a redriven fact arrives after newer ones. Every fact with a balance carries the account version it is "as of"
  (the existing `wallets.account_version`, which every wallet change already moved: no second counter); a consumer keeps the newest.
- **Redrive `POST /api/v1/admin/economy-outbox/redrive`** (ops-admin, forwarded by Runs' proxy; `EconomyOutboxRedriveResponse(Rows)`):
  puts every dead-lettered, unpublished row back for the relay; counted in `rpg_redrives_total{target="economy_outbox"}`. Its own
  endpoint beside `economy-runs/redrive`, not Runs' endpoint moved to Rpg.Hosting (that one keeps its RabbitMQ-era clause and metrics).
- **Pack facts carry their pack version**, and `PackOpened` its opening id, while v1 has no consumer.
- **Outbox gauges read only unpublished rows** (shared `OutboxStore.StatsAsync`, `WHERE published_at IS NULL`) through a partial index
  on `(destination, created_at)`: `economy_outbox_stats` (0003) and Runs' `outbox_stats` (migration 0022).
- **e2e `card_pack_bloodmoon`, `card_ui_replay`** take their gems from the grant (as `card_pack`), no longer from the bot winning its
  run (they failed when it lost; a win's payout is tested elsewhere).
- No fact counters of "written" (`rpg_facts_written`) for Economy: the relay's publish counter and the outbox gauges cover it, and
  nothing is counted before a commit.

~~Open: `economy_outbox` keeps published rows (no retention, as Runs' outbox: 7b).~~ Closed by spec `data-retention` DR4 (7b): the
shared relay deletes a row on confirm; migration 0006 deleted the rows published before.

### PR 6, the contract step and the measurement (built 2026-12-07, `feat/economy-split-contract`)
What was built:
- **Migration `0023_drop_economy_tables.sql`** (the number moved: PR 5 took 0022 for the outbox gauges' index): one
  `DROP TABLE` of section 3.5's copied tables (`account_requests`, `card_ledger`, `card_holdings`, `card_rates`, `pack_ledger`,
  `pack_inventory`, `pack_openings`, `pack_pity`, `pack_types`, `cards`, `catalog_versions`, `wallet_ledger`, `wallets`,
  `completion_marks`, `reward_cycle_resets`, `reward_rules`) and of PR 3's consumer tables (`economy_processed_events`,
  `economy_parked_events`: Economy's since 4b, copied at the cutover), then `players.account_session` (E13). **No CASCADE:** the
  tables' keys point at each other, at `players` and (`completion_marks.battle_id`) at `battle_sessions`, so anything else depending on them (a view, a key from a Runs table)
  fails the migration and its transaction drops nothing. Runs' database then holds `players` (id, display name, created),
  runs, floors, actions, battle sessions, steps, rollbacks, verdict parking, the outbox and the backfill markers. Nothing in Runs
  read these tables since 4b (checked: no reference outside the migrations).
- **The copy after the contract:** `CopyCommand` refuses a source with no economy tables (`CopyRefusedException` naming 0023)
  instead of failing on a missing table; Economy's database is untouched.
- **Tests:** `MigrationTests.Migration0023_DropsTheEconomyTables_KeepsRunsOwn` (a database at 0022 with a player, a run, a wallet,
  a ledger row and a card: every economy table and the column gone, the player and the run kept, a second runner a no-op) and
  `Migration0023_AnUnexpectedDependency_FailsIt_AndNothingIsDropped` (a view over `wallets`: 2BP01, every table still there, 0023
  not recorded); `Migrations_CreateSchema_ThenAreANoOp` lists Runs' own tables and the players columns. The older migrations'
  tests (0006, 0007, 0011, 0012, 0014) check their data through a test runner stopped before 0023 (`RunnerBefore`, the same
  `EmbeddedMigrationRunner`), the schema they were written for. `CopyTests` build the source up to 0022 (the cutover's schema)
  and gain `Copy_RefusesASourcePastTheContractStep`; the worker's `Pending_Superseded_PaidOnceByFact` applies 0021-0022 by hand
  and reads the superseded row from Economy's copy; `FinalFactTests.OperatorReject_NeverTouchesTheVerifiedPrefix` no longer
  writes a wallet into Runs; what it asserted (a reject never takes back the verified prefix's pay) is now the worker suite's `PayoutTests.RunRejected_NeverTakesBackAVerifiedPayout` on Economy's side. **That test only shows that payouts ignore `RunRejected`** (the handler's default arm, `Unused`); it does not drive the operator reject through Runs and the relay (decided with the user: the handler test covers the guarantee, since nothing in Economy reacts to a run's rejection). e2e `economy_split.sql`: Runs' economy tables are gone (was: empty).
- **The measurement tooling (section 5):** `tools/load_baseline.sh` uses `dev_stack.sh`, whose worker runs on the host, not the
  compose verifier, so PR 2's open route question does not arise (checked; nothing to fix). The worker no longer records the
  pickup delay (Runs does since PR 2), so each pass now also scrapes Runs (:5000) and Economy (:5400) at its start and end
  (`server-metrics-*.txt`, `economy-metrics-*.txt`; neither is restarted between passes, so `load_report.py` takes the
  difference) and samples their consumer lag gauges every 5 s (`lag.tsv`). The report gains `economySplit`: end-to-end
  verification (`rpg_verify_end_to_end_seconds`, bucket estimates beside the exact `verdictSeconds` from Postgres), the run
  start's Economy call (`rpg_economy_call_seconds{call="run_start"}`, with outcomes), the payout delay
  (`rpg_economy_payout_delay_seconds`), the mean verdict apply time and the lag peak per series (Economy's by group, Runs' by topic: steps, retry, verdicts). A delta needs both scrapes (an empty or missing one gives null, never a lifetime figure); the sampler starts after the C2 second worker is up and is killed at the pass end and on any exit. Before the end scrapes the pass also waits (up to 300 s) until Economy's payout group has no lag, so the last payouts are in this pass; a pair with a missing scrape gives null figures, never zero. Old reports and
  scrapes without them still read (the pickup falls back to the worker's scrape).
- **Docs:** target architecture (4h built; the stateless verifiers' claim check; payouts from `run.verified` with no voids; the
  run start and the dust lock as decided; the topics table with `RunRejected` and without `GemsVoided`; the two open questions
  answered), game-analytics G22 (`RunRejected` on `run.verified`), roadmap (the 4h row and an as-built note), system map, root
  `CLAUDE.md` (the API row's migrations; the target architecture's built slices).

- **The guard on 0023 (user, 2026-12-07, E12):** a `DO` block first in 0023 raises `RPG01` (message and a hint naming
  `--copy-from` and `--mark-copied`) when the economy tables hold rows and `economy_copy_marker` is missing or empty; the
  runner's one transaction records nothing. `Rpg.Hosting`'s `MigrationRefusal` (`RPG01`) makes `StartupMigration` log it as
  critical and stop the service (exit code 1) instead of retrying every 5 s; any other failure is still retried
  (`StartupMigrationTests`). `CopyCommand` writes the marker (`MarkerDdl`: `id = 1`, `copied_at`, `marked_at`,
  `target_database` (a name, never a connection string), `how` = `copy` | `mark_copied`) in its own transaction after
  Economy's commit; a failure there is `CopyMarkerException` (exit 3: the copy stands, run `--mark-copied`). **The source
  connection must be the owner of Runs' tables** (the role the API migrates with) or a member of it (review round 3): only
  it can lock the tables `IN SHARE MODE` (SELECT is not enough) and only its marker is one the API's 0023 surely reads; any
  other role is refused before anything is copied or written (`CopyTests.ARoleThatDoesNotOwnRunsTables_*`). The copy and the marker
  share one clock reading (`economy_cutover.copied_at` = the marker's). `--mark-copied` exits 2 when refused, 3 when it
  cannot reach or write Runs. Economy's `Program` returns `Environment.ExitCode`, so a refused migration exits 1 there too.
  `--mark-copied` (`CopyCommand.MarkCopiedAsync`, same source settings as `--copy-from`) refuses with no `economy_cutover`
  row, on a Runs database already past 0023, and on any difference from the record, listing each one; it writes nothing then.
  Tests: `MigrationTests.Migration0023_RowsWithoutAConfirmedCopy_AreRefused_NothingDropped` (no table, empty table),
  `Migration0023_AnyDataEconomyWouldNotReseed_IsRefused` (a parked payout, a session, a reset, an operator's rule),
  `CopyTests.AfterTheCopy_RunsContractStep_Applies` (the real marker against the real 0023 file), `CopyTests.MarkDiscarded_*`,
  `AnExistingMarker_IsKept`,
  `Migration0023_EmptyEconomyTables_NeedNoMarker`, `Migration0023_DropsTheEconomyTables_KeepsRunsOwn` (with a marker);
  `CopyTests.MarkCopied_*` (unchanged → marked even with new players; no copy in Economy; a ledger row added; a balance
  changed with the same counts) and the copy's own marker. `MigrationRunner.LockKey` is internal (visible to the API tests),
  so the tests' stopped runner shares it.
- **`--mark-discarded` (user, 2026-12-07):** for a Runs database whose Economy was seeded fresh, not copied (a dev or test
  database: `--copy-from` refuses a seeded target, `--mark-copied` has nothing to confirm). Requires `--yes-discard` with the
  Runs database's own name; refused when Economy records a copy (that is `--mark-copied`'s). It logs every table's rows and
  the sums thrown away, then writes the marker with `how = discarded` and no target (a CHECK ties the two). The name is the
  database the connection really reaches (`current_database()`). Works on a database left behind before Runs' 0021 (only
  the tables it has are measured). Exit 2 refused, 3 unreachable.
- **The marker is written under lock (review round 2):** each of the three writes the marker in one Runs transaction that
  locks the economy tables `IN SHARE MODE` and measures them again; for a copy or `--mark-copied` any difference from
  Economy's record refuses (after a copy: `CopyMarkerException`, "Runs changed after the snapshot": reset Economy and copy
  again). A marker already there is kept and logged, never overwritten.
- **Docs (point 4 of the review with the user):** target architecture no longer calls the 4i numbers pending (they are in
  `kafka-jobs` 5.4).

**Measurement (2026-12-07/08 overnight, section 5).** As `kafka-jobs` 5.4: R=4, P=2, 3 passes per profile, one worker with
2 slots (C2: two workers), the same machine (AMD Ryzen 7 9800X3D, 16 logical cores, 31 GB RAM, Docker 16 CPUs / 15.2 GiB),
nothing else running, the host worker of `dev_stack.sh`, on a fresh database (`DEV_STACK_DB=rpg_load_split`, Economy on
`rpg_economy_rpg_load_split`). Build: this branch at `5221871`. Raw reports: `build/load/20261207_231320-*` and
`build/load/20261208_*` (git-ignored). Cells are the median of 3, the range in brackets, times in seconds; the "4i" rows
are `kafka-jobs` 5.4's Kafka rows.

| Build | Profile | Steps | Pickup p50 / p95 / p99 | Verdict p50 / p95 | Steps/min | Backlog peak / drain | Crash recovery | Run wall p50 / p95 |
|---|---|---|---|---|---|---|---|---|
| 4i | A | 908 [853-916] | 25 [23-25] / 82 [73-96] / 112 [111-115] | 27 [25-27] / 66 [66-79] | 48.8 [46.8-48.9] | 74 [64-90] / 245 [157-854] | | 563 [537-575] / 599 [581-601] |
| 4h | A | 920 [860-946] | 24 [23-25] / 83 [70-93] / 113 [110-115] | 27 [25-28] / 69 [64-73] | 46.7 [46.6-46.8] | 68 [64-74] / 355 [260-861] | | 558 [533-597] / 621 [584-702] |
| 4i | B | 872 [862-880] | 39 [37-39] / 116 [115-126] / 239 [233-265] | 39 [38-40] / 113 [113-122] | 47.8 [45.9-48.7] | 109 [103-120] / 568 [206-712] | | 1039 [1006-1051] / 1104 [1064-1120] |
| 4h | B | 878 [844-910] | 39 [37-49] / 208 [145-224] / 282 [269-285] | 39 [38-51] / 148 [125-152] | 46.0 [46.0-46.6] | 134 [106-148] / 547 [495-563] | | 1094 [1070-1181] / 1119 [1098-1188] |
| 4i | C | 900 [826-928] | 26 [23-27] / 97 [60-98] / 115 [108-116] | 27 [25-29] / 76 [62-78] | 47.2 [47.2-48.2] | 76 [76-86] / 719 [133-776] | 5.7 [5.7-5.8] | 587 [516-611] / 613 [536-633] |
| 4h | C | 904 [794-914] | 26 [23-26] / 91 [70-96] / 114 [110-117] | 28 [25-28] / 72 [64-78] | 45.6 [43.9-46.3] | 69 [62-76] / 129 [127-800] | 8.1 [8.1-8.2] | 593 [539-614] / 671 [562-674] |
| 4i | C2 | 846 [810-910] | 21 [20-22] / 68 [63-86] / 110 [109-113] | 22 [21-24] / 64 [63-71] | 51.3 [51.0-52.3] | 72 [68-72] / 119 [108-701] | 1.6 [0.1-1.8] | 491 [476-554] / 535 [524-588] |
| 4h | C2 | 874 [840-924] | 24 [24-24] / 94 [91-95] / 115 [114-115] | 26 [25-26] / 75 [70-78] | 49.1 [47.5-50.5] | 70 [64-76] / 334 [319-884] | 0.8 [0.4-2.0] | 541 [541-546] / 580 [577-610] |

Every pass: all steps decided, none dead-lettered, none left pending; C / C2 retried 2-3 steps per pass (the killed
worker's jobs), A / B none. Every run-start call succeeded (4 per pass, none refused, unavailable or breaker-open). One
run lost (C2 pass 3) is a game outcome.

**What the split adds, measured directly:**
- **Run start's call to Economy:** under 25 ms in 11 of 12 passes and under 50 ms in all (4 calls a pass, so the
  reported percentiles are interpolated inside one bucket: an upper bound, not a distribution).
- **Payout delay** (a battle's `ActionVerified` to its payout committed in Economy): **mean 0.23-0.27 s** (exact: the
  histogram's sum over its count), 411-487 payouts a pass, every one under 0.5 s (all in the 0.25-0.5 s bucket or below;
  the reported p95 / p99 of 0.47 / 0.49 s are interpolation inside it). This is about one relay poll (250 ms), as 4.2 of
  the target architecture expected.
- **Economy's lag:** the payout group `rpg-economy-runs` peaks at 0-31 messages and drains with the pass; the lock group
  at 0-1. Economy is never the bottleneck: Runs' `verify.steps` lag peaks at 54-139 in the same passes.
- **The stateless worker's own cost per job** (new timers since `kafka-jobs` 5.4): 6 ms outside Godot (the input fetch
  from Runs and the Kafka transaction with the verdict), 67-81 ms handing the result back to the poll loop. Runs applies
  a verdict in 12-13 ms (mean).

**Against 4i.**
- **Time to verdict** (exact, Postgres timestamps): the same at the median in A, B and C (27 / 27, 39 / 39, 28 / 27 s);
  C2 26 against 22 s. The p95 is within 4i's range in A and C; **in B it is longer: 148 [125-152] s against 113 [113-122]**,
  and the ranges do not overlap. Not explained by this measurement. Not the split's hops: a payout happens after the
  verdict, the run-start call is 4 calls a pass, the verdict apply is 12 ms and the verdict topic's lag stays at 1-8. The
  spike's backlog was deeper (peak 134 against 109), so the tail is queueing in `verify.steps`; why it was deeper is not
  isolated. Content, combat, the step verifier and the bot are unchanged since 4i's build (`5d39809`; only the bot's
  `server` console commands changed), so the difference lies in the stack (the stateless worker, Economy and Analytics
  now running beside it) or in the machine on the night; re-running `5d39809` on this machine would separate the two.
- **Throughput:** 4-5 % lower at saturation (A 46.7 against 48.8, B 46.0 against 47.8). Godot's own time per step grew
  from 2.24-2.31 s to 2.31-2.36 s with the same content (it times only the Godot process, so it is not the split's hops;
  more services share the machine than in 4i), which lowers the 2-slot
  ceiling from about 53 to about 51 steps/min; against that ceiling the slots reach 90-91 % in A and B, as in 4i (87-93 %).
- **Run wall:** within 4i's range in A and C; B 5 % longer at the median (1094 against 1039 s), following its tail.
- **Crash recovery:** C 8.1 [8.1-8.2] s against 5.7 s (the restarted worker's first verdict; 2.4 s longer, in every pass,
  cause not isolated); C2 0.8 s against 1.6 s (the surviving worker's next verdict).
- **Caveats** as in `kafka-jobs` 5.4: pickup is a bucket estimate (its p95 / p99 are coarse), drain time varies too widely
  between passes to compare, the workload is closed-loop.
