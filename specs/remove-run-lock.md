# Spec: remove-run-lock: cards can be dusted during a run

Slice 7e2 (roadmap "Next up"), before 7e's PR 7. Status: **🔨 built on `feat/remove-run-lock` (2027-01-01), not merged (section 8).**
Replaces the run lock of `card-collection` 2.3 (decided 2026-11-09), `card-ui` 2.2's run-lock pop-up, and `economy-split` E8 (the dust lock and its orphan check), E18 (the client's
block) and the lock half of E7. Found while reviewing `read-optimization` PR 7: the lock was the hard part of the collection's stamp.

**A run already plays from its own copy of what the account owned at its start, so the lock protects nothing the run needs. It goes, and with it everything that only served it: a table, a
Kafka consumer, a service-to-service call and its credentials. One Economy migration; the collection's contract loses three fields; no game rule inside a run changes.**

## 0. Decisions

| # | Decision | Recommendation | Why |
|---|---|---|---|
| RL1 | The rule | **Any owned, non-core card can be dusted at any time, a run's cards included.** Decided (user, 2027-01-01) | The run start stores the unlocked characters and the item pool on the run (`runs.unlocked_characters`, `runs.card_pool`). Floors, resume and verification read those, never the live account. The player gives the card up for later runs and pays more than its dust to craft it again |
| RL2 | The run in progress | **Keeps the card until it ends**, also after a restart or a resume from the server | It follows from RL1, with no code. Taking the card out of the pool would change the run hash |
| RL3 | `run_locks` | **Dropped, not kept as a record of starts** | Besides the lock, it only replayed a repeated run-start call with the same run id. Runs never repeats that call (`EconomyClient`), and a repeat would be right anyway: Runs writes the run with the answer it received |
| RL4 | The run-start call | Stays, before Runs writes the run: session fence, ownership, pool. **It records nothing about the run.** A start that Runs then fails to write leaves nothing behind | With no lock there are no orphans, so no check for them |
| RL5 | Economy's call to Runs | **Goes:** `RunsClient`, its token, the `Runs` settings; in Runs, `GET /internal/v1/runs/{runId}`; in Keycloak, the client `rpg-economy` and the role `runs-status` | The orphan check was their only use. Economy then calls no other service, and a dust works with Runs down |
| RL6 | The consumer `rpg-economy-locks` on `run.facts` | **Goes**, with its alert, metrics and redrive special case. Runs still publishes `RunStarted` and `RunEnded` | Other consumers read them (Analytics) |
| RL7 | The collection's contract | **`LockedByRunId`, `ActiveRunId` and `ActiveRunStatus` are removed** from `OwnedCardDto` and `CollectionResponse`; error 1403 `CardLockedByRun` and its `runId` / `runStatus` go. The number 1403 is not used again | They existed for the lock: only the padlock, its pop-up and two text lines read them |
| RL8 | The screens | The "In your run" chip, the two run lines on the Collection and the "Cancel run" pop-up go. Dust asks the same question for every card. **No new text about the run** | Minimal UI (user, 2027-01-01) |
| RL9 | `POST /runs/{id}/abandon` | **Stays**, with the console's `abandon` command, `abandon_run()` and `release_cancelled()`; noted for slice 10 | The pop-up was its only caller in play (New run replaces the old one by itself, settled below). Removing an endpoint of Runs is not part of this change |
| RL10 | Delivery | **One PR, `feat/remove-run-lock`**, server first, then Godot after approval; then 7e PR 7 | Neither half is useful alone |

### Settled in the review (user, 2027-01-01)
- **RL8:** the Dust question says nothing about the run. It can come later as a `playtest-fixes` entry if it confuses players.
- **RL9:** no new button to cancel a run. **New run** on the main menu already replaces the current one: Lock in on the class pick asks "Start a new run? Your current run will be abandoned.", and the
  server abandons the old run in the new run's transaction. Cancelling without starting another was only useful to unlock cards. The pause menu's "Abandon run" stays local mode only; the
  endpoint is there if it is wanted online later.

## 1. Purpose & enterprise mapping

