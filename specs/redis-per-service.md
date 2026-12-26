# Spec: redis-per-service: one Redis per service, and cheaper player reads

Slice 8a (roadmap "Next up", before 8 `load-and-chaos`). Status: **📝 approved (user, 2026-12-26), not built; each PR is approved on its own before its code (section 7).**
Replaces `economy-split` E17 (Economy's caches in the shared Redis) and `run-completion` 3.2 (the summary's change counter), and changes
`player-inbox` I7 (one pop-up per battle and challenge), I9 (the poll's interval).

**Three Redis instances instead of one, and Analytics off Redis; the two polls of Runs (the stairs, the run's end) get versioned caches, the main menu's inbox a stored count; the
verdict, battle session, floor, wallet and current-run caches go. One migration each in Runs, Economy, Analytics and Inbox, small contract changes, no game rule touched.**

## 0. Decisions for review

"Roadmap" is the 8a section of `specs/roadmap.md` (user, 2026-12-16). Rows marked **⚠** differ from it, because the code says otherwise.

| # | Decision | Recommendation | Why |
|---|---|---|---|
| RS1 ⚠ | Instances | **Three**: `redis` (:6379) becomes Runs' own; new `gateway-redis` (:6380) and `economy-redis` (:6382). Same image (`redis:7-alpine`), bound to 127.0.0.1. Analytics (RS15), Inbox (RS17) and Challenges (RS2) get none | One team's flush or memory pressure no longer reaches another. Roadmap, less Analytics' and Challenges' |
| RS2 ⚠ | Challenges | **No Redis** (user, 2026-12-26). It already keeps each immutable catalog version in process memory; a read asks Postgres only which versions exist, then for rules, the week and the player's own progress | Roadmap lists its catalog as cache-aside. Redis would save one tiny query out of about six, once per screen open. 8 measures it |
| RS3 | Economy's wallet | **No cache: `WalletCache` is removed**, `GET /wallet` reads Postgres. Decided (user, 2026-12-26) | The Challenges and Inbox screens read it once each time they load, for the gem balance. Never polled, and one lookup by primary key after RS16. Removing it closes the gap where a slow reader put an old balance back for up to 60 s. **The catalog cache stays:** the collection, shop, packs and class-pick screens read it |
| RS4 | The run summary's version | **A column, `runs.summary_version`**, raised by a trigger when a field of the summary changes (option b of the roadmap) | One number to compare. Eleven statements in four files (one in `Rpg.Verification`) write these fields; a trigger cannot be forgotten by the twelfth. Retention's `compacted_at` does not move it |
| RS5 | The run summary's strategy | **Only a run that has ended is cached** (Verifying, Won, Lost, Rejected), **write-through after the commit** with a compare-and-set. A change to a run in play deletes the copy, and a read of one never fills it. A rollback that puts an ended run back in play is written, because the player is still polling. Replaces cache-aside and the counter `run:summary-gen:*` | The one poll in play is the wait at a run's end, and every ended run is read there (user, 2026-12-23). Mid-run only the console's `server check` reads it, and what only dev tools or tests read takes no cache space (user, 2026-12-23) |
| RS6 | TTLs | Summary **10 s** until the run is final (user, 2026-12-26: a player must not wait on an approved run), **30 min** once `Final` is set; catalogs **none** (user, 2026-12-26; 1 h today): static data that only a publish changes, and the publish overwrites the copy (2.4) | A lost cache write is not repaired by the token (4, F3), so the TTL is the bound. Today a skipped delete can stay for 30 min, which a player would spend on "Waiting for the server…". A 2 s poll against a 10 s TTL still hits about 4 times in 5 |
| RS7 ⚠ | `GET /runs/current` | **No cache:** the pointer `run:current:{playerId}` goes, Postgres answers | Roadmap has it on the write-through summary. The game asks once per menu visit, Continue or New run, never in a poll, and it is one indexed row |
| RS8 | Verdict, session and floor caches | **Removed**: `battle:session:*`, `battle:verdict:*`, `battle:voided:*`, `floor:*`. The endpoints stay and read Postgres | **Decided (user, 2026-12-23): what only the dev console or tests read is not cached.** About 250 lines and three invalidation paths go. Slice 10 decides on the endpoints |
| RS9 | Shared code | `Rpg.Hosting/Redis/`: one connection class (four near-copies today, three users left), `VersionedCache<T>`, `CacheMetrics`. Economy's `CatalogCache` and its generation counter go: the catalogs use `VersionedCache<T>` (2.4) | Roadmap, less the cache-aside helper |
| RS10 | Rate limit on run reads | New bucket `reads` for `GET /api/v1/runs/{runId}` (it also matches `/runs/current`): capacity 30, refill 2 per s | A forged `minVersion` always reaches Postgres (F7). The game polls at 0.5 per s, so the bucket is four times what it needs |
| RS11 | Durability and memory | No persistence (`--save "" --appendonly no`). `allkeys-lru` with 128 MB for Runs and Economy; `volatile-ttl` with 64 MB for the gateway | A cold start is always correct. The presence sets have no TTL, so under pressure the gateway drops rate buckets (a refill), never presence |
| RS12 | Exporter | **One** `redis-exporter` scraping the three instances (`/scrape?target=`), series labelled `service` | Roadmap says one each. This is the exporter's own multi-target mode: the same series, two containers fewer |
| RS13 | Delivery | Seven PRs (user, 2026-12-26), section 7 | Each can be reverted alone |
| RS14 | Waiting at the stairs | **New (user, 2026-12-26): a versioned "not verified yet" entry**, `run:stairs:{runId}`, 10 s. A matching retry is answered 1107 from Redis; everything else goes to Postgres, which alone issues a seed (2.6). **The retry goes from 5 s to 2 s** (`GateRetryAfter`; user, 2026-12-26) | While its floor is unverified the game retries `POST /runs/{id}/floors/{n}`, and each retry takes the run's row lock (`FOR UPDATE`), which uploads and verdicts need too. Worst under load: slow verification means more waiting players |
| RS15 ⚠ | Analytics' leaderboards | **A materialized view, `agg_leaderboards`**, refreshed every 60 s with the other views; Analytics' Redis code goes (user, 2026-12-26) | Only the staff dashboard reads these boards, every 60 s per open tab. Analytics' other reports already work this way. The full ranking already runs on every refresh to rebuild the Redis boards, so the view adds no work. The player-facing leaderboard is a later slice, in Challenges (roadmap 8b `leaderboards`) |
| RS16 | `GET /wallet`'s history | **`Recent` (the last 20 ledger rows) leaves `WalletResponse`** (user, 2026-12-26). The history moves to `GET /api/v1/wallet/ledger`, the caller's own newest 20 rows, for the dev console | The Challenges and Inbox screens read only `gems`; the rows are read by the console's `server` and `wait` commands and by tests. The player's read becomes one lookup by primary key: `wallets` keeps the running balance, written in the ledger row's transaction |
| RS17 | The main menu's inbox summary | **Counts stored in Postgres, no Redis** (user, 2026-12-26): one row per player in `inbox_counts`, written in the transaction of every change. The poll answers `{mailWaiting, promptsWaiting, version}` from it, one lookup by primary key. The pop-ups come from a new `GET /inbox/prompts`, only when some wait (2.8) | Every player on the main menu polls it. A Redis copy would still need a version row per player, and with a 60 s poll and a 5 min TTL one poll in five would read Postgres anyway. The stored count is never behind and adds no store, TTL or marker |
| RS18 ⚠ | The menu's poll interval | **15 s for the first 2 minutes on the menu, then 60 s**; coming back to the menu starts again at 15 s (user, 2026-12-26) | Only asking less often spares the service itself. 10,000 idle players: about 670 requests per s today, 170 after. Rewards of a finished run arrive in the first minutes; an idle player may see a gift up to a minute late |
| RS19 | `MailTotal` in the summary | **Removed from `InboxSummaryResponse`** (user, 2026-12-26), and the count reads only waiting mail, on a partial index | The menu shows only `MailWaiting`. The Inbox screen's "12 / 100" comes from `GET /inbox/mail`, which keeps its own `Total`; the dev console reads it there |
| RS20 | The menu's "Open packs (n)" | **New `GET /api/v1/packs/unopened` → `{count}`** (user, 2026-12-26), not cached. The main menu calls it instead of `GET /cards/collection` | The menu shows one number and loads the whole collection for it (cards, wallet, locks, packs, pity: several queries) on every visit. `pack_inventory` already stores the count, one row per pack type, changed in the purchase's or opening's transaction; the call adds up those few rows by primary key. No total column: a pack held for a refund leaves the count when a pack type is published, which no player's transaction sees |
| RS21 | Whole-table counts for Grafana | **`rpg_cards_owned`, `rpg_packs_owned` and `rpg_players` go**, with their counts and charts (user, 2026-12-26) | Economy counts every card and pack of every player each 15 s, Runs every player each 30 s, on the databases that serve players; no alert or game code reads them. What players own and how many there are is Analytics' subject: its `players` table has a row per account. Its dashboard shows no total today; a tile can be added there when one is wanted |
| RS22 | "Has this player opened this pack type before?" | **Index `pack_openings (player_id, pack_id)`, in place of `(player_id, created_at)`** (user, 2026-12-26) | Asked for every pack type with pity when the collection loads and at each opening. Today a "no" reads all of the player's openings, which are never deleted. No query uses the date, so writes cost the same |
| RS23 | The count of dead-lettered steps | **Partial index `run_steps_dead ON run_steps (run_id) WHERE status = 'Pending' AND dead_lettered_at IS NOT NULL`** (user, 2026-12-26) | `BattleVerifyMonitor` counts them every 30 s for the alert on `rpg_verify_dlq_messages` (a player may be stuck), and the redrive looks them up the same way. The answer is normally 0, but no index covers these rows (`run_steps_pending` leaves them out). A healthy step never enters it, so uploads cost the same |
| RS24 ⚠ | A boss reward's pop-ups | **One pop-up per character, never added up** (user, 2026-12-26): "Defeat The Lich with Vlad", with that character's gems. The same for every challenge paid per character. Replaces `player-inbox` I7 | Each is a reward of its own: a character earns it once. A pop-up never changes after it is written, so none can show an old total. The cost: a party of four new characters clicks OK four times per boss ("1 of 4") |
| RS25 | The card collection | **The game keeps the last collection in memory; the server answers "nothing changed" when its stamp still fits** (user, 2026-12-26), 2.10. No Redis | A collection belongs to one player, so a copy in the game saves the same queries as one in Redis, and the download too. A TTL alone would hide cards just opened. How slow the read is has not been measured; slice 8 does |

### Settled in the review
- 2026-12-26: Runs' entries are versioned and written to Redis on every write to Postgres that changes them, right after its commit, never before it.
- 2026-12-23: only ended runs' summaries are cached, write-through (RS5); what only dev tools or tests read is not cached (RS8).
- 2026-12-26: the stairs (RS14), Analytics off Redis (RS15), the wallet's history out and no wallet cache (RS16, RS3), no Redis for Challenges (RS2), no
  cache for `/runs/current` (RS7), the `reads` bucket (RS10), the inbox's stored counts, slower poll and `MailTotal` (RS17-RS19), the pack count (RS20), the whole-table counts (RS21), two indexes (RS22, RS23), one pop-up per character (RS24),
  the collection kept in the game (RS25).

## 1. Purpose & enterprise mapping

One Redis serves the gateway (rate limits, presence), Runs (read models), Economy (wallet, catalogs) and Analytics
(leaderboards). It is the last store the teams share. This slice gives each service that needs one its own, then makes the caches worth
measuring: correct under races, bounded when a write is lost, and each with a hit ratio, so 8's load runs can keep or remove them.

| Component | Role here | Enterprise analogue |
|---|---|---|
| Three Redis instances | One per owning service, disposable | Per-team cache clusters |
| `Rpg.Hosting/Redis` | Connection, versioned cache, metrics | A platform team's cache client library |
| PostgreSQL (Runs) | Source of truth, and of the summary's version | System of record with row versions |
| Gateway | The `reads` bucket; its own Redis | Edge tier |
| `Rpg.Contracts`, `Rpg.Client`, `ServerLink` | Carry the version token | Monotonic-read session tokens |
| Prometheus, Grafana | Hit ratio per cache, health per instance | Cache SLOs |

**Not used:** Kafka and the outbox (a cache write is not a fact), the verifier (stateless), Challenges (RS2), Inbox (RS17), Analytics (RS15).

**What "consistent" means here:** an answer is never older than the last version the client saw, and never newer than Postgres.
It can lag Postgres by up to the TTL when a cache write was lost. Decisions (a purchase, a claim, a floor seed) read Postgres.

## 2. Sequence flow

### 2.1 A change to a run (upload, verdict, stairs, end, abandon, operator reject)
```
Runs   tx: UPDATE runs … → trigger: summary_version + 1 if a summary field changed → COMMIT
       ended, or was ended before (a rollback)  → publish: SELECT the summary row (committed)
                                                  → Lua put-if-not-older(run:summary:v2:{id}, version, json, TTL)
       in play (Active), or Abandoned           → DEL run:summary:v2:{id}
       answer the caller, with the row's Version (upload, end)
```
- The value is read **after** the commit, so it is never uncommitted. Two racing publishers can only leave the newer version.
- Publishing also happens when nothing was written because the request or verdict was a **repeat**: the first attempt may have
  committed and died before its publish.
- A run start and an abandon only delete: the game never waits on an abandoned run.
- A copy exists mid-run only after a rollback, until the next change or its TTL.

### 2.2 The poll at a run's end
```
ServerLink   GET /api/v1/runs/{id}?minVersion=41      (the highest version this client has seen for this run)
gateway      bucket "reads" (own Redis) → Runs
Runs         HMGET run:summary:v2:{id}
               copy, version ≥ 41  → 200 from Redis                                   hit
               copy, version < 41  → Postgres, put-if-not-older, 200                  stale
               no copy             → Postgres, put-if-not-older, 200                  miss
               (a row in play or abandoned: 200, no fill                              not_cached)
               Redis error or breaker open → Postgres, 200, no fill                   error
             the ownership check runs on the copy or the row, as today (another player's run is a 404)
```

### 2.3 The wallet (Economy)
`GET /api/v1/wallet` reads Postgres. Payouts, purchases, gifts and grants commit and touch no Redis.

### 2.4 Catalogs (Economy)
Two entries every player shares, so emptying one would send all its readers to Postgres at once (a stampede). A publish therefore **overwrites, never
deletes** (user, 2026-12-26).
```
publish (admin endpoints, startup seeders)
         tx: write the rows, catalog_revision + 1 → COMMIT
         → read both catalogs and the revision in one snapshot → put-if-not-older, no TTL
a read   Redis → 200                                                                                             hit
         none, or Redis unavailable → one Postgres read per service process, shared by every request waiting for it;
                                      put-if-not-older, 200                                                      miss / error
start, and every reconnect to Redis
         → the publish's second step, so a flushed or restarted Redis is usually filled before a player asks
```
- **No TTL (RS6), so nothing expires under load.** Nothing in the answers depends on the time or the player, and nobody maintains the keys by hand.
- **A failed write is retried every 5 s until it succeeds**, from Postgres' current state; players see the previous catalog meanwhile. A process that dies
  in between writes on its next start. Purchases and crafts always check Postgres, so an old list never decides anything.
- No Redis lock: with N processes a cold entry costs at most N reads. The other caches cannot stampede on one key: each belongs to one run or one player.

### 2.5 The switch on the dev stack
`dev_stack.sh start` recreates `redis` with the new command. It has no volume, so the old keys go with the container, including
the presence sets, which have no TTL. All three start cold, with full rate buckets.

### 2.6 Waiting at the stairs (RS14)
```
ServerLink   POST /api/v1/runs/{id}/floors/{n} {afterSeq, epoch}          every 2 s while the answer is 409 1107
Runs         entry "blocked", same player, floor, epoch and afterSeq  → 409 1107, Retry-After 2: no Postgres      hit
             anything else (none, "open", a mismatch, an error)       → Postgres, as today:
                 floor verified      → seed issued, 200
                 not verified        → 409 1107, then put "blocked" with the summary_version read under the row lock
             after a commit that verifies a floor, rolls the run back or ends it → put "open" with the new version
```
- **Redis can only say "wait".** A wrong or forged-looking entry never issues a seed.
- A "blocked" written late, after the verdict's "open", has the lower version and is refused (3.4). Every such commit raises
  `summary_version`, because it changes `verified_seq`, `epoch` or `status`.
- A hit does not extend the 10 s, so a lost "open" costs a player at most that much extra wait.
- 0.5 requests per s stays within the gateway's `floors` bucket (20, refill 1 per s).

### 2.7 The staff leaderboards (RS15)
`GET /api/v1/analytics/leaderboards/{board}` reads `agg_leaderboards` and joins the players' names. The response, the ranking and its ties
(value, then the earlier second, then player id, then run id) are unchanged; a new result shows at the next refresh, up to 60 s later, where it was
at once. `Leaderboards`' write, rebuild and Redis read paths, `AnalyticsRedis`, its health check and its options go.

### 2.8 The main menu's inbox poll (RS17, RS18)
```
InboxPrompts   GET /api/v1/inbox/summary          at once, every 15 s for 2 min, then every 60 s, while the menu is active
Inbox          SELECT … FROM inbox_counts WHERE player_id = $1        no row: zeros, version 0

InboxPrompts   promptsWaiting > 0, and version differs from the one last loaded
               → GET /api/v1/inbox/prompts        at most 20, oldest first → shown in the queue
               a failed load keeps the old version, so the next poll tries again

a change       tx: write the rows
                   → for each player touched, once, in player id order: raise inbox_counts.version (this locks the row)
                   → count that player's waiting mail and pop-ups again, and store both → COMMIT
```
- **Counted again, never + 1 or - 1**, so a repeat or a bug cannot make it drift. Both counts read partial indexes that hold only waiting rows.
- The row is locked before the count is taken, so of two changes at once the second counts what the first committed. The fixed player order keeps two consumer
  batches from deadlocking.
- **The version keeps a pop-up left on screen from being loaded at every poll.** Loaded pop-ups that cannot show yet (another modal is open) stay in the client.
- **The client forgets the version it loaded when an acknowledgement ends (stored or not) and when the menu becomes active again**, so a pop-up whose
  acknowledgement was not stored, or the ones past the first 20, are loaded at the next poll.
- **Changes:** a fact that adds a prompt or mail or marks a gift claimed, the operator's mail, an acknowledgement, a read, a delete, and the retention job
  when it removes waiting mail. A repeat that changed no row raises nothing.
- Mail past its 30 days leaves the list at once, but the count only when the retention job removes it (every 10 min).

### 2.9 One pop-up per character (RS24)
Economy already sends one `GemsCredited` per character, with its `CharacterId`. Inbox writes one prompt for each, `source_key` `mark:{battleId}:{challengeId}:{characterId}`,
`ON CONFLICT DO NOTHING`: a repeated fact changes nothing, and no prompt is ever updated but by its acknowledgement. No migration: the `characters` column
holds the one character. A prompt from before this change that counts several characters keeps its total and its old words. Economy and the facts do not change.

### 2.10 The collection kept in the game (RS25)
```
login          POST session → the collection with its stamp → ServerLink keeps it
a card screen  GET /api/v1/cards/collection, If-None-Match: "<stamp>"
Economy        one snapshot: account version, held run and its status, catalog revision → the stamp
               equal → 304, no body            → the game uses its copy
               else  → the full read in the same snapshot, 200 with the new stamp → replaces the copy
```
- **The stamp** is `{format}-{playerId}-{accountVersion}-{runId or 0}-{status}-{catalogRevision}`; the game never reads it. The run covers `lockedByRunId`; the
  catalog revision (PR 4) covers retired packs, held refunds and which pity counters are listed. `format` is a constant, raised when the response changes shape.
- **The game asks every time**, so a copy is never shown unchecked; if the request fails, the screen reports it as today.
- One copy, in memory only, inside `get_collection()`, so no screen changes. Callers get their own duplicate. It is dropped at sign-out, on an account
  change and when a new session replaces it. A 304 also sets the account version, from the copy.
- Purchases, crafts and openings are still decided by Postgres and the expected account version.

## 3. Data contracts

### 3.1 `src/Rpg.Contracts` (additive, but for RS16 and RS19; 0 is left off the JSON)
**RS17, RS19:** `InboxSummaryResponse(int MailWaiting, int PromptsWaiting, long Version)`; new `InboxPromptsResponse(IReadOnlyList<InboxPromptDto> Prompts)` for
`GET /api/v1/inbox/prompts`. **RS24:** `InboxPromptDto` gains `string? CharacterId` (left out when null). An older game build still shows the mail count, but no pop-ups until it is updated; they wait in Postgres.

**RS16:** `WalletResponse(long Gems, long AccountVersion)`; new `WalletLedgerResponse(IReadOnlyList<LedgerEntryDto> Recent)`, with its `Rpg.Client` method and
debug-only bridge call. The gateway routes `/api/v1/wallet` exactly today, so the new path needs a route of its own. An older game build still works: its screens read only `gems`.

```csharp
public sealed record RunSummaryResponse(/* as today */,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long Version = 0);   // runs.summary_version
public sealed record RunActionAck(int LastSeq, int Epoch = 0, int VerifiedSeq = 0, long Version = 0);
public sealed record RunEndResponse(string RunId, RunStatus Status, long Version = 0);
public sealed record RunResumeResponse(/* as today */, long Version = 0);
```
Every new `Version` carries the same `JsonIgnore`.

`GET /api/v1/runs/{runId}` takes an optional **`minVersion`** (long). Absent, 0 or negative: any copy will do.
Not a number: 400. Higher than Postgres has: Postgres' answer, a 200, never an error. `/runs/current` takes none (RS7).

Why the uploads and the resume carry it too: after a rollback the client rebuilds from `/resume`. If its next poll were answered by a
copy from before the rollback, the old epoch would look like another rollback and it would rebuild again.

**RS20:** `UnopenedPacksResponse(int Count)`: the sum of the caller's unopened packs, those whose refund is held left out, exactly as `ShopModel.unopened` counts
them from the collection. The rule for a held refund is shared with the collection's read, so the two cannot disagree. The gateway's `/packs/{**rest}` route covers it.
A failed read shows "Open packs" without a number, as today, so Economy is deployed before the client.

**RS25:** `CollectionResponse` gains `string? Stamp` (left out when null), also inside the session's answer. `GET /cards/collection` accepts `If-None-Match` and may
answer 304; `GameServerClient.GetCollectionAsync(stamp)` returns null for it. Without the header, or with an unknown stamp, it answers 200 as today, so either
order of Economy and the client works.

### 3.2 Migrations
**Runs `0028_run_steps_dead.sql` (PR 2):** the index of RS23.

**Runs `0029_summary_version.sql` (PR 3):**
```sql
ALTER TABLE runs ADD COLUMN summary_version bigint NOT NULL DEFAULT 1;

CREATE FUNCTION runs_raise_summary_version() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  NEW.summary_version := OLD.summary_version + 1;
  RETURN NEW;
END $$;

CREATE TRIGGER runs_summary_version BEFORE UPDATE ON runs FOR EACH ROW
  WHEN ((OLD.status, OLD.current_floor, OLD.last_seq, OLD.ended_at, OLD.epoch, OLD.verified_seq, OLD.final_fact)
        IS DISTINCT FROM
        (NEW.status, NEW.current_floor, NEW.last_seq, NEW.ended_at, NEW.epoch, NEW.verified_seq, NEW.final_fact))
  EXECUTE FUNCTION runs_raise_summary_version();
```
One transaction may raise it more than once; only the order matters. The run id, ruleset and start time never change.

**Economy, the pack openings index (PR 2):** creates `pack_openings_player_pack`, drops `pack_openings_player` (RS22).

**Economy, `catalog_revision` (PR 4):** one row, `(id int PRIMARY KEY CHECK (id = 1), revision bigint NOT NULL)`, raised in the transaction of every
catalog, rate and pack type write. Its row lock puts publishes in order.

**Analytics `0009_leaderboards.sql`:** `agg_leaderboards (board, scope, rank, player_id, run_id, value, achieved_at)`, the top 100 of every board and scope,
from the query that rebuilds the boards today; unique index `(board, scope, rank)`, which `REFRESH … CONCURRENTLY` needs. The 100 moves from
`Analytics:LeaderboardSize` into the view, and a `limit` above it stays a 400.

**Inbox `0005_counts.sql` (PR 6):** `inbox_counts (player_id uuid PRIMARY KEY, mail_waiting int NOT NULL, prompts_waiting int NOT NULL, version bigint NOT NULL)`, filled
once from the existing rows; partial index `inbox_mail_waiting ON inbox_mail (player_id, created_at)` where the mail is not deleted and is unread or has an
unclaimed gift.

### 3.3 Redis keys
| Instance | Key | Type, TTL | Change |
|---|---|---|---|
| `redis` (Runs) | `run:summary:v2:{runId}` | hash `{v, json}`; 10 s, or 30 min once final | New name: the old key is a string |
| `redis` (Runs) | `run:stairs:{runId}` | hash `{v, json}`, json = `{state, playerId, floor, epoch, afterSeq, verifiedSeq}`; 10 s | New |
| `economy-redis` | `economy:catalog:v2:{cards,packs}:{scope}` | hash `{v, json}`, v = the revision; no TTL | Moved, now versioned; the `gen` key goes |
| `gateway-redis` | `ratelimit:{playerId}:{bucket}`, `presence:online`, `presence:battle` | as today | Moved; bucket `reads` added |
| gone | `analytics:lb:*`, `economy:wallet:*`, `run:summary:*` (string), `run:summary-gen:*`, `run:current:*`, `floor:*`, `battle:session:*`, `battle:verdict:*`, `battle:voided:*` | | RS3, RS5, RS7, RS8, RS15 |

**No locks:** no `lock:*` key exists today and none is added. Postgres' row and advisory locks decide.

Databases that share an instance (`DEV_STACK_DB`, the tests) do not clash: run ids are unique, and the catalogs are scoped by database name.

### 3.4 The compare-and-set
```lua
-- KEYS[1] the entry; ARGV[1] version, ARGV[2] json, ARGV[3] ttl ms.   1 = written, 0 = refused
local cached = redis.call('HGET', KEYS[1], 'v')
if cached and tonumber(cached) > tonumber(ARGV[1]) then return 0 end
redis.call('HSET', KEYS[1], 'v', ARGV[1], 'json', ARGV[2])
redis.call('PEXPIRE', KEYS[1], ARGV[3])
return 1
```
No TTL (the catalogs): the `PEXPIRE` is left out. Equal versions rewrite the same value and restart the TTL. That is safe because every caller has just read Postgres; a cache hit never
extends it. Versions stay far below 2^53, so Lua's numbers and Godot's JSON floats hold them exactly. Summaries are deleted only
for a run in play, which readers never fill, so the roadmap's versioned delete marker is not needed.

### 3.5 `src/Rpg.Hosting/Redis/`
| Class | Role |
|---|---|
| `RedisConnection` | Connects in the background, never blocks startup; 1 s timeouts everywhere (Runs' and the gateway's request clients have 5 s today); `IsError`, `WhenConnected` (tracing), `Reconnected` (the catalogs' refill). Replaces the copies in Runs, the gateway and Economy; Analytics' goes (RS15). Runs' verdict consumer keeps a connection of its own |
| `CacheBreaker` | One per connection: after an error, cache calls are skipped for 5 s and counted as `error`. Replaces `VerdictCache.Trip`'s per-batch flag. A hung Redis costs one timeout per 5 s, not one per call. The rate limiter and presence do not use it |
| `VersionedCache<T>` | `ReadAsync(key, minVersion)`, `PutAsync(key, version, value, ttl)`. Never throws for Redis or for an unreadable entry |
| `CacheMetrics` | Section 5, on the service's own meter |

### 3.6 Client
- `GameServerClient.GetRunAsync(runId, minVersion = 0)`; `ServerBridge` passes it through.
- `ServerLink` keeps the highest `version` seen for its current run (summary, ack, end, resume), sends it, and resets it when the run
  changes. It is not saved to disk: a new launch starts at 0.
- A server without the field leaves the version at 0, which is today's behaviour.
- `InboxPrompts` gains `idle_after_seconds` (120) and `idle_poll_seconds` (60) beside `poll_seconds` (15). It remembers the version whose
  pop-ups it loaded. `ServerLink` still leaves out what the player dismissed while its acknowledgement is on the way.

### 3.7 Infrastructure and scripts
| File | Change |
|---|---|
| `infra/docker-compose.yml` | New services with health checks: `gateway-redis` (core), `economy-redis` (profile `economy`); RS11's commands on all three; the `economy` container points at its own; `analytics` loses its Redis |
| `appsettings.Development.json` | Gateway :6380, Economy :6382; Analytics' Redis settings go |
| `tools/dev_stack.sh` | Starts and waits for all three; `stop`, `status`; Analytics' key prefix goes |
| `tools/e2e.sh` | Each service gets its own instance, the scenario's index 1-15 on all three, flushed at setup and at the end. Analytics' leak into the dev stack's index 0 (it gets no connection string today) ends with its Redis. `e2e redis-flush` flushes all three, `e2e redis-flush <service>` one |
| `tools/analytics_rebuild.sh` | No longer needs Redis or deletes boards: the view is rebuilt with the database |
| `infra/prometheus/prometheus.yml` | RS12: three targets, relabelled to `service` |

## 4. Failure modes

**Idempotency and retries:** a cache write is idempotent by its version and is never retried on its own. The next change, the next miss or the
TTL repairs it. **Dead letters:** N/A, no queue or topic is added.

| # | Failure | Behaviour | Test |
|---|---|---|---|
| F1 | An instance is flushed (**acceptance scenario 4**) | Next read is a miss: Postgres answers and refills. Rate buckets restart full; presence refills within 5 min | `RunSummaryCacheTests.Flushed…`, existing catalog and gateway tests; e2e `redis_flush`, `verify_redis_flush` |
| F2 | An instance is down or hung | Only its service degrades (`Degraded`, never unready). Reads go to Postgres; rate limits fail open. The other services see nothing | Per service: unreachable Redis; a paused container: the second call within 5 s takes under 100 ms |
| F3 | Commit succeeded, publish lost (Redis error, or the process died) | The old copy is served until its TTL: at most 10 s of extra wait. The token does **not** catch this (the client has not seen the newer version either). A redelivered verdict or repeated upload publishes again | `PublishLost_OldCopyExpires`, `RepeatedUpload_Publishes`, `RedeliveredVerdict_Publishes` |
| F4 | A slow reader or publisher writes an old value late | Refused by the script. If the newer entry has already expired, the old one can land for one more TTL, unless the client's token refuses it | `VersionedCacheTests.OlderPut_Refused`; the race of `run-completion` 3.2 |
| F5 | Rollback: `last_seq` and `verified_seq` go down | The version still goes up, so the new state wins | `Rollback_RaisesVersion_AndReplacesTheCopy` |
| F6 | An upload is repeated (**scenario 1**) | No second effect; the same version is written again | `RepeatedUpload_Publishes` |
| F7 | A forged, huge `minVersion` | A 200 with Postgres' answer, counted `stale`; the copy keeps its real version. The `reads` bucket bounds the rate | `ForgedVersion_GetsPostgres_NeverRaisesTheCopy`; gateway `Reads_AreLimited` |
| F8 | A database restored to an earlier point | Redis may hold higher versions than Postgres until the TTL (30 min for a final run). Rule: **flush the service's Redis after a restore** (free, F1); written in the system map | Documented |
| F9 | An entry written by another build, or corrupt | A miss, counted `error`; the refill replaces it | `UnreadableEntry_IsReplaced` |
| F10 | Redis away during a purchase or payout | No effect: neither uses Redis | Payout and purchase with an unreachable Redis |
| F11 | An admin changes a catalog while Redis is away | The write is retried until it succeeds, and repeated on every reconnect: with no TTL nothing else would replace the old copy | `CatalogWriteFails_IsRetried`; `CatalogEntries_HaveNoTtl` |
| F16 | Many players read a catalog while its entry is missing or Redis is down | One Postgres read per process, shared by all | `ColdCatalog_100Reads_OnePostgresRead`, with Redis up and down; `Publish_NeverEmptiesTheEntry` |
| F12 | The "open" write at the stairs is lost | The player waits at most 10 s longer, then Postgres issues the seed | `StairsOpenLost_SeedIssuedAfterTtl` |
| F13 | Redis holds a wrong "open" or nothing | Postgres checks as today: 1107 if the floor is unverified | `Stairs_OnlyPostgresIssues` |
| F14 | Two changes to one player's inbox at the same time | The second waits for the first, then counts again: the stored counts equal the rows | `ConcurrentChanges_CountsEqualTheRows` |
| F17 | A change to the collection that the stamp misses | The player would see an old collection until the next change | `Collection_EveryChange_ChangesTheStamp`: every writer of 2.10's rows; the collections with and without the stamp are equal |

Scenarios 2, 3, 5 and 7 are not changed by this slice, and their tests must still pass. Scenario 5's verdict stays a verdict with
`errorCode` 2002; `GET /runs/{id}/battles/{seq}` now always reads it from Postgres. Scenario 6 is slice 9's.

## 5. Observability

| Metric | Labels | Replaces |
|---|---|---|
| `rpg_cache_requests_total` | `cache` (`run_summary`, `stairs_gate`, `card_catalog`, `pack_catalog`), `result` (`hit`, `miss`, `stale`, `error`, `not_cached`) | `rpg_cache_reads_total`, `rpg_wallet_reads_total`, `rpg_card_catalog_reads_total` |
| `rpg_cache_writes_total` | `cache`, `result` (`written`, `refused`, `error`) | Runs' and Economy's `rpg_cache_errors_total` |

- `cache` is a fixed name, never an id. All series are created at 0. No histogram: Redis spans already carry the latency.
- The gateway keeps `rpg_cache_errors_total` (`ratelimit`, `zadd`): not a cache read. `rpg_analytics_redis_errors_total` and its panel go.
- **Hit ratio** = `hit / (hit + miss + stale + error)`; `not_cached` (a run in play, RS5) is left out. Panels: every cache on the Overview; hits, and writes per hit, on Runs' and
  Economy's dashboards. The Overview's "Redis: hit ratio and memory" shows memory and evictions **per service**.
- **Alert `RedisDown`** (`redis_up == 0` for 5 min, warning, one per `service`; its text says what that service loses), with promtool cases.

## 6. Test plan

**Golden vectors:** the four changed records in `Rpg.Contracts.Tests`, with and without `Version`; the versionless JSON stays byte-identical. No
combat, run-hash or replay golden may change; if one does, something is wrong.

- **`Rpg.Hosting.Tests`** (real Redis): put newer, equal and older; 100 parallel puts in random order leave the highest version; `minVersion` below,
  equal and above; the TTL is set and a hit does not extend it; the breaker opens, skips and closes (fake clock); an unreadable
  entry; `Reconnected`.
- **`Rpg.GameServerApi.Tests`:** the version rises on each summary field and not on compaction; a **table test over every write path** (start, upload,
  death, stairs, end, abandon, verdict, rollback, won, operator reject) asserting that afterwards the Redis copy equals the Postgres row (ended, rolled back) or is absent (in play, abandoned); a read of a run in play fills nothing; F1-F7, F9, F12 and F13; a repeated stairs call while blocked runs no Postgres command, and a late "blocked" never replaces "open"; the 1107 carries Retry-After 2; the
  battle and floor endpoints from Postgres. The tests of the removed caches go, and `BattleVerifyTests`' behaviour checks stay.
- **`Rpg.EconomyApi.Tests`:** the wallet is right straight after every kind of change, and no `economy:wallet:*` key is written; F10, F11, F16; two racing publishes leave the newer catalog.
- **`Rpg.Gateway.Tests`:** `reads` limits `GET /runs/{id}` and `/runs/current` and no other route.
- **`Rpg.VerifierWorker.Tests`:** the Redis-key assertions in `StepProcessorTests` move to the summary's version.
- **`Rpg.Analytics.Tests`:** `LeaderboardTests` keeps its ranking, tie, scope, limit and name cases, now against the view after a refresh; its Redis cases go.
- **Pack count (RS20):** equals the collection's count for no packs, several types, a zero count, a held refund and a retired type; another player's packs never count; the menu makes no collection call.
- **Counts (RS21):** the three metrics are gone from `/metrics`, `economy.json` and `identity.json`; `CardCollectionTests` no longer reads one.
- **Indexes (RS22, RS23):** a pin on their definitions, and that `pack_openings_player` is gone; the existing pity and dead-letter tests must pass unchanged.
- **Pop-ups per character (RS24):** a party of four with one mark already earned gives three prompts, each with its character and gems; the same facts again, or split over two batches, give the same three; an old summed prompt still shows; `InboxWords` names the boss and the character, and falls back to the id for a character it does not know.
- **Collection (RS25):** F17 over a purchase, opening, craft, dust, gem payout, challenge grant, gift, refund, held refund, run lock, its status change and release, and a published or retired pack; an unchanged account gives 304 with no body and only the stamp's query; another player's stamp gives 200; the client reuses its copy on 304, a caller changing its duplicate leaves the copy alone, sign-out and an account change drop it.
- **Wallet (RS16):** `GET /wallet` answers with no ledger read; `/wallet/ledger` returns only the caller's rows, newest first; the wallet golden and the console commands' tests follow.
- **`Rpg.Inbox.Tests`:** a table test over every change of 2.8: the version rises and the stored counts equal a fresh count; F14; the poll reads only `inbox_counts`; `/inbox/prompts` returns only the caller's; two batches over the same players in opposite order both commit; the migration's fill; the retention job; the summary golden without `MailTotal`.
- **Godot, the poll:** `test_inbox`: 15 s, then 60 s after 2 min, 15 s again on return; pop-ups are loaded once per version, again after a failed load, and never at 0; one whose acknowledgement failed shows again; the console reads the total from the mail list.
- **Godot:** `test_run_completion` and `test_run_authority`: the highest version is sent, reset on a new run, and absent with an older server.
- **Config pins:** no two services share a Redis address in compose, `appsettings` or `e2e.sh`; all three are scrape targets.
- **e2e:** `redis_flush` (it plays to the run's end, where the cache hits are now; its `.metrics` file on the new names), `verify_redis_flush`, `completion_*`, `card_pack`, `economy_split`, `analytics`, `dashboard`; PRs 5 and 6: the inbox scenarios.
  This changes every scenario's wiring, so PR 1 runs the full batch once. After a run, index 0 of every instance holds no `e2e_` key.
- **By hand, by Claude:** a smart-bot run of The Descent on the dev stack to its payout, with the hit ratios read in Grafana; then `economy-redis`
  stopped during a second run, which must finish.

## 7. Delivery

**Approval before each PR (user, 2026-12-26).** Before any code of a PR is written, Claude explains the change to the user and waits for a clear yes:
what happens today, what will change (queries, keys, contracts, screens), what the player notices, the risks, and anything found that differs from this spec.
Approving this spec, or an earlier PR, does not approve the next one. A PR the user turns down or changes is updated here first.

| PR | Branch | Content |
|---|---|---|
| 1 | `feat/redis-per-service` | Analytics off Redis (RS15); the Runs, gateway and Economy instances, the shared `RedisConnection`, scripts, exporter, `RedisDown`, the Overview's per-service panels. Caches as today, moved. Full e2e batch |
| 2 | `feat/cheaper-reads` | No Redis needed: the wallet's cache and history out (RS3, RS16), the pack count (RS20), the whole-table counts out (RS21), the two indexes (RS22, RS23) |
| 3 | `feat/run-summary-cache` | `VersionedCache`, breaker, metrics; Runs migration 0029; the run summary; the stairs entry and its 2 s retry (RS14); the caches of RS7 and RS8 removed; contract, client, `reads` bucket; the Runs cache panels |
| 4 | `feat/catalog-cache` | On PR 3's `VersionedCache`: Economy's `catalog_revision`; the catalogs versioned, overwritten by a publish, without a TTL, one shared read when cold (2.4); `CatalogCache` out; the Economy cache panels |
| 5 | `feat/prompt-per-character` | No Redis needed: one pop-up per character (RS24): Inbox's fact handler, the contract, the client's words |
| 6 | `feat/inbox-counts` | No Redis needed: Inbox migration 0005, the stored counts and `GET /inbox/prompts` (RS17), the slower poll (RS18), `MailTotal` out (RS19); the Inbox rows of the docs |
| 7 | `feat/collection-copy` | No Redis needed: the collection's stamp and 304 in Economy, the copy in the game (RS25) |

Each PR updates the docs it makes stale (system map, README, the `CLAUDE.md` rows and its Redis bullet). In PR 2, Economy is deployed before the client (RS20). In PR 3, either
order of Runs and the client works (3.6). PR 4 needs PR 3, and PR 7 needs PR 4 (`catalog_revision`). PRs 2, 5 and 6 need none, but 5 goes before 6. Reverting PR 3 leaves the column and trigger behind, which are harmless.

**Out of scope:** a player-facing leaderboard (roadmap 8b); Redis Cluster, Sentinel or replicas; TLS and passwords (127.0.0.1 only, as today); the collection in Redis (RS25); lock-free Postgres writes in Economy (offered, not chosen, user 2026-12-23).
