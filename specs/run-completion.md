# Spec: run-completion (slice 5k): "Waiting for the server…", and a run is verified before the menu

Status: **done (2026-12-12): merged #151 (5k) and #152 (the summary cache's change counter, split out at the user's request), playtested by the user, spec synced to the code 2026-12-12** (section 9); draft and review the same day, all questions answered (section 8) (the first draft's "Run completed!" screen, menu
line and background completion are out, user 2026-12-12; Go offline on the stairs' and the end's waits added the same day; section 8). Roadmap **5k**, added 2026-12-09
(user), taken out of `player-inbox` (its Q2). A small UI slice with one additive contract field. The UI is shown in the
browser demo "Run completion UI demo (5k)" (https://claude.ai/artifact/4iAhUJincDAM3AuJJX7cVq).

## 0. Decisions

| # | Decision | Chosen | Why |
|---|---|---|---|
| R1 | What the pop-up says | **"Waiting for the server…"** for every wait in a run (user, 2026-12-12): the floor seed at the stairs ("Connecting to the server…" today), the previous floor's verification ("Verifying the previous floor…"), the run's end ("Verifying the run…") and the rebuild after a 1103 or a rollback ("Restoring the run from the server…"). **One line, no second line; it never says what the server is doing.** The menu's own waits keep their texts (Starting the run…, Resuming your run…, Go online's Connecting…, the screens' loading texts) | The player only needs to know the game is waiting on the server; verification is the server's business. |
| R2 | Every run end is verified before the menu | **Won or lost**, a server run shows its end screen only once the server says the run is **final** (today only a win waits; a loss shows its end screen at once and uploads its death in the background). The existing run-end screen is unchanged and appears after the wait; its Menu, New run and Save and quit stay blocked until then (`leaving_blocked()` covers a lost run too) | The user's ask: the run is verified before taking you back to the main menu. |
| R3 | What "final" means | **`runs.final_fact` is set** (`verified`: Won, or Lost / Abandoned verified to its last seq; `rejected`). The client reads it as a new field `Final` on `RunSummaryResponse` (3.1), never works it out from `Status`, `VerifiedSeq` and `LastSeq` | The server already has the one rule (`RunFacts.RunVerifiedIfCompleteAsync`), genesis case included; a second copy in GDScript would drift. |
| R4 | A rollback or rejection during the wait | Unchanged: a rollback rebuilds the run from its last verified checkpoint and it plays on (run-verify 2.4, the existing rollback message); `Final = Rejected` stops the run with the existing stopped end screen ("Stopped: the server did not accept the run") | No new UI. **As built:** a run no longer in play (Lost, or past `MaxRollbacks`) cannot be resumed from a rollback, so the server's rollback of a lost run is terminal (`RunAggregator`: Rejected, `final_fact = rejected`); the client stops it as rejected (section 9). |
| R5 | Offline at the end | The run is kept in the local save (its queue, a win's end request, and the end itself); the save is **not** forgotten when a lost run's queue drains, only once the run is final. The player leaves through **Go offline** (R9) or by closing the game | Nothing to play meanwhile; the run must survive either way. |
| R10 | One pop-up, one delay | **Every server wait uses the same connecting pop-up** (as the Collection, Shop, Open packs, Inbox and Challenges loads already do; no new window), and **every wait that offers Go offline shows it after one global setting, `ServerLink.go_offline_after_seconds`, default 15 s** (user, 2026-12-12: about 15 s, or 10; one variable for every server wait). It replaces the pop-up's `give_up_after` (0 s, the account wait only) and the immediate Go offline of Go online's sign-in and the run start, which now wait the same 15 s. **The menu's other waits offer it too** (Q3, user 2026-12-12): Continue (`resume`) and the first loads of the Collection, Open packs, Shop, Inbox and Challenges; there it does what it does today (local mode, back to the main menu). Measured from the start of the newest wait (the pop-up's own timer), not from when the pop-up became visible | One rule the player learns once; a quick answer never shows the button; one place to tune it. |
| R9 | Go offline when a floor or the run ends | **The pop-up offers Go offline on the waits where a floor or the run ends** (user, 2026-12-12): the floor seed at the stairs (`floor/`), the previous floor's verification at the stairs (the same `floor/` wait with another text, as built), and the run's end (`end/`, also when reached from Continue). It shows once the wait has lasted **`go_offline_after_seconds`** (R10). Pressing it **saves the run** (`ServerLink.save()`, the queue, seeds, snapshot and a win's end request), drops the run from memory, switches to local mode for the session (`GameMain.go_offline()`, now allowed from these waits in mode `run`) and returns to the main menu, where a one-button dialog says **"Your run is saved. Continue it when you are back online."** Never offered on the rebuild wait (the save is being replaced) or in battle | The player is never stuck on a spinner, and is told the run is safe. The run plays on from the same save: at the stairs, Continue (offline: the existing "Offline · not synced" Continue) returns to the stairs and their wait; at the end, R6 and R7 finish it. |
| R6 | Next launch: New run | When the save holds a finished run that is not final, **New run warns first**: a confirm dialog **"Your last run is not completed."** with **Continue** and **Cancel**. Continue does what the main menu's Continue does (R7). No way to drop it and start anyway | A new run's start abandons the server's active run (account-session 2.2); an unsent death would end Abandoned instead of Lost. |
| R7 | Next launch: Continue | The main menu's Continue is **enabled for a finished, unfinal run** (subtitle "<run> · floor n · not completed"). It loads the run from the save into the end state, shows **"Waiting for the server…"**, uploads what is left (queue, a win's end), waits until final, then shows the run-end screen as at the end of an online run (R2) | The same wait and screen as an online end; nothing new to learn. |
| R8 | Local mode | Unchanged: the end screen at once | No server. |

**Out of this slice (user, 2026-12-12):** a "Run completed!" screen, any status line on the main menu, completing a run in
the background, and a list of rewards at the end; abandoned runs.

## 1. Purpose & enterprise mapping

Today a won server run waits for the verifier before its end screen, but a lost one shows its end screen at once and uploads
its death in the background; a run that ends while the server can't be reached is never uploaded once the game is closed
(the menu offers only active saves, `GameMain._offline_continue`), and the server's copy stays Active until the next run
start abandons it, so its death, its last floor's facts and its challenges are lost. This slice makes every run end wait
until the server says the run is final, keeps an unsent finished run on disk, and finishes it from Continue (or New run's
warning) on the next launch. The pop-up stops describing what the server does.

Components used: the Godot client (`ServerLink`, `GameMain`, the main menu and class pick's start, the connecting pop-up's
text) and `Rpg.GameServerApi` (the existing `GET /api/v1/runs/{id}`, `GET /runs/current`, `POST /runs/{id}/actions`,
`POST /runs/{id}/end`; Postgres `runs.final_fact`; the Redis run summary cache). No Kafka topic, consumer, endpoint or table
is added; Economy, the Inbox, Challenges and Analytics are untouched (they already react to `RunVerified`).

Mapping: a store-and-forward client (durable local queue, idempotent at-least-once delivery on reconnect) with
read-your-writes on an asynchronous pipeline: the client treats its write as done only when the server's downstream work
(verification) has finished.

## 2. Sequence flow

### 2.1 Online end (won or lost)

```
Godot (run)                              Rpg.GameServerApi                    Postgres / Redis / Kafka
 last battle won / party falls
 ServerLink._complete(run): begin_wait("end/<run>", "Waiting for the server…")  [Go offline: R9]
   drained(): POST /runs/{id}/actions (queued, idempotent by seq)  ──►  steps; status Lost at the death action
   win only: POST /runs/{id}/end {seq, runHash, snapshot, epoch}   ──►  status Verifying (202)
   every poll_seconds (2 s): GET /runs/{id}                        ──►  Redis summary, Postgres on a miss
     Final = Verified → forget_save; run.confirm_end(status) → the run-end screen      (aggregator: final_fact,
     Final = Rejected → forget_save; run.stop_on_server_error(…) → stopped end screen   RunVerified / RunRejected
     final None and a new epoch → rebuild from the checkpoint, play on (R4)            on run.verified)
     no answer → retried with backoff, the wait stays (R5)
```

A loss: `RunController` today ends a lost run at once (`run_ended`). With a link it holds the end like a win (`verify_wins`
becomes `verify_ends`): the state is Lost, the run-end screen waits for `confirm_end`.

### 2.2 Offline at the end, next launch (R5-R7)

```
 end: the wait spins, no answer; the player presses Go offline (R9) or closes the game
 Go offline: ServerLink.save(); link retired; local mode; main menu; dialog "Your run is saved. Continue it when you are back online."
 save: {…, snapshot (status Won/Lost), queue, end (a win), lastAckedSeq}   (kept until final)
 next launch, online or not
 Main menu  ── can_continue(): the save holds a finished run (snapshot Won or Lost); GET /runs/{id} of the save's run
               (or no answer: offline) → Continue enabled, "… · not completed"
 New run    ── the same check → confirm "Your last run is not completed."  [Continue] [Cancel]
 Continue   ── GameMain.continue_completion(): resume the save into the end state (the run's snapshot, no play),
               mode "run", ServerLink._complete(run) as in 2.1 → "Waiting for the server…" → the run-end screen
```

If the server answers with the run already final (another device, an earlier attempt), Continue shows the end screen after
one poll. If it answers 1103 (the server holds other actions), the save is dropped and the run is rebuilt from the server as
today (`_rebuild_after_conflict`); if the server's run is gone (404), Abandoned, or ahead of the save (its `lastSeq` past the
save's), the save is dropped and Continue says "No run to continue" (the existing reason "none").

## 3. Data contracts

### 3.1 `src/Rpg.Contracts/Runs/RunSummary.cs` (additive)

```csharp
/// <summary>Spec run-completion R3: whether the run is final on the server (runs.final_fact). None while it can still change.</summary>
public enum RunFinal { None, Verified, Rejected }

public sealed record RunSummaryResponse(string RunId, RunStatus Status, int CurrentFloor, int LastSeq,
    string RulesetVersion, DateTimeOffset StartedAt, DateTimeOffset? EndedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Epoch = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int VerifiedSeq = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] RunFinal Final = RunFinal.None);
```

Filled by `RunStore` from `runs.final_fact` on every summary read; omitted when `None`, so older clients read the same JSON.
No new endpoint, error code, topic or table.

### 3.2 Redis

**`run:summary:{runId}` must not serve a stale `Final`:** every path that writes `runs.final_fact` (the
aggregator pass, the terminal rollback, the operator reject, both backfills) invalidates the key after its commit.
Redis flushed: Postgres (scenario 4).

**A fill never outlives a write (decision D, user 2026-12-12; its own PR, `fix/summary-cache-race`).** Delete-after-commit
alone leaves a gap: a reader that read Postgres before a commit can fill the key after that commit's delete, and the stale
copy (`Final = None`, or `Active` just before a death) is served for the whole 30 min TTL. One new key per run,
`run:summary-gen:{runId}`, a change counter (TTL 2 h, longer than the summary's, so it is not gone between a read and its fill):
- every delete of a summary bumps its counter in the same Redis transaction (`RunSummaryCache.DeleteAsync`, used by the
  endpoints' `InvalidateAsync` and the verdict path's `VerdictCache.InvalidateRunAsync`);
- a reader notes the counter with the cached value (one `MGET`) before it reads Postgres, and fills only if the counter is
  unchanged (one Lua script: compare and `SET EX`); after a Redis error it does not fill;
- `GET /runs/current` fills only the current-run pointer, not the summary (it learns the run id only from its own read).

The same rule protects every status change, not only the end. Tests `RunSummaryCacheTests`.

### 3.3 Local save

Unchanged schema. A finished run's save is kept until final (R5): `ServerLink._acknowledge` no longer calls `forget_save()`
when a Lost run's queue drains. The snapshot's status (Won / Lost) marks it finished.

### 3.4 Godot

| Piece | Change |
|---|---|
| `ServerLink` | `wait_floor_text`, `wait_verify_text`, `wait_end_text`, `wait_rebuild_text` all "Waiting for the server…" (one `@export var wait_server_text`; the keys kept: `floor/` (the stairs and the previous floor's verification), `end/`, `rebuild/`); `_finish_win` → `_complete(run)` for both outcomes, ending on `Final`; the save kept until final |
| `RunController` | `verify_wins` → `verify_ends`: a linked run holds a loss's end like a win's until `confirm_end` |
| `GameMain` | `leaving_blocked()` for Won and Lost; `can_continue()` enables a finished, unfinal save (reason "", subtitle "… · not completed"); `continue_completion()` (2.2); `pending_completion()` for New run; `go_offline()` also from mode `run` while the newest wait is `floor/` or `end/` (saves first, then the menu and `show_problem(saved_offline_text)`, an `@export`) |
| `ServerLink` | `static var go_offline_after_seconds: float = 15.0` (R10), the one delay; the dev console's `server go-offline-after [seconds]` reads and sets it (dev-tools parity); tests set it to 0 |
| `connecting_popup.gd` (user folder, **asked before editing**) | `_offers_go_offline_now()`: the waits that offer Go offline (on the menu and its screens: Go online, the run start, Continue's `resume`, an account action, and the first loads `cards.collection`, `cards.packs`, `cards.shop`, `inbox.screen`, `challenges.screen` (Q3); in mode `run`: R9's `floor/` and `end/`) offer it once the wait has lasted `ServerLink.go_offline_after_seconds`; the `give_up_after` export is removed (R10) |
| `main_menu.gd` (user folder, **asked before editing**) | New run: when `pending_completion()`, the confirm of R6 (texts as `@export`s) before the class pick; Continue → `continue_completion()` for such a save |
| `class_pick.gd` (user folder, **asked before editing**) | `lock_in` refuses to start over a pending completion (the same confirm), so no path abandons it |

## 4. Failure modes

| # | Case | Behaviour | Test |
|---|---|---|---|
| F1 | Closed during the wait | The save keeps the run; next launch: Continue / New run's warning (R6, R7) | Godot `test_completion_after_restart` |
| F2 | The death or the end sent twice (lost answer, restart) | Idempotent by seq and by the end's repeat rule (server-authority 2.2, 2.3): one `Lost`, one `Verifying` (**scenario 1**) | Existing upload and end tests (server side); **open:** the client-side `test_completion_resends_once` was not written |
| F3 | Kafka down at the end (**scenario 3**) | Steps commit, jobs wait in the outbox; the player waits on "Waiting for the server…"; once Kafka is back the run becomes final once and the end screen shows | e2e `completion_kafka_down` |
| F4 | Redis flushed (**scenario 4**) | `Final` read from Postgres | .NET `RunSummary_Final_FromPostgres_WhenRedisFlushed` |
| F5 | A stale `Final` in the cache | Every `final_fact` write deletes the key; a fill that read before a write is refused (3.2, decision D) | .NET `RunSummary_Final_LostBeforeAnyUpload_NotStale_AfterAggregatorFinalizes`, `…NotStale_AfterOperatorReject`; `RunSummaryCacheTests.RunSummary_AFillThatReadBeforeAWrite_IsNeverCached` |
| F6 | Tampered log (**scenario 5**) | A step 2002 rolls back a run in play (it plays on); a lost run's rollback is terminal: `Final = Rejected` and the stopped end screen | Godot `test_a_rejected_run_stops`, `test_a_terminal_rollback_at_the_end_stops_as_rejected`, `test_final_is_read_before_the_epoch`; e2e `completion_tamper` |
| F7 | New run with a pending run | The warning; Cancel starts nothing; the old run is never abandoned | Godot `test_new_run_warns_on_pending_completion`, `test_class_pick_refuses_over_pending` (in `test_class_pick`) |
| F8 | 1103 on Continue | Rebuilt from the server as today | Godot `test_completion_conflict` |
| F9 | Lost before any upload (genesis) | `Final` Verified from the genesis step | .NET `RunSummary_Final_LostBeforeAnyUpload_NotStale_AfterAggregatorFinalizes` |
| F11 | Go offline at the stairs or the end | The save is written before the run leaves memory; Continue resumes it (offline at the stairs it plays up to the same wait; at the end R7). The server keeps the run Active or Verifying; nothing is abandoned | Godot `test_go_offline_from_a_run_wait_saves`; e2e `completion_relaunch` uses Go offline instead of killing the game |
| F10 | Server without `Final` (older build) | A win completes on status `Won` as today; a loss waits until `Final` and so stays on the wait: **deploy the server first** | Godot `test_win_waits_for_verdict` (`test_run_authority`: a win polled to `Won` with no `final`) |
| F12 | A new run replaces one still in its end wait (dev console and e2e scripts; the menu blocks leaving during the wait) | The old wait lets go without an error, its polls stop, and the new run's end waits as usual | Godot `test_a_run_replaced_during_its_end_wait_lets_go` |

Replay mismatches stay verdicts (2002 in the step verdict, then a rollback or rejection), never an HTTP status. Scenarios 1,
3, 4 and 5 are exercised; 2, 6 and 7 are not touched.

## 5. Observability

| Metric | Type | Labels | What |
|---|---|---|---|
| `rpg_run_final_delay_seconds` (new, `rpg.run_final_delay`; **open:** its Grafana panel, slice 6) | histogram | `final` (`verified`, `rejected`), `status` (`won`, `lost`, `abandoned`, `rejected`: the run's status at the claim; a rejected run keeps no outcome) | How long players wait at the end, once per run, on the claim that set `final_fact` (live path only; the backfills are not counted). **From** (user, 2026-12-12): Won and Lost, when the server received the run's last action (a win's end, a loss's death; a win's `ended_at` is set only when it becomes Won, which would read 0 s); Abandoned and Rejected, `runs.ended_at`. p50/p95 panel beside the stairs gate |
| `rpg.runs_awaiting_final_fact` (existing gauge) | gauge | | Runs ended, not final |
| `rpg.run_action_upload_lag` (existing) | histogram | | Finished runs uploaded on a later launch arrive late |

No ids as labels.

## 6. Test plan

**.NET** (`tests/Rpg.GameServerApi.Tests`): `Final` for Active, Verifying, Won, Lost with the tail pending, Lost verified,
Lost before any upload, Abandoned verified, Rejected by the verifier and by an operator; F4, F5, F9; the histogram once per
run. `tests/Rpg.Contracts.Tests`: the `RunSummaryResponse` golden with and without `Final`.

**Godot** (fake bridge, `tests/game/test_run_completion.gd`): every run wait's text is "Waiting for the server…" and the
menu's are unchanged; a loss waits until `Final`, then the run-end screen (and `test_win_waits_for_verdict` updated to
`Final`); Menu and Save and quit refused during the wait; no answer keeps the wait and the save; Go offline offered on
`floor/`, `verify/` and `end/` and not on `rebuild/` or in battle; for every wait that offers it, not before
`go_offline_after_seconds` and at it (R10; `test_connecting_popup` updated: Go online, the start and the account wait no longer
offer it at once; `resume` and every screen's first-load key offer it after the delay), and pressing it saves, goes to local mode, the menu and the
dialog, after which Continue offers the run (stairs: "Offline · not synced"; end: "not completed"); F1, F2, F6-F8, F10, F11;
Continue's subtitle and enablement for a pending save, online and offline.

**e2e** (`tools/e2e.sh`, targeted): `completion_lost` (a loss online: the end screen only after `Final`),
`completion_relaunch` (the API stopped before the death, the game closed, relaunched online: New run warns, Continue
completes), `completion_kafka_down` (F3), `completion_tamper` (F6). As built, no `verify_*` scenario waited for the old texts;
`offline_stairs` (which waited for "Connecting") waits for "Waiting".

**Console (dev-tools parity):** `server completion` (whether a finished run is pending, its run id, seconds waited);
`continue` runs R7; `ui press Continue` / `ui press Cancel` answer R6's dialog.

## 7. Delivery

One PR, `feat/run-completion`: the contract field, its reads and invalidations, the metric, the Godot changes and tests, the
e2e scenarios. **As built: two PRs** (user, 2026-12-12): #152 `fix/summary-cache-race` (3.2's change counter, which protects every
status change, not only the end) and #151 on top of it (the rest). Deploy the API before the client (F10). Then the user's playtest, then `/sync-spec` (card-collection 3.6 gains
losses; the roadmap's 5k entry is rewritten to this scope).

## 8. Questions

| # | Question | Proposal |
|---|---|---|
| Q1 | At the end with no server, how does the player leave? | **Answered (user, 2026-12-12): Go offline on the stairs' and the end's waits (R9)**, back to the menu in offline mode with the run saved |
| Q2 | Should the rebuild text ("Restoring the run from the server…") also become "Waiting for the server…"? | **Answered (user, 2026-12-12): yes** (R1) |
| Q3 | Should the screens' first loads and Continue offer Go offline too? | **Answered (user, 2026-12-12): yes**, after the same `go_offline_after_seconds` (R10) |

The first draft's questions (a "Run completed!" screen, rewards on it, background completion, the menu line, Go offline on
more waits) were answered by cutting them, user 2026-12-12.

## 9. As built (merged #151 and #152, 2026-12-12)

**Server (.NET).** `RunSummaryResponse.Final` (`RunFinal`; golden `run-summary-final.json`), read by `RunStore` from
`final_fact`. The cache race of 3.2 is closed by a change counter (decision D, the user's choice over not caching ended runs):
`run:summary-gen:{runId}` (2 h TTL), bumped in the same Redis transaction that deletes the summary
(`RunSummaryCache.DeleteAsync`, used by `InvalidateAsync` and `VerdictCache.InvalidateRunAsync`); a read takes the summary and
the counter in one `MGET` before Postgres, and a fill is a Lua compare-and-`SET EX` that writes only if the counter is
unchanged. `GET /runs/current` fills only its pointer. The two backfills invalidate after their commit. The metric
`rpg.run_final_delay` (s; `final`, `status` incl. `rejected`) is recorded once per run on the live path only, from the
last action's receipt (Won, Lost) or `ended_at` (Abandoned, Rejected). Tests `RunCompletionTests` (6; the race test is `RunSummaryCacheTests`, in its own PR).

**Godot.**
| Piece | As built |
|---|---|
| `ServerLink` | `wait_server_text` (an `@export`) on the floor, verify, end and rebuild keys; `_complete(run)` (one per run, `_completing`; released before a rollback's rebuild) drains, sends a win's end, polls `GET /runs/{id}` and reads `final` **before** the epoch (a terminal rollback brings both); `final = None` and a new epoch rebuilds; F10: `Won` without `final` is Verified. `rejected_text` (an `@export`) stops a rejected run; a rebuild whose resume answers 1101 (the rollback was terminal) stops the same way. The save is kept until final (`_acknowledge` no longer forgets it). `resume_completion()`, `save_finished()`, `newest_wait_seconds()` (wall clock, per key; a new text keeps the start), `static var go_offline_after_seconds = 15.0` |
| Rollback toast | `ServerLink.rollback_text` is "Your run was restored from the server" (was "…rolled your run back to its last verified checkpoint"; user 2026-12-12: verification is hidden from the player) |
| `RunController` | `verify_ends`: a loss's end is held like a win's (`run_verifying({})` after the commit); the "Verifying run…" toast is gone (the pop-up says it) |
| `GameMain` | `leaving_blocked()` for Won and Lost (its text: "Waiting for the server…", user 2026-12-12: verification is hidden from the player); `go_offline_offered()` (the menu waits of R10/Q3, the account wait by its reconnect time, the run's `floor/` and `end/` keys; never `rebuild/`); `go_offline()` from those run waits saves, then the menu and `saved_offline_text`; `can_continue()` offers a finished save ("… · not completed", online and offline) and drops one the server no longer has (404), abandoned, or behind its log; a run that became final meanwhile is still offered and ends after one poll; `pending_completion()`, `offer_pending_completion()` (R6's confirm, texts as `@export`s), `continue_completion()` |
| `UIPushButton` | `before_open` (a Callable the owning screen sets; New run asks `offer_pending_completion`), guarded against a second press |
| `connecting_popup.gd`, `main_menu.gd`, `class_pick.gd` (user folders) | the pop-up asks `GameMain.go_offline_offered()` (`give_up_after` removed); New run's `before_open`; Continue → `continue_completion()`; Lock in refuses over a pending run |
| Console | `server go-offline-after [s]`, `server completion`, `continue`; `server go-offline` in a run's wait; `server go-online` relinks the link `go-offline` dropped when the Settings have no url (a harness link) |

Tests: `tests/game/test_run_completion.gd` (17, incl. F8 `test_completion_conflict`: a real loss played offline, its death refused with 1103 on Continue, rebuilt from the server's log, still Lost, ended once), `test_class_pick` (`test_class_pick_refuses_over_pending`, F7), `test_cards` (Continue for a finished save), `test_ui_feedback`,
`test_server_mode`, `test_run_authority`; the suite defaults the delay to 0 (`run_tests.gd`, `TestCase.after_each`). e2e:
`completion_lost`, `completion_relaunch` (Go offline, then `server go-online` and `continue`), `completion_tamper` (terminal:
stopped as rejected), `completion_kafka_down` (alone); `offline_stairs` waits for "Waiting".

**Open after the sync (2026-12-12):** the Grafana panel for `rpg_run_final_delay_seconds` (slice 6); tests not written:
F2's client-side resend (`test_completion_resends_once`), the account wait's Go offline after its reconnect time
(`test_connecting_popup` still runs with the delay at 0), Go offline never in battle (no wait that offers it happens in one),
Save and quit refused during a loss's wait (only Menu is tested), and the rebuild wait's text.
