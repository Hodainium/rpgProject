# Spec: read-optimization: cheaper player reads, and one Redis per service

Slice 7e (roadmap "Next up"), a slice of its own; until 2026-12-26 it was 8a `redis-per-service`, the first part of 8 `load-and-chaos`. Status: **📝 approved (user, 2026-12-26), rewritten that
day (Runs without Redis, the stairs only read: PR 1) and approved again. PRs 1 to 6 are merged (#207, #208, #209, 2026-12-26; #212, #213, #214, 2026-12-27); PR 7 is not built and waits for 7e2 `remove-run-lock`. Each PR is approved on its own before its code (section 7).**
Replaces `economy-split` E17 (Economy's caches in the shared Redis), `run-completion` 3.2 (the summary's change counter), `server-authority` 3.6 and `run-verify` 3.5 (Runs' caches) and when
`server-authority` 2.1 stores a floor's seed, `settlement-outbox` 2.4 and 3.5 (the wallet's cache and `Recent`) and the gauges of `card-collection`, `pack-shop` and `player-auth` 5 that count every player's rows; changes `player-inbox` I7 (one pop-up per battle and challenge), I9 (the poll's interval).

**Runs reads Postgres only: its caches and its Redis go, and the stairs request becomes a read without a lock. Analytics leaves Redis too, so Redis stays with the gateway and Economy, one
each. The main menu's inbox poll reads a stored count. Migrations in Runs (one index), Economy, Analytics and Inbox, small contract changes, no game rule touched.**

## 0. Decisions for review

"Roadmap" is the 7e section of `specs/roadmap.md` (user, 2026-12-16). Rows marked **⚠** differ from it, because the code says otherwise.

