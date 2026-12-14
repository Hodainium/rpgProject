# Spec: live-dashboard (slice 7): a web dashboard for what players are doing now and over time

Status: **✅ done, merged 2026-12-14 (#163, #164; follow-ups #165-#169)**. Spec history: **📝 draft 2026-12-13, revised three times the same day after the user's review**: (1) the dashboard never touches the
Runs server; (2) it reads **only Analytics' own data**, no Prometheus: live numbers come from Analytics' projections and
operations stay in Grafana (L1, L7); (3) **Analytics serves the dashboard itself**, so there is one origin and no nginx
and no CORS (L3); then display names (L17) and the Flags page added; then the site baked
into the Analytics image, with its settings read at start (L18). **Designs approved by the user (2026-12-13)** on the
design canvas: https://claude.ai/artifact/GtMQPtDPnivnRR22FAzt1a. The Flags page's highlights decided (user, 2026-12-13,
L12). **PR 1 built 2026-12-13** (`feat/live-dashboard-analytics`, section 9, merged #163); **PR 2 built 2026-12-13** (`feat/live-dashboard-web`, section 10). Roadmap slice 7. Reworks the roadmap's slice 7 text, which
predates the service split (see "What changed since the roadmap text" below). Builds on 4b `game-analytics` (the read
API, the live tiles, the leaderboards, and its reason to exist: reporting reads never load the Runs server or its
database, G1/G2), 4k `analytics-economy` (the economy areas), 4f `player-auth` (Keycloak, the `analytics-reader` and
`ops-admin` roles), 6 `observability` (Grafana, linked, not reused) and 6b `keycloak-theme` (the game's look on the web).
No Godot change, no ruleset change, no change to any game wire contract, **no code change in the Runs API**; outside
Analytics, one additive field on an Economy fact (L17).

## 0. Decisions for review

What exists (surveyed 2026-12-13):
- **Analytics read API** (`src/Rpg.Analytics/AnalyticsEndpoints.cs`, :5200): `GET /api/v1/analytics/{area}` for 14 areas
  (characters, parties, moves, items, events, runs, encounters; packs, pulls, cards, currency, challenges, balances, gifts),
  `GET /analytics/live` (hourly buckets of the last 48 h: runs started, runs won, battles, items taken), `GET
  /analytics/leaderboards/{board}` (any signed-in player), `GET /analytics/flags` (`ops-admin`). Areas and live need
  `analytics-reader` or `ops-admin`. Everything reads materialized views refreshed every 60 s (`asOf` on every answer). Its
  own Postgres (`analytics-postgres`) and its own Redis keys (`analytics:*`).
- **Analytics' projection tables** (`0001_projections.sql`, `0004_economy.sql`) hold every fact as it arrives from Kafka,
  seconds after the Runs, Economy and Challenges outboxes publish it: `runs` (status, `started_at`, `ended_at`), `actions`
  (`player_id`, `received_at`, indexed), `battles`, `rollbacks`, `pack_openings`, `challenge_completions`.
- **Operations** (slice 6): Prometheus scrapes every service every 5 s; Grafana's Overview shows players online and in
  battle (Runs' Redis presence), runs in progress, the verification backlog and `up` per service, with alerts.
- **Keycloak**: realms `rpg` and `rpg-test`; one public client `rpg-game` (loopback redirect only, `webOrigins` empty) and
  service-account clients. Tokens must carry audience `rpg-api` and a flat `roles` claim (mappers on each client). No staff
  user exists in `rpg`.
- **No CORS** is configured on any service. `web-dashboard/` is empty. Node 22.14 and npm 10.9 are on the dev machine. No
  CI workflow in the repo (the suites run locally).

What changed since the roadmap text:
- It read the live feed from Runs' tables (`battle_sessions`, `pack_openings`, `run_rollbacks`). That would put reporting
  load on the Runs primary, which is what 4b moved away from, and packs now live in Economy's database. **The dashboard
  reads only Analytics.**
- It listed "players online, players in a battle, service health" as dashboard pages. Those are operational signals that
  Grafana already shows and alerts on (slice 6); the dashboard links there instead (L1).
- It cited `drop-kafka`, retired by `game-analytics`.
- "Two API replicas behind a load balancer" now spans six services and Runs still runs on the host (L14).

| # | Decision | Recommendation | Why |
|---|---|---|---|
| L1 | Dashboard and Grafana: two audiences | **The dashboard is the product view; Grafana stays the operations view.** The dashboard shows **what players are doing**: who has been active in the last minutes, a live feed of game events, the analytics areas as ranked tables, leaderboards, and (for `ops-admin`) the review flags. It shows **nothing operational** (no service health, no backlog, no presence, no Prometheus data); an **"Open Grafana" button** in the header takes an operator there | Grafana already shows and alerts on service health, presence and the backlog (slice 6); repeating them in React would be a second Grafana. Grafana cannot show the analytics areas or a player-level feed without reading Analytics' database across a service boundary. Each tool answers the questions of its own audience from its own store |
| L2 | Stack | **React 19 + TypeScript + Vite** in `web-dashboard/`, **TanStack Query** for every read (its `refetchInterval` is the poll loop), **React Router**, **zod** to parse every response, **oidc-client-ts** for sign-in, **one chart library, Recharts**, only for the 24-hour chart. Plain CSS with the game's tokens, no component kit. Node pinned in `.nvmrc` (22 LTS) and `engines`; `package-lock.json` committed; versions pinned at implement time | The roadmap fixed React/TS. TanStack Query gives polling, backoff, pause-on-hidden and cache without hand-written loops. zod makes a contract drift fail loudly (L15). Tables are the main view; one chart does not justify a large kit |
| L3 | Who serves the dashboard | **Analytics serves it** (the backend-for-frontend pattern): ASP.NET Core's static files and a fallback to `index.html` for page paths, from the folder `Analytics:DashboardPath` (`web-dashboard/dist`; empty or missing → no site, the API as today). The page and `/api/v1/analytics/*` share one origin (`http://127.0.0.1:5200`), so **no CORS, no proxy, no new container**. The page files are anonymous (sign-in happens in the page); every API route keeps its role check; the fallback never answers under `/api/`, `/health/` or `/metrics`. `index.html` carries a strict Content-Security-Policy (scripts and connections only from its own origin and Keycloak). **Dev only:** `vite dev` on `127.0.0.1:5173` with live reload, proxying `/api/v1/analytics/` to :5200. **The dashboard sends no request to the Runs API, Prometheus or any other service**; only Keycloak sees the browser's origin (its token endpoint), through `webOrigins` on the new client | The dashboard is the Analytics team's product view and talks to nothing else, so it ships from the service that owns it: one deploy, one origin. In a production setup with a shared ingress or API gateway, path routing on one host would do the same job; we have no such platform layer, and a dashboard-only nginx would be infrastructure for one page. Analytics exists so that reporting never loads the game server (4b G1/G2): the dashboard stays up when Runs, Kafka or the observability stack is down. **How the site is shipped: L18.** No upload endpoint: a route that replaces the JavaScript staff run with admin tokens would be a deployment pipeline with a stored-XSS risk, and each replica has its own disk. Trade-off: if Analytics is down the page cannot load either (F2)
| L4 | Other services | **Untouched, but for one field.** No proxy, no endpoint, no presence change in Runs; no change in Inbox, Challenges, the verifier or the observability stack. Economy adds the player's display name to a fact it already publishes (L17) | Everything else the dashboard needs is already in Analytics as facts |
| L5 | Sign-in | **A new public client `rpg-dashboard`** in both realms: Authorization Code + PKCE (S256), redirect URIs `http://127.0.0.1:5200/*` (served by Analytics) and `http://127.0.0.1:5173/*` (Vite dev), `webOrigins` the same two, the `rpg-api` audience and `roles` mappers as on `rpg-game`, refresh-token rotation on. **Tokens in memory only** (oidc-client-ts `InMemoryWebStorage`); a reload signs in again silently while the Keycloak session lives. The dashboard needs **`analytics-reader` or `ops-admin`**; a signed-in account without either sees one "No access" page. The login pages wear the 6b theme already | Same realm, own client: player-auth section 9 expected exactly this. Memory-only tokens keep them out of `localStorage` (XSS). PKCE is the standard for a browser app. Analytics already validates these tokens (the shared `PlayerAuth`) |
| L6 | A staff account | **`tools/dashboard_user.sh <username or email>`** (dev only): gives an **existing** account in the local realm `rpg-test` (`--realm rpg` for the other; default changed in PR 2, user 2026-12-14: Development trusts `rpg-test`, A3 of `player-auth`; in production an operator grants the roles in Keycloak's admin console) `analytics-reader` (and `ops-admin` with `--ops`) through Keycloak's admin REST API, after asking; it never creates an account or touches a password. With no such account it opens the realm's sign-in page, where the account is registered the normal way (as built, user 2026-12-13; section 9). Tests use `rpg-test` accounts with those roles (`TestAccounts`) | No staff user exists; granting a role by hand in the admin console after each realm re-import is easy to forget. A script, not a realm-file user, because realm files hold no secrets |
| L7 | The live numbers | **New Analytics endpoint `GET /api/v1/analytics/now`** (`analytics-reader` or `ops-admin`): four counts from the **projection tables**, as received (not yet verified): **active players** (distinct players with an action received or a run started in the last 5 min), **runs in progress** (status `Active` with an action received or a start in the last 15 min, so a run left open for days does not count), **battles** in the last 5 min, **rollbacks** in the last hour (and how many terminal); plus **`LatestFactAt`**, the newest action's receipt time, so the page can say how fresh the data is. **One snapshot per Analytics process at most every 5 s**, shared by every caller | Analytics owns these facts; indexed counts on its own Postgres cost little and need no other service. "Active" (did something) is a product measure; "online" (has the game open) is presence, which stays Runs' and Grafana's. `LatestFactAt` makes a stalled pipeline visible without reading another system |
| L8 | What the live numbers cannot show | **Accepted:** players idling in a menu (no actions) are not "active"; a battle in progress is invisible until its upload arrives; offline play shows up when it uploads. The tiles say "last 5 min, as received" and the exact presence numbers stay on Grafana's Overview | The game is offline-first: a battle is a fact only once it is uploaded. Showing presence here would mean reading Runs' Redis keys or Prometheus, the cross-team coupling this revision removes |
| L9 | Live feed | **New Analytics endpoint `GET /api/v1/analytics/feed?limit=50&kinds=`** (`analytics-reader` or `ops-admin`), read from the **projection tables** (not the 60 s views): runs started, runs ended (Won, Lost, Abandoned, Rejected), battles (encounter, claimed outcome, verified yet), rollbacks (reason, terminal), packs opened (pack, best rarity), challenge tiers completed. **No cursor:** each poll returns the newest N by occurrence time; the browser merges by item id and keeps the newest 200 | Facts arrive out of order across partitions (game-analytics G6): a time or offset cursor would skip a fact that lands late with an older timestamp. "Newest N, merge by id" is stateless, idempotent, and any replica serves it. Freshness is the consumer's lag, seconds |
| L10 | Player identity on screen | **Decided (user, 2026-12-13): the display name, the account id and a short tag.** Every place that shows a player (feed, leaderboards, flags) shows the **display name** (Keycloak `preferred_username`, L17; "—" while unknown), the **full account id** (the Keycloak `sub`, as Analytics stores it), with a **copy button**, and beside it a **short tag** (`#` + the first 6 hex digits, upper case, of SHA-256 of the id) as a quick visual label. **The API sends the id and the name** (`PlayerId` and `DisplayName` on `FeedItem`, `LeaderboardEntry` and `ReviewFlagRow`); the tag is computed in the browser (`playerTag(id)`, WebCrypto), presentation only | An internal tool: the name is how people talk about a player, and staff need the real id to look a player up in Keycloak, the admin endpoints or the logs. A 36-character UUID is hard to compare at a glance, so the tag helps spot the same player twice in the feed. Keeping the tag out of the API keeps it presentation only |
| L11 | Poll cadence | The live numbers and the feed **5 s**; the 24-hour chart, the areas and the leaderboards **60 s** (the views refresh every 60 s; faster polls return the same rows). **Paused while the tab is hidden**; on errors TanStack's backoff (doubling, capped at 60 s). One open dashboard ≈ 0.45 requests/s, all to Analytics | Matches each source's own freshness. Hidden tabs cost nothing, which matters once slice 8 runs load tests on the same machines |
| L12 | Pages | **Five**: **Live** (home: the numbers, the 24-hour chart, the feed), **Players** (tabs for the seven run areas, a window picker 7 / 30 / 90 days and the verified switch), **Economy** (tabs for the seven economy areas, no verified switch, AE5), **Leaderboards** (four boards, scope all or a character), **Flags** (only with `ops-admin`; hidden otherwise; **decided (user, 2026-12-13): a value worth a look is highlighted in orange**: half or more of the player's runs abandoned, 0.15 or more rollbacks per run, 50 or more fast-gap actions; thresholds as dashboard constants, the numbers always shown beside the colour). Every page shows its data's `asOf`. Ids are shown as they are (no content names: the dashboard has no Godot content index) | Minimal: one page per question. Content display names would need the content catalog exported to the web; left for later (section 8) |
| L13 | Look | **The game's look** (6b tokens): the window gradient `#3a4fb8 → #1b2577 → #121a5a`, light borders, Chakra Petch for headings and numbers, gold links `#ffe28a`; tables on the dark window background with tabular figures. To be approved on the design canvas | A portfolio piece reads as one product: game, login pages, dashboard |
| L14 | Two replicas behind a load balancer | **Not in this slice: moved to 8 `load-and-chaos`**, where Locust needs scale and the services get containerized replicas. This slice keeps the property it needs: every new endpoint reads Analytics' shared Postgres and its only cache is a 5 s per-process snapshot, so N Analytics replicas answer alike (tested, 6.2) | Containerizing and balancing belongs with the load tests that motivate it |
| L15 | Contract drift between C# and TypeScript | **JSON goldens as the bridge:** `Rpg.Contracts.Tests` serializes one example of each record the dashboard reads with `RpgJson` and compares it to `web-dashboard/src/api/goldens/*.json`; the dashboard's Vitest suite parses every golden with its zod schema. A renamed or retyped field fails one side | Hand-written TS types drift silently. Generating TS from C# adds a tool chain; two small golden tests give the same safety |
| L16 | Tooling and build | **`tools/dashboard.sh {install,test,build,dev}`** (each step through `tools/watch.sh`); `build` writes `web-dashboard/dist`, which Analytics serves; `dotnet build` never runs Node. `tools/dev_stack.sh` gains an optional `--dashboard` that builds it once before starting Analytics (or `--dashboard-dev` for the Vite dev server). The Analytics image builds the site itself (L18). `RepoDocsTests` keeps the `CLAUDE.md` row honest | Same "watched, never hang" rule as every other suite. Keeping the Node build out of `dotnet build` keeps the .NET suites as fast and Node-free as today |
| L17 | Where display names come from | **Economy's `PlayerSessionStarted` fact gains `DisplayName`** (optional, additive within v1, as G11 allows; the committed schema regenerated). Economy already keeps each player's name from the token's `preferred_username` on its account row (economy-split E13) and publishes this fact on every account session start, i.e. each time the game signs in on a server. **Analytics projects it into a new `players` table** (`player_id`, `display_name`, `name_at`), keeping the newest name by the fact's occurrence time (order-insensitive, G6); it reads the fact today and drops it (AE9). Players with no session since the change show "—" until their next sign-in (section 8). Usernames cannot be edited by players (`editUsernameAllowed` false), so a name rarely changes; when an admin renames one, the next session carries it | The name has one owner already (Economy's account, from the token), and a fact Economy already publishes reaches Analytics already: one optional field, no new topic, no call from Analytics to Keycloak's admin API (which would need a privileged service account and a synchronous dependency) or to Economy. Closes game-analytics G13's known gap |
| L18 | The deploy artifact | **The site is baked into the Analytics image** (decided 2026-12-13, user, after a second opinion). `infra/analytics/Dockerfile` (exists since 4b; run by the `analytics` compose service) gains a **Node stage** (`node:22-bookworm-slim`, the `.nvmrc` version): `npm ci` on `web-dashboard/package.json` and `package-lock.json`, then `npm run build`; the runtime stage copies `dist` to `/app/dashboard` and sets `Analytics__DashboardPath=/app/dashboard`. `.dockerignore` stops excluding `web-dashboard/` and excludes `web-dashboard/node_modules` and `web-dashboard/dist` instead. **One image is one release** of site and API: what was tested is what runs, every replica serves the same files, rollback is the previous tag; updating the site in a container means a new image. **Build once, run anywhere:** nothing environment-specific is compiled into the site; it reads its settings at start from **`GET /api/v1/analytics/dashboard-config`** (anonymous): the Keycloak authority and client id and the Grafana URL, from Analytics' configuration. **Host-run Analytics** (`tools/dev_stack.sh --dashboard`) serves `web-dashboard/dist` from disk, so a local `tools/dashboard.sh build` goes live without a restart: a convenience for UI work, not a deploy path | The industry pattern for a service that serves its own frontend: an immutable, versioned artifact, no mutable state in a running container, identical replicas. Runtime config instead of `VITE_*` build variables keeps one image valid for every realm and host (the compose Analytics validates against `rpg-test`, a host run against `rpg`). The page cannot load without this config, which is why it is anonymous and holds nothing secret (a public client id and two URLs) |

**Not in this slice:** push (SignalR stays dropped: everything polls), writes of any kind from the dashboard (redrive,
gifts, rule changes stay in the dev tools and admin endpoints), operational signals (service health, presence, backlog:
Grafana), changes outside Analytics but L17's one field, content names and icons, replicas and a balancer (L14, slice 8),
a public deploy of the dashboard.

## 1. Purpose & enterprise mapping

**Purpose.** A browser dashboard for people who shape the game rather than play it (designers, community, operators
looking at behaviour): who has been active in the last minutes and what is happening this minute (runs starting and
ending, battles, rollbacks, packs opened, challenges completed), what players do over days (characters and parties
picked, moves, items, event choices, how deep runs get, encounters, pack and dust flows, challenge completions), the
verified leaderboards and, for operators, the review flags. For the health of the system it links to Grafana.

**Components it uses:**

| Component | Role in this slice |
|---|---|
| `web-dashboard/` (new) | React/TS single-page app, polling only |
| `Rpg.Analytics` (:5200) | Serves the dashboard's files (L3) and is its only backend: existing areas, live tiles, leaderboards, flags; new `GET /analytics/now` (L7) and `GET /analytics/feed` (L9); migration 0005 (indexes) |
| Analytics Postgres, Analytics' Redis keys | Read only, as today (projections, views, boards) |
| Keycloak | New public client `rpg-dashboard` (L5); existing roles `analytics-reader`, `ops-admin` |
| Kafka and the services' outboxes | Unchanged: they already deliver every fact the dashboard shows into Analytics |
| `Rpg.EconomyApi` (Economy) | One optional field, `DisplayName`, on the `PlayerSessionStarted` fact it already publishes (L17) |
| Grafana | Unchanged; linked from the header (L1) |
| Runs API, verifier, Economy, Inbox, Challenges, Prometheus | **Not called** by the dashboard |

**Enterprise mapping** (internal; `specs/design/enterprise-mapping.md`, kept off the README): an admin web frontend over a
reporting service that is isolated from the system of record and fed by its event stream (CQRS read side), with the same
identity provider and role model as the product, read only; the operations view stays on the metrics platform. It
demonstrates read isolation, a clear split between product analytics and operational monitoring, role-gated reads,
polling clients designed so any replica answers, and a typed contract across a language boundary.

## 2. Sequence flow

No Godot client is involved: the dashboard is a browser app. The game's own traffic (Godot → Runs API → outbox → Kafka →
Analytics' consumer → projection tables) is what the dashboard shows, and it is unchanged.

### 2.1 Sign-in
```
Browser ──GET http://127.0.0.1:5200/──▶ Rpg.Analytics (static files, anonymous) ──▶ index.html (CSP header) + assets
Browser ──(oidc-client-ts) authorize, code + PKCE──▶ Keycloak realm rpg, client rpg-dashboard (6b theme)
Keycloak ──redirect /callback?code=…──▶ Browser ──POST token (CORS: webOrigins)──▶ Keycloak ──▶ access + refresh token (memory)
Browser reads the roles claim: analytics-reader or ops-admin → the app; neither → "No access"; Flags only with ops-admin
```
Analytics checks the token itself (issuer, audience `rpg-api`, JWKS); the dashboard's role check is only for the UI.

### 2.2 Live page (every 5 s while visible)
```
Browser ──GET /api/v1/analytics/now (Bearer)──▶ Rpg.Analytics
   Analytics: role check (analytics-reader | ops-admin, else 403 1302)
   Analytics: snapshot younger than 5 s? return it. Else, one read-only transaction on its Postgres:
        active players  = count(DISTINCT player_id) over actions (received_at > now-5m) ∪ runs (started_at > now-5m)
        runs in progress = runs WHERE status='Active' AND (started_at > now-15m OR EXISTS an action received > now-15m)
        battles 5m      = battles ⋈ actions (received_at > now-5m)
        rollbacks 1h    = rollbacks (rolled_back_at > now-1h), and how many terminal
        latest fact     = max(actions.received_at)
   ◀── NowResponse

Browser ──GET /api/v1/analytics/feed?limit=50──▶ Rpg.Analytics
   Analytics: role check; UNION ALL of the newest rows of runs (started, ended), battles⋈actions (received_at),
              rollbacks, pack_openings (+ best rarity from pack_cards), challenge_completions; ORDER BY at DESC, id; LIMIT n
   ◀── FeedResponse   (Browser merges by Id, keeps 200, newest first)
```
Every 60 s: `GET /analytics/live?hours=24` (existing) for the chart.

### 2.3 Players, Economy, Leaderboards, Flags (every 60 s while visible)
```
Browser ──GET /api/v1/analytics/{area}?verified=&from=&to=&limit=──▶ Analytics (views) ──▶ AnalyticsPage<T>
Browser ──GET /api/v1/analytics/leaderboards/{board}?scope=──▶ Analytics (Redis boards, its Postgres on a miss)
Browser ──GET /api/v1/analytics/flags──▶ Analytics (ops-admin)
```
Changing a tab, window or switch fetches at once; then the 60 s poll.

### 2.4 Grafana
The header's "Open Grafana" button is a plain link to `DashboardConfig.GrafanaUrl` (L18; hidden when not configured).
The dashboard reads nothing from Grafana or Prometheus.

## 3. Data contracts

### 3.1 Records (`src/Rpg.Contracts/Analytics/Analytics.cs`)

```csharp
/// GET /api/v1/analytics/now (analytics-reader or ops-admin). Counts facts as received (not yet verified).
/// LatestFactAt: the newest action's receipt time (null before any); the page shows how old it is.
public sealed record NowResponse(
    DateTimeOffset AsOf,
    long ActivePlayers,        // distinct players with an action received or a run started in the last 5 min
    long RunsInProgress,       // Active runs with a start or an action received in the last 15 min
    long BattlesLast5Min,
    long RollbacksLastHour,
    long TerminalRollbacksLastHour,
    DateTimeOffset? LatestFactAt);

/// GET /api/v1/analytics/feed?limit=1-200 (default 50)&kinds=RunStarted,RunEnded,... (analytics-reader or ops-admin).
public sealed record FeedResponse(DateTimeOffset AsOf, IReadOnlyList<FeedItem> Items);

/// Id: stable per fact (the source row's key, hashed with FactIds), so a repeated poll returns the same id.
/// Detail fields by kind (others null):
///   RunStarted: RunStructureId, CharacterIds      RunEnded: Status (Won/Lost/Abandoned/Rejected), Floor
///   Battle: EncounterId, Outcome, Floor, Verified  Rollback: Reason, Terminal
///   PackOpened: PackId, Rarity (the best of the opening)   ChallengeTier: ChallengeId, Tier, Daily
public sealed record FeedItem(
    Guid Id, FeedKind Kind, DateTimeOffset At, Guid PlayerId, string? DisplayName,
    string? RunStructureId = null, IReadOnlyList<string>? CharacterIds = null, string? Status = null, int? Floor = null,
    string? EncounterId = null, string? Outcome = null, bool? Verified = null,
    string? Reason = null, bool? Terminal = null,
    string? PackId = null, string? Rarity = null,
    string? ChallengeId = null, int? Tier = null, bool? Daily = null);

public enum FeedKind { RunStarted, RunEnded, Battle, Rollback, PackOpened, ChallengeTier }

/// GET /api/v1/analytics/dashboard-config (anonymous, L18): what the page needs before it can sign in. No secret.
public sealed record DashboardConfig(string Authority, string ClientId, string? GrafanaUrl);
```
`LeaderboardEntry` and `ReviewFlagRow` gain `string? DisplayName = null` (last parameter; additive; null while unknown).
The short tag of L10 is not on the wire: the dashboard computes it.

The fact (`src/Rpg.Contracts/Facts/EconomyFacts.cs`, L17; still v1, `schemas/PlayerSessionStarted.v1.json` regenerated):
```csharp
/// v1. An account session started: every older session is fenced from now on. DisplayName (added 2026-12, optional): the
/// player's preferred_username as Economy's account row holds it; null in facts written before the change.
public sealed record PlayerSessionStarted(long Session, string? DisplayName = null);
``` Enums serialize as strings (`RpgJson`). `Daily` comes from the challenge's cycle key, as the Inbox
reads it. The windows (5 min, 15 min, 1 h) are configuration (3.5), echoed nowhere: the tiles' labels name them.

### 3.2 HTTP routes (all on Analytics, same origin as the page)

| Route | Role | Answer |
|---|---|---|
| `GET /api/v1/analytics/now` (new) | `analytics-reader` / `ops-admin` | `NowResponse` |
| `GET /api/v1/analytics/feed` (new) | `analytics-reader` / `ops-admin` | `FeedResponse` |
| `GET /api/v1/analytics/dashboard-config` (new, only when `DashboardPath` is set) | anonymous | `DashboardConfig` |
| `GET /api/v1/analytics/live`, `/{area}`, `/leaderboards/{board}`, `/flags` | unchanged | unchanged |
| `GET /`, `/assets/*`, and any other non-API path (new, only when `DashboardPath` is set) | anonymous | the built files; unknown page paths → `index.html` |

Errors: 401 (no or bad token), 403 `1302` (role missing; the existing answer shape), 400 (bad `limit` / `kinds`); an
unknown path under `/api/` stays a 404 (the page fallback never answers there). The dashboard calls no `admin/` route
(it stays read only; operators call them as today, `ops-admin` enforced by Analytics).

### 3.3 Analytics store
Migration `0005_dashboard.sql`: one table, `players (player_id uuid PRIMARY KEY, display_name text NOT NULL, name_at
timestamptz NOT NULL)`, upserted from `PlayerSessionStarted` only when the fact's `occurredAt` is newer than `name_at`
(and a fact without a name is skipped), so redeliveries and out-of-order facts leave the newest name (G6); the feed,
boards and flags join it with a `LEFT JOIN`. Indexes: `runs (ended_at)`, `runs (status, started_at) WHERE status = 'Active'`,
`rollbacks (rolled_back_at)`, `pack_openings (occurred_at)`, `challenge_completions (completed_at)` (`runs (started_at)`
and `actions (received_at)` exist). No view. Every `/now` and `/feed` query reads a bounded recent window
through an index; the query plans are checked in 6.2 (no sequential scan on `actions`).

### 3.4 Redis, Kafka, queues
**No new Redis key** (the 5 s snapshot is in process memory; Analytics' leaderboard keys are read as today). **No new
topic or consumer.** No RabbitMQ (gone since `kafka-jobs`).

### 3.5 Keycloak and configuration
- Both realm files: client `rpg-dashboard` (L5); `tools/keycloak_reimport.sh` applies it.
- Analytics: `Analytics:NowSnapshotTtl` (5 s), `Analytics:ActiveWindow` (5 min), `Analytics:RunInProgressWindow`
  (15 min), `Analytics:RollbackWindow` (1 h).
- Analytics: `Analytics:DashboardPath` (default empty; the image sets `/app/dashboard`, `tools/dev_stack.sh --dashboard`
  sets `web-dashboard/dist`); `Analytics:Dashboard:Authority` (default: the `Auth:Authority` Analytics already validates
  tokens against), `Analytics:Dashboard:ClientId` (`rpg-dashboard`), `Analytics:Dashboard:GrafanaUrl` (default
  `http://127.0.0.1:3000/d/rpg-overview`).
- `web-dashboard/vite.config.ts`: the dev proxy, `/api/v1/analytics/` to `http://127.0.0.1:5200` only.
- No `VITE_*` build variables: the site reads `DashboardConfig` at start (L18).
- `infra/analytics/Dockerfile` (Node stage, L18) and `.dockerignore` (`web-dashboard/` included, its `node_modules` and
  `dist` excluded).

## 4. Failure modes

Every new route is a read: no idempotency key, no write, nothing to retry on the server side. Retries are the browser's
next poll (TanStack backoff, L11).

| # | Failure | Behaviour | Test |
|---|---|---|---|
| F1 | The Runs API, Kafka or the Analytics consumer stops (no new facts) | The dashboard keeps working on what Analytics has; the counts fall as the windows pass; **`LatestFactAt` older than 2 min → a yellow "no new data since hh:mm" badge** on the Live page. The why is Grafana's (link) | `Now_reports_latest_fact_at` (6.2), `Stale_facts_badge` (Vitest), e2e 6.5 |
| F2 | Analytics down | An open page keeps its last data and shows "Analytics unreachable, retrying" with its `asOf` (fetches fail); a new page load fails, as the page is served by Analytics too (accepted, L3) | `Banner_on_network_error` (Vitest) |
| F3 | A run left open for days | Not counted in "runs in progress" once 15 min pass without an action | `Now_dormant_active_run_not_in_progress` |
| F4 | A run rolled back or rejected | Battles count what was uploaded (the tile says "as received"); the rollback appears in its own tile and in the feed | `Now_counts_rollbacks_and_terminal` |
| F5 | Redis flushed (**acceptance scenario 4**) | The dashboard reads no Redis key except the leaderboards, which rebuild from Analytics' Postgres on a miss (existing, 4b); `/now` and `/feed` read only Postgres | Existing `Leaderboard_rebuilds_after_flush` (4b); new `Now_and_feed_need_no_redis` (Redis stopped, both answer) |
| F6 | Token expired | oidc-client-ts renews with the refresh token before expiry; a 401 anyway → one silent renew, then the sign-in page | `Expired_token_renews_once_then_signs_in` (Vitest, MSW) |
| F7 | Account without a role | 403 `1302` from every route; the app shows "No access" and never polls | `Now_without_role_is_403_1302`, `Feed_without_role_is_403_1302`, `NoAccess_page` (Vitest) |
| F8 | Facts arrive out of order or twice | The feed is newest-N by occurrence; ids are stable, so the browser's merge dedups; a late fact appears at its own time position. Counts are over stored rows, which are idempotent by event id (4b) | `Feed_ids_are_stable_across_polls`, `Feed_merge_dedups_and_orders` (Vitest), `Now_duplicate_fact_counts_once` |
| F9 | Views stale (refresher stopped) | Pages show `asOf`; older than 5 minutes → a yellow "data as of hh:mm" badge | `Stale_asOf_badge` (Vitest) |
| F10 | Many dashboards at once | Each Analytics process runs the `/now` queries at most every 5 s however many callers | `Now_concurrent_callers_share_one_snapshot` |
| F11 | Two Analytics replicas | Both read the same Postgres; answers agree within the 5 s snapshot (L14) | `Now_two_hosts_agree` |
| F12 | Contract drift | A changed record fails the golden on the .NET side and the zod parse on the web side (L15) | 6.1, 6.4 |
| F13 | Keycloak down | Sign-in fails with Keycloak's own error; a signed-in tab keeps working until its token expires (Analytics caches the JWKS) | manual (6.6) |
| F14 | The page fallback catches an API path | Never: the fallback is mapped after every route and excludes `/api/`, `/health/` and `/metrics`; an unknown API path is a 404 problem answer, not `index.html` | `Unknown_api_path_is_404_not_index` |
| F15 | Page served without the build | `DashboardPath` empty or missing → no static files and no fallback; the API answers as today | `No_dashboard_path_serves_no_site` |
| F16 | A player with no name yet (no session since L17) | `DisplayName` null; the page shows "—" with the id and tag | `Feed_player_without_session_has_null_name` |
| F17 | Session facts out of order or redelivered | The newest `occurredAt` wins; an older or repeated fact leaves the name as it is | `Players_keeps_newest_name`, `Players_redelivery_is_a_no_op` |

Acceptance scenarios: **4** (Redis flushed) is covered by F5 for this feature's reads. **7** (load spike visible) is slice
8's and stays in Grafana. 1, 2, 3, 5 and 6 do not apply (no writes, no jobs, no verdicts). No replay mismatch passes
through this feature; a rollback in the feed carries its stored reason, and the 2002 error contract is untouched.

## 5. Observability

Metrics, on Analytics (no player, run, item, character, move or encounter id in any label):

| Instrument | Type | Labels | What |
|---|---|---|---|
| `rpg_analytics_now_duration_seconds` | histogram | none | Time to build a `/now` snapshot (cached answers not counted) |
| `rpg_analytics_feed_duration_seconds` | histogram | none | The feed query |
| `rpg_auth_forbidden_total` | counter (existing) | `role` | F7 |

Grafana: the Analytics dashboard gains one row "Dashboard reads" (`/now` and `/feed` p95, and the existing HTTP request
rate for the two routes). `DashboardTests` and `not_graphed.md` stay in step (O14). The dashboard itself sends no
telemetry (no browser RUM). The existing HTTP metrics and traces of Analytics cover the new routes.

## 6. Test plan

### 6.1 Contracts and repo files (`tests/Rpg.Contracts.Tests`, pure)
- Goldens for `NowResponse`, `FeedResponse` (one item of each kind), `DashboardConfig` and `LeaderboardEntry`, serialized with
  `RpgJson`, equal to `web-dashboard/src/api/goldens/*.json` (L15).
- `RepoDocsTests`: the `CLAUDE.md` rows for `web-dashboard/` (no longer listed as empty) and `load-test/`.
- Realm files: `rpg-dashboard` exists in both, public, PKCE S256 required, the two redirect URIs, the audience and roles
  mappers (as the `rpg-game` checks).
- `web-dashboard/vite.config.ts`: the dev proxy forwards only `/api/v1/analytics/` (a text check).

### 6.2 Analytics (`tests/Rpg.Analytics.Tests`, Testcontainers)
- Now: F1, F3, F4, F5, F8, F10, F11 above; `Now_counts_active_players_from_actions_and_starts` (one player with actions,
  one with only a start, one outside the window), `Now_without_role_is_403_1302`, `Now_and_feed_use_indexes` (`EXPLAIN` on
  a seeded table: no sequential scan on `actions` or `runs`).
- Names: F16, F17; `Leaderboard_and_flags_carry_display_name`.
- Feed: `Feed_returns_newest_first_across_kinds` (one fact of each kind at known times), `Feed_kinds_filter`,
  `Feed_limit_bounds` (1-200, else 400), `Feed_ids_are_stable_across_polls`, `Feed_rejected_run_shows_Rejected` (a run
  ended Lost then Rejected appears with the ranked status, G19), `Feed_pack_rarity_is_the_best_of_the_opening`,
  `Feed_without_role_is_403_1302`.
- Serving the site (a temporary `dist` with an `index.html` and one asset): `Index_is_served_anonymously_with_csp`,
  `Page_path_falls_back_to_index`, `Asset_is_served_with_its_type`, `Unknown_api_path_is_404_not_index` (F14),
  `Api_still_needs_a_token_when_site_is_on`, `No_dashboard_path_serves_no_site` (F15),
  `Index_is_no_cache_and_assets_immutable`, `Rebuilt_site_is_served_without_restart` (the files replaced under a running host),
  `Dashboard_config_is_anonymous_and_from_configuration`, `No_dashboard_config_without_dashboard_path`.

### 6.3 Other services
- Economy (`tests/Rpg.EconomyApi.Tests`): `Session_fact_carries_display_name` (the account row's name on the fact).
- Contracts: the regenerated `PlayerSessionStarted.v1.json` equals the generated schema, the old golden (no name) still
  deserializes, and the Redpanda registry accepts it as `BACKWARD` compatible (the existing G11 tests).
- Runs, Inbox, Challenges, the verifier: no change; their suites run as the usual gate.

### 6.4 Web dashboard (`web-dashboard`, Vitest + Testing Library + MSW; `tools/dashboard.sh test`)
- Every golden of 6.1 parses with its zod schema (L15).
- `playerTag` golden vector (three fixed ids → three fixed tags); every player cell shows the display name (or "—"), the
  full id, the tag and a working copy button (feed, leaderboards, flags).
- Live page: the four numbers with their windows, the "no new data since" badge (F1), feed merge and dedup (F8), banner on
  network error (F2), stale `asOf` badge (F9), the Grafana link from `DashboardConfig` (hidden when null); the page reads
  `dashboard-config` before sign-in and shows an error page if it cannot.
- Polling: intervals per L11 with fake timers; no request while `document.hidden`; backoff after errors; **no request to
  any path outside `/api/v1/analytics/`** (MSW fails on an unhandled request).
- Auth: "No access" without a role (F7); the Flags tab only with `ops-admin`; the Flags highlights at and just below each
  threshold; silent renew then sign-in (F6).
- Players and Economy: switching tab, window and verified refetches with the right query string; the verified switch is
  absent on Economy.
- `npm run build` and `tsc --noEmit` pass (part of `tools/dashboard.sh test`).

### 6.5 End to end (`tools/e2e.sh`, new scenario `dashboard`)
With the core stack and the `analytics` profile: a test account with `analytics-reader` gets a token from `rpg-test`
through the `rpg-dashboard` client's PKCE flow (the `KeycloakAuthTests` browser helper), a bot plays one short server-mode
run, then through Analytics: `/now` counts the player active and the run in progress within 30 s, `/feed` shows its
RunStarted and battles and, after the end, its RunEnded. Then the API is stopped: `/now` and `/feed` still answer and
`LatestFactAt` stops moving (F1). Run alone (it stops the API).

### 6.5b The image (`tools/analytics_image_check.sh`, new, Docker, on demand and before PR 2)
Builds `infra/analytics/Dockerfile` (through `tools/watch.sh`), starts it with the `analytics` profile's dependencies,
then checks over HTTP: `/` is `index.html` with the CSP and no-cache headers, a hashed asset from it is served with
`immutable`, a page path falls back to `index.html`, `dashboard-config` names the compose realm, `/api/v1/analytics/now`
without a token is 401, an unknown `/api/` path is 404. Also checks the image holds no `node_modules` (the runtime stage
copies `dist` only). Exit 0 all pass, 1 any failure, 124 a stall.

### 6.6 Manual gate (the user)
`tools/dev_stack.sh start --dashboard`, open `http://127.0.0.1:5200/`, sign in with an account `tools/dashboard_user.sh` gave the roles, play a run in the game in
server mode and watch it on the Live page; stop the API and see the dashboard stay up with the "no new data" badge; stop
Analytics and see the banner; stop Keycloak with a tab open (F13). Then the same from the image: `docker compose
--profile analytics up -d --build analytics` and open `http://127.0.0.1:5200/` (signs in on `rpg-test`). The look is checked
against the approved canvas.

### 6.7 Suites
`dotnet build`, `tools/dotnet_test.sh` (Contracts, Analytics; the others as the usual gate), `tools/dashboard.sh test`,
the `dashboard` e2e scenario. No Godot change, so `tools/godot_tests.sh` only as the usual gate.

## 7. Delivery

Two pull requests (proposal):
1. **`feat/live-dashboard-analytics`**: contracts (3.1), Economy's `DisplayName` on `PlayerSessionStarted` (L17),
   Analytics' `players` projection, `/now` and `/feed`, migration 0005, the
   Keycloak client, `tools/dashboard_user.sh`, metrics and the Grafana row, tests 6.1-6.2, the goldens.
2. **`feat/live-dashboard-web`**: `web-dashboard/` (the five pages), the zod schemas over the goldens, `tools/dashboard.sh`,
   Analytics' static serving and `dashboard-config` (L3, L18) and their tests, the Node stage in the Analytics image and
   `.dockerignore`, `tools/analytics_image_check.sh`, `dev_stack.sh --dashboard`, tests 6.4-6.5b, the
   `CLAUDE.md` rows, the roadmap row.

## 8. Open questions
- Names of players with no session since L17: shown "—" until they sign in again. A one-time backfill (Economy
  re-publishing a `PlayerSessionStarted`-like fact per account from its account rows) is possible if the gap matters.
- Content names and icons (character, item, encounter names instead of ids): would need the Godot content catalog exported
  for the web, as the challenge catalog is exported to `infra/challenges/` (L12).

## 9. As built (PR 1, 2026-12-13)

Where things are: `src/Rpg.Analytics/DashboardReads.cs` (`NowSnapshots`, `LiveFeed`), routes in `AnalyticsEndpoints.cs`,
`Migrations/0005_dashboard.sql`, the `players` projection in `EconomyProjectors.cs`, names on the boards (`Leaderboards.cs`)
and the flags; the contracts in `src/Rpg.Contracts/Analytics/Analytics.cs`; Economy's name on the fact in
`src/Rpg.Economy/Cards/CardStore.cs` (`StartSessionAsync`); client `rpg-dashboard` in both realm files (add it to a running
Keycloak with `tools/keycloak_reimport.sh --add-missing`); `tools/dashboard_user.sh`; panels 13-14 of
`infra/grafana/provisioning/dashboards/analytics_pipeline.json`. Tests: `tests/Rpg.Analytics.Tests/DashboardReadTests.cs`,
`tests/Rpg.Contracts.Tests/DashboardContractTests.cs` (goldens in `web-dashboard/src/api/goldens/`), `RealmFileTests`
(`Realm_HasTheDashboardClient`), `EconomyFactTests.Session_fact_carries_display_name`.

Details the sections above leave open, as built:
- **One RunEnded item per run.** Its id is the run's (the `runs` row is the source), and it carries the status that ranks
  highest (G19): a run ended Lost and later Rejected is the same item, now Rejected. The dashboard's merge replaces an item
  by id with the newer poll's copy.
- **Feed ids:** `LiveFeed.ItemId` = UUIDv5 (the shared `DeterministicIds`) of `feed:{kind}:{key}`, the key being the run
  (RunStarted, RunEnded), run, epoch and seq (Battle), run and epoch (Rollback), the opening id (PackOpened) or the
  completion's event id (ChallengeTier).
- **Battle `Verified`:** inside the run's verified prefix and not cut by a later rollback (the `action_facts` rule of 0002).
- **Pack `Rarity`:** the best card by `CardRarities.Order` compared case-insensitively, given as stored; a rarity outside
  that list ranks below every known one.
- **`kinds`:** names of `FeedKind`, exact case, separated by commas; empty means every kind; anything else is 400.
- **Analytics takes the dashboard's tokens** (review fix): the shared `ServiceTokenGuard` takes only player clients' tokens
  (`azp`), so a token from `rpg-dashboard` was refused 1304. `AuthOptions.ExtraAllowedClients` (default empty) lists further
  clients per service; Analytics' `appsettings.json` lists `rpg-dashboard`, and every other service still refuses it.
- **The session fact carries the token's name** (review fixes): the token's `preferred_username`, the account row's name only
  when the token has none, so an account whose row has no name yet (a row a fact consumer made) still reaches Analytics named,
  and an admin's rename in Keycloak reaches it with the next session. Economy's row is not changed at session start; default
  names for nameless rows are slice 7a `email-login` (user, 2026-12-13).
- **A session fact without a name** (written before L17, or an account row whose name is still empty) is processed and keeps
  nothing; `PlayerSessionStarted` is no longer counted `unused`.
- **Grafana:** the "Dashboard reads" row is two panels titled "Dashboard reads: ..." (no dashboard here uses Grafana row
  panels).
- **`rpg-dashboard`** also sets `post.logout.redirect.uris` to the two origins, so a sign-out can return to the page.
- **`tools/dashboard_user.sh` only grants roles** (user, 2026-12-13): no dev password anywhere, in `infra/` or elsewhere.
  It finds the account by username or email; if found, it shows the account and the role change and asks `[y/N]` before
  changing anything (`--yes` skips the question; with no terminal and no `--yes` it changes nothing, exit 4); it never touches
  the password. If not found, it opens `/realms/<realm>/account/` in the browser, where "Register" makes the account the normal
  way (the verification email lands in Mailpit), and exits 3; run it again afterwards. Takes `--realm rpg-test` too (default
  `rpg`); without `--ops` an account that holds `ops-admin` loses it. `infra/.env` gives only the Keycloak admin login.

## 10. As built (PR 2, 2026-12-13)

Where things are: the app in `web-dashboard/` (map in `specs/design/system-map.md`); the serving in
`src/Rpg.Analytics/DashboardSite.cs` (wired in `Program.cs`, options in `AnalyticsOptions.cs`); `tools/dashboard.sh`,
`tools/dev_stack.sh start --dashboard | --dashboard-dev`, `tools/analytics_image_check.sh`, the Node stage of
`infra/analytics/Dockerfile` and `.dockerignore`; the e2e scenario `client-godot/tests/e2e/dashboard.txt` with its
`dashboard.analytics-http` and `tools/e2e_analytics_http.py`. Tests: `tests/Rpg.Analytics.Tests/DashboardSiteTests.cs`,
`RepoDocsTests` (the `CLAUDE.md` rows, the dev proxy), the Vitest suite (`web-dashboard/src/**/*.test.ts(x)`).

Details the sections above leave open, as built:
- **Versions** (pinned exactly, 2026-12-13): React 19.3, TanStack Query 5.108, zod 4.6, oidc-client-ts 3.5, Recharts 3.11, Vite 8.4,
  Vitest 5.1, TypeScript 7.0, MSW 3.0. **React Router 7** and **jsdom 29**, not the newest majors: those need Node 22.22, the dev
  machine has 22.14 (`engines`: `>=22.12 <23`).
- **Fonts:** Chakra Petch is bundled from the 6b theme (OFL, its licence in `public/licenses/`). **Inter is not**: the canvas loaded it
  from Google Fonts, which L3's CSP forbids; the body uses the system UI font (Segoe UI on Windows).
- **The page's CSP:** `default-src 'none'`; scripts, fonts and images from its own origin; `style-src 'self' 'unsafe-inline'` (React's
  and the chart's style attributes); `connect-src` and `form-action` its own origin and Keycloak's (from `DashboardConfig.Authority`);
  `frame-ancestors 'none'`, `base-uri 'none'`. Also `nosniff` and `Referrer-Policy: no-referrer`. `index.html` is `no-cache`;
  `/assets/*` (hashed) a year and `immutable`; other files `no-cache`.
- **The fallback** answers GET and HEAD only (a POST to an API route stays 405), page paths without a file extension only (a missing
  `/assets/x.js` is a 404, never the page), and answers an unknown `/api/`, `/health/` or `/metrics` path with a 404 problem.
  `DashboardPath` set but not a folder: no site, and a warning at start. The Grafana link and the authority must be absolute http(s)
  URLs (checked at start and by the page's zod schema: the link lands in an `href`).
- **Sign-in:** a reload or a new tab starts a redirect through Keycloak (silent while its session lives); renewals use the refresh
  token (`automaticSilentRenew`); the one-redirect PKCE state is in `sessionStorage`, the tokens only in memory. After sign-in the
  page returns to the path it started from (only a path of this site: no open redirect). The roles shown are read from the access
  token's `roles` claim, for the UI only. A callback this tab did not start (a new account's verification link, which Mailpit opens in a new tab; a
  reload of `/callback`) starts one fresh sign-in, at most once a minute per tab, and lands on Live (fix, 2026-12-14); an `error` Keycloak
  sends back is shown, never retried.
- **Polling and errors:** a failed fetch (no answer, or 5xx) is retried with 1 s, 2 s, 4 s, ... at most 60 s between tries, while the
  tab is visible, and the page keeps its data with the "Analytics unreachable, retrying" banner; a 4xx is not retried; an answer
  that does not parse is an error on the page (L15), never an empty table.
  **A request the browser blocks** (2026-12-14): an ad or tracker blocker's filter lists can match a path like
  `/analytics/events` (Ghostery did). A request with no answer is followed by one anonymous read of `dashboard-config`; if that
  answers, the banner says the browser blocked a request, probably a blocker, and asks to allow the site (still retried). If it
  fails too, "Analytics unreachable" as before.
- **Live page:** the four numbers as the canvas; "newest data hh:mm:ss (n s ago)"; the 24-hour chart is four small bar series
  (Recharts), verified only, UTC hours, with the hours the API leaves out drawn as zeros. The feed shows ids and floors as stored
  (floors 0-based, as the facts carry them); a rollback's reason `ReplayMismatch` reads "Replay mismatch (2002)".
- **Players and Economy:** at most 100 rows per area (the API's order), the window ends today (UTC). Win rate: wins over ended runs
  (characters), over runs (parties, which carry no ended count). Balances say the window does not apply.
- **Leaderboards:** the API gives no `asOf` for a board, so the page shows when it read it. The scope list is every character in
  the characters area over the last 366 days (the boards' scopes are characters that were ever in a party).
- **Flags:** up to 200 rows; the thresholds of L12 in `src/lib/flags.ts`.
- **Tests that guard the "only Analytics" rule:** MSW's server ends with a catch-all handler that records any request no test
  expected, and every test fails on one (MSW 3 has no `onUnhandledRequest` option); `getJson` refuses a path outside
  `/api/v1/analytics/`.
- **`dev_stack.sh --dashboard`** builds the site (skipped with `--no-build` when a build exists) and starts Analytics with
  `Analytics__DashboardPath` on `web-dashboard/dist`; `--dashboard-dev` also runs Vite on :5173. Development Analytics trusts
  **`rpg-test`** (`player-auth` A3), so a host run signs in there, not at `rpg` as L18 said; `tools/dashboard_user.sh` now
  gives the roles in `rpg-test` by default (user, 2026-12-14; `--realm rpg` for the other).
- **The image check** (6.5b) runs the image on its own (port 5290) with the compose service's realm and no database, broker or Redis:
  none of its checks needs them, and it never touches a running stack.
- **The e2e scenario** (6.5) signs in with a Python helper that walks Keycloak's login form for `rpg-dashboard` with PKCE (not the
  C# `TestBrowser`, which lives in a test project); its checks are a new per-scenario file `.analytics-http`. The open knight run
  stands in for "the run in progress", since the checks run after the script; it also checks the player's name from Economy's
  session fact (L17).

