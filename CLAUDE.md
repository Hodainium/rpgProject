# Project: Turn-Based RPG Distributed System Demo (.NET 10 + Godot 4.7 + GodotGAS)

A data-driven roguelike (Isaac-style floors and items × Honkai: Star Rail turn-based combat, built on GodotGAS) that
plays offline-first and submits battles and runs to a distributed .NET backend for verification, settlement,
player analytics and live monitoring. The game is the frontend and the traffic generator; the backend mirrors enterprise infrastructure.
Game design: `specs/design/game-design.md`. Enterprise mapping (internal, kept off the README): `specs/design/enterprise-mapping.md`.
Pitch: every battle and every run is a versioned distributed workflow with server-issued floor seeds, an ordered idempotent
command log, at-least-once replay verification, exactly-once reward effects, outbox-based job publication, player
analytics, and end-to-end observability.

## Current state (keep this section truthful)
A short index: one row per component, what it is and where to read more. **The detailed inventory (every hook, file,
command and test of every slice) is `specs/design/system-map.md`**; each feature's authority is its spec, and slice
status is the table in `specs/roadmap.md`. When a slice lands, put its detail in its spec, change at most the one row
here it affects, and keep this file under 24 KB (checked by `RepoDocsTests` in `tests/Rpg.Contracts.Tests`).