| # | Decision | Recommendation | Why |
|---|---|---|---|
| RS1 ⚠ | Instances | **Two** (looked at again and confirmed, user, 2026-12-26): `gateway-redis` keeps :6379, new `economy-redis` on :6380. Same image (`redis:7-alpine`), bound to 127.0.0.1. Runs (RS4), Analytics (RS15), Inbox (RS17) and Challenges (RS2) get none | One team's flush, crash or memory pressure no longer reaches another, and each gets the eviction rule it needs: Economy may lose any key, the gateway never its presence sets (RS11) |
| RS2 ⚠ | Challenges | **No Redis** (user, 2026-12-26). It already keeps each immutable catalog version in process memory; a read asks Postgres only which versions exist, then for rules, the week and the player's own progress | Roadmap lists its catalog as cache-aside. Redis would save one tiny query out of about six, once per screen open. 8 measures it |
| RS3 | Economy's wallet | **No cache: `WalletCache` is removed**, `GET /wallet` reads Postgres. Decided (user, 2026-12-26) | The Challenges and Inbox screens read it once each time they load, for the gem balance. Never polled, and one lookup by primary key after RS16. Removing it closes the gap where a slow reader put an old balance back for up to 60 s. **The catalog cache stays:** the collection, shop, packs and class-pick screens read it |
| RS4 ⚠ | The run summary, the poll at a run's end | **No cache: `GET /runs/{id}` reads Postgres** (user, 2026-12-26). No version column, trigger, `minVersion` or `Version` field | It is one row by primary key, so Redis would save almost nothing, and Runs can do nothing without Postgres anyway. A poll always sees the last commit; a cached copy could be up to 10 s old. 8 measures it; a cache can come back if the numbers ask for it |
| RS6 | The catalogs' TTL | **None** (user, 2026-12-26; 1 h today): static data that only a publish changes, and the publish overwrites the copy (2.4) | Nothing expires under load |
| RS7 ⚠ | `GET /runs/current` | **No cache:** the pointer `run:current:{playerId}` goes, Postgres answers | The game asks once per menu visit, Continue or New run, never in a poll, and it is one indexed row |
| RS8 | Verdict, session and floor caches | **Removed**: `battle:session:*`, `battle:verdict:*`, `battle:voided:*`, `floor:*`. The endpoints stay and read Postgres | **Decided (user, 2026-12-23): what only the dev console or tests read is not cached.** With RS4 and RS7 nothing in Runs uses Redis: the connections, the health check, the tracing and the settings go too. Slice 10 decides on the endpoints |
| RS9 | Shared code | `Rpg.Hosting/Redis/`: one connection class (four near-copies today, two users left), `VersionedCache<T>`, `CacheMetrics`. Economy's `CatalogCache` and its generation counter go: the catalogs use `VersionedCache<T>` (2.4) | Roadmap, less the cache-aside helper |
| RS10 | Rate limit on run reads | New bucket `reads` for `GET /api/v1/runs/{runId}` (it also matches `/runs/current`): capacity 30, refill 2 per s | Every read now reaches Postgres, and none is limited today. The game polls at 0.5 per s, so the bucket is four times what it needs |
| RS11 | Durability and memory | No persistence (`--save "" --appendonly no`). `allkeys-lru` with 128 MB for Economy; `volatile-ttl` with 64 MB for the gateway | A cold start is always correct. The presence sets have no TTL, so under pressure the gateway drops rate buckets (a refill), never presence |
| RS12 | Exporter | **One** `redis-exporter` scraping both instances (`/scrape?target=`), series labelled `service` | Roadmap says one each. This is the exporter's own multi-target mode: the same series, one container fewer |
| RS13 | Delivery | Seven PRs (user, 2026-12-26), section 7 | Each can be reverted alone |
| RS14 ⚠ | Waiting at the stairs | **The stairs request only reads: no lock, no write** (user, 2026-12-26), 2.6. The next floor's seed is stored when `next_floor` is uploaded; the verdict that verifies a floor makes the next one current, in its own transaction; the stairs hand out the seed of the current floor. **The retry goes from 5 s to 2 s** (`GateRetryAfter`; user, 2026-12-26) | Each retry takes the run's row lock today, which the uploads and verdicts of that run need too, although "not verified yet" writes nothing. Both writes move to transactions that hold the lock anyway. A verified floor is never rolled back, so the answer cannot become wrong after it is given |
| RS15 ⚠ | Analytics' leaderboards | **A materialized view, `agg_leaderboards`**, refreshed every 60 s with the other views; Analytics' Redis code goes (user, 2026-12-26) | Only the staff dashboard reads these boards, every 60 s per open tab. Analytics' other reports already work this way. The full ranking already runs on every refresh to rebuild the Redis boards, so the view adds no work. The player-facing leaderboard is a later slice, in Challenges (roadmap 8b `leaderboards`) |
| RS16 | `GET /wallet`'s history | **`Recent` (the last 20 ledger rows) leaves `WalletResponse`** (user, 2026-12-26). The history moves to `GET /api/v1/wallet/ledger`, the caller's own newest 20 rows, for the dev console | The Challenges and Inbox screens read only `gems`; the rows are read by the console's `server` and `wait` commands and by tests. The player's read becomes one lookup by primary key: `wallets` keeps the running balance, written in the ledger row's transaction |
| RS17 | The main menu's inbox summary | **Counts stored in Postgres, no Redis** (user, 2026-12-26): one row per player in `inbox_counts`, written in the transaction of every change. The poll answers `{mailWaiting, promptsWaiting, version}` from it, one lookup by primary key. The pop-ups come from a new `GET /inbox/prompts`, only when some wait (2.8) | Every player on the main menu polls it. A Redis copy would still need a version row per player, and with a 60 s poll and a 5 min TTL one poll in five would read Postgres anyway. The stored count is never behind and adds no store, TTL or marker |
| RS18 ⚠ | The menu's poll interval | **15 s for the first 2 minutes on the menu, then 60 s**; coming back to the menu starts again at 15 s (user, 2026-12-26) | Only asking less often spares the service itself. 10,000 idle players: about 670 requests per s today, 170 after. Rewards of a finished run arrive in the first minutes; an idle player may see a gift up to a minute late |
| RS19 | `MailTotal` in the summary | **Removed from `InboxSummaryResponse`** (user, 2026-12-26), and the count reads only waiting mail, on a partial index | The menu shows only `MailWaiting`. The Inbox screen's "12 / 100" comes from `GET /inbox/mail`, which keeps its own `Total`; the dev console reads it there |
| RS20 | The menu's "Open packs (n)" | **New `GET /api/v1/packs/unopened` → `{count}`** (user, 2026-12-26), not cached. The main menu calls it instead of `GET /cards/collection` | The menu shows one number and loads the whole collection for it (cards, wallet, locks, packs, pity: several queries) on every visit. `pack_inventory` already stores the count, one row per pack type, changed in the purchase's or opening's transaction; the call adds up those few rows by primary key. No total column: a pack held for a refund leaves the count when a pack type is published, which no player's transaction sees |
| RS21 | Whole-table counts for Grafana | **`rpg_cards_owned`, `rpg_packs_owned` and `rpg_players` go**, with their counts and charts (user, 2026-12-26) | Economy counts every card and pack of every player each 15 s, Runs every player each 30 s, on the databases that serve players; no alert or game code reads them. What players own and how many there are is Analytics' subject: its `players` table has a row per account. Its dashboard shows no total today; a tile can be added there when one is wanted |
| RS22 | "Has this player opened this pack type before?" | **Index `pack_openings (player_id, pack_id)`, in place of `(player_id, created_at)`** (user, 2026-12-26) | Asked for every pack type with pity when the collection loads and at each opening. Today a "no" reads all of the player's openings, which are never deleted. No query uses the date, so writes cost the same |
| RS23 | The count of dead-lettered steps | **Partial index `run_steps_dead ON run_steps (run_id) WHERE status = 'Pending' AND dead_lettered_at IS NOT NULL`** (user, 2026-12-26) | `BattleVerifyMonitor` counts them every 30 s for the alert on `rpg_verify_dlq_messages` (a player may be stuck), and the redrive looks them up the same way. The answer is normally 0, but no index covers these rows (`run_steps_pending` leaves them out). A healthy step never enters it, so uploads cost the same |
| RS24 ⚠ | A boss reward's pop-ups | **One pop-up per character, never added up** (user, 2026-12-26): "Defeat The Lich with Vlad", with that character's gems. The same for every challenge paid per character. Replaces `player-inbox` I7 | Each is a reward of its own: a character earns it once. A pop-up never changes after it is written, so none can show an old total. The cost: a party of four new characters gets four pop-ups per boss ("1 of 4"), or one click on "OK to all (4)", which shows while more than three wait |
| RS25 | The card collection | **The game keeps the last collection in memory; the server answers "nothing changed" when its stamp still fits** (user, 2026-12-26), 2.10. No Redis | A collection belongs to one player, so a copy in the game saves the same queries as one in Redis, and the download too. A TTL alone would hide cards just opened. How slow the read is has not been measured; slice 8 does |

### Settled in the review
- 2026-12-26, after the first approval: Runs leaves Redis (RS4, RS7, RS8) and the stairs only read (RS14), built first (PR 1); this replaces the versioned caches of the approved text.
  Economy's catalogs stay in Redis (2.4). The PR that separates the Redis instances is looked at again after PR 1.
- 2026-12-26, before PR 1's code: the stairs flow of 2.6 (RS14). It replaces "the first action of a floor records the move", which would have rejected an honest player whose step ended in the
  rest stop, let `Continue` name the wrong floor, and needed a check on every upload.