Starting a run takes a snapshot of the account and then also locks the account's cards. The snapshot alone keeps the run correct. Keeping the lock right across two services costs a table, a consumer,
an on-demand check between services with its own role and secret, an alert and about twenty tests, and it lets Runs being down refuse a dust.

| Component | Role here | Enterprise analogue |
|---|---|---|
| Economy's Postgres | Owns the cards; decides a dust alone, under the account lock | System of record |
| Runs' Postgres | Keeps the run's own copy of the pool | A snapshot taken at order time (the price on an order, not the catalog's) |
| Godot client | Loses a pop-up and a chip | |

**Pattern:** copy the data a process needs when it starts, instead of a lock held across services for hours. **Not used:** Redis, Kafka (a consumer less), the verifier.

**What this gives up:** the working example of a cross-service lock with orphan handling. `economy-split` keeps the design and its history.

## 2. Sequence flow

### 2.1 A run start
```
Client   POST /api/v1/runs { rulesetVersion, runStructureId, characterIds, session }                        unchanged
Runs     → Economy POST /internal/v1/accounts/{playerId}/run-start
Economy     one transaction under the account lock: account row → session fence (409 1412)
            → ownership (400 1409) → unlocked characters and item pool → COMMIT                              no run_locks row
         ← { runId, unlockedCharacterIds, cardPool }
Runs     its own transaction: the run with that pool, as today                                               fails: nothing to clean up
```

### 2.2 A dust
```
Client   POST /api/v1/cards/{cardId}/dust { requestKey, session, expectedAccountVersion }
Economy     account lock → stored answer of this key? → fence (1412, 1413) → collectible (1404) → owned (1406)
            → delete the holding, both ledgers, the wallet (version + 1), the fact, the stored answer → COMMIT
         ← 200 DustResponse
```
No question to Runs before it, and no 1403 or 503 1501 from it.

### 2.3 A dust that races a run start
The account lock still puts them in order. Dust first: the card is not in the pool, and a party with that character is refused (1409). Start first: the card is in the pool, and the dust then
succeeds. Both are right.

### 2.4 After the run
The next start reads the account again. "Play again" with a dusted character gets the existing 1409 and its message on the class pick.

## 3. Data contracts

### 3.1 `src/Rpg.Contracts`
```csharp
public sealed record OwnedCardDto(string CardId, DateTimeOffset AcquiredAt, string Source);
public sealed record CollectionResponse(IReadOnlyList<OwnedCardDto> Owned, long Gems, long Dust, long AccountVersion,
    IReadOnlyList<PityStateDto> Pity, IReadOnlyList<OwnedPackDto> OwnedPacks);
public sealed record RunStartCheckResponse(Guid RunId, IReadOnlyList<string>? UnlockedCharacterIds, IReadOnlyList<string>? CardPool);   // LockedAt goes
// gone: RunStatusResponse, ApiErrors.CardLockedByRun (1403), the RunId and RunStatus of the client's ApiProblem (only 1403 filled them)
```
`RunEndedStatuses` stays (`RunFacts` uses it).

**Mixed versions:** an older game with the new Economy still works: it may show its old pop-up for an item card of a loaded run, and the dust then succeeds. A new game with the old Economy shows a 1403 as a
plain refusal. Deploy Economy before the game. Runs and Economy are deployed together, as `dev_stack.sh` does.

### 3.2 Migration: Economy `0010_remove_run_locks.sql`
```sql
DROP TABLE run_locks;
DELETE FROM economy_parked_events WHERE topic = <run.facts, with the prefix>;      -- lock facts only: nothing would handle them
DELETE FROM economy_consumer_offsets WHERE group_name = 'rpg-economy-locks';
```
The topic may carry an environment prefix, so the delete matches on the suffix. A payout is parked from `run.verified` and is never touched. The old Economy must be stopped first. **Going back to an older build needs
the table made again by hand**, and it would start with no locks. No Runs migration.

### 3.3 Kafka and Redis
No topic, schema or key changes. The group `rpg-economy-locks` has no members any more, and Kafka drops its offsets by itself.

### 3.4 What goes, by place
| Place | Goes | Stays |
|---|---|---|
| `src/Rpg.EconomyApi` | In `RunLocks.cs`: `RunsClient`, `RunsTokens`, the orphan and ended checks, the lock insert and replay (the class becomes `RunStarts`); `RunLockFactsHandler` and the lock half of `RunFactsHandler`; `RunsOptions`, `LocksEnabled`, `RunLockKeep` and its retention rule; the gauge's query; the redrive's `run.facts` case; `CopyCommand`'s lock step | The run start, the fence, the payouts, the payout redrive |
| `src/Rpg.Economy` | `HeldRun`, `HeldRunAsync`, the lock check in `DustAsync`, `CardFailure.CardLockedByRun` and `ServiceUnavailable` (only the dust used it) | The account lock, the fences |
| `src/Rpg.GameServerApi` | `GET /internal/v1/runs/{runId}`, comments about orphans | `RunWriteTimeout`, the superseded start (1414): they protect Runs' own run |
| `src/Rpg.Hosting` | `RunsStatusRole`, `IsRunsStatusReader` | `runs-internal`, `economy-internal` |
| `infra/` | Realms: client `rpg-economy`, its service account, role `runs-status`; compose: Economy's `Runs__*`; the alert on `rpg-economy-locks` and its promtool cases; Grafana: section 5 | |
| `tools/` | `dev_stack.sh`, `e2e.sh`: Economy's `Runs__*`, the secret, the group in the lag wait | |
| `client-godot/game/` | `cancel_run_and_retry`, `CARD_LOCKED_BY_RUN`; `CollectionModel`'s `locked` and `run_pool`; `active_run_card_pool` (link and `GameMain`); `CardPage`'s chip; lock texts in `dust`, `cardui`, `abandon`, `refused` and the `cards` report | The padlock glyph: the class pick uses it for characters not owned |
| `client-godot/presentation/` (**the user's folder: these edits need this spec's approval**) | `card_detail.gd`: the pop-up, its three texts and `verifying_text`; `collection.gd`: the two run lines, the `locked` status text, the pool argument; the `RunLine` label in `collection.tscn` (only those lines use it) | Everything else |

A Keycloak realm is only imported into an empty database, so a running dev stack keeps the unused client and role until its realm is made again. They give access to an endpoint that no longer exists.

## 4. Failure modes

**Idempotency:** a dust is still safe to repeat by its request key. A run start is still not repeated by the client when its answer is lost (as today). **Dead letters:** N/A, no queue is added; one consumer goes.

| # | Failure | Behaviour | Test |
|---|---|---|---|
| F1 | A card is dusted during a run | The run keeps it: resume returns the same pool, the steps verify, the run is paid | `Dust_DuringARun_Succeeds`; e2e `card_run_dust` |
| F2 | The game restarts without its save after that dust | The resume gives the run's stored pool, so the run hash matches | e2e `card_run_dust` (the resume step) |
| F3 | A dust races a run start | 2.3: the pool has the card exactly when the start went first; the dust succeeds either way | `Dust_RacingRunStart` (changed) |
| F4 | Runs is down | A dust works (today: 503 1501 for a card an unconfirmed lock holds) | `Dust_NeedsNoOtherService`: Economy has no `Runs` settings |
| F5 | Economy answers a run start, then Runs fails or times out | Nothing is left in Economy; the next start works | `RunStart_LeavesNothingBehind`; e2e `runs_slow_start` |
| F6 | The answer of a dust is lost (**scenario 1**'s rule) | The same key gives the stored answer: one dust | Existing dust replay tests |
| F7 | A lock fact was parked before the upgrade | Deleted by the migration; parked payouts stay | `Migration_DropsParkedLockFacts_KeepsParkedPayouts` |
| F8 | A dusted character is picked again | 400 1409, as today | Existing `RunStart_ACharacterNotOwned_Is1409` |

Acceptance scenarios 2 to 7 are not changed by this slice, and their tests must still pass. A replay mismatch stays a verdict with `errorCode` 2002; nothing about it changes, and the pool stays part of what is verified.

## 5. Observability

| Metric | Change |
|---|---|
| `rpg_economy_run_locks`, `rpg_economy_orphan_checks_total`, `rpg_economy_run_lock_facts_total` | Removed, with their Grafana series |
| `rpg_economy_run_starts_total{result}` | `locked` becomes `ok`; `replayed` and `run_id_reused` go |
| `rpg_economy_consumer_lag{group}` | Loses `rpg-economy-locks`, as does the alert |
| Retention metrics | Lose `rule="run_locks"`; the promtool case that uses it names another rule |

Nothing is added: dusts are already counted. The panel "Run starts, fences and orphan checks" becomes "Run starts and fences".

## 6. Test plan

**Golden vectors:** `card-collection-response.json`, `card-collection-response-empty.json` and `account-session-response.json` lose the three fields. No combat, run-hash or replay golden may change.

- **`Rpg.EconomyApi.Tests`:** F1, F3 to F5, F7. `RunLockTests` keeps the run start's fence, role, ownership and catalog cases (renamed `RunStartTests`); its lock and orphan cases go. Dusting the same card with and
  without a run gives the same ledger rows. `CopyTests` loses the lock rows. A pin that `run_locks` is gone.
- **`Rpg.GameServerApi.Tests`, `Rpg.Gateway.Tests`:** the status endpoint's tests go; `/internal/**` is still never routed.
- **Dashboards and alerts:** `DashboardTests` and promtool pass without the removed series.
- **Godot:** dust asks the normal question for a card of the loaded run and sends one call; no entry has a `locked` state; a 1403 from an older server is a plain refusal; `abandon` still works. The
  pop-up's tests go.
- **e2e:** `card_run_lock` becomes **`card_run_dust`**: buy and open a pack, start a run, dust one of its cards, restart without the save, resume, play to the end, verified.
  `card_ui_run_lock` becomes `card_ui_run_dust` (the same dust through the card detail; the run can still be continued). Changed checks that read `run_locks`: `runs_down`, `runs_slow_start`, `economy_down`, `economy_split`.
  Only these run, with `card_pack` and `account_session_fence`.

## 7. Delivery

1. This spec is reviewed and merged (`spec/remove-run-lock`).
2. `feat/remove-run-lock`: contracts and server, gates and reviews; then the Godot part after the user's yes (Save All first).
3. 7e PR 7 `feat/collection-copy`, with the shorter stamp (`read-optimization` 2.10).

The PR also marks the replaced rules in `card-collection`, `card-ui`, `economy-split`, `economy-rewards`, `data-retention` (DR8) and `account-session`, and updates the system map, `target-architecture` and
the Economy row of `CLAUDE.md`.

**Out of scope:** the abandon endpoint (RL9, slice 10); any change to what a run start checks; trading or selling cards, which does not exist.

## 8. As built (2027-01-01)
- **Economy:** `RunStarts.cs` (was `RunLocks.cs`): `EconomyAccounts` is the `AccountSchema` only, `RunStarts` answers a run start
  (`ok`, `session_replaced`, `character_locked` in `rpg_economy_run_starts_total`) and the fence. `RunFactsHandler` reads `run.verified` only.
- **Older game builds are not supported** (user, 2027-01-01: no real players yet): update the game with the server.
- **Godot:** `CardAccount.run` lost its `key` parameter (only the 1403 path passed one) and the constants 1403 and 1410. `dust` in the
  console prints a refusal like any other.
- **Godot tests:** `test_card_ui::test_dust_a_card_of_the_loaded_run` (a linked run whose pool holds the card: the normal question, one
  call, the run untouched), `test_a_1403_from_an_older_server_is_a_plain_refusal`, `test_dust_cancel_sends_nothing`.
- **e2e:** `card_run_dust` and `card_ui_run_dust` both play the run to its end and check that every step is Verified. The second continues
  from its local save with `server resume`, not through the menu's Continue button.
  `card_run_payout` (added in review, user 2027-01-01) proves F1's last part: a card is dusted during a run that is certain to win (the
  fixtures' titan), and the boss is still paid. It has its own card catalog over the fixtures (`card_run_payout.card-catalog.json`).
