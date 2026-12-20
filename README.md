# Turn-Based RPG Distributed System Demo

> **Status: work in progress.** The game is playable and the core backend workflow (server-issued seeds, ordered
> action logs, replay verification, exactly-once rewards) works end to end, split into services that each own their database; analytics, a staff
> dashboard and observability are in place. Load testing and chaos runs are still to come. See [Progress](#progress) below.

A roguelike with Isaac-style floors and items and Honkai: Star Rail-style turn-based combat, built in Godot 4.7 on
GodotGAS, backed by a distributed .NET 10 system that verifies, settles and observes everything the player does.

The game plays **offline-first**. Every battle and every run is treated as a versioned distributed workflow:

- the server issues each floor's seed at the stairs (HMAC), so the client can only play the floor it was given;
- the client uploads its choices as an **ordered, idempotent command log** in batches;
- headless Godot workers **replay** each segment of the log and accept or reject it (a mismatch is a verdict, code 2002);
- rewards leave the run **exactly once**, only after verification, in the same transaction as their events;
- events reach the event log only through a **transactional outbox**;
- everything is measured and traced end to end.

The game is both the frontend and the traffic generator for the backend.

## Goals

1. **A real, data-driven game.** Every character, enemy, item, room, event and floor is content (Godot resources on
   GodotGAS abilities, effects and tags); new content needs no code. Combat is deterministic and replayable.
2. **Server authority without a live connection.** Seeds come from the server, the client plays offline, and the server
   verifies by replaying the same game code (one combat implementation, never re-written on the server).
3. **Correct under failure.** Duplicate requests, killed workers, a down event log or a flushed cache must not lose or
   double anything. Each failure scenario has a spec and an automated test.
4. **An account economy.** Gems from verified boss clears and challenges; a Hearthstone-style card collection (packs,
   pity, dust, craft) that decides which characters and items a run can use.
5. **Player analytics.** Every action is logged and projected into analytics tables: most played characters and
   parties, most used moves, items picked up, event decisions, packs and dust flows.
6. **Observability and a live dashboard.** Metrics, traces and Grafana dashboards; a React dashboard with live
   players online, battles in progress, verdicts and analytics.
7. **Load and chaos.** Locust load profiles and scripted chaos runs that show backpressure and recovery in Grafana.

## Tech stack

| Area | Technology |
|---|---|
| Game client | Godot 4.7.2 (.NET), GDScript, GodotGAS 1.1.2 (gameplay ability system), C# bridge |
| Backend services | .NET 10, ASP.NET Core 10 (REST, JWT bearer auth), .NET Worker services |
| Edge | A thin YARP API gateway: one URL for the game, routing per team, token checks, rate limits, presence |
| Verification | Headless Godot workers (also as a Linux Docker image) consuming jobs from Kafka |
| Database | PostgreSQL 16 (source of truth: runs, action logs, verdicts, ledgers, outbox) |
| Cache / coordination | Redis 7 (cache-aside with Postgres fallback, presence, Lua token-bucket rate limiting) |
| Job transport | Apache Kafka in KRaft mode (keyed partitions, offsets committed after the database commit, retry and dead-letter topics) |
| Observability | OpenTelemetry .NET, Prometheus (alerts tested with promtool), Grafana, Tempo |
| Staff dashboard | React + TypeScript (Vite), served by the analytics service |
| Testing | Microsoft.Testing.Platform, Testcontainers, an in-house GDScript test runner, end-to-end scripts driving the real game headless |
| Infrastructure | Docker Compose |
| Planned | Locust |

## Architecture

```mermaid
flowchart LR
    G[Godot client<br/>offline-first] -- REST: runs, floor seeds,<br/>action batches, end --> GW[API gateway<br/>YARP]
    GW --> API[Runs API<br/>ASP.NET Core]
    GW --> SVC[Economy, Inbox,<br/>Challenges services]
    API --> PG[(PostgreSQL)]
    API <--> R[(Redis)]
    GW <--> R
    API -- outbox --> RELAY[Outbox relay]
    RELAY --> MQ[[Apache Kafka]]
    MQ --> W[Verifier workers<br/>headless Godot]
    W -- verdict + settlement<br/>in one transaction --> PG
    GW & API & W --> PROM[Prometheus / Grafana]
    MQ <--> SVC
    MQ --> AN[Analytics service]
    AN --> DASH[React staff dashboard]
```

## Progress

Measured against the goals above, not against internal slices. Percentages are rough estimates.

| Goal | Status | Progress |
|---|---|---|
| 1. Data-driven game | Playable ten-floor run (The Descent) with branching routes, 17 classes, 30+ enemies and bosses, 100+ items, gear, keys and chests, events, statuses and boss phases, auto battle, an FF7-style UI, card and pack screens, a class pick, a VFX framework with a full effects pass, sound, Windows exports. Still to do: card balance, polish and balance tuning. | ~85% |
| 2. Server authority | Done: HMAC floor seeds, Keycloak accounts (sign-in through the browser), ordered idempotent action batches with checkpoints, local saves and resume, stairs and win gates, step-by-step run verification by stateless headless Godot workers with rollback, every run end waiting for the server's final word, an API gateway in front of every service. Still to do: routing jobs by ruleset version. | ~90% |
| 3. Correct under failure | 5 of the 7 acceptance scenarios pass automated end-to-end tests (duplicate request, worker killed mid-job, Kafka down, Redis flushed, tampered log). Done as well: services that each own their database, exactly-once effects across them (outbox, Kafka transactions, idempotent consumers), parking and redrive, data retention. Still to do: ruleset change during an open battle, load spike with recovery. | ~75% |
| 4. Account economy | Done: an economy service with its own database (gem ledger paid from verified facts, versioned reward rules, card catalog, packs with pity, dust and craft, the run's item pool as a verified input), weekly and daily challenges, an inbox with prompts and claimable gifts, and their screens in the game. Still to do: card balance and the economy numbers. | ~85% |
| 5. Player analytics | Done: an analytics service with its own database that consumes the run, economy and challenge facts from Kafka into projections and views (most played classes and parties, moves, items, event decisions, packs, dust and gems), a read API, verified leaderboards in Redis. Every fact is archived to object storage (a data lake), from which analytics can be rebuilt, so the Kafka topics need to keep only 30 days. | ~80% |
| 6. Observability and dashboard | Done: Prometheus metrics on every service, OpenTelemetry traces across Kafka into Tempo with exemplars and a service graph, an Overview and one Grafana dashboard per service (checked by tests), alerts tested with promtool, and a React staff dashboard (live players, feed, players, economy, leaderboards, review flags). Still to do: the worker's scrape and trace alert at scale. | ~90% |
| 7. Load and chaos | A fixed bot workload measured the verification transport (RabbitMQ against Kafka). Still to do: Locust load profiles, chaos runs, scaling the verifiers, the Grafana demo. | ~10% |

**Overall: roughly 75% of the way to the project's goals.** Correct verified runs and rewards, the split into
services, analytics and observability are in place; what remains is mostly balance, ruleset versioning and the
demonstration under load.

Test suites today: about 1,780 .NET tests (many against real Postgres, Redis and Kafka via Testcontainers),
about 1,600 Godot tests, a Vitest suite for the dashboard, and a set of end-to-end scenarios that run the real game headless against the real server and
workers. The detailed build order is in [`specs/roadmap.md`](specs/roadmap.md).

## Repository layout

| Path | What it is |
|---|---|
| `client-godot/` | The Godot game: combat kernel (`combat/`), run layer and UI (`game/`), content (`content/`), presentation, tests |
| `src/Rpg.Contracts/` | Wire contracts only (request/response records, queue messages); no game logic |
| `src/Rpg.Client/` | Typed HTTP client used by the game |
| `src/Rpg.Gateway/` | The API gateway in front of every service: routing, token checks, rate limiting, presence |
| `src/Rpg.GameServerApi/` | REST API for runs, migrations, outbox relay, caches |
| `src/Rpg.EconomyApi/`, `src/Rpg.Inbox/`, `src/Rpg.Challenges/` | The economy, inbox and challenges services, each with its own database |
| `src/Rpg.Analytics/` | The analytics service: projections, views, read API, leaderboards; serves the staff dashboard |
| `src/Rpg.Hosting/` | What every service shares: migrations, auth, the outbox, the Kafka fact consumer, retention |
| `src/Rpg.VerifierWorker/` | Verification worker hosting headless Godot |
| `src/Rpg.Economy/` | Rewards, challenges, wallet ledger, cards |
| `src/Rpg.Verification/` | The Kafka job topics and run facts shared by the runs API and the worker |
| `web-dashboard/` | The React staff dashboard |
| `tests/` | .NET test projects |
| `infra/` | Docker Compose for Postgres, Redis, Apache Kafka, Keycloak, Prometheus, Grafana, Tempo, the verifier and the services |
| `specs/` | Specifications (spec-driven development: every feature has a spec before code) and the roadmap |
| `tools/` | Test runners, exports, the local dev stack and end-to-end scripts |

## Getting started

Requirements: .NET SDK 10.0.402, Godot 4.7.2 .NET, Docker, Git Bash (on Windows).

```sh
dotnet build && dotnet test                  # build and test the .NET side

cd infra
cp .env.example .env                         # then edit
docker compose up -d                         # Postgres, Redis, Kafka (or the whole backend: tools/dev_stack.sh start, always
                                             # once the data lake expires facts: alone, Kafka deletes unread ones)
docker compose --profile observability up -d # + Prometheus (9090) and Grafana (3000)
```

The server needs one development secret (see `infra/.env.example`); player accounts live in Keycloak (admin console on
http://127.0.0.1:8080/admin, local mail in Mailpit on http://127.0.0.1:8025):

```sh
cd src/Rpg.GameServerApi
dotnet user-secrets set Seeds:Secret <32+ characters>
```

Then `tools/dev_stack.sh start` runs the infrastructure, the gateway (port 5000, the game's one URL), the runs API (port 5600)
behind it and a verifier worker (port 5100) in one
command. The game also plays fully offline with no server configured. Godot tests: `tools/godot_tests.sh`;
end-to-end scenarios: `tools/e2e.sh`.