- 2026-12-26, before PR 2's code: `rpg_wallet_reads_total` goes in PR 2, with the cache it measured; the e2e checks that read a removed metric go without a replacement (`economy_split`, `settle_boss`,
  `full_run`); the Identity dashboard's "Keycloak up" takes the width of the removed "Players", and Economy's "Reads by source" becomes "Card catalog reads by source".
- 2026-12-26, before PR 3's code (user): two instances (RS1), and five points the spec left open:
  (1) `redis-exporter` depends on no Redis in compose: `economy-redis` is in the profile `economy`, and monitoring must start without it. Monitoring started by hand without Economy therefore shows `RedisDown` for `economy`.
  (2) `agg_leaderboards` is a view like the others and refreshed last: if it fails, the refresh fails, so every report's `asOf` stays old until the next good one, although the other views are fresh. No special handling that could hide a stopped board.
  (3) Economy gets the Redis spans the gateway already has; section 5 counts on them.
  (4) `CatalogCache` stays as it is until PR 4, so the shared `RedisConnection` carries `DatabaseForWriteAsync` until then.
  (5) `tools/analytics_image_check.sh` loses its Redis address.
- 2026-12-27, before PR 4's code (user): (1) after each fill of Redis, Postgres is asked whether the revision is still the newest (2.4, F18); (2) a (re)connect closes the breaker at once, so the refill that follows is not skipped. After the review: (3) entries newer than Postgres are overwritten (F8).
- 2026-12-27, before PR 5's code (user): (1) a pop-up from before it that counts a single character gets the new words, one that counts several keeps its own; (2) the `added` result of
  `rpg_inbox_facts_total` goes, nothing can produce it any more; (3) a mark counted in a pop-up from before it has the old key, so a replay that both the watermark and the processed rows miss shows it once more
  (no gems move): accepted, no permanent check for it.
- 2026-12-27, after PR 5's review (user): **PR 6 raises the pop-ups sent at once from 20 to 100** (`InboxStore.MaxPrompts`, as many as one acknowledgement takes). One per character, a first
  full clear with four new characters can earn about 40: with 20, "OK to all (20)" clears half and the rest come at a later poll. Until PR 6 the 20 stays.
- 2026-12-27, before PR 6's code (user): the stored counts correct themselves at every start of the Inbox (2.8, F19), so going back to an older build and forward again leaves no wrong count.
- 2027-01-01, before PR 7's code: **the run lock goes first** (user; spec `remove-run-lock`, slice 7e2), so the stamp no longer has to cover a held run (2.10). Its review had found that the stamp missed the lock's time.
  Three points found in the same review, **for the user to approve with PR 7:** the stamp is read before the data; a 304 gives the copy whose stamp was sent; the limit after a database restore (F20).
- 2026-12-23: what only dev tools or tests read is not cached (RS8).
- 2026-12-26: the stairs (RS14), Analytics off Redis (RS15), the wallet's history out and no wallet cache (RS16, RS3), no Redis for Challenges (RS2), no
  cache for `/runs/current` (RS7), the `reads` bucket (RS10), the inbox's stored counts, slower poll and `MailTotal` (RS17-RS19), the pack count (RS20), the whole-table counts (RS21), two indexes (RS22, RS23), one pop-up per character (RS24),
  the collection kept in the game (RS25).

## 1. Purpose & enterprise mapping

One Redis serves the gateway (rate limits, presence), Runs (read models), Economy (wallet, catalogs) and Analytics
(leaderboards). It is the last store the teams share. This slice first makes the common player reads cheap in Postgres, drops the caches that then save nothing, and gives
the two services that still need Redis one each. The cache that stays has a hit ratio, so 8's load runs can keep or remove it.

| Component | Role here | Enterprise analogue |
|---|---|---|
| Two Redis instances | One per owning service, disposable | Per-team cache clusters |
| `Rpg.Hosting/Redis` | Connection, versioned cache, metrics | A platform team's cache client library |
| PostgreSQL (Runs) | Source of truth, and what every run read answers from | System of record |
| Gateway | The `reads` bucket; its own Redis | Edge tier |
| Prometheus, Grafana | Hit ratio per cache, health per instance | Cache SLOs |

**Not used:** Kafka and the outbox (a cache write is not a fact), the verifier (stateless), Redis in Runs (RS4), Challenges (RS2), Inbox (RS17) and Analytics (RS15).

**Consistency:** every answer about a run, a wallet or an inbox is the last commit. Only the catalogs can lag, while a failed write to Redis is retried. Decisions (a purchase, a claim, a
floor seed) read Postgres.

## 2. Sequence flow

### 2.1 A change to a run (upload, verdict, end, abandon, operator reject)
Commits to Postgres and touches no Redis. The verdict consumer's own Redis connection and its per-batch breaker go with `VerdictCache`.

### 2.2 The poll at a run's end
```
ServerLink   GET /api/v1/runs/{id}          every 2 s until `final` is set, as today
gateway      bucket "reads"
Runs         SELECT … FROM runs WHERE run_id = $1     one row by primary key; another player's run is a 404, as today
```

### 2.3 The wallet (Economy)
`GET /api/v1/wallet` reads Postgres. Payouts, purchases, gifts and grants commit and touch no Redis.

### 2.4 Catalogs (Economy)
Two entries every player shares, so emptying one would send all its readers to Postgres at once (a stampede). A publish therefore **overwrites, never
deletes** (user, 2026-12-26).
```
publish (admin endpoints, startup seeders)
         tx: write the rows, catalog_revision + 1 → COMMIT
         → a fill: read both catalogs and the revision in one snapshot → put-if-not-older, no TTL
                   → is that revision still the newest in Postgres? no: fill again (5 times, then the retry)
a read   Redis → 200                                                                                             hit
         none, or Redis unavailable → one Postgres read per service process, shared by every request waiting for it;
                                      a fill of both, 200                                                        miss / error
start, and every reconnect to Redis
         → the publish's second step, so a flushed or restarted Redis is usually filled before a player asks
```
- **No TTL (RS6), so nothing expires under load.** Nothing in the answers depends on the time or the player, and nobody maintains the keys by hand.
- **A failed write is retried every 5 s until it succeeds**, from Postgres' current state; players see the previous catalog meanwhile. A process that dies
  in between writes on its next start. Purchases and crafts always check Postgres, so an old list never decides anything.
