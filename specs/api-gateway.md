# Spec: api-gateway: a thin YARP gateway in front of every service

Slice 7b4 (roadmap "Next up" 1, before 7c `data-lake`; decided 2026-12-16, user). Status: **✅ Done: PR 1 merged #189 (section 8), PR 2 merged #190 (section 9), synced 2026-12-16**. Spec approved 2026-12-16 (user; Q1-Q3 and the 503/504/502 split decided).
Replaces the proxy decision of `economy-split` E2 (and its copies, `player-inbox` I11 and `challenges` J13): the game still
has one base URL, but the edge stops living inside Runs.

**One new service (`src/Rpg.Gateway`), Runs trimmed and moved to :5600, no contract change, no client change.**

## 0. Decisions for review

| # | Decision | Recommendation | Why |
|---|---|---|---|
| GW1 | The service | A new **`src/Rpg.Gateway`** (ASP.NET Core 10, YARP's full reverse proxy: `AddReverseProxy().LoadFromConfig`) on **:5000**, the URL the game already uses. **Runs (`Rpg.GameServerApi`) moves to :5600** (user, 2026-12-16). The project is **not renamed** in this slice | `Rpg.Client`, the Godot settings, the e2e game and every player build keep `http://localhost:5000`. A rename touches every script and doc for no behaviour; it can come in slice 10 `cleanup` |
| GW2 | The route table | **Decided (Q1): config, one route per team's path family** (`appsettings.json` `ReverseProxy:Routes`), e.g. `/api/v1/runs/{**rest}` → `runs`, `/api/v1/inbox/{**rest}` → `inbox`; plus **exact routes for the rate-limited endpoints**, which carry the bucket (GW4). The full table is section 3.1. A path no route matches is the gateway's **404** and never leaves it. A startup check refuses any route whose path is not under `/api/v1/` (so `/internal/**` can never be routed, F24 of `economy-split`) | Today each proxied endpoint is mapped one by one inside Runs, so another team's new endpoint needs a Runs change. A family per team makes the config the ownership map: a team adds endpoints under its prefix without touching the gateway; it touches the gateway only for a new prefix or a new rate limit. The service still answers 404 for a path it does not have |
| GW3 | Authentication at the edge | The gateway **validates every bearer token** (`Rpg.Hosting` `AddPlayerAuth`, the same realm settings as Runs) and **refuses before forwarding**: no or bad token → 401 (`rpg_auth_rejected_total`, as today), a service account's token → 403 (`UseServiceTokenGuard`, as today). Anonymous routes: `/api/v1/auth/config` (answered **by the gateway**, it owns the auth settings), `/api/v1/info` (forwarded to Runs), the gateway's own `/health/*` and `/metrics`. **Every service still validates the token itself** (zero trust: nothing trusts the hop) and checks admin roles itself; the gateway checks no role | Early refusal keeps junk off every service and refuses an anonymous upload before its body is sent anywhere. Roles stay with the team that owns the endpoint |
| GW4 | Per-player rate limits | **Move to the gateway, unchanged**: the same buckets (`runs`, `floors`, `actions`), the same defaults and `RateLimit` section, the same Redis keys (`ratelimit:{playerId}:{bucket}`) and Lua script, the same 429 `errorCode` 1201 with `Retry-After`, the same fail-open on Redis errors. The bucket is the route's metadata `RateLimitBucket`; a route without it is not limited (the inbox and challenge reads, the admin paths, as today). The token is taken **before the request is forwarded**, so a limited upload's body is never sent on. **Runs loses its `RateLimiter`**, the `.RateLimited(...)` filters and the upload gate's token taking | One place for a player's budget across every service. Same keys, so the cutover resets no bucket. Taking the token before forwarding keeps `upload-compression`'s "limited before the body is inflated" (now: before it is even sent) |
| GW5 | Request bodies | **Passed through untouched**: no decompression, `Content-Encoding` and the bytes forwarded as they came. One **coarse cap**: Kestrel's `MaxRequestBodySize` = `Gateway:MaxRequestBodyBytes`, default **8 MB** (Runs' decompressed log limit, so a valid compressed upload is always under it) → 413 at the gateway, by `Content-Length` before any byte is read, or once a streamed body passes it. **Runs keeps** the exact per-endpoint limits after decompression, the 415 switch, the bad-body 400 and its wire and body metrics | The gateway stays thin and CPU-cheap (Brotli is Runs' concern, its endpoints know their limits). The cap only stops absurd bodies from being streamed to a service |
| GW6 | Presence | **Moves to the gateway** (user, 2026-12-16): every authenticated request it routes touches `presence:online`, whatever service it is for; `POST /api/v1/presence` (the heartbeat) is **answered by the gateway**; `rpg_players_online` and `rpg_players_in_battle` are computed and exported by the gateway. Same Redis keys and windows. Runs loses `PresenceTracker`, `PresenceMonitor` and the endpoint | "Players online" keeps its meaning (every authenticated request counted, the proxied ones included, as today). A heartbeat is no Runs fact; served at the edge it still works with Runs down |
| GW7 | A service down or slow | **Decided (user, 2026-12-16): the answer says whether the request reached the service.** (a) **It did not** (the connection was refused or could not be made, no destination, so nothing was sent): **503 `errorCode` 1501 with `Retry-After: 5`**, a ProblemDetails titled `"<Service> unavailable"`: safe to repeat, the service did nothing. (b) **It did, and no answer came within the cluster's `ActivityTimeout`**: **504** "<Service> timed out". (c) **It did, and the connection broke before an answer**: **502** "<Service> failed". 502 and 504 carry no `errorCode` and no `Retry-After`: the outcome is unknown, the service may have done the work. On that cluster's routes only. Whatever a service answers itself (its own 503 1501, 409, 413, …) is passed through as it is. A client that went away gets nothing and counts as no failure. Timeouts: `runs` 30 s, `economy` 10 s, `inbox` 10 s, `challenges` 30 s (the last three as today). **Changes:** a Runs outage is now 503 1501 on the run paths (it was a refused connection, status 0); a timeout on the economy, inbox and challenge paths is now 504 (the proxies in Runs answered 503 1501) | The game repeats a run start only on a 503 (`server_link.gd` `start_run`), because a start is not idempotent: a second one abandons the first run. A 503 for a request Runs may have handled would start a second run. With the split, a start that reached a slow Runs gets a 504 and is not repeated, exactly as a start with no answer today. Every other call already retries any status ≥ 500, 0 or 429 (`server_link.gd`), so the game needs no change. It is also CLAUDE.md's error contract: 503 only when a service cannot be reached. A run start blocked by a Runs outage now waits with "Waiting for the server…" and Go offline (`run-completion` R10) instead of failing, and the wallet, inbox and challenges keep working: the reason for this slice |
| GW8 | No retries, no logic | The gateway **never retries** (YARP's default; a POST may not be repeated by the edge; the client retries with its idempotency keys), caches no response, aggregates nothing (no BFF), adds no endpoint but `/api/v1/auth/config`, `/api/v1/presence` and its health and metrics | A thin edge has nothing to get wrong. Exactly-once stays where it is decided (the services' idempotency, E6) |
| GW9 | What Runs keeps | The run endpoints, the Runs admin endpoints (`/api/v1/admin/{outbox,steps,verdicts,runs}/**`), `/api/v1/info`, `/internal/**` (the verifier's and Economy's calls, now to :5600 directly), the upload pipeline (GW5), its token validation and the service-token guard, the run-start and abandon calls to Economy and Challenges with their breakers. **Loses:** the three proxies (`EconomyProxy`, `InboxProxy`, `ChallengesProxy` and their options, the `Inbox` and `Challenges` config sections, the forwarder half of `Economy`), rate limits (GW4), presence (GW6), `/api/v1/auth/config` (GW3), `rpg_proxy_requests_total` and `rpg_rate_limited_total` (now the gateway's) | Runs becomes one team's service. Its outgoing calls (`EconomyClient`) are Runs' own and stay |
| GW10 | The gateway's own health | Ready when it started with a valid route table; **Redis is `Degraded` only** (limits fail open, presence is skipped); **no upstream is part of readiness** | One service down must never take the whole edge out of a load balancer's rotation; GW7 answers for it per route |
| GW11 | Deployment in dev | Like Runs: **on the host**, started by `tools/dev_stack.sh` (the new name `gateway` next to `api`) and `tools/e2e.sh`; no image, no compose service (Runs has none either). Compose's verifier and Economy default `RUNS_BASE_URL` to `http://host.docker.internal:5600` | Parity with Runs; an image for both can come with a deploy slice |
| GW12 | Delivery | **PR 1 `feat/api-gateway`**: the gateway, Runs trimmed, the scripts, compose, Prometheus targets, the moved and new tests. It must be one PR: limits and presence move atomically, and Runs off :5000 needs the gateway on it. **PR 2 `feat/api-gateway-observability`**: the gateway's Grafana dashboard, the Overview changes, the alerts and their promtool tests, the system map, the CLAUDE.md rows, `README.md`, the roadmap | PR 1 is the behaviour and is reviewable on its own; PR 2 is what an operator sees |

## 1. Purpose & enterprise mapping

`Rpg.GameServerApi` is today both **Runs** (the run authority) and **the edge** of the whole backend: it authenticates
every request, owns every player's rate limits and presence, and forwards the economy, inbox and challenge paths to their
services with YARP. That breaks the target architecture's premise (one team per service,
`specs/design/target-architecture.md`) in three ways:

- **Outages couple:** Runs down (a bad deploy, its Postgres down) takes the wallet, the cards, the inbox and the challenges
  with it, though none of them needs Runs.
- **Ownership couples:** another team's new endpoint is a Runs change and a Runs deploy.
- **Scaling couples:** the edge is cheap per request and wide; Runs is heavy per upload (Brotli, Postgres). One process
  scales both together.

The fix is the standard one: a **thin API gateway** (routing, authentication, rate limiting, request size, presence) in
front of independent services, configured by data, with no domain logic. In enterprise terms: the edge/ingress tier
(an API gateway such as an Envoy or Kong deployment) owned by a platform team, separate from the domain services it
fronts, with zero-trust services behind it. It also fixes the topology before slice 8 measures the load-test baseline.

**Components used:** the new `Rpg.Gateway` (YARP, `Rpg.Hosting`'s auth and telemetry), Redis (rate limits and presence,
keys unchanged), Keycloak (JWKS only), Prometheus, Tempo, Grafana. Runs, Economy, Inbox and Challenges as upstreams.
Not used: Postgres and Kafka (the gateway has neither), `Rpg.Contracts` (no new DTO), the Godot client (unchanged),
Analytics (the staff dashboard keeps reaching it directly, same origin; section 7 L2).

### 1.1 What changes, file by file
| File | Change |
|---|---|
| `src/Rpg.Gateway/` (new) | `Program.cs`; `appsettings.json` (the route table, section 3.1; `Gateway`, `RateLimit`, `Auth` sections), `appsettings.Development.json` (the upstreams on 127.0.0.1); `Routing/RouteTableCheck.cs` (GW2's startup check); `RateLimiting/` (moved from Runs, GW4); `Presence/` (moved, GW6); `Unavailable/ServiceUnavailableMiddleware.cs` (GW7, in YARP's proxy pipeline); `Observability/GatewayMetrics.cs`; `Health/GatewayHealth.cs` (GW10); `Infrastructure/RedisConnection.cs`; `Properties/launchSettings.json` (:5000) |
| `src/Rpg.GameServerApi/` | Removes `Economy/EconomyProxy.cs`'s forwarder half (keeps `AddEconomyLink`'s client, tokens, breaker), `Inbox/`, `Challenges/`, `RateLimiting/`, `Presence/` (but `MonitorOptions`, which moves next to `RunsInProgressMonitor`), `Auth/AuthEndpoints.cs`; drops `.RateLimited(...)` on the run endpoints and the token taking in `Uploads/Uploads.cs`; `launchSettings.json` → :5600; the `Inbox` and `Challenges` sections leave `appsettings.Development.json` |
| `Rpg.slnx` | `src/Rpg.Gateway`, `tests/Rpg.Gateway.Tests` |
| `Directory.Packages.props` | Nothing new: `Yarp.ReverseProxy` is already pinned (Runs uses its forwarder) |
| `tools/dev_stack.sh` | Builds and spawns `gateway` (:5000) after `api` (:5600); `api_url` → :5600 for the internal callers; the summary prints both; `stop`, `status` and logs know `gateway` |
| `tools/e2e.sh` | Runs on a second free port, the gateway on the scenario's port (the game talks to it); the internal callers (`Runs__BaseUrl`) get Runs' port; `.gateway-metrics` expectations beside `.metrics` (section 6.4) |
| `infra/docker-compose.yml` | `RUNS_BASE_URL` default → `http://host.docker.internal:5600` (verifier, Economy) |
| `infra/prometheus/prometheus.yml` | New job `rpg-gateway` (`host.docker.internal:5000`); `rpg-game-server-api` → `:5600` (job name kept, GW1) |
| `infra/prometheus/alerts.yml` + `alerts.test.yml` | PR 2: `GatewayDown`, `GatewayUpstreamUnreachable`; the Runs-down alert's text (section 5.3) |
| `infra/grafana/provisioning/dashboards/` | PR 2: `gateway.json` (new); Overview's presence panels on `job="rpg-gateway"`; `runs_verification.json` loses the proxy and rate-limit panels |
| `tests/Rpg.Gateway.Tests/` (new) | Section 6.1; the proxy tests of `EconomyLinkTests` and the rate-limit and presence tests of `RunAuthorityTests` and `UploadCompressionTests` move here |