| Path | What it is |
|---|---|
| `client-godot/` | Godot 4.7.2 .NET project with GodotGAS v1.1.2 and our editor plugin `addons/rpg_dev/`; autoloads `Dev` and `GameplayMessages`; main scene `game/game_main.tscn`. One C# script, `net/ServerBridge.cs`, the only adapter to `Rpg.Client` (spec `server-authority` 3.7; admin calls inside `#if DEBUG`). `content/` and `presentation/` hold the demo set: 17 classes (incl. the Blood Moon five and the Lifebinder), the ten-floor run The Descent with route chapters, 262 cards, events, items, gear, looks, sounds and VFX. Rules for working here: `client-godot/CLAUDE.md`. |
| `client-godot/combat/` | Deterministic battle kernel (spec `combat-replay-core`, `atomic-battles`): turn order, `CombatASC`, execution tables, ×100 fixed point, state hash v1, recorder, headless replay runner and trace diff. Hooks added by later specs (`item-pass`, `ult-interrupts`, `content-pass`, `skill-points`, `item-power`, `second-pack`, `descent-lifebinder`, `run-verify`, `overtime-all`) are listed in the system map. Goldens in `tests/fixtures/`. |
| `client-godot/game/` | Run layer (spec `game-skeleton`): content types, the seeded floor generator, `RunState` / `RunController`, `GameMain`. UI framework (`ui-framework`, `ff7-ui`, `ui-feedback`), message bus (`gameplay-messages`), server mode and the run journal (`server-authority` Parts A/B, `run-verify`, `hash-id-lists`: run hash `run-v3`), the step verifier `game/verify/`, cards and their screens (`card-collection`, `card-ui`, `pack-shop`, `account-session`, `class-pick`), the player's Auto (`auto-battle`, `auto-support`), the inbox's main-menu prompts and mailbox (`player-inbox`: `game/inbox/`, `UINoticeQueue`), the challenge catalog and milestones (`challenges`: `game/challenges/`), every run end waiting until the server says it is final (`run-completion`), and the run features of the 1f-5j slices (keys and gear, chests, events, food, floor rooms, drops, level cap). |
| `client-godot/game/dev/` + `addons/rpg_dev/` | Dev tools (spec `dev-tools`): console and its command registry, sandbox, content validator, seed tools, play report and balance gate (`seed_report --play`, 600 seeds in `game/dev/balance_seeds.json`), the smart run bot (`bot-play`), Windows exports (`player` / `dev` / `full`). **Claude drives everything headless** with `game/tools/dev_run.tscn` and `game/tools/validate_content.tscn`. |
| `client-godot/game/fx/` | VFX framework (spec `vfx-framework`, `vfx-content-pass`, `vfx-stencil`): `FxDefinition` / layers / registry, `FxManager`, the GodotGAS cue bridge, the shader library; presentation only, never in a hash. |
| `client-godot/game/view/` | Unit views and style (spec `animation-sets`, `cube-style`, `item-cards`, `battle-death-fade`): `UnitAnimator`, `StyleRegistry`, attachments, props, item cards; presentation only. |
| `client-godot/tests/` | In-house GDScript test runner (`run_tests.tscn`, ~1490 tests), fixtures and goldens in `tests/fixtures/`, e2e scenarios in `tests/e2e/`. |
| `Rpg.slnx` + `global.json` | Root solution (all .NET projects plus `rpgDemo.csproj`); .NET SDK 10.0.402; Microsoft.Testing.Platform; versions in `Directory.Packages.props`. |
| `src/Rpg.Contracts/` | Wire contracts only (records, `RpgJson`, `ApiErrors`): runs, battles, steps, auth, presence, economy, cards. No game logic. |
| `src/Rpg.Client/` | `GameServerClient`, the typed HTTP client over the contracts (bearer token, Brotli uploads from 1 KB, `GameServerApiException`); `Auth/`: the sign-in (PKCE through the system browser, OIDC client, encrypted `TokenStore`, bridge records; spec `player-auth`). No Godot, no game logic. |
| `src/Rpg.Client.Testing/` | Debug-only test accounts on the `rpg-test` realm (`TestAccounts`); never in the player build (`tools/release_check.sh`). |
| `src/Rpg.GameServerApi/` | ASP.NET Core 10 API on :5600 behind the gateway (Runs): runs, floor seeds, action uploads, the stairs gate, end, resume, battles, steps, admin endpoints (incl. the operator run reject, spec `economy-split` E19), upload limits, metrics; embedded SQL migrations (0001-0027; since `economy-split` PR 6 only Runs' own tables, the economy's dropped); Redis cache-aside with Postgres fallback; the outbox relay to Kafka `verify.steps` (spec `kafka-jobs`) and the run fact topics `run.actions`, `run.facts`, `run.verified` (spec `game-analytics` PR 1: `RunFacts` in `Rpg.Verification`; consumed by `Rpg.Analytics`), the lag monitor and the stale-step sweeper; it asks Economy and Challenges at every run start and abandon (breaker); retention (spec `data-retention` PR 2): final runs compacted 7 days after they become final, voided tails deleted after 30. |
| `src/Rpg.Gateway/` | The API gateway on :5000, the game's one URL (spec `api-gateway`, 7b4): YARP routes per team's path family to Runs, Economy, Inbox and Challenges; checks tokens, rate limits, presence, the 8 MB body cap; 503 1501 / 504 / 502 when a service is not reached, slow or broken; Grafana `gateway.json`. |
| `src/Rpg.Economy/` | The one module for rewards, wallets, ledgers, completion marks and cards / packs (specs `economy-rewards`, `economy-challenges`, `card-collection`). Since spec `economy-split` PR 3 a battle is paid from its `ActionVerified` on `run.verified` (consumer `rpg-economy-runs`, in `Rpg.EconomyApi` since PR 4b); no pending gems. No game logic. |
| `src/Rpg.EconomyApi/` | The Economy service on :5400 with its own Postgres (spec `economy-split` PR 4a, live since the 4b cutover): every economy endpoint (reached through the gateway), the internal run-start and fence calls, `run_locks` with the orphan check, the payout, lock and challenge-grant consumers, the economy facts on `economy.facts` through its own outbox and relay (PR 5), the one-time `--copy-from`, the Development-only gem grant. |
| `src/Rpg.Inbox/` | The Inbox service on :5500 with its own Postgres (spec `player-inbox`, 4e): consumes `economy.facts` (group `rpg-inbox-economy`) and `challenge.facts` (`rpg-inbox-challenges`) into main-menu prompts (a boss's completion marks, a challenge tier) and mail (operator gifts that Economy holds until the player claims them; text mail from its admin endpoint); read, ack, read and delete API; parking and redrive; publishes nothing and calls no other service. The claim is Economy's (`/api/v1/economy/gifts/claim`). |
| `src/Rpg.Challenges/` | The Challenges service on :5300 with its own Postgres (spec `challenges`, 4j; the Godot screen is Part B, section 13; dailies from verifier-reported run stats, spec `daily-challenges`, 4l): counts `run.verified` (group `rpg-challenges`) against the catalog exported from Godot (`infra/challenges/`), publishes `ChallengeCompleted` on `challenge.facts` through its outbox; Economy pays, the Inbox prompts. Deploy Runs first. |
| `src/Rpg.Verification/` | What the API and the worker share: the Kafka job topics (`VerifyKafka`), the run facts (`RunFacts`, `FactIds`), `StoredBattle`. No game logic. |
| `src/Rpg.Analytics/` + `src/Rpg.Hosting/` | The Analytics service on :5200 with its own Postgres (spec `game-analytics` PR 2): consumes the run fact topics, `economy.facts` and `challenge.facts` (spec `analytics-economy`, 4k) into projections and views, read API for `analytics-reader`, verified leaderboards in Redis (PR 3); `Rpg.Hosting` holds what every service shares (spec `economy-split` PR 1): the migration runner, `PlayerAuth`, the Kafka settings, the outbox (writer, store, relay, sink; deletes on confirm), `FactConsumerHost<THandler>` (batching, parking, redrive, the offset watermark with topic ids, spec `topic-ids`) `RetentionHost` (spec `data-retention`) and `Lake/` (fact archive, restore; spec `data-lake`); tested on its own in `tests/Rpg.Hosting.Tests`. |
| `src/Rpg.VerifierWorker/` | The verifier worker on :5100, stateless (spec `economy-split` PR 2): `StepConsumer` on Kafka `verify.steps` and `RetryRelay` for the retry topics (spec `kafka-jobs`), each step's input from Runs' internal endpoint (Keycloak client `rpg-verifier`), headless Godot per step (`GodotStepRunner`), one Kafka transaction per job (its verdict on `verify.verdicts`, which Runs applies, and its offset); `infra/verifier/Dockerfile`. **Not yet: routing by ruleset version (slice 9).** |
| `tests/` | `Rpg.Contracts.Tests` (goldens, purity guards, `RepoDocsTests`), `Rpg.GameServerApi.Tests` (Testcontainers, **Docker required**), `Rpg.VerifierWorker.Tests`, `Rpg.Client.Tests`, `Rpg.Analytics.Tests`, `Rpg.EconomyApi.Tests`, `Rpg.Inbox.Tests`, `Rpg.Challenges.Tests`. |
| `load-test/` | **Empty.** |
| `web-dashboard/` | The staff dashboard (spec `live-dashboard`, slice 7): React/TS + Vite, served by `Rpg.Analytics` from `web-dashboard/dist` (host) or baked into its image, reading only Analytics; sign-in at Keycloak client `rpg-dashboard`; five pages (Live, Players, Economy, Leaderboards, Flags); zod schemas over the JSON goldens in `src/api/goldens/` (L15); Vitest suite. `tools/dashboard.sh {install,test,build,dev}`. |
| `specs/` | Slice specs; `specs/roadmap.md` (**build order and status: read it to know what's next**); `specs/design/` (design intent: game design, combat design, run authority decisions, target architecture, the Kafka decision, the system map). |
| `tools/` | Watched runs (`watch.sh`), the local backend (`dev_stack.sh`), the suites (`godot_tests.sh`, `dotnet_test.sh`), exports (`export.sh`, `build_tools/*.bat`), e2e (`e2e.sh`), the Linux verifier image check, audio import, the release check. Details: `specs/dev-tools.md` and the system map. |
| `infra/docker-compose.yml` | Postgres, Redis, Apache Kafka (KRaft, one node, image `infra/kafka/` with its JMX exporter; spec `apache-kafka`), Keycloak (realms `rpg`, `rpg-test`; spec `player-auth`; the game's CSS-only login theme `keycloak/themes/rpg`, spec `keycloak-theme`) on its own Postgres, Mailpit; Prometheus (exemplars on, Tempo's span metrics by remote write; alerts tested by promtool), Grafana (the Overview and one dashboard per team, checked by `DashboardTests`), Redpanda Console, Tempo (traces and the service graph) and the Postgres and Redis exporters (spec `observability`) under `observability`; the verifier under `workers`; `analytics-postgres` and the Analytics service under `analytics`; `economy-postgres` and the Economy service under `economy`; `inbox-postgres` and the Inbox service under `inbox`; `challenges-postgres` and the Challenges service under `challenges`; SeaweedFS, Kafka's S3 store (spec `tiered-storage`); the old archive's sink (`data-lake`) under `lake`. |
| `.gitattributes` | LF everywhere (CRLF only for `.sln` / `.ps1` / `.cmd` / `.bat`), binaries marked. |

Do not describe or code against components listed as empty as though they exist. Update this table when that changes.

## Planned components
- **`src/Rpg.GameServerApi`**: ASP.NET Core 10 REST API. Runs: `POST /api/v1/runs`,
  `POST /api/v1/runs/{id}/floors/{n}` (floor seed at the stairs), `POST /api/v1/runs/{id}/actions` (batched async
  quick messages; battles travel here), `POST /api/v1/runs/{id}/end`, `GET /api/v1/runs/current`,
  `GET /api/v1/runs/{id}/resume`, `GET /api/v1/runs/{id}/battles/{seq}` (session and, from slice 3, its verdict).
  Auth: Keycloak accounts (spec `player-auth`; `GET /api/v1/auth/config`, tokens checked against the realm's JWKS). Cards (slice 5): collection, packs, dust and craft endpoints. Analytics read API for the
  dashboard (player behaviour aggregates). Spec for battles and runs: `specs/server-authority.md`.
- **`src/Rpg.Contracts`**: .NET 10 class library holding only the wire contracts: HTTP request/response `record` DTOs and
  queue/event message schemas. Referenced by the server and `Rpg.Client`.
  **No game logic of any kind:** no combat, no RNG, no stats or formulas.
- **`src/Rpg.Client`**: .NET 10 class library, the client's HTTP layer: a typed wrapper over `HttpClient` using
  `Rpg.Contracts` DTOs. Referenced by the Godot project. No Godot dependency, no game logic.
- **Verifier workers**: headless Godot 4.7.2 .NET containers running the `client-godot` project. They consume
  verification jobs from Kafka.
- **PostgreSQL**: the source of truth for players, runs and their ordered action logs, run inventory, account
  card collection, currency ledgers (gems, dust), battle sessions (seed + conditions + ruleset version), settlements, the outbox,
  and the analytics projections.
- **Redis**: a cache in front of Postgres battle sessions (30-min TTL) plus `lock:battle:{id}` / `lock:player:{id}`
  to suppress duplicate work; also live presence, per-player rate limiting, the floor read model, verdict cache, the
  analytics leaderboards and the pack catalog cache (slice placement: "Redis plan" in
  `specs/roadmap.md`). **Never the source of correctness:** every entry can be rebuilt from Postgres.
- **Run authority (2026-10-20):** the client gets one floor at a time (HMAC floor seed at the stairs) and plays it
  offline; every in-floor action is async and verified in parallel by headless Godot; the client stays within one
  floor of the last verified floor. Action policy table: "Run authority model" in `specs/roadmap.md`.
- **Kafka (Apache Kafka in KRaft mode locally since 7b2 `apache-kafka`; Redpanda before), since slice 4i `kafka-jobs`**: the verification jobs (`verify.steps`, keyed by step, retry and
  dead-letter topics); RabbitMQ is gone. Measured against a RabbitMQ baseline (spec `kafka-jobs` 5.4).
- **Run facts on Kafka (spec `game-analytics`, 2026-12-05; replaces the "no event log" of spec `drop-kafka`):** Runs publishes
  facts to Kafka (`run.actions`, `run.facts`, `run.verified`) through the outbox; Analytics consumes them (`Rpg.Analytics`,
  4b; leaderboards and the backfill in PR 3). The old domain events stay gone.
- **Target architecture (decided 2026-11-29; built so far: 4i `kafka-jobs`, 4f, 4b, 4h `economy-split`, 4e `player-inbox`, 4j `challenges` and 4k `analytics-economy`):** under the stated premise that each service is owned by
  a separate team, the system splits into Keycloak (identity, slice 4f), Runs (run authority), a stateless verifier pool,
  Economy (4h), Inbox (4e) and Analytics (4b), each with its own database. Kafka is the one messaging platform: facts
  between services and the verification jobs (4i `kafka-jobs`, keyed by step so a run's steps stay parallel; RabbitMQ
  leaves, on a mentor's advice). Postgres decides and is the event store; Kafka is the event bus; sync HTTP for questions.
  Design: `specs/design/target-architecture.md`; why: `specs/design/kafka-decision.md`.
- **Prometheus/Grafana + OpenTelemetry .NET**: operational metrics and traces (latency, queue age, rejections).
  **`web-dashboard`** (built, slice 7): React/TS, polling Analytics only (no push channel; SignalR dropped, user 2026-11-28): who is
  active now and a live feed **and** player analytics (most played characters and parties, most used moves, items picked up,
  event decisions, packs opened, dust flows); presence and service health stay in Grafana (spec `live-dashboard` L1). **`load-test`**: Locust.

## Battle workflow decisions (2026-10-14)
- **Single combat implementation:** GodotGAS (GDScript) in `client-godot/` is the only combat logic. Never
  re-implement turn order, effects, tags, activation or RNG in C#. Combat must run headless, with no rendering or
  animation in the simulation path.
- **RNG:** Godot's `RandomNumberGenerator`, seeded with the server-issued seed. The client and the verifier must run the
  identical pinned Godot build (4.7.2 .NET). Known limitation: the client knows the seed, so it can simulate ahead.
  This is accepted for the offline-first model and documented as a tradeoff.
- **No battle handshake (2026-10-20):** battle seeds come from the server-issued floor seed; a battle is uploaded
  in the run's action log (conditions + action log) and stored as a battle session in Postgres, cached in Redis.
  If Redis misses, the server reads Postgres.
- **Verify is asynchronous:** an uploaded battle becomes a job on Kafka; the upload is acknowledged at once. The
  verdict is read from `GET /runs/{id}/battles/{seq}`; clients poll (no push: SignalR dropped, user 2026-11-28).
- **Exactly-once effects (one pattern per boundary, spec `economy-split` E6):** the outbox for Postgres → Kafka; Kafka
  transactions for Kafka → Kafka (the verifier and the retry relay); idempotent consumers (step guards, processed-events
  tables) for Kafka → Postgres.
- **Outbox:** services publish only through their outbox. The one exception is the stateless verifier, which publishes
  inside a Kafka transaction together with its input offset; it never writes to a database. Not publishing in that sense:
  a fact consumer's dead-letter copy (spec `economy-split` E6). Its parked row in Postgres is the record; the copy is for
  inspection, may be lost, and no redrive or alert reads it.
- **Ruleset versioning:** `ruleset_version` (Godot build + content hash) is recorded at run start and carried on every
  job. Only one verifier version runs for now; routing to the matching version is a later milestone.
- **Replay log, state hash and turn order are specified and built** (`specs/combat-replay-core.md`): HSR-style action
  value; party decisions only in the log, enemy turns re-simulated; checkpoint hash per party action; state hash v1;
  every rejection is 2002 with a `MismatchReason`. Real battle **content** is still to be designed (design break 1).

## Game and run decisions (2026-10-19)
- **Data-driven, GAS-first:** every mechanic is data (`content/`: characters, enemies, items, rooms, events,
  chapters, runs) on GodotGAS building blocks (abilities, effects, tags, AttributeSets, cues). New content never needs
  code. Design: `specs/design/game-design.md`; implementation: `specs/game-skeleton.md`.
- **Deterministic runs:** a run is a seed plus an ordered log of the player's choices; floor generation, pools, shops,
  drops and battles all draw from seeded streams, so a run can be replayed and verified like a battle.
- **Authority:** the server issues each floor's seed at the stairs (the client plays the floor offline), orders and
  stores the run's actions as authenticated, idempotent quick messages, and verifies battles and runs by replay in headless
  Godot. Game rules never run in C#. Rewards that leave the run are granted only after verification. The full map of
  what is server-authoritative, server-verified and client-only is section 0 of `specs/server-authority.md`.
- **Local mode:** with no server configured the game plays fully offline (seeds derived on the client, nothing sent,
  nothing rewarded). Dev tools and system tests use it.
- **Player analytics:** every player action is logged (runs and their quick messages, battle sessions and action
  logs). General behaviour metrics (most played characters and parties, most used moves, items picked up, event
  decisions, packs and dust) are aggregated from those tables (views and aggregates in Postgres, spec `drop-kafka`),
  filterable to verified runs. Live counts (players online, in a
  battle) are Prometheus gauges. **Never use item, character, move or encounter ids as Prometheus labels** (unbounded
  cardinality). Design: `specs/design/game-design.md` section 10.

## Error contract
A replay mismatch is a **verdict**, not an HTTP status on `/verify`. `GET /battle/{id}/result` returns
`{ "status": "Rejected", "errorCode": 2002, "error": "ReplayMismatch", ... }`.
HTTP 4xx codes are for requests the server refuses: malformed (400), unauthorized (401/403), or refused by state (409, e.g.
not enough currency, claims paused); 503 only when a service cannot be reached. Use code 2002 in specs, code, events and metric labels.

## Acceptance: failure scenarios
Each must have a spec and an automated test before the workflow counts as done:
1. Duplicate `/verify` with the same idempotency key → one settlement.
2. Worker killed mid-job, before its Kafka transaction commits → the job is redelivered, no double verdict or reward.
3. Kafka down during uploads → the steps commit, their jobs wait in the outbox, and once it is back every step is
   verified and settled exactly once (was "RabbitMQ down" until spec `kafka-jobs`).
4. Redis flushed → falls back to the Postgres snapshot.
5. Tampered action log → deterministic rejection with code 2002.
6. Ruleset changed while a battle is open → verified against its original version (later milestone).
7. Load spike → queue age, backpressure and recovery visible in Grafana.

## Spec-Driven Development
1. Write or update a spec in `specs/<feature>.md` (use `/spec`) before implementing a feature.
2. Client↔server contracts are C# `record` DTOs in `src/Rpg.Contracts/`, defined before endpoint code.
3. Combat number policy: **every number a designer types is stored ×100 as a whole number** (up to 2 decimals:
   `500` → `50000`, `150`% → `15000`, `80.5` → `8050`), converted once at edit time. Combat uses only integer
   `+ − × ÷` (no `pow`/`sqrt`/etc.) and the seeded RNG. Details: `specs/combat-replay-core.md`, "Number format".
4. **GodotGAS resources are the single source of truth** for combat data: the tag registry, AttributeSets, effect `.tres` files and ExecCalcs.
   Tune values there. Specs describe intent and don't duplicate numbers that already live in Godot.

## Commits and design ownership
- Commit prefixes: `spec:` (specs/ADRs), `feat:`/`fix:` (system code), `design:` (the user's work in
  `client-godot/content/`, `presentation/`, `godot_gas/`), `chore:` (tooling/infra).
- The user's design folders are protected; see the ownership section in `client-godot/CLAUDE.md`. Never commit unless asked.
- Slice cycle: `/spec` → `/implement` → commit `feat:` → user tuning → commit `design:` → `/sync-spec` → commit `spec:`.
- **Branches and pull requests (from 2026-11-02):** never commit or push to `main` directly. Each slice or change gets a
  branch from an up-to-date `main` (`spec/<slice>`, `feat/<slice>`, `design/<topic>`, `fix/<topic>`), pushed and merged
  through a pull request whose body says what and why, with the test results. Commit prefixes are unchanged, they just
  live on the branch. Still commit, push and open or merge a PR only when asked. Never force-push `main`.

## Build & test
- `dotnet build` and `dotnet test` from the repo root must pass before touching Godot scenes (`tools/dotnet_test.sh`
  runs the tests watched).
- Godot system tests: `tools/godot_tests.sh` (parallel shards, each watched; about 26 s instead of 50 s; `-- --filter
  <text>`; `-- --update-goldens` runs as one shard). Details in `client-godot/CLAUDE.md` section 4. Both suites must
  pass for a slice to count as done.
- **Use the machine, never hang:** independent headless jobs run in parallel processes; every headless Godot or long
  `dotnet` run goes through `tools/watch.sh` (or a script that uses it), so a stall is killed and reported, never left
  idle. Builders, imports and golden updates stay sequential.
- Infra: `tools/dev_stack.sh start` (add `--observability` for Prometheus/Grafana). Secrets in `infra/.env` (see `.env.example`).