- **Why the question after each fill** (user, 2026-12-27): a slow reader holds revision 4, a publish writes 5, and Redis is flushed without losing a connection. The reader's put then finds an empty
  entry, so nothing refuses revision 4, and without a TTL it would stay. The question costs one row per fill and nothing on a hit.
- **A write that throws may still have committed** (a connection lost at the commit), so it is followed by a retry too.
- **An edit by hand** (SQL on the rates, cards or pack types) raises no revision: restart Economy, whose start writes the entries again.
- No Redis lock: with N processes a cold entry costs at most N reads.

### 2.5 The switch on the dev stack
`dev_stack.sh start` replaces the container `redis` with the two new ones (`--remove-orphans`). It has no volume, so the old keys go with it, including
the presence sets, which have no TTL. Both start cold, with full rate buckets.

### 2.6 The stairs (RS14)
```
upload       … next_floor (seq 40)          under the run's lock: floor 4's end_seq = 40, only if it has none yet;
                                            INSERT run_floors (5, HMAC(run, 5)) ON CONFLICT DO NOTHING
             rest stop actions (41, 42)     labelled floor 4, the floor being left: stored, nothing moves

verdict      floor 4 verified (its log up to seq 40)        under the run's lock, in the verdict's transaction:
                                            verified_at set; the run still Active → runs.current_floor = 5

ServerLink   POST /api/v1/runs/{id}/floors/5 {afterSeq, epoch}            every 2 s while the answer is 409 1107
Runs         SELECT … FROM runs WHERE run_id = $1 AND player_id = $2      one row by primary key, no lock
                 no row                                 → 404
                 another epoch                          → 409 1108
                 not Active                             → 409 1101
                 floor 5 is the current floor           → 200, SELECT floor_seed FROM run_floors: one more row, read only now
                 not the next floor                     → 409 1105
                 afterSeq is not last_seq               → 409 1106
                 else (floor 4 is not verified)         → 409 1107, Retry-After 2
```
The codes and their order are today's; only the lock and the writes leave the route.

- **Why no lock is needed:** the answer depends on one fact that never turns back. A rollback keeps the verified part of the log, so a verified floor stays verified and `current_floor` never
  goes below it. If the run is abandoned or rejected just after the answer, the seed is worth nothing: its uploads are refused. The seed is a second query because a floor's seed never changes
  once the floor is current.
- **The player still cannot look ahead:** the seed is stored early but leaves the server only once floor 4 is verified. `GET /resume` returns the seeds up to `current_floor`, so it holds
  floor 5's back until then, by the same fact as the stairs.
- **The rest stop** is played on floor 4's streams and labelled floor 4, but it comes after `next_floor`, which always closes a step: it is verified with floor 5's first step and never delays
  the stairs. A rejected rest stop action rolls back to just after `next_floor`; floor 5 stays current with the same seed.
- **The verifier** needs no change, and always has the seed it needs: the client also attaches a snapshot after 100 actions (`CHECKPOINT_EVERY`), so a step can end inside a rest stop, or on
  its last action, which already enters floor 5.
- **Only while the run is Active:** a floor verified after the run was abandoned or lost does not move it, so its end and its verified fact name the same floor.
- **A rollback to before `next_floor`** deletes the floors after the one the log now stands on. Otherwise a false `next_floor` on the last floor would leave a floor that a later win marks verified.
- **A second `next_floor`** on the same floor (a tampered client) does not move `end_seq`: the verified floor would lose its verification in the rollback that follows, and the run would be stuck.
- **Two devices** get the same seed; the first upload wins, as today (1103 for the other).
- `run_floors.issued_at` now means "stored", at `next_floor`. What the player sees of `current_floor` (Continue) is as today or earlier: the new floor once the old one is verified.
- **At the deploy**, a run whose `next_floor` is stored but whose next seed was not handed out yet has no row for that floor and would wait forever (or get a 500, if a rollback had already moved it there): such a run
  is finished or cancelled first. Finds them: `SELECT run_id FROM runs r WHERE status = 'Active' AND (SELECT count(*) FROM run_actions a WHERE a.run_id = r.run_id AND a.type = 'next_floor') >
  (SELECT max(floor) FROM run_floors f WHERE f.run_id = r.run_id)`.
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
               → GET /api/v1/inbox/prompts        at most 100, oldest first → shown in the queue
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
  acknowledgement was not stored, or the ones past the first 100, are loaded at the next poll.
- **Changes:** a fact that adds a prompt or mail or marks a gift claimed, the operator's mail, an acknowledgement, a read, a delete, and the retention job
  when it removes waiting mail. A repeat that changed no row raises nothing.
- **Corrected at every start:** a background pass finds the players whose stored counts differ from their rows (or who have waiting rows and no stored row) and counts each again
  as a change does, in batches, in player id order, retried until one pass succeeds. It covers writes that did not go through this code: an older build, SQL by hand. It logs how many it corrected; a right row is not touched.
- Mail past its 30 days leaves the list at once, but the count only when the retention job removes it (every 10 min).

### 2.9 One pop-up per character (RS24)
Economy already sends one `GemsCredited` per character, with its `CharacterId`. Inbox writes one prompt for each, `source_key` `mark:{battleId}:{challengeId}:{characterId}`,
`ON CONFLICT DO NOTHING`: a repeated fact changes nothing, and no prompt is ever updated but by its acknowledgement. No migration: the `characters` column
holds the one character. A prompt from before this change that counts several characters keeps its total and its old words. Economy and the facts do not change.