## 2. Sequence flow

### 2.1 A player request (any service)
1. The game (`Rpg.Client`, base URL `http://localhost:5000`, unchanged) sends `POST /api/v1/packs/{id}/open` with its bearer
   token.
2. **Kestrel** (gateway): the body cap (GW5). A declared `Content-Length` over 8 MB → 413, nothing read.
3. **Routing:** YARP's route table picks the route (here `economy-writes`, metadata `RateLimitBucket=actions`,
   `MetricRoute=economy`). No match → 404, done.
4. **Authentication:** the token is checked against the realm's JWKS (cached by `PlayerAuth`). Missing or invalid → 401;
   `rpg_auth_rejected_total{reason}` counts it. A service account's token → 403 (the guard).
5. **Presence:** `ZADD presence:online <now> <playerId>`, fire and forget (GW6).
6. **Rate limit:** the route has a bucket → the Lua script takes a token from `ratelimit:{playerId}:actions`. Empty → 429
   1201 with `Retry-After`; `rpg_rate_limited_total{bucket}` counts it; nothing is forwarded. Redis error → passes.
7. **Forward:** YARP sends the request unchanged (method, path, query, headers including `Authorization` and
   `Content-Encoding`, the body streamed) to the cluster's one destination (`http://127.0.0.1:5400` in dev), with
   `traceparent` and the default `X-Forwarded-*` headers.