### 2.10 The collection kept in the game (RS25)
```
login          POST session → the collection with its stamp → ServerLink keeps it
a card screen  GET /api/v1/cards/collection, If-None-Match: "<stamp>"
Economy        one snapshot: account version and catalog revision, one query → the stamp
               equal → 304, no body            → the game uses its copy
               else  → the full read in the same snapshot, 200 with the new stamp → replaces the copy
```
- **The stamp** is `{format}-{playerId}-{accountVersion}-{catalogRevision}`; the game never reads it. Every change to cards, packs, pity, gems or dust raises the account version; the
  catalog revision (PR 4) covers retired packs, held refunds and which pity counters are listed. `format` is a constant, raised when the response changes shape.
- **The stamp is read before the data.** The login's read is not one snapshot (a reward can commit in the middle of it), so the stamp may be older than the data, never newer: the worst case is one full read too many.
- **A 304 gives the copy whose stamp was sent**, kept by that request: a new session may replace the copy meanwhile.
- **The game asks every time**, so a copy is never shown unchecked; if the request fails, the screen reports it as today.
- One copy, in memory only, inside `get_collection()`, so no screen changes. Callers get their own duplicate. It is dropped at sign-out, on an account
  change and when a new session replaces it. A 304 also sets the account version, from the copy.
- Purchases, crafts and openings are still decided by Postgres and the expected account version.

## 3. Data contracts

### 3.1 `src/Rpg.Contracts` (additive, but for RS16 and RS19)
**RS17, RS19:** `InboxSummaryResponse(int MailWaiting, int PromptsWaiting, long Version)`; new `InboxPromptsResponse(IReadOnlyList<InboxPromptDto> Prompts)` for
`GET /api/v1/inbox/prompts`. **RS24:** `InboxPromptDto` gains `string? CharacterId` (left out when null). An older game build still shows the mail count, but no pop-ups until it is updated (it logs a script error at each poll: its `prompts` is null); they wait in Postgres. Update the game together with the Inbox.

**RS16:** `WalletResponse(long Gems, long AccountVersion)`; new `WalletLedgerResponse(IReadOnlyList<LedgerEntryDto> Recent)`, with its `Rpg.Client` method and
debug-only bridge call. The gateway routes `/api/v1/wallet` exactly today, so the new path needs a route of its own. An older game build still works: its screens read only `gems`.

**Runs:** no contract changes.

**RS20:** `UnopenedPacksResponse(int Count)`: the sum of the caller's unopened packs, those whose refund is held left out, exactly as `ShopModel.unopened` counts
them from the collection. The rule for a held refund is shared with the collection's read (`PackType.RefundHeld`), so the two cannot disagree; `pack_types` is read only for a row with a hold on it. The gateway's `/packs/{**rest}` route covers it.
A failed read shows "Open packs" without a number, as today, so Economy is deployed before the client.

**RS25:** `CollectionResponse` gains `string? Stamp` (left out when null), also inside the session's answer. `GET /cards/collection` accepts `If-None-Match` and may
answer 304; `GameServerClient.GetCollectionAsync(stamp)` returns null for it. Without the header, or with an unknown stamp, it answers 200 as today, so either
order of Economy and the client works.

### 3.2 Migrations
**Runs `0028_run_steps_dead.sql` (PR 2):** the index of RS23.

**Economy `0008_pack_openings_player_pack.sql` (PR 2):** creates `pack_openings_player_pack`, drops `pack_openings_player` (RS22).

**Economy, `catalog_revision` (PR 4):** one row, `(id int PRIMARY KEY CHECK (id = 1), revision bigint NOT NULL)`, raised in the transaction of every
catalog, rate and pack type write. Its row lock puts publishes in order.

**Analytics `0009_leaderboards.sql`:** `agg_leaderboards (board, scope, rank, player_id, run_id, value, achieved_at)`, the top 100 of every board and scope,
from the query that rebuilds the boards today; unique index `(board, scope, rank)`, which `REFRESH … CONCURRENTLY` needs. Creating it ranks the whole history, so the shared migration runner gives a script 300 s (as the refresher), no longer the connection's 30 s. The 100 moves from
`Analytics:LeaderboardSize` into the view, and a `limit` above it stays a 400.

**Inbox `0005_counts.sql` (PR 6):** `inbox_counts (player_id uuid PRIMARY KEY, mail_waiting int NOT NULL, prompts_waiting int NOT NULL, version bigint NOT NULL)`, filled
once from the existing rows; partial index `inbox_mail_waiting ON inbox_mail (player_id, created_at)` where the mail is not deleted and is unread or has an
unclaimed gift.

### 3.3 Redis keys
| Instance | Key | Type, TTL | Change |
|---|---|---|---|
| `economy-redis` | `economy:catalog:v2:{cards,packs}:{scope}` | hash `{v, json}`, v = the revision; no TTL | Moved, now versioned; the `gen` key goes (on an instance that keeps running it stays, unused, until a flush) |
| `gateway-redis` | `ratelimit:{playerId}:{bucket}`, `presence:online`, `presence:battle` | as today | Moved; bucket `reads` added |
| gone | `analytics:lb:*`, `economy:wallet:*`, `run:summary:*` (string), `run:summary-gen:*`, `run:current:*`, `floor:*`, `battle:session:*`, `battle:verdict:*`, `battle:voided:*` | | RS3, RS4, RS7, RS8, RS15 |

**No locks:** no `lock:*` key exists today and none is added. Postgres' row and advisory locks decide.

Databases that share an instance (`DEV_STACK_DB`, the tests) do not clash: player ids are unique, and the catalogs are scoped by database name.