8. **The service** validates the token again, checks roles, does its work and answers. The gateway streams the answer
   back as it is and counts `rpg_proxy_requests_total{route="economy", status}`.
9. **The service fails** and no byte of the answer was sent (GW7): not reachable → 503 1501 with `Retry-After: 5`;
   reached but no answer within `ActivityTimeout` → 504; reached and the connection broke → 502. Each is counted in
   `rpg_proxy_unavailable_total{cluster, status}` (D6).

### 2.2 An upload (`POST /api/v1/runs/{id}/actions`, Brotli)
Steps 1-6 as above (bucket `actions`, taken before any body byte is forwarded). Step 7 streams the compressed bytes to
Runs (:5600). Runs' upload pipeline (spec `upload-compression`) runs as today, minus the rate-limit token: it checks the
encoding (415), the declared length (413), inflates within the endpoint's limit (413, 400) and records wire and body
sizes. An anonymous upload stops at step 4; Runs never sees its body.

### 2.3 The heartbeat (`POST /api/v1/presence`)
Answered by the gateway (steps 2-5, then `HeartbeatAsync`: `presence:online`, and `presence:battle` added or removed by
the activity) → 204, or 400 for an unknown activity. No upstream is involved, so it works while Runs is down.
`PresenceMonitor` (in the gateway) trims and counts both sets every `Monitors:Interval` into the two gauges.

### 2.4 Internal calls (unchanged, but not through the gateway)
The verifier's step input (`/internal/v1/runs/{id}/steps/...`) and Economy's run status (`/internal/v1/runs/{id}`) go
straight to Runs on :5600 (`Runs__BaseUrl`). The gateway has no route for them: a request to `/internal/...` on :5000
is a 404 from the gateway.

### 2.5 Runs down
The game's run calls answer 503 1501 (GW7): uploads queue and retry (status ≥ 500 is retryable), a run start shows
"Waiting for the server…" and Go offline after 15 s (`run-completion` R10, unchanged), the stairs wait offline as today.
The menu's wallet, cards, packs, inbox and challenges keep working (their routes never touch Runs). Before this slice
the whole menu was offline.

## 3. Data contracts

**No new or changed DTO in `src/Rpg.Contracts/`.** Every request and answer passes through unchanged; the gateway's own
answers reuse what exists: `AuthConfigResponse` (moved, same JSON), `PresenceRequest`, ProblemDetails with `errorCode`
1201 (`ApiErrors.RateLimited`) and 1501 (`ApiErrors.ServiceUnavailable`). No Kafka topic, no queue, no database.

### 3.1 The route table (`ReverseProxy` in `src/Rpg.Gateway/appsettings.json`)
A YARP route matches one path, so a family of several prefixes is several routes (37 in all, against about 54 endpoint
by endpoint). Routes are matched most specific first (YARP orders by `Order`, then by the pattern's precedence); the rate-limited
routes carry `Order: 0`, the families `Order: 100`. Every route has metadata `MetricRoute` (the bounded label of
section 5). `{**rest}` is optional, so `/api/v1/inbox/{**rest}` also matches `/api/v1/inbox`.

| Route id | Methods | Path | Cluster | `RateLimitBucket` | `MetricRoute` |
|---|---|---|---|---|---|
| `runs-start` | POST | `/api/v1/runs` | runs | runs | runs |
| `runs-floor-seed` | POST | `/api/v1/runs/{runId}/floors/{floor}` | runs | floors | runs |
| `runs-actions` | POST | `/api/v1/runs/{runId}/actions` | runs | actions | runs |
| `runs` | any | `/api/v1/runs/{**rest}` | runs | | runs |
| `runs-info` | GET | `/api/v1/info` (anonymous) | runs | | runs |
| `runs-admin-outbox`, `runs-admin-steps`, `runs-admin-verdicts`, `runs-admin-runs` | any | `/api/v1/admin/<name>/{**rest}`, one route each (`outbox`, `steps`, `verdicts`, `runs`) | runs | | runs-admin |
| `economy-account-session` | POST | `/api/v1/account/session` | economy | actions | economy |
| `economy-packs-refunds` | POST | `/api/v1/packs/refunds` | economy | actions | economy |
| `economy-packs-buy` | POST | `/api/v1/packs/{packId}/buy` | economy | actions | economy |
| `economy-packs-open` | POST | `/api/v1/packs/{packId}/open` | economy | actions | economy |
| `economy-cards-dust` | POST | `/api/v1/cards/{cardId}/dust` | economy | actions | economy |
| `economy-cards-craft` | POST | `/api/v1/cards/{cardId}/craft` | economy | actions | economy |
| `economy-gifts-claim` | POST | `/api/v1/economy/gifts/claim` | economy | actions | economy |
| `economy-wallet` | any | `/api/v1/wallet` | economy | | economy |
| `economy-cards`, `economy-packs`, `economy-account`, `economy-namespace` | any | `/api/v1/{cards,packs,account,economy}/{**rest}`, one route each | economy | | economy |
| `economy-admin-<name>` (9 routes) | any | `/api/v1/admin/<name>/{**rest}` for `reward-rules`, `reward-cycles`, `pack-types`, `card-rates`, `economy-runs`, `economy-grants`, `economy-outbox`, `gems`, `economy` | economy | | economy-admin |
| `inbox-prompts-ack` | POST | `/api/v1/inbox/prompts/ack` | inbox | actions | inbox |
| `inbox-mail-read` | POST | `/api/v1/inbox/mail/read` | inbox | actions | inbox |
| `inbox-mail-delete` | POST | `/api/v1/inbox/mail/delete` | inbox | actions | inbox |
| `inbox` | any | `/api/v1/inbox/{**rest}` | inbox | | inbox |
| `inbox-admin` | any | `/api/v1/admin/inbox/{**rest}` | inbox | | inbox-admin |
| `challenges` | any | `/api/v1/challenges/{**rest}` | challenges | | challenges |
| `challenges-admin` | any | `/api/v1/admin/challenges/{**rest}` | challenges | | challenges-admin |

Served by the gateway itself (not YARP): `GET /api/v1/auth/config` (anonymous), `POST /api/v1/presence`, `/health/live`,
`/health/ready`, `/metrics`. The rate-limited routes are exactly today's (`.RateLimited(...)` in Runs, `EconomyProxy`,
`InboxProxy`); a test pins the list (6.1 T6).