### 3.4 The compare-and-set (the catalogs)
```lua
-- KEYS[1] the entry; ARGV[1] version, ARGV[2] json.   1 = written, 0 = refused
local cached = redis.pcall('HGET', KEYS[1], 'v')
if type(cached) == 'table' then            -- no hash at all (F9): replaced
  redis.call('DEL', KEYS[1])
  cached = false
end
local version = cached and tonumber(cached)
if version and version > tonumber(ARGV[1]) and ARGV[3] == '0' then return 0 end   -- ARGV[3]: '1' = even if newer (F8)
redis.call('HSET', KEYS[1], 'v', ARGV[1], 'json', ARGV[2])
return 1
```
Equal versions rewrite the same value, which is safe because every caller has just read Postgres. Versions stay far below 2^53, so Lua's numbers hold them exactly.

### 3.5 `src/Rpg.Hosting/Redis/`
| Class | Role |
|---|---|
| `RedisConnection` | Connects in the background, never blocks startup; 1 s timeouts everywhere (the gateway's client has 5 s today); `IsError`, `WhenConnected` (tracing), `Connected` (raised on the first connect and every reconnect: the catalogs' refill). Replaces the copies in the gateway and Economy; Runs' and Analytics' go (RS8, RS15). |
| `CacheBreaker` | One per connection: after an error, cache calls are skipped for 5 s and counted as `error`; then one call tries again while the others are still skipped. A (re)connect closes it at once. A hung Redis costs one timeout per 5 s, not one per call. The rate limiter and presence do not use it |
| `VersionedCache<T>` | `ReadAsync(key)`, `PutAsync(key, version, value)`. Never throws for Redis or for an unreadable entry. Economy's `Catalogs` (`src/Rpg.EconomyApi/Catalogs.cs`) builds 2.4 on it: the shared read, the publish, the retry |
| `CacheMetrics` | Section 5, on the service's own meter |

### 3.6 Client
- `ServerLink` needs no change for PR 1: it already obeys `Retry-After` at the stairs and asks again after a resume.
- `InboxPrompts` gains `idle_after_seconds` (120) and `idle_poll_seconds` (60) beside `poll_seconds` (15). It remembers the version whose
  pop-ups it loaded. `ServerLink` still leaves out what the player dismissed while its acknowledgement is on the way.

### 3.7 Infrastructure and scripts
| File | Change |
|---|---|
| `infra/docker-compose.yml` | PR 1: nothing but Runs' settings. PR 3: `gateway-redis` (core) in place of `redis`, new `economy-redis` (profile `economy`), health checks; RS11's commands on both; the `economy` container points at its own; `analytics` loses its Redis |
| `appsettings.Development.json` | Economy :6380; Runs' Redis setting goes (PR 1); Analytics' Redis settings go |
| `tools/dev_stack.sh` | Starts and waits for both; `stop`, `status`; Analytics' key prefix goes |
| `tools/e2e.sh` | Each service gets its own instance, the scenario's index 1-15 on both, flushed at setup and at the end. Analytics' leak into the dev stack's index 0 (it gets no connection string today) ends with its Redis. `e2e redis-flush` flushes both |
| `tools/analytics_rebuild.sh`, `tools/analytics_image_check.sh` | No longer need Redis; the rebuild deletes no boards: the view is rebuilt with the database |
| `infra/prometheus/prometheus.yml` | RS12: two targets, relabelled to `service`; the exporter waits for neither instance |

## 4. Failure modes

**Idempotency and retries:** a cache write is idempotent by its version. Only a catalog publish retries it (2.4). A repeated stairs request gives the same seed and writes nothing. **Dead
letters:** N/A, no queue or topic is added.

| # | Failure | Behaviour | Test |
|---|---|---|---|
| F1 | An instance is flushed (**acceptance scenario 4**) | Next read is a miss: Postgres answers and refills. Rate buckets restart full; presence refills within 5 min. Runs has nothing to flush | Existing catalog and gateway tests; e2e `redis_flush`, `verify_redis_flush` |
| F2 | An instance is down or hung | Only its service degrades (`Degraded`, never unready). Reads go to Postgres; rate limits fail open. The other services see nothing | Per service: unreachable Redis; the paused container (the second call within 5 s takes under 100 ms) with the breaker in PR 4 |
| F3 | An answer of the stairs is lost | Nothing was written, so asking again gives the same seed | `Stairs_AskedAgain_SameSeed_NothingWritten` |
| F4 | A slow reader or publisher writes an old catalog late | Refused by the script | `VersionedCacheTests.OlderPut_Refused` |
| F5 | A rollback | From the rest stop or later: floor 4 stays verified and floor 5 current, with the same seed and the new epoch. To before `next_floor`: floor 5's row is deleted and floor 4 is current | `ARollbackAtTheRestStop_KeepsTheFloorAndItsSeed`, `ARollbackBeforeTheStairs_DropsTheNextFloor` |
| F6 | An upload is repeated (**scenario 1**), or a second `next_floor` is uploaded | No second effect: the floor keeps its `end_seq` and its seed | `ASecondNextFloor_NeverMovesTheFloorsEnd` |
| F7 | A run is abandoned at the rest stop, then its floor is verified | The run stays on that floor: its end and its verified fact agree | `AFloorVerifiedAfterAnAbandon_DoesNotMoveTheRun` |
| F8 | A database restored to an earlier point | Economy's Redis may hold a newer catalog than Postgres, and no TTL ends it. A put refused although Postgres confirms its revision as the newest means just that, so the fill **overwrites both entries**, logs a warning and fills again (user, 2026-12-27; replaces the rule to flush by hand). It happens at a start, a reconnect or a publish: restart Economy after a restore | `ARestoredDatabase_OverwritesTheNewerEntries` |
| F9 | An entry written by another build, or corrupt | A miss, counted `error`; the refill replaces it | `UnreadableEntry_IsReplaced` |
| F18 | A slow fill, a publish, then a flush that breaks no connection | The fill finds a newer revision in Postgres and fills again | `ASlowFill_AfterAPublishAndAFlush_EndsWithTheNewest` |
| F10 | Redis away during a purchase or payout | No effect: neither uses Redis | Payout and purchase with an unreachable Redis |
| F11 | An admin changes a catalog while Redis is away | The write is retried until it succeeds, and repeated on every reconnect: with no TTL nothing else would replace the old copy | `CatalogWriteFails_IsRetried`; `CatalogEntries_HaveNoTtl` |
| F16 | Many players read a catalog while its entry is missing or Redis is down | One Postgres read per process, shared by all | `ColdCatalog_100Reads_OnePostgresRead`, with Redis up and down; `Publish_NeverEmptiesTheEntry` |
| F12 | A resume between `next_floor` and the verdict | The next seed is not in `floorSeeds`; after the verdict it is | `Resume_HoldsTheNextSeedBack_UntilTheFloorIsVerified` |
| F13 | A verdict, abandon or reject lands while the stairs request reads | One statement decides, so one snapshot of the run: either answer was true at that moment | `Stairs_TakeNoLock`: answered while another transaction holds the run's row |
| F14 | Two changes to one player's inbox at the same time | The second waits for the first, then counts again: the stored counts equal the rows | `ConcurrentChanges_CountsEqualTheRows` |
| F19 | An older Inbox build, or SQL by hand, changed rows without counting them | The next start corrects every wrong count. An older build that runs beside the new one is not covered until then, so the old Inbox is stopped before the new one starts (as `dev_stack.sh` does) | `AStart_CorrectsWrongCounts_AndLeavesRightOnes` |
| F20 | Economy's database is restored to an earlier point while a game stays open | The account can reach the same version again with other contents, so an old stamp may fit: the game shows the old collection until the next change, session or restart. Accepted, nothing is built for it | None |
| F17 | A change to the collection that the stamp misses | The player would see an old collection until the next change | `Collection_EveryChange_ChangesTheStamp`: every writer of 2.10's rows; the collections with and without the stamp are equal |