Clusters (one destination each): `runs` → `Clusters:runs:Destinations:main:Address` (dev `http://127.0.0.1:5600`),
`economy` → `:5400`, `inbox` → `:5500`, `challenges` → `:5300`, each with `HttpRequest.ActivityTimeout` (GW7) and the
`HttpClient` settings the proxies use today (no proxy, no redirects, no automatic decompression, no cookies, connect
timeout 3 s). The addresses have no default in `appsettings.json`: a deployment without them must not start (as the
`BaseUrl`s today).

### 3.2 Configuration (`src/Rpg.Gateway`)
| Key | Default | Meaning |
|---|---|---|
| `Gateway:MaxRequestBodyBytes` | 8388608 | GW5's coarse cap (wire bytes) |
| `Gateway:RetryAfterSeconds` | 5 | The `Retry-After` of a 503 1501 |
| `RateLimit:Buckets:<name>` | as `RateLimitOptions.Default` | Moved unchanged from Runs (a deployment's overrides move with it) |
| `Monitors:Interval` | 30 s | The presence gauges' period (Runs keeps its own for its run gauges) |
| `Auth:*` | as Runs | The realm (`Authority`, `RequireHttpsMetadata`, audience) |
| `ConnectionStrings:Redis` | | Rate limits and presence |

### 3.3 Redis keys (moved, unchanged)
| Key | Type | TTL | Writer |
|---|---|---|---|
| `ratelimit:{playerId}:{bucket}` | hash {tokens, updatedAt}, one Lua script on Redis's clock | 10 min idle (`PEXPIRE`) | the gateway (was Runs) |
| `presence:online` | sorted set, score = last seen (unix s) | trimmed past 5 min by the monitor | the gateway (was Runs) |
| `presence:battle` | sorted set | trimmed past 2 min | the gateway (was Runs) |

No lock. Both are hints (never the source of correctness, CLAUDE.md "Redis"): rebuilt by the next requests after a flush.

## 4. Failure modes

| # | Failure | Behaviour | Test |
|---|---|---|---|
| F1 | **Runs down** | 503 1501 on the `runs*` routes only; economy, inbox, challenges and the heartbeat served. The game's run start waits ("Waiting for the server…", Go offline), uploads stay queued and retry; once Runs is back everything goes through once (the existing idempotency: action seq, run start keys) | T8; e2e `runs_down` (new, 6.4) |
| F2 | Economy, Inbox or Challenges down | 503 1501 on that service's routes only, as today | T8 (moved from `EconomyLinkTests`); e2e `economy_down`, `inbox_down`, `challenges_service_down` (through the gateway now) |
| F3 | A service slow | No answer started within the cluster's `ActivityTimeout` → 504, no `Retry-After` (today's proxies answered 503 1501). A run start that timed out is not repeated by the game (it may have started the run), as with no answer today; the player retries from the menu and the server's answer tells what happened | T9; e2e `runs_slow_start` (new, 6.4) |
| F3b | A connection broken mid-request | 502, no `Retry-After`; outcome unknown as F3 | T9 |
| F4 | **Gateway down** | Every call is a refused connection (status 0): the game goes offline as it does today when the API is down; services and their consumers carry on. `GatewayDown` alert (critical) | promtool (PR 2) |
| F5 | Redis down | Rate limits fail open (`rpg_cache_errors_total{operation="ratelimit"}`), presence not stored (`…{operation="zadd"}`), gauges keep their last value; readiness `Degraded`, never unready (GW10) | T5, T11 |
| F6 | Redis flushed | Buckets start full, presence restarts empty and refills within a heartbeat (CLAUDE.md acceptance 4: no correctness in Redis) | T5 (a flushed bucket), e2e `redis_flush` through the gateway |
| F7 | Keycloak down | Tokens validate from the cached JWKS as in every service today (`player-auth` F-rows); a key rotation during the outage → 401 until it is back | e2e `auth_keycloak_down` through the gateway |
| F8 | The player goes away mid-request | YARP cancels the upstream call; no answer, no `unavailable` count | T9 |
| F9 | A request for `/internal/**` (or any unrouted path) on :5000 | 404 from the gateway, nothing forwarded | T3 |
| F10 | A service account's token on :5000 | 403 at the gateway, nothing forwarded (the guard) | T4 |
| F11 | An anonymous or expired-token upload | 401 before any body byte is forwarded | T4 |
| F12 | A body over 8 MB on the wire | 413 at the gateway (declared length, or streamed past the cap); bodies under it but over Runs' exact limits are Runs' 413 as today | T7, `UploadCompressionTests` (unchanged) |
| F13 | A service answers an error | Passed through unchanged (status, body, `Retry-After`), including its own 503 1501: the gateway never rewrites an answer it received. Runs' own 503s keep their meaning, "nothing was started": Economy unreachable or too slow at a run start (1501, `economy-split` E9; an orphan lock is dropped by Economy's check) and its database unreachable ("Database unavailable", no `errorCode`). The game repeats a start on any of them, as today. They are told apart from the gateway's by their title, and in metrics: `rpg_proxy_requests_total{status="503"}` counts both, `rpg_proxy_unavailable_total` only the gateway's | T8 |
| F14 | A request repeated by the client after a 503 | The gateway never retries (GW8); the repeat is a new request, and the service's idempotency makes its effect once (acceptance 1, unchanged) | existing service tests; T10 checks the gateway sends one upstream request per incoming one |