Scenarios 2, 3, 5 and 7 are not changed by this slice, and their tests must still pass. Scenario 5's verdict stays a verdict with
`errorCode` 2002; `GET /runs/{id}/battles/{seq}` now always reads it from Postgres. Scenario 6 is slice 9's.

## 5. Observability

| Metric | Labels | Replaces |
|---|---|---|
| `rpg_cache_requests_total` | `cache` (`card_catalog`, `pack_catalog`), `result` (`hit`, `miss`, `error`) | `rpg_wallet_reads_total`, `rpg_card_catalog_reads_total` |
| `rpg_cache_writes_total` | `cache`, `result` (`written`, `refused`, `error`) | Economy's `rpg_cache_errors_total` |

- `cache` is a fixed name, never an id. All series are created at 0, once the host has started (OpenTelemetry drops what is measured before). No histogram: Redis spans already carry the latency.
- The gateway keeps `rpg_cache_errors_total` (`ratelimit`, `zadd`): not a cache read. `rpg_analytics_redis_errors_total` and its panel go.
- **Runs' `rpg_cache_reads_total` and `rpg_cache_errors_total` go** with their panel (PR 1). `rpg_floor_seeds_total{issued}` and `rpg_stairs_gate_total{open}` count answers to a request with `afterSeq` (the stairs), so a repeated one counts again; one without it (`server check`) is `repeated`.
- **Hit ratio** = `hit / (hit + miss + error)`. Panels: every cache on the Overview; hits, and writes per hit, on
  Economy's dashboard. The Overview's "Redis: hit ratio and memory" shows memory and evictions **per service**, and keeps today's ratio, split per service, until PR 4.
- **Alert `RedisDown`** (`redis_up == 0`, or the exporter itself down, for 5 min, warning, one per `service`; its text says what that service loses), with promtool cases.

## 6. Test plan

**Golden vectors:** no Runs record changes. No combat, run-hash or replay golden may change; if one does, something is wrong.

- **PR 3:** `RedisConnectionTests` (shared timeouts, a start that never blocks, a paused container costs a call about 1 s and is used again afterwards), `RedisPinTests` (the config pins below), `ASlowScript_OutlivesTheConnectionsTimeout`, promtool cases for `RedisDown` (one instance, the exporter itself); boards: `ANewResult_ShowsAtTheNextRefresh`, `ABoard_KeepsItsBest100`, and the golden stream now pins them.
- **`Rpg.Hosting.Tests`** (real Redis): put newer, equal and older; 100 parallel puts in random order leave the highest version; the entry has no TTL; the breaker opens, skips and closes (fake clock); an unreadable
  entry; a connect closes the breaker.
- **`Rpg.GameServerApi.Tests`:** every answer of 2.6 in its order; F3, F6, F12, F13; the 1107 carries Retry-After 2; the summary, current run, battle and floor endpoints straight
  after every write path; the service starts, is ready and serves a run with no Redis configured. The tests of the removed caches go; `BattleVerifyTests`' behaviour checks stay.