**Acceptance scenarios (CLAUDE.md):** this slice adds no new one. It keeps 1 (duplicate request → one settlement: the
gateway forwards once, F14), 3 (Kafka down: unaffected, the gateway has no Kafka), 4 (Redis flushed, F6) and 5 (a
tampered log is still Runs' 2002 verdict; the gateway never inspects bodies) passing **through the gateway**, by running
their e2e scenarios against it (6.4). It prepares 7 (load spike visible): the gateway's request rate, 429s and 503s are
the edge view slice 8 measures. Replay mismatches stay verdicts with `errorCode` 2002 on the battle and step reads;
the gateway passes them through like any answer.

## 5. Observability

### 5.1 Gateway metrics (meter `Rpg.Gateway`, job `rpg-gateway`)
| Metric | Type | Labels | Notes |
|---|---|---|---|
| `rpg_proxy_requests_total` | counter | `route` (the `MetricRoute` values of 3.1), `status_class` (`2xx` …; D2) | **Moved** from Runs, same name; gains `runs` and `runs-admin`, and `economy-admin` splits from `economy` (Q2, decided). Never a path with an id |
| `rpg_proxy_unavailable_total` | counter | `cluster`, `status` (503, 504, 502); ~~`error`~~ (D6: dropped; YARP's `ForwarderError` name is in the gateway's warning log line) | New: each 503, 504 or 502 the gateway made itself. **D6:** every cluster's three series are created at 0 when the gateway starts and when its route table reloads |
| `rpg_rate_limited_total` | counter | `bucket` | Moved |
| `rpg_auth_rejected_total`, `rpg_auth_forbidden_total` | counter | `reason`, `role` | The shared `IAuthMetrics`, now also from the gateway |
| `rpg_cache_errors_total` | counter | `operation` (`ratelimit`, `zadd`) | Moved with their callers |
| `rpg_players_online`, `rpg_players_in_battle` | gauge | | Moved |
| `rpg_dependency_health` | gauge | `dependency` (`redis`) | As every service |
| `rpg_build_info` | gauge | `service`, `version` | As every service |
| `http_server_request_duration_seconds` | histogram | `http_route` (the YARP route's pattern: bounded), `http_response_status_code`, method | From `AddRpgTelemetry`'s ASP.NET Core instrumentation; the edge latency per route |
| `http_client_request_duration_seconds` | histogram | `server_address`, status | YARP's upstream calls (HttpClient instrumentation): the latency each service adds |

No item, character, player or run id in any label (CLAUDE.md "Player analytics").

### 5.2 Traces
The gateway's span (`AddRpgTelemetry`, `Rpg.Gateway` service name) becomes the root of every player request; YARP
forwards `traceparent`, so Runs', Economy's, Inbox's and Challenges' server spans are its children, and Tempo's service
graph shows `rpg-gateway` → each service. Health and metrics are not traced (`RpgTelemetry.IsTraced`, as everywhere).

### 5.3 Dashboards and alerts (PR 2)
- **`gateway.json`** (new; the platform team's): requests by team and status class (`rpg_proxy_requests_total`), the exact
  codes per route from `http_server_request_duration_seconds_count` (D2), 503, 504 and 502 by cluster and status (D6), 429 by
  bucket, edge p50/p95/p99 per route, upstream latency per service, auth rejections, presence gauges, Redis health.
  `DashboardTests` gains it.
- **Overview:** the players-online and in-battle panels read `job="rpg-gateway"`; a gateway-up stat and a 503-rate stat.
- **`runs_verification.json`:** the proxy and rate-limit panels leave (they are the gateway's now); upload panels stay.
- **Alerts:** `GatewayDown` (`up{job="rpg-gateway"} == 0` for 1 m, critical: "every player call fails; services keep
  consuming"). The Runs-down alert's description loses "the proxied economy, inbox and challenge paths are down with it"
  and says the run paths answer 503 1501 at the gateway.
- **`GatewayUpstreamUnreachable`** (Q3, decided): `sum by (cluster) (increase(rpg_proxy_unavailable_total[5m])) >= 5`
  for 2 m, critical, one alert per cluster. Summary: "The gateway cannot reach {{ $labels.cluster }}: players get 503 on
  its paths". Description: if that service's own down alert (`RunsApiDown`, `EconomyDown`, `InboxDown`, `ChallengesDown`)
  fires too, it is the same outage, seen from the players' side; if not, the service is up but the gateway cannot reach
  it: check the cluster's address in the gateway's settings, the network, and the service's latency against the
  cluster's `ActivityTimeout` (`rpg_proxy_unavailable_total` by `status` tells which: 503 not reachable, 504 too
  slow, 502 broken; D6: the gateway's warning log line and the trace say why). Five failures, as
  `EconomyUnreachable` counts, so one slow request is no outage. It deliberately does **not** hide itself while the down
  alert fires: two alerts for one outage are accepted (the stack has no Alertmanager, so nothing is paged; if one comes,
  an inhibition rule groups them, not the expression). `ApiErrorRate{job="rpg-gateway"}` may fire as well; it stays as
  it is.

## 6. Test plan

### 6.1 `tests/Rpg.Gateway.Tests` (new; WebApplicationFactory hosts the gateway; the upstreams are in-process stand-in
servers on free ports that record what they receive and answer as told; Redis by Testcontainers, **Docker required**;
tokens from the shared `TestTokens` key, moved to a small shared test helper or linked as a file)
| # | Test | Proves |
|---|---|---|
| T1 | `Routes_ForwardEachFamily` (table-driven over 3.1: one path per route, plus `/api/v1/inbox` without a slash) | Every family reaches its cluster with method, path, query, body, `Authorization` and `Content-Encoding` unchanged; the answer comes back as sent |
| T2 | `RouteTable_EveryPathUnderApiV1` + `RouteTable_RefusesInternal_AtStartup` + `RouteTable_ClusterWithoutAddress_RefusesToStart` | GW2's check: the shipped table passes; a table with `/internal/{**rest}` or `/{**rest}` fails to start |
| T3 | `Unrouted_404_NothingForwarded` (`/internal/v1/runs/{id}`, `/api/v1/nope`, `/metrics` of a service) | F9 |
| T4 | `Anonymous_401`, `ServiceToken_403`, `AnonymousUpload_BodyNeverSent`, `AuthConfig_Anonymous`, `Info_Anonymous_ForwardedToRuns` | GW3, F10, F11 |
| T5 | `RateLimit_PerRouteBucket` (runs, floors, actions, the economy and inbox writes: 429 1201, `Retry-After` ≥ 1, the same key format as before), `RateLimit_ReadsAndAdminUnlimited`, `RateLimit_RedisDown_FailsOpen`, `RateLimit_FlushedBucket_StartsFull`, `RateLimit_BucketsShared_AcrossServices` (an economy write and an upload draw from one `actions` bucket, as today) | GW4, F5, F6 |
| T6 | `RateLimitedRoutes_AreExactlyTodays` | The bucketed routes equal the list mapped with `.RateLimited` before this slice (written out in the test) |
| T7 | `BodyCap_DeclaredLength_413`, `BodyCap_Streamed_413`, `CompressedBody_PassesThroughUntouched` (the stand-in gets the same bytes and header) | GW5, F12 |
| T8 | `ServiceDown_503_1501_OnItsRoutesOnly` (for each cluster: stopped → its routes 503 1501 with `Retry-After: 5`, the others served; includes **Runs down, wallet/inbox/challenges served**), `ServiceError_PassedThrough` (409, 413, its own 503 1501 with its `Retry-After`) | GW7, F1, F2, F13 |
| T9 | `SlowService_504_AfterActivityTimeout_NoRetryAfter`, `ConnectionBroken_502`, `Refused_503_1501_NothingSent` (the stand-in saw no request), `ConnectTimeout_503_1501` (section 8), `ClientGone_NoAnswer_NotCountedUnavailable` | GW7, F3, F3b, F8 |
| T10 | `NoRetry_OneUpstreamRequestPerRequest` (the stand-in fails the first connection) | GW8, F14 |
| T11 | `Presence_TouchedForEveryCluster`, `Presence_NotForAnonymous`, `Heartbeat_204_And_400`, `Heartbeat_BodyOverTheSmallLimit_413` (section 8), `Heartbeat_WorksWithRunsDown`, `Gauges_OnlineAndInBattle` | GW6 (moved from `RunAuthorityTests.Gauges_PresenceAndRuns`, the presence half) |
| T12 | `Metrics_RouteLabels_Bounded` (only 3.1's `MetricRoute` values appear; D6: no `error` label), `Trace_ParentForwarded` (the stand-in sees a `traceparent` whose trace id is the gateway's span's), `UnavailableSeries_PrecreatedAtZero`, `UnavailableSeries_PrecreatedForAClusterAddedByReload` (D6) | Section 5 |
| T13 | `Ready_WithRedisDown_Degraded`, `Ready_WithEveryUpstreamDown_StillReady` | GW10 |

### 6.2 `tests/Rpg.GameServerApi.Tests` (Runs)
- **Leave** (moved to T1-T11): the `Proxy_*`, `InboxProxy_*`, `ChallengesProxy_*`, `ProxyAnswers503_*`,
  `ChallengesDown_RunsUnaffected` tests of `EconomyLinkTests` (the run-start and abandon calls to Economy and
  Challenges, and their breaker, stay there); `RateLimit_Exceeded_Returns429`, `RateLimit_RedisDown_FailsOpen` and the
  presence half of `Gauges_PresenceAndRuns` (`RunAuthorityTests`); `Upload_RateLimitedBeforeTheBodyIsInflated`
  (`UploadCompressionTests`, now T5 + T4's body-never-sent).
- **New:** `Runs_NoLongerServesOtherTeamsPaths` (`/api/v1/wallet`, `/api/v1/inbox/summary`, `/api/v1/challenges`,
  `/api/v1/presence`, `/api/v1/auth/config` → 404 on Runs) and `Runs_UploadsNotRateLimited` (more than a bucket's
  capacity of uploads pass on Runs directly: the limit is the gateway's, section 7 L1).
- Everything else unchanged and passing (uploads' exact limits, the 2002 verdicts, the internal endpoints).

### 6.3 Other suites
- `Rpg.Contracts.Tests`: unchanged goldens (no DTO changes; `AuthConfigResponse` keeps its golden); `RepoDocsTests`
  (CLAUDE.md under 24 KB after PR 2's row changes).
- promtool: `GatewayDown` fires and resolves; `GatewayUpstreamUnreachable` fires for one cluster at 5 failures in 5 m,
  not at 4, names the cluster, fires together with that service's down alert, and resolves; the Runs-down alert's new
  text (PR 2).
- `DashboardTests`: `gateway.json` parses, every query's metric exists in the gateway's or a service's scrape (PR 2).
- Godot suite: unchanged (no client change); run once to confirm (PR 1: 1605/1605, section 8).

### 6.4 End to end (`tools/e2e.sh`, every scenario now through the gateway)
Targeted, not the full 40-minute batch for every iteration; the full batch once before
PR 1 is opened, since every scenario's path changes:
- **New `runs_slow_start`:** Runs held past the `runs` timeout on a run start (a fault hook in the harness); the game gets
  a 504, does not repeat the start, and one run row exists once Runs answers.
- **New `runs_down`:** the game on the menu with the gateway and the services up; `e2e api-stop`; the menu's wallet,
  inbox and challenges load; a run start waits ("Waiting for the server…"); `e2e api-start`; the run starts once
  (one run row, one Economy lock).
- Through the gateway, re-run alone first: `economy_split`, `economy_down`, `inbox_down`, `challenges_service_down`,
  `upload_plain`, `auth_keycloak_down`, `redis_flush`, `traces` (the root span is now the gateway's; its expectations
  updated), `full_run`.
- `.metrics` files that assert presence, rate-limit or proxy counters move those lines to `.gateway-metrics` (read from
  the gateway's `/metrics`).
- A bot run of The Descent on the dev stack through the gateway, won and paid.

## 7. Known limits and open questions

- **L1. Runs reached directly skips the rate limits.** Authentication and roles still hold everywhere (zero trust), but
  the per-player budget lives only at the gateway. In dev every service binds 127.0.0.1; in a deployment only the
  gateway is exposed. Accepted; the test `Runs_UploadsNotRateLimited` documents it.
- **L2. Analytics is not behind the gateway.** The staff dashboard is served by Analytics and calls it on its own
  origin (spec `live-dashboard`); it is a staff tool, not the game. Routing `/api/v1/analytics/**` through the gateway
  later is one config route.
- **L3. One destination per cluster.** YARP's load balancing and active health checks are not used until a service runs
  more than one instance (slice 8 may add them: config only).
- **Q1. Decided (user, 2026-12-16): families per team** (GW2), the common setup for a gateway in front of a company's
  own services. What it costs: the gateway's own latency and span names show the family (`/api/v1/inbox/{**rest}`), not
  the exact path; each service still reports its exact paths, one level down in the same trace. A mistyped path is
  the service's 404 rather than the gateway's.
- **Q2. Decided (user, 2026-12-16):** `economy-admin` is its own `MetricRoute` label, split from `economy` (5.1), as
  inbox and challenges already are.
- **Q3. Decided (user, 2026-12-16):** add `GatewayUpstreamUnreachable` per service (5.3), even though it fires next to
  the service's own down alert in a real outage: more detail is worth a second red line, and de-duplication belongs
  in Alertmanager, not in the rule.
- **L4. Accepted (user, 2026-12-16). The .NET HTTP handler resends a request without a body.** YARP never retries (GW8), but `SocketsHttpHandler`
  transparently sends a request again, up to 3 more times, when its connection closes before the first response byte
  and the request has no body (a GET, or a bodyless POST such as `/api/v1/account/session`). A request with a body is
  sent once. This was true of the proxies inside Runs and is true of the game's own client; the services' idempotency
  holds for it. T10 proves the no-retry rule on requests with bodies. The one bodyless state change is the account session
  (`POST /api/v1/account/session`): a resend after Economy committed raises the session twice; the client keeps the last
  answer (the current session) and another device was already fenced by the first, so only `AccountSessionStarted` counts
  twice. The common trigger (an idle connection closed as it is reused) never reached Economy, which is why .NET resends.
  If a session ever means more, an idempotency key on it is a slice of its own.

## 8. Implementation notes (PR 1, `feat/api-gateway`)

**Built:** `src/Rpg.Gateway` as in 1.1: `Routing/RouteTableCheck.cs` (an `IProxyConfigFilter`: every route under
`/api/v1/`, a literal first segment after it, an existing cluster, a `MetricRoute` and a known bucket; every
cluster an absolute http(s) destination and a positive `ActivityTimeout`; a failure stops the start with
"Gateway route '<id>': …" or "Gateway cluster '<id>': …"; and `GatewayHttpClientFactory`, the connect timeout 3 s),
`RateLimiting/RateLimiter.cs` (the script unchanged; `UseRateLimits` in YARP's pipeline reads the route's
`RateLimitBucket`), `Presence/Presence.cs` (touched after the endpoint is matched, never for an unrouted path or a
service token), `Unavailable/ServiceUnavailableMiddleware.cs` (`UseGatewayAnswers`: GW7's split from YARP's
`IForwarderErrorFeature`; `UseBodyCap` before routing), `Health/GatewayHealth.cs`, `Observability/GatewayMetrics.cs`.
The pipeline: body cap, routing, authentication, authorization, the service-token guard, presence; the proxy's own
pipeline: rate limit, the 503/504/502 answers and the route count, load balancing. Runs: `AddEconomyLink` without the
forwarder; `MonitorOptions` beside `RunsInProgressMonitor`; `:5600`.

**How GW7 decides "not reached":** no destination, or a `ForwarderError.Request` whose exception is a
`HttpRequestException` with `ConnectionError` or `NameResolutionError`, or the connect timeout (a `TaskCanceledException`
over a `TimeoutException`) → 503 1501. `RequestTimedOut` (the cluster's `ActivityTimeout`) → 504. Anything else → 502.
The client gone (its `RequestAborted`) → no answer, no count. A streamed body past the cap (a `BadHttpRequestException`
413 in the error's chain) → 413, not a 502. Review fix: the connect timeout is checked before the error kind, because YARP
files it under `RequestTimedOut` (and a cancellation never counts as the client gone when no connection was made); T9
`ConnectTimeout_503_1501`.

**Heartbeat body limit (review fix):** `POST /api/v1/presence` keeps Runs' 64 KB small-endpoint limit
(`RequestSizeLimit` metadata, applied by routing: 413 declared or streamed); the 8 MB cap is for the forwarded routes.

**Scripts:** `tools/dev_stack.sh` starts `gateway` on :5000 after `api` (now :5600; `logs gateway`, `status`). `tools/e2e.sh`
runs each scenario's gateway on its port (5100 + index, the game's URL) and Runs on **5700 + index**; the gateway's
clusters point at the scenario's own Runs, Economy, Inbox and Challenges ports; `#! env` lines reach the gateway too.
New control actions: `api-stop` / `api-start` (Runs alone) and `gateway-stop` / `gateway-start`; `server-stop` /
`server-start` stop and start both, so the existing scenarios keep their meaning (the game reaches nothing); `runs-hold` locks
the scenario's `runs` table for 10 s (past a lowered gateway runs timeout, under Economy:RunWriteTimeout). The game's `e2e`
dev command knows the new actions. **`runs_slow_start`**: the runs timeout set to 3 s, `runs-hold`, a start → the game sees
the 504 and has no run; Runs commits the held start (one run, one Economy lock, one `created` start: never repeated), the
gateway counted one 504 for `runs` and no 503 or 502 for it. **`runs_down`**: `api-stop`; the wallet, inbox prompts and
challenges load; a start waits under "…retrying"; `api-start`; the run starts once (one run, one lock, one `created`), the
gateway counted 503s for `runs` and 2xx for `economy`, `inbox` and `challenges`.
`.gateway-metrics`: `full_run` (players online), `economy_split` (the economy proxy count) and `auth_keycloak_down` (no 401
at the gateway, its scrape proven by `rpg_build_info`; the Runs line stays); `traces.traces` expects the gateway's span.
`Rpg.Hosting.Tests` lists the gateway among the services (telemetry setup, the dashboards' instruments);
`infra/grafana/not_graphed.md` lists `rpg_proxy_unavailable_total` until PR 2 graphs it.

**Results (2026-12-16):** the two new scenarios, the targeted list of 6.4 (each alone where it stops a shared container), the
full batch (53 scenarios, `-j 4`) and the five that stop Kafka or Keycloak, each alone, all pass; `challenges_kafka_down`
once missed its 60 s wait for the fifth prompt after Kafka came back (its consumers rejoining) and passed on a rerun.
Godot suite 1605/1605. A smart-bot run of The Descent on the dev stack through the gateway: won, every battle verified, paid
4010 gems; the gateway counted no 503/504/502, no 401, 403 or 429 (its 56 `4xx` on `runs` were the stairs' 409 while a floor
was verified, Runs' own answer passed through).

**Deviations from this spec (all confirmed, user, 2026-12-16):**
- **D1. Accepted (user, 2026-12-16).** The `economy` cluster's `ActivityTimeout` is **30 s**, not 10 s: GW7 says "as today", and today's
  `Economy:ProxyTimeout` is 30 s (inbox 10 s and challenges 30 s are as written).
- **D2. Accepted (user, 2026-12-16), for good.** `rpg_proxy_requests_total` keeps its label **`status_class`** (`2xx` …), not `status`: it is the moved metric,
  and the Runs dashboards and `economy_split`'s e2e expectation read `status_class`. `rpg_proxy_unavailable_total` has
  `status` as written. The exact code per route is already in `http_server_request_duration_seconds` (`http_route`,
  `http_response_status_code`); the counter stays the per-team summary.
- **D3. Accepted (user, 2026-12-16), as a counter of the gateway's one 403.** The gateway checks no role (the services do),
  so `rpg_auth_forbidden_total` counts only what the shared service-token guard refuses at the edge: `role="player"`, a
  service account's token (403 1304). Services never call each other through the gateway, so one there is a misconfigured
  service or a client secret used from outside. A check before `UseServiceTokenGuard` uses the guard's own `Refuses` test
  (the guard itself, shared by every service, still counts nothing; behind the gateway the services' guards stay uncounted:
  a change to `Rpg.Hosting` of its own if wanted). T4 `ServiceToken_403` asserts the count.
- **D4. Accepted (user, 2026-12-16).** (1) GW2's check also refuses a route whose first segment after `/api/v1/` is a
  parameter (`/api/v1/{**rest}` would pass "under `/api/v1/`" yet send every player path, other teams' and future ones, to
  one cluster, undoing GW2's own 404 for an unrouted path). (2) No `..` check: Kestrel removes dot segments before routing,
  so such a route could never match a request; a check that catches nothing was dropped (review with the user).
  (3) Not a deviation, how GW6 is read: presence is touched for a request a route or a gateway endpoint matched ("every
  authenticated request it routes"), never for a 404 path, so junk paths with a valid token do not make a player online.
- **D5. Accepted (user, 2026-12-16).** Files 1.1 does not list: the default `Runs:BaseUrl` of Economy (`EconomyOptions`, `appsettings.Development.json`) and
  of the verifier (`VerifierOptions`, `appsettings.json`) moves to `:5600` (GW9: the internal calls go to Runs directly;
  on :5000 the gateway answers `/internal/**` 404); `tools/load_baseline.sh` scrapes Runs' `/metrics` on :5600 (the bots
  keep :5000); `tools/dev_stack.bat`, `dev_stack_start.bat` and `load_report.py` comments.

## 9. Implementation notes (PR 2, `feat/api-gateway-observability`)

**Built (5.3):**
- **`infra/grafana/provisioning/dashboards/gateway.json`** (uid `rpg-gateway`, title Gateway, tags `rpg`, `gateway`), three
  rows. *Traffic and latency:* requests per minute by `route` and `status_class` (`rpg_proxy_requests_total`, D2); the
  exact codes per route (`http_server_request_duration_seconds_count{job="rpg-gateway"}` by `http_route` and
  `http_response_status_code`, the probes and `/metrics` left out: the edge's own 401, 403, 429, 413 and 404 show here);
  edge latency p50 / p95 / p99 per route (exemplars on p95); upstream latency p95 per service
  (`http_client_request_duration_seconds{job="rpg-gateway"}` by `server_address` and `server_port`: in dev every service is
  on 127.0.0.1, so the port tells them apart; Keycloak's JWKS fetches appear there too). *Answers the gateway made itself:*
  503 / 504 / 502 by `cluster` and `status`, only the series above 0 (D6); 429 by bucket; 401 by reason and 403 by role at the edge (linked to
  Identity). *Presence and Redis:* the two presence gauges; Redis health and its `ratelimit` / `zadd` errors. Panels that
  break down by team link to the four team dashboards.
- **Overview:** the Up stat narrows to 16 columns; beside it a **Gateway** stat (`max(up{job="rpg-gateway"})`) and a
  **Service unreachable (503 / min)** stat (`sum(rate(rpg_proxy_unavailable_total{status="503"}[5m])) * 60`: a real 0
  before any 503, the series existing from the start, D6), both linked to the Gateway dashboard. The players panel reads `job="rpg-gateway"` and links to it too. Texts updated: the Up stat names
  `GatewayDown`; requests per service says the gateway counts every player request once and the service again.
- **`runs_verification.json`:** "Refused requests" keeps only the bodies refused (renamed "Request bodies refused");
  "Dependency health and proxied requests" keeps only the health (renamed "Dependency health"); both say where the moved
  series are now. Identity is unchanged (its 401 / 403 sums now include the gateway's, which is where most refusals happen).
- **Alerts (`alerts.yml`, new group `gateway`):** `GatewayDown` (`up{job="rpg-gateway"} == 0` for 1 m, critical) and
  `GatewayUpstreamUnreachable` (`sum by (cluster) (increase(rpg_proxy_unavailable_total[5m])) >= 5` for 2 m, critical; the
  summary and description of 5.3). `RunsApiDown` now says :5600 and that the gateway answers the run paths 503 1501 while
  the wallet, cards, packs, inbox and challenges keep working. The redrive texts of `EconomyPayoutsParked`, `InboxParked`
  and `ChallengesParked` say the gateway (not the API) forwards the call.
- **promtool (`alerts.test.yml`):** `GatewayDown` fires at 4 m and resolves; `GatewayUpstreamUnreachable` at the real
  scrape interval (5 s), the series starting at 0 as the gateway creates them (D6): the `runs` cluster's fifth 503 fires it after its 2 m, named `cluster: runs`, at the same time as
  `RunsApiDown` (its new text); the `economy` cluster's four 504s never fire; it resolves once the failures leave the window.
  The `RunsApiDown` and trace tests' Runs instance moved to `:5600`.
- **Tests:** `SpikeScrape` adds the `rpg-gateway` job (up, memory, requests), moves the presence gauges to it and adds a
  few gateway 503s during the spike, so `Overview_queries_return_series` covers the new tiles; `not_graphed.md` drops
  `rpg_proxy_unavailable_total` (graphed and alerted now: `Every_instrument_is_graphed_or_listed` would fail on it).
- **Docs:** the system map gains the `src/Rpg.Gateway/` row and the Runs row's move note; CLAUDE.md gains the gateway row,
  and the Runs row loses presence, rate limits and the proxies (24 402 bytes, under the 24 KB of `RepoDocsTests`), the
  EconomyApi row says "through the gateway"; `README.md` adds the gateway to the stack, the architecture diagram, the
  layout and the dev-stack ports; the roadmap marks 7b4's PRs.

**D6 (user, 2026-12-16): `rpg_proxy_unavailable_total` loses its `error` label, and its series exist from the start.**
Found while writing `GatewayUpstreamUnreachable`: the counter's series for a label set was created by its first failure,
already at 1, so `increase()` never saw that failure and a cluster's first outage since the gateway started fired at the
sixth, not the fifth. The fix Prometheus recommends is to create the known label sets at 0; with YARP's `ForwarderError`
as a label that meant about 20-25 (status, error) pairs per cluster, kept in step with the classifier by hand. So:
- **Labels `cluster`, `status` only.** The status already says what happened (503 not reached, 504 too slow, 502 broken).
  Why (YARP's error and the exception) moves to a **warning log line** in `ServiceUnavailableMiddleware`
  ("Gateway answered {Status} for cluster {Cluster}: {Error}", with the exception): YARP's own line is Information and the
  gateway filters `Yarp` at Warning. The HttpClient span of the trace carries the exception too. Lost: the finer reason
  inside a status (refused vs name not resolved vs connect timeout vs no destination; broken headers vs body) in Grafana.
- **Precreated:** `GatewayMetrics.PrecreateUnavailable` adds 0 for every cluster of YARP's loaded route table × 503, 504,
  502 (12 series today), from `UnavailableSeries.PrecreateUnavailableSeries`: once the host has started
  (`ApplicationStarted`: OpenTelemetry's meter listener starts with the host, and a measurement taken before it is dropped,
  found by the test) and again on every reload of the route table (`ChangeToken.OnChange` on the config provider). A
  restart starts the counters at 0 again, which Prometheus reads as a counter reset.
- **Changed with it:** the gateway tests (`UnavailableTests`, `BodyCapTests`, T12) look for values above 0 instead of a
  series' absence (`Scrape.NonZero`); new `UnavailableSeries_PrecreatedAtZero` (all 12 at 0 before any request) and
  `UnavailableSeries_PrecreatedForAClusterAddedByReload`; e2e `runs_slow_start.gateway-metrics` refuses a 503 or 502 above 0
  (its zero series would match the old line); the dashboard, the Overview stat (no `or vector(0)`), the alert's comment
  and description, `SpikeScrape` and the promtool series lose `error`.

**Results (2026-12-16):** `Rpg.Gateway.Tests` 44/44 after D6; e2e `runs_slow_start` and `runs_down` pass after D6; `Rpg.Hosting.Tests` 94/94 (dashboards parse, every metric exists, every instrument graphed or
listed, every query parses in the pinned Prometheus, the Overview's queries return series for the spike, promtool on
`alerts.test.yml`); the whole .NET suite 1778/1778 before D6, and after D6 `Rpg.Contracts.Tests` 516/516 (`RepoDocsTests`; no other project references the gateway). The Godot suite was not run: PR 2 changes no game code (under `client-godot/` only the e2e expectation file of D6).