- **`Rpg.EconomyApi.Tests`:** the wallet is right straight after every kind of change, and no `economy:wallet:*` key is written; F10, F11, F16; two racing publishes leave the newer catalog.
- **`Rpg.Gateway.Tests`:** `reads` limits `GET /runs/{id}` and `/runs/current` and no other route.
- **`Rpg.VerifierWorker.Tests`:** the Redis-key assertions in `StepProcessorTests` become reads of the run; F5, F7; the verdict that verifies a floor makes the next one current; a step that ends in the rest stop has the next seed in its input.
- **`Rpg.Analytics.Tests`:** `LeaderboardTests` keeps its ranking, tie, scope, limit and name cases, now against the view after a refresh; its Redis cases go.
- **Pack count (RS20):** equals the collection's count for no packs, several types, a zero count, a held refund and a retired type; another player's packs never count; the menu makes no collection call.
- **Counts (RS21):** the three metrics are gone from `/metrics`, `economy.json` and `identity.json`; `CardCollectionTests` no longer reads one.
- **Indexes (RS22, RS23):** a pin on their definitions, and that `pack_openings_player` is gone; the existing pity and dead-letter tests must pass unchanged.
- **Pop-ups per character (RS24):** a party of four with one mark already earned gives three prompts, each with its character and gems; the same facts again, or split over two batches, give the same three; an old summed prompt still shows; `InboxWords` names the boss and the character, and falls back to the id for a character it does not know.
- **Collection (RS25):** F17 over a purchase, opening, craft, dust, gem payout, challenge grant, gift, refund, held refund, and a published or retired pack; a reward that commits during a login's read gives a stamp that no longer fits; an unchanged account gives 304 with no body and only the stamp's query; another player's stamp gives 200; the client reuses its copy on 304, a caller changing its duplicate leaves the copy alone, sign-out and an account change drop it.
- **Wallet (RS16):** `GET /wallet` answers with no ledger read; `/wallet/ledger` returns only the caller's rows, newest first; the wallet golden and the console commands' tests follow.
- **`Rpg.Inbox.Tests`:** a table test over every change of 2.8: the version rises and the stored counts equal a fresh count; F14; the poll reads only `inbox_counts`; `/inbox/prompts` returns only the caller's; two batches over the same players in opposite order both commit; the migration's fill; the retention job; the summary golden without `MailTotal`.
- **Godot, the poll:** `test_inbox`: 15 s, then 60 s after 2 min, 15 s again on return; pop-ups are loaded once per version, again after a failed load, and never at 0; one whose acknowledgement failed shows again; the console reads the total from the mail list.
- **Godot (PR 1):** no code changes; `test_step_runner`: a step whose 100th action is the last of a rest stop, so it ends on the new floor, verifies.
- **Config pins:** no two services share a Redis address in compose, `appsettings` or `e2e.sh`; both are scrape targets.
- **e2e, PR 1:** `stairs`, `offline_stairs`, `resume`, `conflict`, `redis_flush` (its `.metrics` file drops Runs' cache series), `verify_redis_flush`, `retention_compaction`, `completion_*`, the rollback
  scenarios, and one new, `resume_rest_stop` (The Descent, the real verifier): a client restarted without its save right after the rest stop. **PR 3** changes every scenario's wiring, so it runs the full batch once; after a run, index 0 of
  both instances holds no `e2e_` key. PRs 5 and 6: the inbox scenarios.
- **By hand, by Claude:** a smart-bot run of The Descent on the dev stack to its payout, with the hit ratios read in Grafana; then `economy-redis`
  stopped during a second run, which must finish.

## 7. Delivery

**Approval before each PR (user, 2026-12-26).** Before any code of a PR is written, Claude explains the change to the user and waits for a clear yes:
what happens today, what will change (queries, keys, contracts, screens), what the player notices, the risks, and anything found that differs from this spec.
Approving this spec, or an earlier PR, does not approve the next one. A PR the user turns down or changes is updated here first.

| PR | Branch | Content |
|---|---|---|
| 1 | `feat/runs-without-redis` | The stairs only read, the next seed stored at `next_floor`, the verdict moves the run, resume holds the seed back, the 2 s retry (RS14); the summary, current-run, verdict, session and floor caches out, and Redis out of Runs (RS4, RS7, RS8); the `reads` bucket (RS10) |
| 2 | `feat/cheaper-reads` | No Redis needed: the wallet's cache and history out (RS3, RS16), the pack count (RS20), the whole-table counts out (RS21), the two indexes (RS22, RS23) |
| 3 | `feat/separate-redis` | Analytics off Redis (RS15); the gateway and Economy instances, the shared `RedisConnection`, scripts, exporter, `RedisDown`, the Overview's per-service panels. Full e2e batch |
| 4 | `feat/catalog-cache` | `VersionedCache`, breaker, metrics; Economy's `catalog_revision`; the catalogs versioned, overwritten by a publish, without a TTL, one shared read when cold (2.4); `CatalogCache` out; the Economy cache panels |
| 5 | `feat/prompt-per-character` | No Redis needed: one pop-up per character (RS24): Inbox's fact handler, the contract, the client's words |
| 6 | `feat/inbox-counts` | No Redis needed: Inbox migration 0005, the stored counts and `GET /inbox/prompts` (RS17), at most 100 pop-ups at once, the slower poll (RS18), `MailTotal` out (RS19); the Inbox rows of the docs |
| 7 | `feat/collection-copy` | No Redis needed: the collection's stamp and 304 in Economy, the copy in the game (RS25) |

Each PR updates the docs it makes stale (system map, README, the `CLAUDE.md` rows and its Redis bullet). In PR 2, Economy is deployed before the client (RS20). PR 1 needs no
client update: an older game works with it, and reverting it is safe (the old stairs find the row stored, or insert it). Deploying it needs no run waiting at the stairs (2.6). PR 4 needs PR 3 (the shared connection), and the old Economy stopped before the new one starts (as `dev_stack.sh` does): a publish by the old build raises no revision,
and PR 7 needs PR 4 (`catalog_revision`) and slice 7e2 `remove-run-lock`. PRs 1, 2, 5 and 6 need none, but 5 goes before 6.

**Out of scope:** a player-facing leaderboard (roadmap 8b); Redis Cluster, Sentinel or replicas; TLS and passwords (127.0.0.1 only, as today); the collection in Redis (RS25); lock-free Postgres writes in Economy (offered, not chosen, user 2026-12-23).
