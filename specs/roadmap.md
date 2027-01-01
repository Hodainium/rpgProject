# Roadmap: slices and design breaks

Agreed 2026-10-14. This is the build order. Each slice gets its own `specs/<slice>.md` via `/spec` before any code.
Cycle per slice: `/spec` → `/implement` → commit `feat:` → `/sync-spec` → commit `spec:`.

## Next up
The build order from here (user, 2026-11-29; reordered 2026-12-06 and 2026-12-12). The table below is sorted by slice number, not by this order.
1. **7e2 `remove-run-lock`**
2. **7e `read-optimization`** (PR 7, the last one)
3. **8b `leaderboards`**
4. **8 `load-and-chaos`**
5. **9 `ruleset-versioning`**
6. **10 `cleanup`**

Done since the last reorder: 4l `daily-challenges` (#161), 7 `live-dashboard` (#163, #164, follow-ups #165-#169), 7b
`data-retention` (#175, #176, #178, #179), 7b2 `apache-kafka` (#183), 7b3 `topic-ids` (#186), 7b4 `api-gateway` (#189, #190), 7c `data-lake` (#196, #198, #199) and
7d `tiered-storage` (#202, #203, #204).
Withdrawn: 7a `email-login` (2026-12-14, `specs/email-login.md` section W).

(User, 2026-12-12, after 5k.) Design for 1: `specs/observability.md`, reviewed 2026-12-12, ready for `/implement`. Built and **awaiting the user's playtest**, any time alongside:
1f4 `event-items`, 5f `upload-compression`, 5h `item-power`, 5i `level-cap`, 5j `second-pack`, 5j2 `descent-lifebinder`.
**Claude keeps this list current:** when a slice is done, remove it; when the order changes, change it here and in the
change log together.

## Where we are
| Slice | Status | Date |
|---|---|---|
| 0. `project-skeleton` | ✅ Done | 2026-10-19 |
| 1. `combat-replay-core` | ✅ Done | 2026-10-19 |
| 1b. `game-skeleton` | ✅ Done | 2026-10-19 |
| 1c. `dev-tools` | ✅ Done (spec synced; remaining work listed in `specs/dev-tools.md`) | 2026-10-20 |
| 1c2. `item-pass` | ✅ Done (spec synced; known test gaps listed in `specs/item-pass.md` 6) | 2026-10-20 |
| 1c3. `animation-sets` | ✅ Done (spec synced; `uid://` test for `view` still to add, `specs/animation-sets.md` 6) | 2026-10-21 |
| 1c4. `ult-interrupts` | ✅ Done (spec synced; one known test gap in `specs/ult-interrupts.md` 6) | 2026-10-21 |
| 1c4b. `atomic-battles` | ✅ Done | 2026-10-22 |
| 1c5. `content-pass` | ✅ Done (2026-10-25) | 2026-10-22 |
| 1d. `playable-demo` | 🔨 Implementing (A–C6 done: tools, the ten-floor Descent, 11 classes, XP and rest; smart 4-member 35.33% (2026-10-27); D screens done; D2 `ui-framework` (Lyra-style UI) done; D3 `gameplay-messages` (Lyra-style message bus) done; E Windows export done (player, dev and full builds, release check); next the design break: your tuning on the smart 4-member report, then F `/sync-spec`) | 2026-10-26 |
| 1e. `auto-battle` | ✅ Done (`AutoPolicy` as the player's Auto, `Ability.Role.*` tags incl. RestoreMP, battle panel and Settings; smart 4-member 35.33%; small follow-ups in the spec) | 2026-10-27 |
| 1f. `ff7-ui` | ✅ Done (spec synced; FF7 theme on every screen, battle HUD, toasts and battle feed, exploration HUD and map views, Equipment/Armor/Use/Status screens, Block and Basic tags, descriptions; 389 Godot tests; smart 4-member 35.33%; small follow-ups in the spec's section 6) | 2026-10-27 |
| 1f2. `keys-and-gear` | ✅ Done (spec synced; smart 4-member 33.33%; keyed golden and follow-ups done; keys as a second currency that opens item rooms and shops, the Accessory and Weapon slots with new pieces, one logged swap action for gear and a logged move for use items, Field / Battle usage tags on abilities, a room-reveal item that shows unexplored event rooms on the map) | |
| 1f3. `skill-points` | ✅ Done (spec synced; smart 4-member 31.8% on the 600 balance seeds, sound parties 38.9%, about 3 basics per ability, 0 turn limits; MP is Skill Points: SP from basic attacks per class, +7% a level, costs at 2.5× through the cost pass, SP items; level skills with ranks and passives, enemy levels and secret skills; turn limit 500 as a loss; soft enrage on bosses; the death map, pair and boss analysis, `BattleLog`) | |
| 1f4. `event-items` | 🔨 Implemented, awaiting playtest (who gets an item from an event or a chest: `GiveItem.recipient` FIRST/RANDOM/CHOOSE, chests always CHOOSE, the logged `give_to` and the Give to panel; item toasts for every gift) | 2026-10-27 |
| 1f5. `playtest-fixes` | 🔨 Ongoing, stays open (small UI and game adjustments from playtesting, one numbered entry each; was `ui-fixes`: menu frame, battle HUD panels, run toasts, feed lines, party strip; B16–B22 battle pacing merged 2026-11-14 (PR #45): spins, passives and blinks, the 1× / 2× / 3× pace, a battle in its own room, no phantom numbers after a battle; open: B15, the Weak!/Resist label overlap) | 2026-11-14 |
| 2. `run-checkout` | ✅ Done (spec synced; `server-authority` Part A: runs and HMAC floor seeds from the server, the Redis run cache with Postgres fallback (scenario 4), the ruleset version stamped at export, the client's seed source with local mode byte-identical; checked end to end by `tools/e2e.sh`) | 2026-10-27 |
| 2b. `run-authority` | ✅ Done (spec synced; `server-authority` Part B: bearer dev tokens, the action log uploaded in ordered idempotent batches with checkpoint snapshots and battle sessions, the stairs and win gates, local saves and resume from the save or the server's log, presence and the Lua rate limiter; seven `tools/e2e.sh` scenarios; remaining: a manual windowed playthrough of the demo against the dev server) | 2026-10-27 |
| 3. `battle-verify` | ✅ Done (server half: contracts, migration 0003, jobs on RabbitMQ, the reconciler, the verifier worker with retry tiers and DLQ, the verdict endpoint, caches, metrics, Grafana panels; Godot half: `server verdict`, `wait verdict`, the e2e worker/tamper steps and five `verify_*` scenarios, the Linux image check (18 goldens identical on Linux and Windows); open items in `specs/battle-verify.md` section 8: a malformed replay request is retried and never rejected (fix planned in slice 4a); a killed worker's lock delay (removal planned in slice 4)) | 2026-11-02 |
| 4. `settlement-outbox` | ✅ Done (spec synced; one outbox for RabbitMQ jobs and Redpanda events with a relay, exactly-once boss settlement in the verdict transaction behind three gates, the wallet and `GET /wallet`, `BattleFacts` from the Godot replay, `lock:battle` and the sweeper removed; 257 .NET, 539 Godot, 14 e2e scenarios; open: trace continuity through the outbox, retention, pending gems in 4a) | 2026-11-03 |
| 4d. `economy-challenges` | ✅ Done (a reward per challenge id paid once per cycle, no tiers (a score band is independent stars), weekly ISO-week cycles from battle time, event expiry, manual resets for everyone or one player, a Development clock offset, data-driven challenge conditions and stars in Godot content; 377 .NET, 558 Godot, e2e `reward_challenge`, `reward_stars`, `reward_clock_offset`, `reward_reset`) | 2026-11-06 |
| 4c. `economy-rewards` | ✅ Done (commit f501e4e; spec `specs/economy-rewards.md`): per-boss reward rules in a server-owned table, the economy boundary (Godot run inventory vs account economy), admin endpoint and console command, and trace continuity through the outbox | |
| 4a. `run-verify` | ✅ Done (spec synced; steps cut at the claimed snapshots with a genesis anchor the server builds at run start, a worker pool replaying each step in headless Godot with a battle simulated once, the fan-in aggregator (verified prefix, links, floors, win, rollback with epoch, `MaxRollbacks`), the stairs gate 1107 and epoch gate 1108, pending gems claimed at release, the floor read model, run hash `run-v2` covering everything that decides play; the per-battle worker is removed; 416 .NET, 582 Godot, the e2e scenarios and the Linux golden check pass; open: routing by ruleset (9), retention (7b)) | 2026-11-08 |
| 4e. `player-inbox` | ✅ Done (merged 2026-12-09: backend #134, Godot #135, the claim splash #136, a dismissable "REWARDS RECEIVED" window after a paid claim, and the claim follow-up every 0.3 s). Built 2026-12-09 in two PRs (backend `feat/inbox-backend`, then Godot `feat/player-inbox-godot`): the `Rpg.Inbox` service, Economy's gifts and claim, `InboxProxy`, the main-menu prompts (`UINoticeQueue`), the Inbox button and the mailbox; reviewed against the user's design points (prompt versions, mail paging, idempotent prompts, the data the Inbox owns); e2e `inbox_rewards`, `inbox_gift`, `inbox_down`, `inbox_kafka_down` pass (`tools/e2e.sh` `#! inbox`); playtested 2026-12-09 (Delete after a claim follows the claim; a claim splash, a window the player dismisses, is a small follow-up PR, user 2026-12-09); to ship as two PRs (backend, then Godot; user 2026-12-09). Spec rewritten 2026-12-09 (`specs/player-inbox.md`): its own service `Rpg.Inbox` on :5500 with its own Postgres, consuming `economy.facts`: challenge rewards become main-menu prompts (one pipeline, 4j's too; gems already granted, never in the mailbox), operator gifts become mail in a Honkai-style mailbox whose gems Economy holds until the player claims them; an "Inbox (n)" button (demo "Player Inbox UI demo (4e)"); **built after 4h, before 4j** (user, 2026-12-09). Was: spec written 2026-11-21 (the verifier wrote messages in the paying transaction), moved after 4b as a Kafka consumer (2026-11-29), after 4j (2026-12-05/06) | 2026-11-21 |
| 4g. `drop-kafka` | ✅ Done, merged 2026-11-29 (PR #100) (`specs/drop-kafka.md`; Redpanda, `Confluent.Kafka` and the 18 domain events removed, the outbox carries only verification jobs, `run_rollbacks` and the void columns hold what only the events held, migration 0014 backfills them; acceptance scenario 3 is now "RabbitMQ down", .NET `RabbitDown_JobsDrainInOrderWhenItReturns` and e2e `outbox_rabbit_down`) | 2026-11-29 |
| 4i. `kafka-jobs` | ✅ Done (merged PR #107 2026-12-01; `specs/kafka-jobs.md`; verification jobs on Kafka (Redpanda): `verify.steps` keyed `runId:stepNo` over 64 partitions, retry topics held by the worker's `RetryRelay`, `verify.steps.dlq`, the offset committed after the Postgres commit, the stale-step sweeper, migration 0015; RabbitMQ removed; acceptance scenario 3 is now "Kafka down during uploads", e2e `outbox_kafka_down`; the load-test baseline is part of it, its tools `tools/load_baseline.sh` and `tools/load_report.py` built, its numbers measured 2026-11-30 (5.4): about 7 % lower throughput than RabbitMQ at 2 slots, verdict time better at the median) (spec drafted 2026-11-29; added 2026-11-29, user, on a mentor's advice: Kafka in, RabbitMQ out; the verification jobs' transport swapped and nothing else, measured against the load-test baseline; after the baseline, before 4f, `specs/design/target-architecture.md`) | 2026-11-29 |
| 4b. `game-analytics` | 🔨 PR 1 merged 2026-12-05 (#112: the Runs side, run facts on three topics through the outbox; section 9 of the spec); PR 2 merged 2026-12-06 (#115: the `Rpg.Analytics` service, its database, views, read API; section 10; with its Godot step: the captured golden stream, e2e scenario `analytics`, the digest test; Runs fixes #113, #114: a death's end is now verified); PR 3 built 2026-12-06 (`feat/game-analytics-boards`: Redis leaderboards and `player_streaks`, the throttled backfill, Redpanda Console; section 11), then `/sync-spec`. Spec written 2026-12-05 (`specs/game-analytics.md`; its own service `Rpg.Analytics` and Postgres container, three fact topics (`run.actions`, `run.facts`, `run.verified`), verified leaderboards and streaks, review flags, a throttled backfill; built in three PRs: Runs facts, the service, boards and backfill) | 2026-12-05 |
| 4j. `challenges` | ✅ Done (2026-12-12): Part A, the backend (`Rpg.Challenges`, Economy's grants, the Inbox's challenge prompts, the Godot facts, catalog types, export and console, e2e `#! challenges`; spec section 12), merged #140; Part B, the Challenges screen (spec section 13; no NEW mark, user 2026-12-10), merged #141; the e2e interrupt cleanup #144; spec synced 2026-12-12, open: its Grafana row (slice 6). Seen in demo windows, no separate playtest. 📝 Spec written 2026-12-06, revised 2026-12-09 against what 4h built (spec section 9: 16xx codes and 1501, the per-path proxy, Economy's grant consumer with its own parked table, `GemsCredited` and the settlement pause, cap `EconomyGrants:MaxAmount`, opt-in e2e, a rejected run's verified prefix counts) (`specs/challenges.md`; its own service `Rpg.Challenges` on :5300 with its own Postgres, counting `run.verified`, publishing `challenge.facts`, paid by Economy's grant consumer; UI approved from the browser demo; tabs Weekly · Kills · Bosses · Completions, Isaac-style prompts on the main menu) (added 2026-12-05, user; after 4h, before 4e, user 2026-12-06; **after 4e**, user 2026-12-09: prompts through the inbox) | 2026-12-05 |
| 4h. `economy-split` | ✅ Done (all six PRs merged, #122-#130; the 0024 cleanup #131). PR 1 (shared hosting) merged #122; PR 2 (stateless verifiers: the input endpoint, `verify.verdicts`, Kafka transactions, `rpg-verifier`) merged #123; PR 3 (payouts from `run.verified`, one final fact per run, the operator reject, migration 0021) merged #124; PR 4a (the Economy service alone) merged #125; PR 4b (the cutover: proxy, run-start and fence calls with a breaker, the API's economy code removed, one run lock per run, the Godot dust block and 503 wait, the admin gem grant, e2e `economy_split` / `economy_down`) merged #126; PR 5 (`economy.facts` through Economy's own outbox) merged #127; PR 6 (the contract step: Runs' migration 0023 drops the economy tables; the load measurement; docs) merged #129, its measurement #130. 📝 Spec written 2026-12-06 (`specs/economy-split.md`; six PRs: shared hosting, stateless verifiers with `verify.verdicts`, payouts from `run.verified` and one final fact per run, the `Rpg.EconomyApi` service on :5400 with its own Postgres and a synchronous run start, `economy.facts`, the contract step and measurement). Was: ⬜ Not started (added 2026-11-29, user: Economy as its own service and database, payouts from run facts, economy facts on Kafka, stateless verifier workers with `verify.verdicts`; **2026-12-06 (user): built next, whole, before 4j and 4e; also takes the shared consumer host and outbox relay (spec `challenges` J14)**; `specs/design/target-architecture.md`) | 2026-11-29 |
| 4k. `analytics-economy` | ✅ Done (merged 2026-12-12, #147; the two consumers, migration 0004, the seven areas, e2e `analytics_economy`; spec section 9). Spec accepted 2026-12-12 (`specs/analytics-economy.md`; added 2026-12-06, user: Analytics' consumer of `economy.facts` and `challenge.facts` for pack, dust, gem, challenge and gift figures; Economy's grant fact gets its tier as a field, AE12) | 2026-12-12 |
| 4l. `daily-challenges` | ✅ Done (merged 2026-12-13, #161; 25-entry pool, the user's OK; build notes: spec section 9). 📝 Spec written 2026-12-13 (`specs/daily-challenges.md`: dailies mirror weeklies exactly (draw, day pin, the Inbox's `daily` flag, a Daily tab first); a 22-entry pool counted from Lyra-style `Stat.*` run stats the verifier reports on `ActionVerified.Stats`; `standard` 100 gems; no chapter dailies). Was: ⬜ Not started (user, 2026-12-13): **3 daily challenges a day, the same for everyone**, drawn from a pool such as collect 10 keys, collect 50 coins, buy 3 items in a shop, defeat 3 bosses, defeat 20 enemies, win 10 battles, complete a challenge room, use 3 keys, obtain 5 items, obtain 5 armor pieces. Extends 4j `challenges`: a `daily` cycle and pool beside the weekly one (the same hash draw over the day's key); most counts are not in the verified run facts yet, so Godot reports them in its facts. Spec first | |
| 5. `card-collection` | ✅ Done (spec synced; the account's cards on the server: catalog, packs with Epic / Legendary / Mythic pity and a Rare guarantee, dust and craft, the run lock, the run's item pool as a verified input, `POST /runs/{id}/abandon`; Godot: the pool in the run hash and steps, card tags on all 160 demo cards, core-set proposal, console commands, run-end gate; no Vault pool; 535 .NET, 626 Godot, 5 card e2e scenarios; not built: the Grafana row; the screens are 5b, the numbers 5c) | 2026-11-09 |
| 5a. `vfx-framework` | ✅ Done, accepted by the user 2026-11-15 (`specs/vfx-framework.md`; data-driven FX in 2D, 3D and hybrid, the GodotGAS cue bridge, the hybrid stage, a shader library, a proof set of 12 effects, dev tools, the gallery; built on by 5a2 `vfx-content-pass` and 5a3 `vfx-stencil`) | 2026-11-15 |
| 5a2. `vfx-content-pass` | ✅ Built 2026-11-09 (effects for hits, DoTs, controls, stat statuses, heals, revives, 24 ultimates, battle moments and damage numbers; open for playtest fixes) | `specs/vfx-content-pass.md` |
| 5a3. `vfx-stencil` | ✅ Done (PRs #21, #22, #23, #24; `specs/vfx-stencil.md`, reusable reference `specs/design/stencil-over-own-unit.md`): stencil replaces the depth bias, each unit stamps its battle position's value, effects draw over their own unit in two passes (OWN, OTHER) through `FxStencilMaterial`, the shader copies are prepared at boot, run start and battle start; the leak went from 270 to 6 pixels at equal GPU time and the first-battle hitch is gone (user playtest 2026-11-12). Open items in the spec. | 2026-11-12 |
| 5a4. `cube-style` | ✅ Done 2026-11-15 (`specs/cube-style.md`, an art experiment in rounds with user gates; round 1, the stage moods, done (PR #26); round 2, attachments as data, done; round 4, the roll-out: Sets P, 1, 2, 3, 4, 5, the party pass and the floor-1 refresh done and merged 2026-11-13 (PRs #34-#41); Sets 4b and 5b (the 12 `route-enemies` enemies) merged 2026-11-13 (PR #42); Set K (keys, armor icons, chests), the last set, approved 2026-11-14 (PR #47); the Lich redesign, the last item, approved 2026-11-15 (a royal mantle with a spiked collar, a skull face, an iron crown, a bone staff, soul wisps)) | 2026-11-15 |
| 5a4b. `route-enemies` | ✅ Done, playtested 2026-11-14 (`specs/route-enemies.md`; one elite and two regulars more on each ending-route chapter, 12 encounters, drops obey the card pool; smart 4-member 31.3% → 29.3%; merged in PR #43, looks in cube-style Sets 4b and 5b; open: the gate has never run with a card pool, so replaced drops are unmeasured) | 2026-11-14 |
| 5a4c. `food-items` | ✅ Done, playtested 2026-11-14 (`specs/food-items.md`, synced; food becomes passive: the holder heals on pickup and keeps a max HP or max SP bonus; the player chooses who gets every drop (the last boss drops nothing; encounter rewards may be CHOOSE); smart 4-member 29.3% → 31.0%; merged in PR #44; open: `GiveItem` / `RemoveItem` inside an item hook ignore the holder (the Mystery Box), older code) | 2026-11-14 |
| 5a5. `floor-chests` | ✅ Done, playtested 2026-11-15 (smart 4-member 31.0% → 31.3%); spec written 2026-11-14 (`specs/floor-chests.md`; a chest stays in its room and opens there like a shop, its items and armor pop out onto the floor as pickups beside the open chest; the map tints rooms with something left in them; reviewed and decided 2026-11-14) | |
| 5e. `audio-pass` | ✅ Done, playtested 2026-11-15 (`specs/audio-pass.md`; one balanced sound bank from the EasyRPG RTP sounds (credited), Pixel Combat and Retro Menu FX, Retro Anime for two ults; every move, status, battle moment, menu and run event sounds; Master / Effects / Interface sliders; `CREDITS.md` and a Credits screen) | 2026-11-15 |
| 5b0. `pack-shop` | ✅ Built 2026-11-15, on `feat/pack-shop` (`specs/pack-shop.md`; packs bought in a shop and owned unopened, open spends an owned pack, 5 cards per pack, one openability rule, retire with a refund settled at login (no polling; unpriced packs held for a support check), Postgres down = 503 at login; console `packs buy`; 595 .NET, 932 Godot, the four card e2e scenarios) | 2026-11-15 |
| 5b1. `account-session` | ✅ Built 2026-11-18, on `feat/account-session` (`specs/account-session.md`; the login session and the account version fence every account change: buy, open, dust, craft, refunds, the run abandon and the run start; 409 1412 / 1413; `wallets.account_version`; the Shop's gate, Use it here and Go online; 616 .NET, 970 Godot, e2e `account_session_fence`) | 2026-11-18 |
| 5b. `card-ui` | 📝 Spec written 2026-11-15 (`specs/card-ui.md`; screens to the approved browser prototype in `specs/design/card-ui-prototype/`; card faces A and B both built, picked in the engine; game-icons item art, prerendered cube portraits; after 5b0) | 2026-11-15 |
| 5b2. `item-cards` | ✅ Built 2026-11-21 on `feat/item-cards` (`specs/item-cards.md`, synced; every floor item is its own spinning Grimoire card at 0.7 with a rarity rim and one tiered aura `fx.item_aura` (motes, a glow pool, sparks from Epic, ribbons at Legendary, corrupted magenta), shared with armor; name-and-price labels for cards, keys and armor alike, kept above their pickup on screen; keys x1.2 and armor x1.3 game-wide; floor faces baked into mipmapped textures; picked in two live gates (concepts A-F, sizes, labels, auras; no drop flash); Godot 1109, .NET 616) | 2026-11-21 |
| 5b4. `class-pick` | ✅ Built, playtested and spec synced 2026-11-19 on `feat/class-pick` (`specs/class-pick.md`; Part 1 the Arcanist and Plaguewright looks and 4K portraits, merged #68; Part 2 the Mewgenics-style class pick: a live 3D turntable of the cubes (only the arrows turn it, oval ring, cubes shrink away at the back, floor effects hold still), the class card as two stacked windows, portrait party slots, six developer presets, unowned classes greyed with a lock over the one in front (card-ui 2.6); effects ignore fog framework-wide; the run picker and seed moved to the dev `runsetup`; e2e `class_pick_locked`) | 2026-11-19 |
| 5b5. `ui-feedback` | ✅ Done, playtested 2026-11-20, merged in PR #75 (spec synced; `specs/ui-feedback.md`; no white message line: a refusal flashes the widget it is about (SP bar, equipment slot, Gold and Keys counters, room tile, stairs, member rows, battle command and target), rare problems are one-button dialogs, dev text goes to the dev console; all 27 messages decided one by one with the user; next after 5b4, before 5b2) | 2026-11-19 |
| 5b3. `floor-rooms` | ✅ Built and playtested 2026-11-21 on `feat/floor-rooms` (`specs/floor-rooms.md`; map icons for both rooms, the room kept in battle between waves; open: room props and the wave toast; challenge rooms with three waves, armories, items-only item rooms, floors growing +2 rooms per depth to 25; Godot 1125, .NET 619; added 2026-11-15: bigger floors, a challenge room (three waves, an item reward), an armory (armor or a weapon) on every floor, item rooms give items only; before 5c) | 2026-11-15 |
| 5g. `bot-play` | ✅ Done (built 2026-11-22, measured and merged 2026-11-23, PR #89; spec section 8: smart 12.33% → 16.83%, the baseline for 5h; open tuning, after 5h and 5i: `altar_floor`, spec section 7) (spec written 2026-11-22: `specs/bot-play.md`; the run bots explore by what a floor can hold (full on loot floors, straight to the boss otherwise, challenge rooms found on the way), `Unit.Role.*` / `Item.Fit.*` / `Item.Grants.*` tags with live roles, party-aware placement (survival spreads, damage may stack on a carry), gear always worn and upgraded, smarter shops and field actions, spread vs carry profiles measured; first of four before 5c) | 2026-11-22 |
| 5h. `item-power` | 🔨 Built 2026-11-23, merged 2026-11-24 (PR #90), measured (spec section 8: smart 16.83% → 21.33%), awaiting playtest (spec `specs/item-power.md`, written 2026-11-22; 40 new strong items and gear (10 Legendary, 6 Void, 8 Epic, 8 Rare, 8 weapons and armor; Core 33, Descent 7), kernel hooks K1-K8 (ally events, DoT ticks, trigger chance, random targets, dying, event amount, echo, copies) and what the build added (D11-D17: at most 3 ults per unit between turns, the proc-chain rule, faster chain pacing), copies only from named items and stacking in full, no Treasure/Boss overlap for new items) | 2026-11-23 |
| 5i. `level-cap` | 🔨 Built 2026-11-24, merged 2026-11-25 (PR #91), measured (spec section 8: smart 21.33% → 49.83%, winners end at level 30), awaiting playtest; open: Auto's heal and buff choice (spec Q1) (spec `specs/level-cap.md`, written 2026-11-22; cap 50, a typical run ends near 30, XP curve and income set by measurement, tapering growth bands, ten new level rows per class from 12 to 50 with passives, enemy levels by depth) | 2026-11-24 |
| 5i2. `auto-support` | ✅ Done (built 2026-11-25/26, spec synced, merged 2026-11-26, PR #92; gate 296 of 600 (49.33%) against main's 291 on the same run, noise: the Cleric and Bard kits are used (Mass Heal, Benediction, Grand Anthem), the win rate did not move; open: the last resort against a drain mirror, seed 137548 reaches the 500-turn cap on the Reflection because every Ranger move feeds a drain, so it Blocks (an older skill-points gap, its own fix)) (`specs/auto-support.md`; closes level-cap Q1: Auto picks the heal that restores the most missing HP with a 125% SP-efficiency step (a cleansing heal skips it while an ally is afflicted), heals when two allies are under 70%, casts a party buff two allies lack when affordable; `RestoreReader` + `restore_of` on the two heal ExecCalcs; measured on 100 seeds, 600 at the end; before 5j, so the Lifebinder is measured with a working Auto) | 2026-11-25 |
| 5j. `second-pack` | 🔨 Built 2026-11-27 on `feat/second-pack`, spec synced the same day, awaiting the user's playtest and PR; gate 346 of 600 (57.67%) against main's 296; open: one drain stalemate (seed 211944, see 5j3) (spec written 2026-11-22, roster changed 2026-11-26; `specs/second-pack.md`; the Blood Moon pack, 58 cards (30 more items in three batches of 10, all approved): the Vampire Vlad (lifesteal, HP costs), the Bloodbinder (HP-cost healer, party lifesteal, Blood Pool meter), the Vampire Hunter (crits: Focus, Silvered), the Werewolf (break and follow-ups, Wolf Form with an alternate look, permanent at level 40), the Bloodletter (DoT and support, Bleeds heal the party); 53 items, none for a single character; hooks B1-B7 (B6 bleed on hit, B7 a lifesteal stat), presentation hook P1 (state looks); all five looks and the Werewolf's transform approved (PRs #95 and the roster PR); next: `/implement second-pack`) | 2026-11-26 |
| 5j2. `descent-lifebinder` | 🔨 Built 2026-11-28, merged the same day (PR #99), awaiting the user's playtest (D1-D5: the meter is the ult bar, Verdant Heart +30% `energy_regen`, the shapes renamed, the Crown on `bloom_meter`, the new kernel hook row aims; gate 52 of 100, Lifebinder parties 18 of 23; after the final review's Auto fixes 344 of 600; open tunable: Auto's urgent-heal threshold `HEAL_URGENT_BELOW` 35% (40 or 45 after the playtest); open, for future content: Auto and a targeted ally move with an aimed hit, and self or party ults with an aimed hit, spec 2b); spec written 2026-11-26 (`specs/descent-lifebinder.md`; after 5j: the Lifebinder moves to the Descent Pack unchanged, with its three items and its approved look, Descent 79 → 83 cards; needs 5j's B2-B4) | 2026-11-26 |
| 5j3. `overtime-all` | ✅ Done (merged PR #105 2026-11-29; `specs/overtime-all.md`: one clock in `BattleRules` for every fight from turn 50, bosses included, the 14 per-enemy clocks removed; gate 344 of 600, unchanged, no turn limit) (user, 2026-11-27: every enemy gets an overtime clock, not only bosses and the Reflection, so no battle can stall to the 500-turn cap; closes the drain stalemates: seed 137548 (auto-support) and seed 211944 (second-pack: a lone Pyromancer against the Bound Demon's Fire drain, Auto Blocks to the cap); small, not urgent: about 1 seed in 600, a verified loss) | 2026-11-27 |
| 4f. `player-auth` | ✅ Done (merged PR #109 2026-12-05; `specs/player-auth.md`, section 0b "As built": Keycloak accounts with email verification and the password on the sign-up page, PKCE sign-in through the system browser, an encrypted token store, JWKS validation in the API, debug-only test accounts on the `rpg-test` realm, e2e `auth_keycloak_down`; Google sign-in removed by the user) | 2026-12-05 |
| 5c. `card-balance` | ⬜ Not started (after 5g-5j) | |
| 5d. `event-pass` + `unique-events` | ✅ Done, both parts playtested (`event-pass` merged #83, signed off and spec synced 2026-11-22; `unique-events` merged #84, playtested 2026-11-22: a query event once per run, the normal-room fallback, drained pools give food; event rooms ~15 per run; gate measured, not tuned, `event-pass` section 8) | 2026-11-22 |
| 5d2. `hash-id-lists` | ✅ Done, playtested 2026-11-22 (PR #86, `feat/hash-id-lists` (`specs/hash-id-lists.md`; run hash `run-v3`: the snapshot encoded one to one (`RunCanonical`, `RunHash`), so merged or split ids hash differently; H12: steps and resumes start from the verifier's own checkpoint state (`run_actions.verified_snapshot`, migration 0013); Godot 1226, .NET 625, e2e `snapshot_ids_forged`) | 2026-11-22 |
| 5f. `upload-compression` | 🔨 Built 2026-11-22, awaiting playtest (`specs/upload-compression.md`, synced to the build; the rate-limit token taken before a body is inflated; one demo floor measured 13.9x on actions, the Descent measurement to do; Brotli Optimal on the client's uploads, measured at 47x on real 50-action batches (185 KB → 3 KB, 0.36 ms); request decompression on the server with per-endpoint limits (8 MB actions and end, 64 KB elsewhere) against zip bombs; checkpoints stay as often as today: they keep steps short and the stairs gate quick; storage is retention's job, 7b) | 2026-11-22 |
| 5k. `run-completion` | ✅ Done, playtested (merged 2026-12-12: #151, and #152 the summary cache's change counter, split out; spec synced 2026-12-12). Every wait in a run says "Waiting for the server…"; every run end, won or lost, waits until the server says it is final (`RunSummaryResponse.final`) before its end screen; a run finished offline is kept, New run warns and Continue completes it; Go offline on the stairs' and the end's waits after `go_offline_after_seconds`. No "Run completed!" screen (scope cut, user 2026-12-12). Open: its Grafana panel (slice 6) and five small client tests (spec section 9) | 2026-12-12 |
| 6. `observability` | 🔨 PR 1 (traces: Tempo, the two trace fixes, `godot.replay`, trace ids in logs, exemplars, e2e `traces`) merged #155 (2026-12-13); PR 2 (the Overview and one dashboard per team, the store exporters, Tempo's service graph, five alerts, step `kind` and `error_code="2002"`, dashboards-as-code tests) built 2026-12-13 on `feat/observability-dashboards` (spec section 10); PR 3 (the `TracesNotExported` alert and the `rpg_trace_export_enabled` gauge, spec section 11) built 2026-12-13 on `feat/observability-trace-alert`. 📝 Spec reviewed (`specs/observability.md`, 2026-12-12; Tempo, console logs, dashboards per team, all three store exporters, service graph) | |
| 6b. `keycloak-theme` | ✅ Done (merged 2026-12-13, #159; look approved by the user on the live pages) (`specs/keycloak-theme.md`; a CSS-only login theme extending `keycloak.v2` on both realms: the game's window card, blue buttons, gold links, Chakra Petch, the realms renamed "rpgDemo", the loopback page styled too, on every player-facing page; `keycloak_reimport.sh --settings`; emails and consoles not themed; look approved on the demo canvas 2026-12-13) | 2026-12-13 |
| 7. `live-dashboard` | ✅ Done (merged 2026-12-14; `specs/live-dashboard.md`; designs on https://claude.ai/artifact/GtMQPtDPnivnRR22FAzt1a; used by the user on the live stack): PR 1 #163 (Analytics `/now`, `/feed`, display names, the `rpg-dashboard` client); PR 2 #164 (the React app in `web-dashboard/`, served by Analytics and baked into its image; `tools/dashboard.sh`, `dev_stack.sh --dashboard`, the image check, the `dashboard` e2e scenario). Follow-ups from the user's use: #165 `dev_stack.sh --realm rpg`, #166 a sign-in callback from another tab, #167 rest-stop choices labelled `rest-stop`, #168 zod jitless (no CSP eval report), #169 the banner names a browser blocker | 2026-12-14 |
| 7a. `email-login` | ❌ Withdrawn (user, 2026-12-14; spec #171, `specs/email-login.md` section W): built and reviewed on a local branch, dropped before any PR. Players keep their unique public username (sign-in by username or email, brute-force protection on); a display name with a tag needed custom code in Keycloak (internal SPIs) for a name only staff see. Private logins come back with a Profile service once players see each other's names | 2026-12-14 |
| 7b. `data-retention` | ✅ Done: #175, #176, #178, #179 (one-time fact backfills removed); synced (`specs/data-retention.md` 9, 10) | 2026-12-15 |
| 7b2. `apache-kafka` | ✅ Done: merged #183 2026-12-16, synced (`specs/apache-kafka.md`; spike and check results in its section 9): Redpanda replaced by Apache Kafka 4.4.0 (KRaft) locally, in the tests and in monitoring; dev stack switched (2.2) and the manual checks (6.4) done 2026-12-16; e2e `economy_split`, `analytics`, `upload_plain` and the four `*_kafka_down` (alone) pass; a bot run of The Descent on the dev stack won and was paid | 2026-12-15 |
| 7b3. `topic-ids` | ✅ Done: merged #186 2026-12-16, synced: a `topic_id` per watermark row (four migrations), looked up on assignment, when offsets go backwards and on a partition's first message; a recreate is `topic_recreated` (alert `FactTopicRecreated`), an unknown id holds (`FactTopicIdUnknown`). Limits L4 (a refill outrunning a running consumer) and L5 (prefetched old-life messages after a running recreate) kept, prevented by L1 (`specs/topic-ids.md` 4, 9) | 2026-12-16 |
| 7b4. `api-gateway` | ✅ Done, synced 2026-12-16: PR 1 merged #189 (the gateway on :5000, Runs trimmed and on :5600, the scripts, e2e `runs_slow_start` and `runs_down`; the full e2e batch and a bot run of The Descent through the gateway pass; spec section 8); PR 2 merged #190 (Grafana `gateway.json`, the Overview's gateway tiles, alerts `GatewayDown` and `GatewayUpstreamUnreachable` with promtool tests, the unavailable series created at 0 (D6), the docs; spec section 9) | |
| 7c. `data-lake` | ↩ Built, then replaced and removed by 7d (2026-12-21): spec #195; PR 1 (the sink: SeaweedFS, Kafka Connect, `tools/lake.sh check`) merged #196 2026-12-18; PR 2 (the restore: `analytics_rebuild.sh --from-lake`) merged #198 2026-12-18; PR 3 (the 30-day retention: `tools/lake.sh expire` / `hold`; 30 days for every other topic too) merged #199 2026-12-19, and `expire` run on the dev stack | |
| 7d. `tiered-storage` | ✅ Done: PR 1 merged #202 2026-12-21 (`specs/tiered-storage.md` section 9; the spike passed; the dev stack proof 6.4 passed 2026-12-21, the five real fact topics tiered), PR 2 merged #203 (the lake is gone; 9.4), PR 3 merged #204 2026-12-23 (section 10: the store-down alert, a rebuild that can be undone): Kafka's own tiered storage keeps every fact, the last 30 days on the broker's disk and the rest in S3 | 2026-12-23 |
| 7e. `read-optimization` | 📝 Spec approved 2026-12-26, rewritten and approved again the same day (PR 1: Runs without Redis, the stairs only read); seven PRs, PR 1 (`feat/runs-without-redis`) merged 2026-12-26 (#207), PR 2 (`feat/cheaper-reads`) merged 2026-12-26 (#208), PR 3 (`feat/separate-redis`) merged 2026-12-26 (#209), PR 4 (`feat/catalog-cache`) merged 2026-12-27 (#212), PR 5 (`feat/prompt-per-character`) merged 2026-12-27 (#213), PR 6 (`feat/inbox-counts`) merged 2026-12-27 (#214), PR 7 (`feat/collection-copy`) after 7e2 (`specs/read-optimization.md`; it differs from the section below on Challenges, Analytics, the Inbox and `/runs/current`). A slice of its own (user, 2026-12-26; was 8a `redis-per-service`, the first part of 8), built before 8's load runs | |
| 7e2. `remove-run-lock` | 🔨 Built on `feat/remove-run-lock`, not merged (spec approved 2027-01-01, user: cards can be dusted during a run, because the run plays from its own copy; the lock, its consumer and Economy's call to Runs go; `specs/remove-run-lock.md`), before 7e's PR 7 | |
| 8b. `leaderboards` | ⬜ Not started (2026-12-26, user: after 7e, before 8's load runs) | |
| 8. `load-and-chaos` | ⬜ Not started (2026-11-29, user: a first part, the load-test baseline of today's monolith on RabbitMQ, comes before 4i `kafka-jobs`; later the same day folded into 4i `kafka-jobs` (measured 2026-11-30, spec `kafka-jobs` 5.4), so 8 keeps Locust, the full chaos runs and the verifier's scaling: warm processes, Kubernetes or dynamic slots; Redis per service added 2026-12-16, moved to 8a the same day, since 2026-12-26 slice 7e). **Owed from `observability`:** the worker scrape by DNS discovery (O16) and the worker's `TracesNotExported` variant from its step jobs (D22). **Owed from `tiered-storage`:** the time `tools/analytics_rebuild.sh` takes at volume, from S3 | |
| 9. `ruleset-versioning` | ⬜ Not started | |
| 10. `cleanup` | ⬜ Not started (collecting notes) | |

Statuses: ⬜ Not started · ⏭️ Next · 📝 Spec written · 🔨 Implementing · ✅ Done (acceptance scenarios pass).
**Claude keeps this table current:** update it whenever `/spec`, `/implement` or `/sync-spec` moves a slice, and
include the change in that slice's commit.

## Open issues
Small known problems outside any slice, parked until there is a reason to fix them (none affects play, rewards or
verification). Fix one when its code is next touched, or batch them in a `fix/` branch; remove the line when it is fixed.
- **`tools/e2e.sh` with no arguments always fails** (found 2026-11-29, drop-kafka review): the run-alone guard counts
  `outbox_rabbit_down` (it stops the shared RabbitMQ; since spec `kafka-jobs` `outbox_kafka_down`, which stops the shared
  broker) as a problem whenever more than one scenario is picked, so the default
  "every scenario" run exits 1 before starting. Naming the scenarios works. Fix: run the parallel batch, then the run-alone
  scenarios one at a time.
- **The e2e harness writes its answer file non-atomically** (found 2026-11-29): `printf '%s' "$answer" > "$control/done"`
  creates the file before writing it, so `e2e.gd` can read an empty answer and fail a fault step (seen once in about 60
  scenario runs, `verify_fabricated_conditions`). Fix: write `done.tmp`, then `mv` it to `done`.
- **`RunAggregator`'s `kind` argument is unused** (found 2026-11-29): `EndRunAsync` and `RollBackCoreAsync` take `kind`
  ("Step" / "Genesis") and nothing reads it; `run_rollbacks.rejected_step_no = -1` is what marks a failed start. Fix: drop
  the parameter, or store it in `run_rollbacks` if a reader needs it.
- **`tools/e2e.sh` can give two running scenarios the same slot** (found 2026-12-07, economy-split PR 6 e2e gate): the slot
  (server port 5100 + index, Redis database, worker, Analytics and Economy ports) is `index % 15 + 1` in start order, not a
  free slot, so a scenario still running when 15 more have started shares its port and Redis database with the next one.
  Seen: `card_ui_open` ran 8 minutes (the bot lost, its waits timed out), `reward_reset` got slot 7 too, its API failed to
  bind :5107 and every step said "no connection"; both passed on a rerun. Fix: hand out the lowest free slot (one marker
  file per slot, released when the scenario ends).
- **`card_ui_open` still needs the bot to win** (the same e2e gate): its gems come from beating the boss, as `card_pack`'s
  did before PR 4b; on a seed where the bot loses, `wait gems 200` fails. Fix: grant the gems with `server gems`, like
  `card_pack` and `card_ui_run_lock`.
- **Done 2026-12-09 (Runs migration 0024, `fix/battle-dead-letter-columns`): the columns, their `_voided` copies and the index condition are gone; the e2e check was in four files, not two (`verify_redis_flush.sql`, `verify_worker_kill.sql` too).** Was: **Two dead columns on `battle_sessions`** (found 2026-12-07, economy-split PR 6 schema check; user: a small cleanup
  migration after PR 6, not in it): `dead_lettered_at` and `dead_letter_reason` are never written since dead-lettering
  moved to `run_steps` (the insert in `RunStore.Actions.cs` leaves them null; the verdict update in `BattleVerdicts.cs`
  never sets them), so they are always null. Read only as "is null": the unverified-battles gauge query
  (`RunStore.UnverifiedAsync`), the partial index `battle_sessions_pending` (migration 0003), and two e2e checks
  (`verify_battle.sql`, `verify_demo_content.sql`: `dead_lettered_at is null`); the rollback copies both into
  `battle_sessions_voided`, which has them too. Fix: one migration drops the four columns and recreates the index without
  the condition on them; the gauge query, the rollback's copy (`RunAggregator`) and the two e2e lines lose them.
- **Two load regressions after 4h, cause not isolated** (found 2026-12-08, economy-split PR 6 measurement, spec
  `economy-split` 9): the spike profile's verdict p95 is 148 s against 4i's 113 s, and crash recovery (C) 8.1 s against
  5.7 s. Content and bot are unchanged since 4i's build `5d39809`, so it is the new stack or the machine. Check: rerun
  `5d39809` on this machine (profiles B and C); if it reproduces 4i's numbers, rerun the commit before the split to narrow
  it down. For the recovery, read the worker's startup timeline in the C logs first.
- **Done in economy-split PR 4b (2026-12-07): `card_pack` and `card_ui_run_lock` grant themselves 100 gems with `server gems`.** Was: **two e2e scenarios need the bot to win** (found 2026-12-06, economy-split PR 2 rerun): `card_pack` and
  `card_ui_run_lock` earn their first 100 gems by beating a boss in a one-floor run on a server-issued seed. On some seeds
  the bot loses first, the run pays nothing and the pack steps fail (both failed together once in a 34-scenario batch, and
  passed on a rerun). A fixed seed is not the fix: the server issuing the seed is what they test, and retrying failed
  scenarios would hide real failures. Fix (economy-split PR 3 or 4, when wallets move into Economy): a Development-only
  admin gem grant on the Economy service's admin API, like `server reward` / `server card-rate`, so these scenarios grant
  themselves the gems and test packs, not winning.

## Stretch goals
Not on the build order; picked up only if there is time and a reason (user, 2026-12-05).
- **`deploy`: a first public deployment.** A host for the API, the verifiers and Keycloak, a domain, TLS, the deployment's
  secret store, and real email for Keycloak's verification and reset mails (an SMTP provider such as Amazon SES or
  Postmark: the realms' `smtpServer` gains `auth` / `starttls` / user / password from env, SPF, DKIM and DMARC on the
  domain, a Keycloak email theme, bounces via the provider's suppression list). Until then Mailpit catches every mail
  locally. Why a stretch goal: the project is judged on its design, tests and failure handling, which a local stack, CI
  and a demo show; a hosted server mainly adds a link few would use (the client is a downloaded game).

## Changing the roadmap
The roadmap is a living plan. Slices can be reordered, split, merged, added or dropped whenever the user decides.
- Edit the slice list and the table together, so they never disagree.
- Add a line to the change log below saying what changed and why.
- Claude may propose a change (e.g. a slice turns out too big) but only edits the roadmap after the user agrees.
- Commit roadmap changes as `spec:`.

### Change log
- 2026-10-14: Roadmap created (slices 0–9, four suggested design breaks).
- 2026-10-14: Server renamed `Rpg.BasServer` → `Rpg.GameServerApi`; client HTTP layer moved to its own library `src/Rpg.Client`.
- 2026-10-14: Target .NET 10 LTS instead of .NET 8 (support ends 2026-11-10); Godot fallback recorded in the project-skeleton spec.
- 2026-10-19: Design notes moved to `specs/design/` (`combat-design.md`); slice specs stay at the top of `specs/`.
- 2026-10-19: Added slice 1b `game-skeleton` (the Godot game's bare bones) after slice 1 and before slice 2, at the
  user's request: having the game's structure in place first helps the rest of development. To be specced in a
  separate game-design chat.
- 2026-10-19: Split 1b into 1b `game-skeleton`, 1c `dev-tools`, 1d `items-and-loadouts`, 1e `playable-demo`, at the
  user's request, following the game design outline in `specs/design/game-design.md`.
- 2026-10-19: Added slice 2b `run-authority` (authentication; server-owned run state; batched battles plus quick
  authenticated messages for out-of-battle actions) and a system-design pass after 1d, at the user's request.
- 2026-10-19: Merged `items-and-loadouts` into 1b `game-skeleton` (all game mechanics before any tooling; no tools for
  mechanics that don't exist yet). Order is now 1b skeleton → system-design pass → 1c dev tools → 1d playable demo.
  The demo content moved from 1b to 1d. At the user's request.
- 2026-10-19: 1b also creates a small example set in the user's folders (`content/demo/`, `presentation/demo/`, real
  tags and the AttributeSet in `godot_gas/`) so the hand-made structure is visible early; 1d grows it. At the user's request.
- 2026-10-19: Kept `dev-tools` (1c) before `playable-demo` (1d). Building the demo with the tools is expected to expose
  limits and wrong assumptions in them; fixing those is part of 1d's scope. At the user's request.
- 2026-10-19: The system-design pass writes one spec, `specs/server-authority.md`, split into Part A (slice 2
  `battle-checkout`: sessions, Postgres, Redis) and Part B (slice 2b `run-authority`: auth, run state, items), built in
  that order. Both are client ↔ server work and share contracts. At the user's request.
- 2026-10-19: Added 4b `game-analytics` (after the outbox, which it needs) and live-monitoring and player-analytics
  pages in slice 7: players online and in battle, most played characters and parties, most used moves, items picked
  up, event decisions, gacha banner earnings (general behaviour, not per-player pricing). Root `CLAUDE.md`,
  `README.md` and `game-design.md` now describe the roguelike, not only battles. At the user's request.
- 2026-10-19: Added 1c2 `item-pass` after the dev tools: more items, tested with the console's `give` command
  instead of a temporary in-demo button. At the user's request.
- 2026-10-20: Run authority model decided (section "Run authority model" below): the client gets a whole floor at a
  time and plays it offline; every action inside it is async and server-verified; only floor changes, run start/resume
  and account actions block. Battles inside a floor no longer need a blocking handshake (seeds come from the floor),
  so `server-authority` Parts A and B are to be revised. Added 3b `run-verify` (segment jobs, parallel verification,
  floor fan-in, rollback). Placed nine Redis uses in their slices (presence, rate limiting, floor read model,
  verdict cache, work locks, live counters, leaderboards, SignalR backplane, gacha banner cache). At the user's request.
- 2026-10-20: A won run ends **blocking** (no victory screen before the server verifies the run); a death ends async.
  Local saves added; without one, resume rebuilds the run from the server's acknowledged log. At the user's request.
- 2026-10-20: `server-authority` revised for the floor model. Slice 2 renamed `battle-checkout` → `run-checkout` (runs
  and floor seeds; the blocking battle handshake is gone). 3b `run-verify` moved after the outbox and renumbered 4a:
  it publishes floor verdicts and anti-cheat events and its run-end gate settles rewards. At the user's request.
- 2026-10-20: Room sizes and shapes taken out of 1c `dev-tools` (not a priority; rooms stay 1×1 for now). At the
  user's request.
- 2026-10-20: Added 1c3 `animation-sets` after the item pass and before the demo: a unit animation set with slots
  (idle, walk, hit, block, death…), one AnimationTree shared by characters and enemies, and ability animations as
  montages. The demo's characters and enemies are then built on it. At the user's request.
- 2026-10-20: 1c2 `item-pass` grew: hit tags (crit, weakness, break, follow-up), HSR toughness and break with a
  Persona-style One More, armor slots with an armor inventory. Added 1c4 `ult-interrupts` (ults at any time, HSR) as
  its own later slice. At the user's request.
- 2026-10-20: 1c2 `item-pass` done: 35 new items and 10 armor pieces in the demo, both suites green, spec synced.
- 2026-10-21: Added 1c5 `content-pass` after 1c4 and before 1d `playable-demo`: the polish and content slice. It
  closes the remaining work and test gaps left by 1c, 1c2 and 1c3, and adds more enemies, bosses and items plus
  status effects, buffs and debuffs, so the demo is built on finished tools and a wider content base. The content is
  chosen to push the game design and cover many mechanic interactions, so the later system slices (verify, replay,
  analytics, load) are tested against many real gameplay cases. At the user's request.
- 2026-10-21: 1c4 `ult-interrupts` done: HSR ult windows (BETWEEN and DECISION), enemy interrupts, retargeting, the
  `interrupt` log field; Execute, Resurrection and the Golem's Quake in the demo; both suites green, spec synced.
  Added a verifier-cost consideration to slice 8 (state hash per checkpoint, measured). At the user's request.
- 2026-10-22: Added 1c4b `atomic-battles` after 1c4 and before 1c5: a battle is verified as one atomic unit (no
  per-action checkpoints in the log, only the final hash), with an opt-in determinism trace for tests and dev that
  finds the first divergent action. Placed before 1c5 so 1c5's goldens are recorded once, and before slice 3 because
  nothing stores action logs yet, so the breaking log change costs nothing. Resolves slice 8's verifier-cost
  consideration. At the user's request.
- 2026-10-22: 1c4b spec written. Corrected its goldens example: the tampered goldens were replayed without the
  checkpoint compare and give `TurnMismatch` / `InvalidTarget`, not `FinalHashMismatch`; added two tampered goldens
  for the end-of-battle reasons. At the user's request.
- 2026-10-22: 1c4b done and synced. Slice 8's verifier-cost note updated with the measured saving (the turn loop of
  `ult-seed-7` halved) and the cost that remains per job (content index, setup, process startup).
- 2026-10-22: 1c5 spec written and reviewed: statuses with six battle hooks (control skip, status chance, per-stack
  DoTs, combined break/ult events, boss phases, action delay and advance), two enemy brains, content chosen for
  mechanic coverage, and the earlier slices' gaps. All decisions approved as recommended. At the user's request.
- 2026-10-25: 1c5 done and synced. Added during the build (D10, the user's decision): party units have no toughness
  and are never Broken; an enemy hit on a party weakness knocks the unit down (`State.Downed`) and gives the enemy a
  One More (hook H7). 2026-10-26 (D13): `effect_hit` and `effect_res` removed; a row's `chance` is the chance (unset
  = always lands), immunity tags are the counter; Witch's Eye adds a turn to its holder's debuffs (hook H8,
  `debuff_turns`), Hexbreaker Charm Wards at battle start. Built differently from the spec: the delay sits on the
  execution row (no `Data.Delay`), phase tags are `State.Phase.Two` / `Three`, the break effects are three passives
  per character, no `Event.Ability.Used.FollowUp`, no sandbox layout. Still open: the equip/unequip run-log replay
  (4a), the dev-tools manual checklist, demo content that uses a row delay.
- 2026-10-26: Slice 5 `gacha` replaced by a Hearthstone-style card system, split into 5 `card-collection` (characters
  and items are cards; owning one unlocks it; character copies are eidolons, level = copies held − 1; gems buy packs;
  dust any card for a flat rate; craft the base set for dust) and 5b `card-market` (order book per card, escrow,
  exactly-once trades, a house account that buys at the dust rate and relists its stock). Decided by the user: held
  copies count as eidolons, order-book prices, gems buy packs and dust comes only from cards. Root `CLAUDE.md`,
  `game-design.md` and `server-authority.md` follow. At the user's request.
- 2026-10-27: Added 1f `ff7-ui` after 1e and before slice 2: an FF7 window theme shared by every screen (old ones
  restyled), an FF7-style battle HUD (party window, command window with hints, Honkai turn order) and a new
  exploration HUD (toasts, Equipment, Armor, Use Item and Use Ability menus). Client-only. Added 1f2 `keys-and-gear`
  right after it for the mechanics those menus need (keys, accessories and weapons, logged swaps, Field / Battle
  usage tags). At the user's request.
- 2026-10-26: Added 1e `auto-battle` after 1d and before slice 2: smart auto play becomes a player feature (one shared
  policy for the battle panel and the reports, ability roles as GAS tags). At the user's request.
- 2026-10-26: 1d step E: three export levels instead of one (player release build; dev and full debug builds with
  the dev tools, or everything incl. tests, so Claude can drive and test exported builds), two patched GodotGAS
  bugs (an editor class name in runtime code broke every export; a self-typed export leaked at exit), each with a
  test that fails when an update brings it back, and a release check script. Spec `playable-demo`
  3.12. At the user's request.
- 2026-10-26: 1d `playable-demo` grew (amendments C2 and C3, in the slice spec): encounter grants, brains and
  rewards, armor always to the inventory, rarity tiers with pool weights; then the full ten-floor Descent (six
  chapters: Cellar, Crypt, Ember Forge, Hollow with no item rooms, Silent Cathedral, the Vault with a final boss that
  mirrors the party's items), before the screens. At the user's request.
- 2026-10-27: 2b `run-authority` done and synced (`f254fad`): Part B as specified, plus the decisions made while
  building (spec `server-authority` decision 17). At the user's request, the seed field and run-end line in server
  mode (the dev-tools remaining-work item).
- 2026-11-03: 4 `settlement-outbox` done and synced (`f3ec811`). Built differently from the spec: the settlement config sits on
  the worker, the ledger key includes the boss id (a battle can hold two bosses), the migration backfills only sessions
  not enqueued in the last 10 minutes, the relay has a failure breaker; trace continuity through the outbox is not built
  yet (spec section 9). At the user's request.
- 2026-11-09: Slice 5b `card-market` removed entirely, at the user's request (the matching design was still open and
  the game is single-collection, like Hearthstone: no trading between players). Slice 5 is reshaped the same day: no
  eidolons (one copy unlocks a card, duplicates add no power and are worth dust); a core set every account owns, always in
  the pools and not dustable, so a collection can't be stripped down to one strong item; Hearthstone-style crafting (any
  card for dust); and a removal-only run lock covering every card acquired before the run started, one acquisition time per card. No house account, escrow or market routes.
  Then: Boss stays at 21 cards, Void starts all core, Vault gets five new items to reach 15, core items are picked by
  lowest rarity first, and two sub-slices follow slice 5: 5b `card-ui` (the number 5b, freed by the market, is reused) and 5c `card-balance`.
  Later the same day: a card is owned once (a duplicate is auto-dusted on arrival, so ownership is a set and there is no
  copy cap to decide); the run lock never expires and the player cancels the run from a pop-up to dust; the core set is
  sized like Isaac's starting item pools, with the existing room pool tags on each card. Market mentions in 4b, 7, the Redis plan and the other
  specs and docs are removed.
- 2026-11-09: Slice 5 review answers: 6 core characters, characters are Mythic (above Legendary), Hearthstone-style pity timers for Legendary and Mythic, new Food items, new card fixtures, a Verifying run blocks leaving to the main menu. Numbers open for tuning. See `specs/card-collection.md` section 8.
- 2026-11-09: Added slice 5d `unique-events` next to 5c: an event drawn from a query appears once per run, and a named item already seen falls back to the fallback item (gap found reviewing slice 5; at the user's request). Revised 2026-11-21: named items may repeat; a drained pool gives food.
- 2026-11-08: Added slice 7b `data-retention` before 8, at the user's request: outbox, step, voided and settled-session
  tables grow forever and slice 8 should measure it. Also dropped the per-battle verifier role (`verify.battle`) with 4a:
  a battle is verified inside its step, so legacy runs (started before 4a) are simply never verified.
- 2026-11-03: Added slice 4c `economy-rewards` as the immediate next slice, before 4a, at the user's request: gem rewards
  become per-boss rows in a versioned, server-owned table (not content, not configuration), so retuning never changes the
  ruleset version; and the economy boundary is recorded: the run's inventory stays in Godot, the account economy
  (currencies, the ledger and, from slice 5, card ownership) lives in Postgres in one module, with Godot reporting facts
  and never value. Replaces slice 4's flat `Settlement:GemsPerBossMark`.
- 2026-11-10: Added an open question to 4b `game-analytics`: where the analytics tables live (main Postgres, a separate
  analytics database or schema, or a column store such as ClickHouse), to decide when the 4b spec is written. Added by an
  external chat (resume write-up discussion), at the user's request.
- 2026-11-13: Added slice 5e `audio-pass` (a new sound-effect bank and volume sliders, no music) at the user's request;
  licence check first (OFF's soundtrack ruled out: no reuse licence; the shipped RTP pack's origin to check); it comes
  after the cube-style roll-out and before 5b `card-ui`.
- 2026-11-14: `route-enemies` and `food-items` marked done after the user's playtest (PRs #43, #44); cube-style Sets 4b and
  5b merged (PR #42), Set K next; `playtest-fixes` B16–B22 (battle pacing) merged (PR #45).
- 2026-11-14: cube-style Set K (the shop key, rarity-tinted armor icons, the three chest states) approved and built; the
  roll-out's last set. Next: 5a5 `floor-chests`.
- 2026-11-14: 5a5 `floor-chests` spec written and reviewed: rewards pop out onto the floor instead of waiting in a filled chest; the map tint added (user).
- 2026-11-15: 5a5 `floor-chests` done (PR #48). 5a `vfx-framework` marked done (user). 5a4 `cube-style`: one item left, a Lich
  redesign (its own chat), then 5e `audio-pass` (user).
- 2026-11-15: the Lich redesign approved; 5a4 `cube-style` done. Next: 5e `audio-pass`.
- 2026-11-15: 5e `audio-pass` built and playtested (user: "I loved the playtest"); next: 5b `card-ui`.
- 2026-11-15: added 5b3 `floor-rooms` before 5c (user); 5c also gets more player agency over items and more keys (user).
- 2026-11-15: 5d `unique-events` moved before 5c, after 5b3 (user: it will change the balance before the last tweaks). Order: 5b, 5b2, 5b3, 5d, 5c.
- 2026-11-15: "more events" moved from 5c into 5d (user), so the once-per-run rule never runs a chapter dry.
- 2026-11-15: 5b `card-ui` specced; the user approved the browser prototype of the screens. Packs are bought in a separate Shop and
  owned unopened, as in Hearthstone (user), so the server half becomes its own sub-slice **5b0 `pack-shop`**, built first.
  Order: 5b0, 5b, 5b2, 5b3, 5d, 5c.
- 2026-11-15: 5b0 `pack-shop` built, with the openability rule, 5-card packs and retire-with-refund (user); next: 5b `card-ui`.
- 2026-11-21: 4e `player-inbox` added (spec written; it grew out of a run-rewards pop-up): built just before 4b `game-analytics`,
  because the web dashboard will message players and send gems; not now, the 5b2 → 5b3 → 5d → 5c order goes on first (user).
- 2026-11-21: 5d split in two specs (user): `event-pass` (part 1: the events, fewer event rooms, member targeting, class
  choices, bot choice tags) and `unique-events` (part 2, revised: an exhausted pool gives a normal room instead of an empty one).
- 2026-11-22: 5d2 `hash-id-lists` built (run hash v3, H12). Next: 5f `upload-compression` (user: compression is the lever; per-battle
  checkpoints stay, they keep the stairs wait short), then the `unique-events` playtest and 5c.
- 2026-11-22: four slices added before 5c (user: the bots play badly, items barely help, levels stop too early, one pack):
  5g `bot-play`, 5h `item-power`, 5i `level-cap`, 5j `second-pack`, in that order; 5c re-measures and tunes on top of all
  four. Bots first, so the items are measured with bots that play well. Analytics-driven bots wait for the analytics pipeline.
- 2026-11-25: 5i2 `auto-support` added after 5i, before 5j (user): Auto's heal and buff choice (level-cap Q1), so the gate stops
  understating the Cleric and the Bard and 5j's Lifebinder is measured with a working Auto.
- 2026-11-26: 5i2 `auto-support` done (PR #92). Open: the drain-mirror turn limit (seed 137548). Next: 5j `second-pack`.
- 2026-11-27: 5j `second-pack` built (gate 346 of 600). 5j3 `overtime-all` added (user): an overtime clock on every enemy, a later
- 2026-11-28: 5j2 `descent-lifebinder` merged (PR #99, gate 344 of 600). Order after it (user): 5j3 `overtime-all`, then 4e
  `player-inbox` (spec written 2026-11-21), then the new 4f `player-auth` (email and password, Google sign-in).
  slice for the drain stalemates (seeds 137548 and 211944).
- 2026-11-28: SignalR dropped (user): clients and the slice 7 dashboard poll; the Redis backplane is gone from the Redis plan.
  Kafka's consumers placed in 4b (projections, counters, leaderboards, the dashboard's recent events, schema registry, lag,
  a decision record); the inbox (4e) stays plain Postgres.
- 2026-11-29: Kafka dropped (user; spec `drop-kafka` written and built as slice 4g; why: `specs/design/kafka-decision.md`):
  Redpanda and the 18 domain events go, the tables are the record, the outbox carries only verification jobs. 7b gains the
  rule that no history is purged before 4b's aggregates or an archive cover it. The 4b, Redis-plan, 6, 7 and 4e texts that
  still name Redpanda are updated by the drop-kafka PR.
- 2026-11-29: an "Open issues" section for small known problems outside any slice (user: park them, they are small and
  affect nothing); the first three come from the drop-kafka review.
- 2026-11-29: target architecture (user; `specs/design/target-architecture.md`, `specs/design/kafka-decision.md`): under the
  stated premise that each service is owned by a separate team, the system splits into Keycloak, Runs, a stateless
  verifier pool, Economy, Inbox and Analytics, and Kafka returns for the facts between them. RabbitMQ leaves as well, on a
  mentor's advice (one messaging platform; the new 4i `kafka-jobs`). New order after 5j3: the load-test baseline (first
  part of 8, on RabbitMQ), 4i `kafka-jobs`, 4f `player-auth` on Keycloak, 4b `game-analytics` as its own service, 4e
  `player-inbox` as a consumer, the new 4h `economy-split`.
- 2026-11-29: a "Next up" list at the top of the roadmap (user): the build order in one place, with the slices awaiting
  playtest beside it; the status table stays sorted by slice number.
- 2026-11-29: 5j3 `overtime-all` merged (PR #105). The load-test baseline is no longer a step of its own (user): the
  600-seed balance gate runs in local mode with no broker, so it is no transport baseline; a fixed server-mode bot
  workload is measured on RabbitMQ as the first part of 4i `kafka-jobs`, then again on Kafka (`specs/kafka-jobs.md` 5).
- 2026-12-01: slice 8 gains "scaling the verifiers on demand" (user): Kubernetes or dynamic worker slots, explored
  together with warm Godot processes. The 4i baseline numbers are in (spec `kafka-jobs` 5.4).
- 2026-12-01: slice 8 gains the verifier capacity measurements (user): a slot sweep (2 to 16 slots), a split test
  (workers x slots at a fixed total) and the crash test at higher slot counts.
- 2026-12-01: 4i `kafka-jobs` merged (PR #107), its baseline measured (spec 5.4); removed from "Next up", where 4f
  `player-auth` is now first.
- 2026-12-05: 4f `player-auth` merged (PR #109); removed from "Next up".
- 2026-12-05: added slice 4j `challenges` after 4b, before 4e (user): a main-menu Challenges screen with one-time,
  tiered kill-count and weekly class challenges on 4d's rewards; the inbox shows their notices.
- 2026-12-05: 4j's open questions answered (user): verified runs only, counted from the slice on, every challenge and
  tier pays one pack's gem price, a class win means the class is in the winning party, one-time wins with 1, 2 or 3
  characters, one fully random weekly party from the week's seed.
- 2026-12-05: new section "Stretch goals" with `deploy` (a first public deployment with real email for Keycloak), off
  the build order (user: deployment matters little for the project's purpose; Mailpit covers email until then).
- 2026-12-05: 4b `game-analytics` spec written and reviewed (user): Analytics on its own Postgres container; facts on
  `run.actions`, `run.facts` and the verified stream `run.verified` (which 4j counts, no rollback logic); live tiles from
  a view, so the Redis plan's live counters row becomes leaderboards only; a backfill from the cutover; Redpanda Console
  in compose; built in three PRs.
- 2026-12-06: 4b PR 2 merged (#115). PR 3 built: the Redis plan's live-counters row is gone (the live tiles are a view,
  G9) and the leaderboards row names the four verified boards.
- 2026-12-06: 4j `challenges` spec written (user): Challenges as its own service (`Rpg.Challenges`, its own Postgres),
  counting `run.verified`, publishing `challenge.facts`, paid by an Economy grant consumer; UI approved from a browser demo.
- 2026-12-06: new order (user): 4h `economy-split` first and whole (Economy's service, payouts from run facts, the
  stateless verifiers, and the shared consumer host and relay), then 4j `challenges`, then 4e `player-inbox`.
- 2026-12-06: 4h spec written (`specs/economy-split.md`). Added 4k `analytics-economy` after 4e (user): 4h publishes
  `economy.facts` with no consumer; each consumer is built with the feature that uses it (the Inbox in 4e), and
  Analytics' economy figures get this slice. The seasonal login reward of the 4h entry leaves 4h for a slice of its own
  (user; not yet placed in the order).
- 2026-12-09: new order (user): 4e `player-inbox` before 4j `challenges`; every main-menu prompt goes through the inbox
  (one pipeline). `specs/player-inbox.md` rewritten (its own service consuming `economy.facts`, prompt messages, the
  Honkai-style screen); `specs/challenges.md` trimmed (no notices endpoints, `acknowledged_at`, 1602 or `ChallengePrompt`).
- 2026-12-09: added 5k `run-completion` (user): the run's end waits for the server like the stairs, then "Run completed!";
  an offline-finished run uploads later and shows that screen on the main menu; Go offline on every wait except a hard block
  in a run. Taken out of `player-inbox` (its old run-end pieces, Q2).
- 2026-12-09: 4b left Next up (done); `specs/challenges.md` checked against what 4e built (section 11: e2e needs `#! inbox`
  too, the Inbox's lag monitor and `inbox.dlq`, the ack wording gone; a 4j prompt is named from the client's content, as 4e's I6).
- 2026-12-12: 4j `challenges` done and left Next up (Part A #140, Part B #141, the e2e interrupt cleanup #144); spec synced to
  the code, the missing F9, F18 and kills tests added; open: its Grafana row (slice 6).
- 2026-12-12: 4k `analytics-economy` done and left Next up (spec #146, build #147: Analytics consumes `economy.facts` and
  `challenge.facts`; spec section 9 lists what the build decided); 5k `run-completion` is next. Found on the way and
  fixed in #148: the service images failed to restore on GHSA-jhxf-6qff-p2jg (`Microsoft.Bcl.Cryptography` pinned to
  10.0.16, central transitive pinning on).
- 2026-12-12: 5k `run-completion` done, playtested, and left Next up (spec #150; the build #151 and the summary cache's change
  counter #152, split out at the user's request; spec synced: the verify wait shares the stairs' key, a lost run's cheated step
  is a terminal rejection, two PRs). New order (user): 6 `observability`, 7 `live-dashboard`, 7b `data-retention`,
  8 `load-and-chaos`, 9 `ruleset-versioning`.
- 2026-12-13: 6b `keycloak-theme` added after 6 (user): the game's look on Keycloak's player-facing pages; spec written.
- 2026-12-13: 6b merged (#159). 4l `daily-challenges` added next, before 7 (user): 3 daily challenges a day for everyone, from a pool; spec in a new chat.
- 2026-12-13: 4l `daily-challenges` built on `feat/daily-challenges` (spec #160): verifier-reported run stats on `ActionVerified.Stats`, the daily cycle, draw and day pin, the Inbox's `daily` flag, the Daily tab; all 25 pool entries (user).
- 2026-12-13: 7 `live-dashboard` spec reviewed (user): the "### 7." section predates the service split and is replaced by the spec. The
  dashboard reads only Analytics (Analytics serves the page too; no nginx, no CORS), never the Runs API or Prometheus; operational
  signals (presence, backlog, service health) stay in Grafana; display names reach Analytics on Economy's `PlayerSessionStarted`; the site is baked
  into the Analytics image (L18);
  two API replicas behind a balancer move to 8 `load-and-chaos`.
- 2026-12-13: 7a `email-login` added right after 7 (user): the login name stops being the name on the leaderboards; email-only
  sign-in plus a nickname that is the display name. Spec in its own branch.
- 2026-12-14: 7a `email-login` withdrawn (user) after it was built and reviewed: the tag needed a Keycloak extension on
  internal SPIs; the unique public username stays (brute-force protection on). Next is 7b `data-retention`.
- 2026-12-14: slice 7c `data-lake` added after 7b (user, `data-retention` DR10): object storage as the fact archive, so the
  fact topics can get a finite retention once the lake holds everything.
- 2026-12-14: slice 10 `cleanup` added after 9 (user): one place that collects outstanding cleanups; the first note comes
  from the `data-retention` review (Analytics' receipts table).
- 2026-12-15: slice 7b2 `apache-kafka` added before 7c (user): the broker becomes Apache Kafka (KRaft mode) instead of
  Redpanda, to mirror the target stack. Redpanda's tiered storage needs an Enterprise license; Apache Kafka's (3.9 and later,
  with an S3 storage plugin) is free, so 7c can use tiered storage to MinIO instead of a custom lake with its own replay and
  expiry (7c's spec decides). The services keep the same Kafka client; the work is compose, Testcontainers, the scripts' `rpk`
  calls, and the broker metrics (JMX instead of Redpanda's) in Prometheus, Grafana and the alerts. Slice 8 then measures the
  real broker. Start with a spike timing Kafka's startup in compose and in a test fixture.
- 2026-12-15: slice 7b3 `topic-ids` added after 7b2 and before 7c (user, during the `apache-kafka` review, its Q2): a
  follow-up to `data-retention` that closes F12's known gap with topic ids. Kept out of 7b2 so 7b2 changes no service code,
  and not in slice 8. The 7b2 dev switch starts from a fresh stack (user: no old data is kept; slice 8 makes plenty).
- 2026-12-16: 7b2 `apache-kafka` merged (#183) and synced; removed from "Next up", where 7b3 `topic-ids` is next.
- 2026-12-16: 7b3 `topic-ids` merged (#186) and synced; removed from "Next up", where 7c `data-lake` is next (its L1 rule:
  restores only into fresh consumers, which also prevents limits L4 and L5).
- 2026-12-16: slice 7b4 `api-gateway` added before 7c (user): a thin YARP gateway on :5000 in front of Runs (:5600),
  Economy, Inbox and Challenges; replaces `economy-split` E2's proxy inside Runs. Next up: 7b4, then 7c.
- 2026-12-16: Redis per service added to 8 `load-and-chaos` (user): today one Redis serves the gateway, Runs and
  Analytics, the one store the teams still share. Split it per service in 8, and add caches in front of other services
  only where the load runs show a hot read path.
- 2026-12-16: 7b4 `api-gateway` merged (#189, #190) and synced; removed from "Next up", where 7c `data-lake` is next.
- 2026-12-16: slice 8a `redis-per-service` added after 7c and before 8 (user): one Redis per service, shared write-through
  and cache-aside helpers in `Rpg.Hosting` with hit and miss metrics, and a candidate cache or two per service, so 8's load runs measure the misses and the
  caches are adjusted by the numbers. The existing Redis becomes Runs' own; the gateway and Analytics get new ones.
  Runs' run summary is write-through with a versioned compare-and-set and a client version token (its verdict and floor
  caches have no reader in play and may go; their endpoints are assessed in 10), the catalogs cache-aside,
  the wallet and owned cards not cached. Replaces the Redis bullet added to 8 earlier the same day.
- 2027-01-01: slice 7e2 `remove-run-lock` added before 7e's PR 7 (user): a run already has its own copy of the account's cards, so dusting them during a run is allowed. Found while reviewing the collection's stamp.
- 2026-12-19: 7c `data-lake` merged (#196, #198, #199); every Kafka topic keeps 30 days (user; the plan said 7, for the fact topics only).
  Removed from "Next up", where 8a `redis-per-service` is next.
- 2026-12-26: slice 8b `leaderboards` added after 8a and before 8 (user): player-facing, inside Challenges. Analytics' boards leave Redis in 8a.
- 2026-12-26: 8a `redis-per-service` split from 8 and renamed 7e `read-optimization` (user): a slice of its own, still seven PRs. PR 1 is now
  Runs without Redis and a stairs request that only reads; separating the Redis instances (two: gateway, Economy) is looked at again after it. Entries above keep the old name.
- 2026-12-20: slice 7d `tiered-storage` added before 8a (user): the history need not live outside Kafka, so Kafka's own tiered storage replaces
  the lake of 7c: no fact expires, and the sink, the check, the restore and the hold are no longer needed. The fact topics of the dev stack
  keep everything again until then.


## Design tuning: any time, not just in breaks
The user may tune `client-godot/content/`, `presentation/` and `godot_gas/` at any point in the project.
The "design breaks" below are only suggestions for when there is something new to feel. They are not gates.
- System tests run only on `tests/fixtures/`, so tuning can never fail them. Only content golden replays change;
  re-record them when the change was intentional (see `client-godot/CLAUDE.md` section 0).
- Tuning changes the content hash, so `ruleset_version` changes. Until slice 9, a battle that is open while you tune
  may be rejected with 2002. That's expected in dev.
- Commit tuning on its own as `design:`, separate from `feat:` commits. Running `/sync-spec` afterwards keeps specs truthful.
- Before Claude runs `/implement`, the tree should be clean (commit or stash design work first) and the Godot editor saved.

## Run authority model (decided 2026-10-20)
**The client gets a whole floor at a time and plays it offline.** Every action on the floor is applied at once,
logged in order, uploaded when there's a connection, and verified asynchronously by headless Godot. The server is
authoritative over the *outcome* (verdicts, rollback, rewards), not over each step as it happens. A player on the
subway can play a floor between stops and fetch the next one at the next stop.

- **Floor seed:** `HMAC(serverSecret, runId, floor)`, issued at the stairs. Stateless, the same on retry, and
  recomputable by any worker. Everything on the floor (layout, contents, shop stock, events, battle seeds) comes from
  it. The client never gets a seed for a floor it hasn't reached.
- **Verification in parallel:** the floor log is cut into **steps**: *segments* (out-of-battle actions between
  battles) and *battles*. Each step is its own job, starting from the state the client **claimed** at that point, so
  all of a floor's jobs run in parallel. A fan-in aggregator then checks the **links**: each step's start hash must
  equal the previous step's verified end hash. A floor is valid when every step **and** every link is valid.
- **Bounded lead (gates):** the client may be at most one floor ahead of the last verified floor. A rejected step or
  a broken link rolls the run back to the last valid checkpoint and writes an anti-cheat event through the outbox.
  Rewards that leave the run wait for the whole run to be verified.
- **Accepted cheat:** a modded client can see the whole current floor (and every battle seed on it) and play it
  perfectly. Every action it sends is legal, so replay can't reject it; statistical detection (4b) may flag it later.
  Copying a local save to retry a battle before it uploads is the same cheat (hindsight on a known seed), so it's
  accepted too. Once an action is acknowledged it can't be redone: a different action at the same seq is 409 `1103`.
- **Local saves and the server's copy:** the server's acknowledged log is the run's truth; a local save is a cache of
  it plus the pending tail. A run is event-sourced, so the server never needs game rules to restore one: the client
  rebuilds the state by replaying the log (from the run start in 2b, from the last verified snapshot once 4a exists).
  If the save and the server disagree (played on another device, an old save restored), the server wins and the save
  is discarded.

### Client action policy
**Blocking** = the server must answer before the action completes (needs a connection).
**Async** = applied locally at once, sent as an ordered idempotent quick message (queued while offline), verified
later by a worker; the server's verdict is final. **Free** = client-only, never sent, never trusted.

| Action | Policy | Verified by | Notes |
|---|---|---|---|
| Sign in / dev token | Blocking | | |
| Start a run | Blocking | | Server creates the run and issues floor 1's seed |
| Resume a run | Blocking | | With a local save: the server confirms it (same run, its acknowledged log is a prefix of the save's), then the client uploads what's still pending. Without one (new device, wiped save): the client downloads the last verified checkpoint plus the acknowledged actions after it and replays them locally |
| **Take the stairs (next floor)** | **Blocking** | | Gate: this floor's log fully uploaded and the previous floor verified; returns the next floor's seed. Hidden behind the transition |
| Enter a room / move on the map | Async | segment job | Adjacency and the room's contents checked against the floor regenerated from its seed |
| Event choice | Async | segment job | Outcome comes from the floor seed |
| Item pickup (take) | Async | segment job | Item must be on offer in that room and not taken yet |
| Shop purchase | Async | segment job | Item in stock, enough coins |
| Field item or skill use | Async | segment job | |
| Battle start | Async | battle job + link check | Seed from the floor seed; the encounter must match the room's (floor read model) |
| Battle turns and result | Async | battle job | Action log replayed; mismatch → 2002 |
| **End the run (win)** | **Blocking** | run fan-in | The victory screen appears only after the server has verified every floor; rewards settle in the same step. A short "Verifying run…" screen covers it (usually only the last floor is still pending). Offline: the run waits at that screen until a connection. Rejected: rollback to the last valid checkpoint, no victory |
| End the run (death) | Async | run fan-in | The defeat screen shows at once; nothing is paid out, so there's nothing to protect |
| Save locally | Free | | `user://` save of the run state, the floor seed and the unsent action queue. A convenience copy: the server's acknowledged log always wins |
| Opening packs, dusting, crafting, spending currency, the account collection | Blocking | | Server RNG (packs) and server state; settled with the outbox (5). Cards held by a run in progress are locked |
| Animations, sounds, camera, Auto/Skip, menus, settings, inspecting items, the map view | Free | | |

### Redis plan
Redis is never the source of correctness: every entry can be lost and rebuilt from Postgres.
Runs uses none since 7e PR 1 (2026-12-26): its rows below (run summary, battle session, verdict, deduplication, floor read model) are history.

| Use | Redis structure | Slice |
|---|---|---|
| Run summary cache (scenario 4), delete-on-write cache-aside | string, 30-min TTL | 2 |
| Battle session cache | string, 30-min TTL | 2b |
| **Live presence** ("players online") | sorted set player → last seen; `ZCOUNT` over 5 min, `ZREMRANGEBYSCORE` to trim | 2b |
| **Per-player rate limiting** (actions, run starts) | token bucket or sliding window in a Lua script | 2b (tripped by Locust in 8) |
| **Verdict cache** for `GET …/result` polling | string, written after the settlement commit | 3 |
| **Work-deduplication locks** (`lock:battle:{id}`, per-step locks) | `SET NX` with TTL; Postgres unique constraints still guarantee exactly-once | 3, 4a |
| **Floor read model** (floor hash, room → encounter and offers, written when a floor's entry step is verified) | hash per run and floor | 4a |
| **Leaderboards** (fewest moves, deepest floor, clears, best win streak; overall and per character; **verified runs only**; no live counters: the live tiles are a view, spec `game-analytics` G9) | sorted sets `analytics:lb:{board}:{scope}`, written on consume, rebuilt from Postgres on every refresh and on a miss | 4b (shown in 7) |
| **Pack catalog cache** (pack types, odds, card lists) | string/hash, invalidated when a pack changes | 5 |

## Slices

### 0. `project-skeleton`
`Rpg.slnx`, `Rpg.Contracts`, `Rpg.Client`, `Rpg.GameServerApi` (`/health` only), test projects, Godot `.csproj`. Server connects to the
compose stack (Postgres, Redis, RabbitMQ). Baseline OpenTelemetry and Prometheus `/metrics` wiring.
Done when `dotnet build` and `dotnet test` pass at the root; update the CLAUDE.md status table.

### 1. `combat-replay-core`
Turn order (HSR-style action value / speed), replay log schema (seed, party snapshot, ordered actions), state hash
(fields, order, integers only). Headless runner: `(seed, snapshot, action log) → final state + hash`.
Golden determinism tests on `tests/fixtures/` content only.

> 🎨 Suggested design break 1, combat feel: characters, enemies, abilities and effects in `content/`; damage formula
> and speed tuning; a battle scene in `presentation/` that plays back sim events.

### 1b. `game-skeleton`
**Purpose:** every game mechanic laid out as data before any tooling is built, so making the game becomes filling in
data files. GAS-first (`specs/design/game-design.md` section 2a). Spec: `specs/game-skeleton.md`.
World and run: rooms, chapters, floor-gen rules, run structure, hand-made floor layouts, Isaac-style seeded floor
generator, RNG streams, run state and run log. Units: characters and enemies (subclasses of `UnitDefinition`),
loadouts with encounter and placement overrides, elite variants, floor scaling. Items (passive/active, pools,
character-specific, triggered passives), equipment, shops and treasure rooms, coin drops, events. HP/MP carry-over,
out-of-battle item and spell use, `BattleSnapshot` schema v2 (touches `combat/`, `Rpg.Contracts` and goldens).
Minimal clickable flow on placeholder (graybox) screens, proven on test fixtures.

> 🧭 After 1b, a system-design pass: plan what the run adds that the wire contracts and backend don't support yet
> (run seed and RNG streams, run log, item grants, purchases, out-of-battle actions, snapshot v2 on the server side).
> **It writes one spec, `specs/server-authority.md`, in two parts that are built in order:** Part A = slice 2
> `run-checkout` (runs, floor seeds, Postgres, Redis), Part B = slice 2b `run-authority` (auth, run state, items). One spec
> so the contracts, schema and auth model are designed once; two parts so each build stays small and testable.
> **The spec opens with an authority map:** every piece of state and every action, marked as **server-authoritative**
> (the server decides; the client asks), **server-verified** (the client runs it, the server replays or checks it), or
> **client-only** (presentation and preferences, never trusted, never sent). Both parts are built from that map.
> Later slices (3–9) pick up what it leaves for them.

### 1c. `dev-tools`
**Purpose:** fast content iteration, built only for mechanics that exist: build a room and play it in seconds, jump to
any state, catch broken content at once.
Isaac-style console, 3D room editor with "Play this room", floor layout editor, seed runner / generation viewer,
content validator (runs as a test), short seed codes. Rooms stay 1×1 (room sizes and shapes deferred).

### 1c2. `item-pass`
**Purpose:** a wider item set, built and tested with the 1c tools (the console's `give <item>` makes every item
testable at once instead of waiting for treasure and shop rolls). More stat, damage-type, triggered and usable items on
the existing item mechanics; new mechanics only if an item needs one. Content work in the user's folders.

### 1c3. `animation-sets`
**Purpose:** a new character or enemy slots in by dragging animations into named slots, instead of hand-wiring each one.
- **Animation set** (presentation resource): slots such as idle, walk, hit react, block, death, victory and a
  generic cast; empty slots fall back to a default set. A unit's view scene picks its set, and `UnitDefinition`
  holds only the view's path, so loading a definition (verifier, replays) never loads models or animations.
- **One AnimationTree for every unit:** a state machine for the slots plus a montage slot on top, where the casting
  ability's own animation plays (its `execute` keys still time the hits, so combat and replay are unchanged).
- Shared animations across models through Godot's humanoid skeleton profile and bone maps.
- Presentation only: combat stays animation-free and the headless verifier never plays any. A new 1c template
  `animation_set` creates an empty set that falls back to the default one; Play shows a unit with its set.

### 1c4. `ult-interrupts`
**Purpose:** ults can be used at any time, as in Honkai: Star Rail: a character with a full ult charge can cast it
between any two actions (including during an enemy's turn order), not only on its own turn. Needs the action log to
record an ult at the point it was cast and the replay to honour it (`specs/combat-replay-core.md` already leaves
room for ultimates that interrupt). Builds on 1c2's break and One More rules.

### 1c4b. `atomic-battles`
**Purpose:** a battle is one atomic unit, end to end. The log carries the party's decisions, the claimed outcome and
the claimed final hash, nothing per action. The client stops hashing after every party action and the verifier
hashes once, at the end. The verdict was already atomic (one job, one Verified or 2002, all rewards or none); this
makes the log match it.
- **Contract:** `ActionEntry` loses `Checkpoint`, so `ActionLog.schemaVersion` becomes 2 (breaking). Now is the
  cheapest time: no server stores logs before slice 2b. **Decided 2026-10-22:** the verifier reads v2 only; a v1
  log is an unsupported `schemaVersion` (runner error, as today for unknown versions), since no v1 logs exist outside
  the goldens, which are re-recorded.
- **Mismatch reasons:** `CheckpointMismatch` goes. Structural reasons keep their turn (`TurnMismatch`,
  `ActorMismatch`, `IllegalAbility`, `InvalidTarget`, `LogExhausted`, `TrailingActions`); any other tampering shows
  up at the end as `OutcomeMismatch` or `FinalHashMismatch`. Still 2002, still deterministic (scenario 5).
- **Determinism trace (tests and dev only, zero cost when off):** an opt-in trace that records the state hash (and,
  on demand, the canonical lines) after **every** action: party, enemy, ult interrupt and One More, finer than
  today's party-only checkpoints. It never enters the wire contract. A test helper and a headless tool replay a
  request twice in fresh processes, and record vs replay, with the trace on, and diff the traces: the first
  divergent action plus the lines that differ (which attribute, tag or effect). The golden test prints that on a
  failure. For a production false 2002 later (slice 3+), the rejected request is kept and rerun locally with the
  trace on.
- **Goldens:** re-recorded on purpose (combat goldens, the scripted-run game golden); the tampered goldens' reasons
  change (measured: `ult-seed-7-tampered-turn` → `TurnMismatch` at turn 2, `squad-seed-42-tampered-target` →
  `InvalidTarget` at turn 11), and two new tampered goldens cover `FinalHashMismatch` and `OutcomeMismatch`.
- **Scope:** battle checkpoints only. Run checkpoints (`RunSnapshot` at checkpoint actions, `specs/server-authority.md`)
  are a different mechanism and stay. Specs to update: `combat-replay-core`, `item-pass`, `ult-interrupts`,
  `dev-tools`, and any `server-authority` text on battle checkpoints.

### 1c5. `content-pass`
**Purpose:** the polish and content slice before the demo. It closes what earlier slices left open and widens the
content, so 1d is spent building a run rather than fixing tools or inventing mechanics.
- **Focus: content that pushes the game design and exercises the mechanics.** Every enemy, boss, item and status is
  chosen to cover a mechanic or an interaction between mechanics (break with One More, follow-ups off statuses, ults
  interrupting during DoT ticks, death and revive under debuffs, stacking and expiry, resist vs weakness…), not for
  volume. The aim is a wide set of real gameplay cases, so that when the system slices land (2b run authority, 3
  battle verify, 4a run verify, 4b analytics, 8 load) the verifier, replay and analytics are fed many different
  mechanic paths instead of a few happy paths. The spec lists which mechanic each piece of content covers.
- **Remaining work and test gaps:** `specs/dev-tools.md` "Remaining work" (`kill` queued during an enemy turn,
  plus the manual checks), `specs/item-pass.md` 6 known gaps (dead character equipped, demo Fire-beats-Physical on
  a Slime, demo break recovery; the equip/unequip run-log replay waits for 4a), `specs/animation-sets.md` 6 (the
  `uid://` test for `view`), and anything 1c4 leaves open (`specs/ult-interrupts.md` 8: items that react to ults,
  smarter enemy ult timing, ults × statuses, party toughness, ult balance; and 6 "Known gaps": a test that a custom
  brain picking an ult as a turn action is a runner error, with the first `EnemyBrain` subclass).
- **Status effects, buffs and debuffs:** design them first (the "Not yet designed" items in
  `specs/design/combat-design.md`: magnitudes, durations, stacking, how they show), then build them as GAS content
  on the existing `Status.*` tags. Damage over time, stat ups and downs, control effects; break effects per damage
  type (`specs/item-pass.md` 8) fit here.
- **More test content:** enemies (incl. variants and resistances), bosses (multi-phase or scripted behaviour as
  data), and items that use the new statuses. Fixtures for the system tests; demo content in `content/demo/` made
  by builder scenes like 1c2's, on request and without changing the user's existing files unasked.
- Any new mechanic stays data on GodotGAS building blocks; new battle code only where a status rule needs a hook,
  with goldens re-recorded only for intentional changes.

### 1d. `playable-demo`
**Purpose:** a short run playable start to finish, to show people, and the first real test of the dev tools.
Grows 1b's example set (`content/demo/`, `presentation/demo/`) into the full demo, built with the 1c tools: coloured-cube units whose ability animations jump, spin or flash;
demo AttributeSet and tags made the GodotGAS way; a short run through battles, an event, a treasure room, a shop and a
boss. **Includes adjusting the dev tools** wherever building the demo exposes limits or wrong assumptions in them.

### 1e. `auto-battle`
**Purpose:** smart auto play as a player feature (client-only). Today the battle panel's Auto plays the first usable
ability on the first target, while the smart policy that the balance reports measure (`SmartController`, spec
`playable-demo` 3.9) is a dev tool left out of the player build. One policy, shipped: the battle panel's Auto and the
dev reports use the same system code, so the reports measure what players get. Abilities say what they do through GAS
tags (heal, revive, buff…) instead of the file-name guess the dev policy uses today, checked by the validator.
Player options to settle in the spec: Auto per battle or run-wide (and a setting), whether Auto may spend ults, a
Simple / Smart choice. Auto picks are ordinary player inputs in the action log (replayed and verified like manual
ones; no wire change); whether to record that a battle was played on Auto, for analytics (4b), is a spec decision.

### 1f. `ff7-ui`
**Purpose:** the game's look and battle screen, client-only (spec `specs/ff7-ui.md`). One theme with FF7 blue
gradient windows that every screen and every later UI element uses; a battle HUD with a party window (HP, MP, ult bar,
ULT button at any time), a command window (Attack, Ability, Block, Item, hints) and the Honkai turn order; on the
map, Isaac-style toasts (pickups, floor and chapter), a battle feed, and Equipment, Armor, Use Item, Use Ability and
Status screens. Built on the existing
Lyra-style UI framework and message bus; no wire change, run hashes and replays unchanged.

### 1f2. `keys-and-gear`
**Purpose:** the game mechanics the new exploration menus need (client-only, run rules, so run logs and hashes
change and the scripted run golden is regenerated on purpose). Keys: a second run currency like Isaac's; a cleared
room may drop one (seeded chance, a "You found a key!" toast); item rooms and shops are locked and cost a key to enter.
Gear: Accessory is a real armor slot with more accessories, Weapon is an equipment slot with more weapons, and use items
sit in Item slots. Equipping a piece or a use item another character holds swaps the two, as a logged run action.
Abilities and items say where they work with GAS tags (Field, Battle, or both), shown as [Field Only], [Battles Only] or
[Field and Battles] and checked by the validator; the Use Item and Use Ability menus read them.

### 1f3. `skill-points`
**Purpose:** a quick game design pass before the distributed slices. MP becomes Honkai: Star Rail's Skill Points
while keeping today's numeric scale (not 5 SP, but pools like 67, 143 or 205), with Persona as the reference for the
numbers: a basic attack gives SP back, an ability costs about two to three basic attacks' worth (a few cost about
one), so the turn rhythm is "attack, attack, ability" as in Honkai. Ability costs and the SP items (Ether and the
other MP restores) are retuned to match; the smart 4-member report stays the balance gate. Spec: `specs/skill-points.md` (done 2026-10-27).

### 2. `run-checkout` (Part A of `specs/server-authority.md`)
**First hookup to the server: runs, floor seeds, SQL, Redis.** The server starts a run and issues **floor seeds**
(HMAC of a server secret, the run id and the floor): floor 0 at run start, each next floor at the stairs. The client
generates and plays each floor offline from its seed. Contracts DTOs; SQL migration runner; Postgres schema
(`players`, `runs`, `run_floors`); `POST /runs`, `POST /runs/{id}/floors/{n}`, `GET /runs/current`, `GET /runs/{id}`;
Redis run-summary cache, delete-on-write, with Postgres fallback (**scenario 4**); `ruleset_version` hash computation;
`ServerBridge` + `ServerLink`; the client's **seed source** (local mode byte-identical to today). No action upload yet.

### 2b. `run-authority` (Part B of `specs/server-authority.md`)
**Auth, the action log, saves.** **Purpose:** the server owns the record of everything the player does; nothing is
trusted until verified.
- **Authentication** (bearer token; a dev token issuer until a real identity provider) on every player-state endpoint.
- **Every in-floor action is an async quick message**, battles included: applied locally at once, queued while
  offline, uploaded in ordered, idempotent batches (`(runId, seq)`), with a claimed **state snapshot** at each
  checkpoint (`start_run`, battle pending, `battle`, `next_floor`) so 4a can verify a floor's steps in parallel.
  Battles become `battle_sessions` rows on upload.
- **Gates:** the stairs need the floor's log fully uploaded; a won run blocks on "Verifying run…"
  (`Run:AutoApproveWins` stands in until 4a).
- **Local saves** and **resume without a save** (latest checkpoint snapshot + replay of the accepted tail on the
  client); the server's log always wins.
- Redis: **live presence** (sorted sets, heartbeat for "in battle"), **per-player rate limiting** (Lua token bucket,
  fails open), battle session cache.

### 3. `battle-verify`
A battle submitted in the run log (conditions + action log) → RabbitMQ job. Headless Godot verifier worker container
replays it and writes a verdict. `GET /runs/{id}/battles/{seq}` shows it. Retries, DLQ, `lock:battle:{id}`.
**Scenario 1** (duplicate submission), **scenario 5** (tampered log → 2002).
Redis: **verdict cache** for result polling (written after the commit) and **work-deduplication locks** (`SET NX` + TTL).

### 4. `settlement-outbox`
Reward settlement + outbox row in one Postgres transaction, then ack; unique constraint makes redelivery a no-op.
**Also in this slice (decided 2026-11-01): remove the `lock:battle:{id}` dedup lock that slice 3 added, or cut its TTL heavily.** A killed worker's lock outlives it for up to `LockTtl` (120 s), so its job waits about 2 minutes for a replacement worker (`specs/battle-verify.md` 8, item 2); correctness never depends on the lock, so it can go.
Outbox relay → Redpanda. **Scenario 2** (killed before ack), **scenario 3** (Redpanda down). (Since spec `drop-kafka` the
outbox carries only RabbitMQ verification jobs and scenario 3 is "RabbitMQ down"; since spec `kafka-jobs` the jobs go
to Kafka and scenario 3 is "Kafka down during uploads".)

### 4c. `economy-rewards`
**Purpose:** per-boss gem rewards from a server-owned, versioned `reward_rules` table, an admin endpoint and a console
command to set them, the ledger recording the rule version, and the account-economy boundary that slice 5's cards plug
into. Also carries the open item from slice 4: every outbox row stores the `traceparent` of its writer, so one trace follows a
battle from the upload through the relay and the worker to the event. Spec: `specs/economy-rewards.md`. Built before 4a;
needs slice 4 committed first.

### 4a. `run-verify`
**Purpose:** verify whole floors in parallel and keep the client within one floor of the server
("Run authority model"). Comes after the outbox because it publishes `FloorVerified` and anti-cheat events and the
run-end gate settles rewards. Same Godot verifier image, one step queue,
`verify.segment` (actions from a claimed snapshot, a battle included, and floor generation at `next_floor`; the
per-battle `verify.battle` worker of slice 3 was removed with this slice). A C# fan-in aggregator (process manager, idempotent, state in Postgres) checks the links between steps
and emits the floor verdict through the outbox. The `1107` stairs gate (the floor just played must be verified), the real
**run-end verdict** (removes `Run:AutoApproveWins`), `Rejected` + rollback to the last valid checkpoint, resume from
the latest *verified* checkpoint, verdicts pushed to the client, anti-cheat events, and the **floor read model** in
Redis (written when a floor's entry step is verified). Floor N+1 can't be generated ahead of time: its item pools
depend on what was seen and held on floor N.
**Also in this slice (decided 2026-11-02): pending gems.** Slice 4 settles completion-mark gems on a verified battle
while trusting its claimed conditions (`specs/settlement-outbox.md` 8, item 1). 4a adds `wallet_ledger.status`
(`pending`/`released`/`voided`): slice 4's grants start `pending`, are released when the fan-in aggregator confirms the
battle's conditions against the run state, and voided (with an event) if the floor is rejected or rolled back.
**Also in this slice (decided 2026-11-02): reject malformed replay requests.** Today `ReplayRunner` exits 1 for a request
it refuses (unknown content id, bad schema version, unknown field), the worker retries it five times, dead-letters it, and
the session stays `Submitted` with no verdict (`specs/battle-verify.md` 8, item 1). Give the runner a distinct exit code
(e.g. 3) and a `MismatchReason` (e.g. `MalformedRequest`) so the worker commits a `Rejected` 2002 verdict at once, no retries.
Changes `combat/` and the combat-replay-core contract, so it goes in with the rejection semantics. Test: a tampered
request with an unknown encounter id → Rejected 2002, one attempt.

> 🎨 Suggested design break 2, reward loop: payouts, post-battle results screen, progression pacing, more encounters.

### 4e. `player-inbox`
Added 2026-11-21 at the user's request (spec `specs/player-inbox.md`). A server inbox per player: rewards a verified run paid (written
by the verifier worker in the transaction that pays them), messages and gems from support or the developers (an admin endpoint now,
the web dashboard later); the game shows unread messages on the main menu one at a time, Isaac-style, and marks them read on the
server. With it: a finished run, won or lost, is verified before the main menu when online; offline or after Go offline it is kept in
the save and uploaded when the game is back online; every wait on the server offers Go offline. **Built just before 4b**, after the
5-series slices now in progress (user, 2026-11-21). **Changed 2026-11-29 (user): built after 4b, as its own service** (its
own database, notices and read state) **that consumes run facts from Runs and economy facts from Economy on Kafka**
(`specs/design/target-architecture.md`): a reward notice comes from Economy's `GemsCredited`, no longer written by the
verifier worker in the paying transaction. `specs/player-inbox.md` is revised to this before it is built.
**2026-12-05 (user):** built after 4j `challenges`, whose completions (one-time, a kill-count tier, a weekly win) are
among the notices the player clicks through after a run.
**2026-12-06 (user):** built after 4h and 4j: it consumes run facts, Economy's facts and `challenge.facts` at once, and the
challenge prompts move from the Challenges service's endpoint to the inbox (hidden from its list, shown as main-menu
prompts; spec `challenges` J12).
**2026-12-09 (user): built after 4h, before 4j;** completion prompts go through one pipeline, the inbox: any message can be
a prompt, shown on the main menu one at a time without opening the inbox; first producer Economy's `GemsCredited`, 4j's
`ChallengeCompleted` later through the same path. Spec rewritten (`specs/player-inbox.md`).

### 4f. `player-auth`
Added 2026-11-28 at the user's request. Real player accounts instead of the Development-only dev token: email and password
(sign-up, verification, login, reset; like Honkai) and Google sign-in (OpenID Connect with PKCE through the system browser);
the server keeps issuing the bearer tokens the game already uses, so runs, cards and the account session are unchanged; a
login screen before the main menu. Spec drafted 2026-12-01 (`specs/player-auth.md`).
**Changed 2026-11-29 (user): on Keycloak, not our own token service** (`specs/design/target-architecture.md`). Keycloak
runs in `infra/docker-compose.yml` with its realm as JSON in the repo; email and password (verification, reset) and
Google through identity brokering; the game signs in with the authorization code flow and PKCE through the system
browser and a loopback redirect, and refreshes silently; every service checks the tokens locally against Keycloak's
JWKS (asymmetric keys replace `Auth:SigningKey`); `economy-admin` and `ops-admin` become realm roles; a test realm with a
direct grant replaces the Development-only dev-token endpoint for `dev_run`, e2e and Locust. Built after 4i
`kafka-jobs`, before 4b.

### 4i. `kafka-jobs`
Added 2026-11-29 at the user's request, on a mentor's advice (`specs/design/target-architecture.md` section 6,
`specs/design/kafka-decision.md`; spec to write). One messaging platform: Kafka comes in (Apache Kafka in KRaft mode or
Redpanda, decided here) and RabbitMQ leaves. Only the transport of the verification jobs changes; the workers still read
and write Postgres as today (stateless workers are 4h). `verify.steps` keyed by `runId:stepNo` across many partitions,
so a run's steps stay parallel and the `RunAggregator` joins them as before; one job at a time per partition, the offset
committed after the Postgres commit, the partition paused during a replay; retry topics for today's 5 s / 30 s / 120 s
tiers and a dead-letter topic with the ops redrive; the outbox's only destination becomes Kafka; queue depth and age
become consumer lag (metrics, Grafana, alerts). Acceptance scenario 2 becomes "killed after the Postgres commit, before the
offset commit", scenario 3 "Kafka down during uploads"; `Rpg.Verification`, the worker, the compose file, `dev_stack.sh`,
`tools/e2e.sh` (vhosts give way to topics or consumer groups per scenario) and every scenario that runs the worker move
with it. Measured against the load-test baseline: p99 verification latency and lag in a spike, the cost of Kafka's job
semantics. Built after the baseline, before 4f.
**Built 2026-11-29** (`specs/kafka-jobs.md`): Redpanda, 64 partitions, retry topics held by the worker's retry consumer,
static membership, a slot watchdog and a stale-step sweeper; the e2e scenarios use a topic prefix per scenario. The
baseline is part of this slice, measured 2026-11-30 (spec 5.4).

### 4b. `game-analytics`
**Purpose:** understand how the game is played (`specs/design/game-design.md` section 10): general player
behaviour, not per-player pricing. The facts are already in Postgres (runs and their actions: room entered, item picked
up, event decision, field use; battle sessions with their moves and result; the ledgers): views and aggregates over those
tables (spec `drop-kafka`: no event log), filterable to verified runs; a read API
for aggregates: most played characters and parties, most used moves, most picked-up items and who holds them, event
decisions, how far runs get, encounter wins and losses, each filterable to verified runs. Pack and dust
figures join in slice 5. No item, character or move ids as Prometheus labels.
Redis: **live analytics counters** (`HINCRBY` / sorted sets, for the live tiles; Postgres keeps the history) and
**leaderboards** (sorted sets, fastest clear and deepest floor per character, **verified runs only**, rebuildable from
Postgres). **Anomaly flags** (too-perfect play, abandon rate, inhuman action speed) computed over the tables feed a delayed
review queue, not instant bans.
**Kafka's role here: dropped by `drop-kafka`, then back (user, 2026-11-29, later the same day; why:
`specs/design/kafka-decision.md`, design: `specs/design/target-architecture.md`).** Analytics becomes its own service
with its own store, so it can no longer read Runs' or Economy's tables: it consumes their facts from Kafka, newly
designed for it (never the removed events): `run.actions` (every accepted action, through the outbox, the facts
analytics needs from runs) and the run facts. The broker is already there (4i); this slice adds the first fact topics and
their consumers, with no saga, and is built after 4f. The
plan of 2026-11-28 below is the design again: Kafka earns its place only with several independent readers of the same
facts, so this slice gives it real consumers: the analytics projections (Postgres tables, idempotent by event id, rebuildable
by resetting the consumer to offset 0), the Redis live counters and leaderboards, and the recent-events table slice 7's
dashboard polls. With them: events partitioned by player id (per-player order), an idempotent consumer table
(`processed_events`), a dead-letter topic for poison events, consumer lag in Grafana, and a schema registry with a
compatibility check in CI. A short decision record (`specs/design/`) says why Kafka here and when Postgres alone would be
enough (one reader, small volume; since 2026-11-29 the inbox is a consumer too, 4e). Optional comparison: CDC
(Debezium on the write-ahead log) against the polling outbox relay.
**Open question (spec time):** analytics tables in the main Postgres, a separate analytics database or schema, or a
column store (ClickHouse)? A separate store isolates analytics queries from gameplay writes and is the textbook reason
for streaming through Kafka; the main Postgres is simpler for a demo. A separate database or schema on the same
Postgres server is the cheap middle ground. (2026-11-29: the main Postgres is out, since Analytics owns its own store;
a separate database or a column store remains open; Kafka or Redpanda is decided in 4i.)

### 4j. `challenges`
**2026-12-06 (user): spec written (`specs/challenges.md`); Challenges is its own service with its own database, paid
through Economy's grant consumer; built after 4h, before 4e.** **2026-12-09 (user): built after 4e; its prompts are inbox
messages (spec `challenges` section 10).**
Added 2026-12-05 at the user's request (spec to write: `/spec challenges`). Puts 4d `economy-challenges` (a reward per
challenge id, paid once per cycle after verification, weekly ISO-week cycles, conditions as Godot content) to real use
with a **Challenges** button on the main menu: a screen listing every challenge, its progress and what it pays.
- **One-time challenges:** completed once per account, never reset. Examples: hold item X and item Y together; beat The
  Void for the first time; reach floor N for the first time; beat a boss for the first time.
- **Tiered kill counts**, per enemy and per boss, counted across the account's runs: a tier completes and the next goal
  appears, the count never drops. Enemies 10 → 50 → 100 → 250 → 500 → 1000; bosses 1 → 5 → 10 → 20 → 50 → 100 (five
  or more tiers, continuing upward). 4d says "no tiers"; this slice changes that rule.
- **Weekly challenges** (Isaac-style completions), reset every ISO week: win a run with a class (win a Void run with
  the Archer, a chest run with the Pyromancer), and randomized compositions: beat a run with a set party drawn from a
  seed the server issues for the week, the same for every player.
- **Notices:** completing a challenge shows a click-through notice when the run ends. Until 4e the Challenges screen
  marks what is new; with 4e the notices come from the inbox (challenge completions are among the economy facts it
  consumes).
- **Why after 4b:** progress (kills per enemy, floors, items held, wins by class) is counted from verified runs' facts,
  the fact topics 4b creates. **Why before 4e:** the inbox spec is revised for Kafka anyway, so it is written once with
  challenge notices in it.
- **Decided (user, 2026-12-05):**
  - Only verified server runs count; offline runs never do.
  - Counting starts when the slice ships: runs before it are not counted, even though their logs are stored.
  - Every challenge and every tier pays the gem price of one pack, for now (a server-owned reward rule, so it can be
    tuned later).
  - "Win with the Archer" means the Archer is in the winning party; solo or not doesn't matter.
  - One-time challenges also include winning with a party of only 1, only 2 and only 3 characters.
  - One weekly random-party challenge: a fully random party, drawn from the week's server seed (the same for everyone).

### 4h. `economy-split`
Added 2026-11-29 at the user's request (`specs/design/target-architecture.md`; spec to write). Economy becomes its own
service with its own database: wallets, ledgers, reward rules and cycles, completion marks, cards, packs, pity and the
account session move out of the run database, with their own outbox publishing economy facts. Payouts come from run
facts (`PrefixAdvanced` releases, `RunRolledBack` voids; a rollback wins over a late release; idempotent by event id);
the run start asks Economy synchronously for party ownership, the card pool and the session; the dust run lock reads a
local view of active runs built from run facts (or a synchronous call, spec time); the login reward is paid in the
session-start transaction. With it, the verifier workers become stateless: Runs builds each `StepRequest`, the worker
publishes the verdict on `verify.verdicts`, Runs applies it in one transaction and settlement leaves the worker. Acceptance scenarios 1-3
are proven again across the boundary, and the load test runs again against the baseline. Optional
later: a card market inside Economy (atomic trades, `TradeCompleted` fan-out).
**2026-12-06 (user): moved first, built whole, before 4j and 4e.** It also moves 4b's consumer loop and the outbox
relay into `Rpg.Hosting` for every service (spec `challenges` J14), and it hosts the grant consumer 4j needs
(`rpg-economy-grants` on `challenge.facts`, built with 4j).
**2026-12-06 (user): spec written (`specs/economy-split.md`).** The login reward named above is not part of 4h: it gets
its own slice. `economy.facts` is published with no consumer; Analytics' consumer is 4k.
**As built (2026-12-07, six pull requests; the spec is the authority):** payouts come from `run.verified` (a battle is
paid when its `ActionVerified` arrives; no pending, release or void, E3), not from `PrefixAdvanced` / `RunRolledBack`;
the dust lock is taken by the run-start call and released by `RunEnded`, orphans checked on demand (E8); the workers
fetch each step's input from Runs (claim check) and publish verdicts in Kafka transactions (E4-E6); every ended run gets
one final fact, `RunVerified` or `RunRejected` (E19). Runs' copies of the economy tables were dropped by its migration
0023 (PR 6, the contract step).

### 4k. `analytics-economy`
Added 2026-12-06 at the user's request (spec to write). Analytics (4b's service) consumes `economy.facts` (4h) and
`challenge.facts` (4j) into projections and views: packs bought and opened, cards pulled and auto-dusted, dust earned and
spent, crafts, gems credited by reason, challenge completions; the "packs and dust" figures of `game-design` section 10.
The same consumer template (`FactConsumerHost`, processed events, parking, lag) and the same rule: no card, item or
challenge id as a Prometheus label. Built after 4j and 4e, when all three fact streams exist.

### 5. `card-collection` (replaces `gacha`, 2026-10-26)
**Purpose:** Hearthstone-style collecting instead of gacha pulls. Every playable character and every item is a
**card** in the player's account collection.
- **What owning a card does:** one copy unlocks it (a character becomes playable; an item enters the run's item
  pools). **A card is owned once** (decided 2026-11-09): there are no eidolons and duplicates add no power, so a copy
  of a card the player already owns is **auto-dusted on arrival** (from a pack; a card that is already owned can't be
  crafted). Ownership is therefore a set, not a count.
- **Rarities:** characters are always **Mythic**, a tier above Legendary (decided 2026-11-09); items are Common, Rare, Epic or Legendary.
- **Core set (Hearthstone's Basic set; decided 2026-11-09):** a fixed set of cards every account owns from the start:
  the starter characters and a baseline of items. Core cards are always in the run's pools, can't be dusted, and are
  never crafted or found in packs. The item pool of a run is the core set plus the collected cards, so the pool is
  never tiny: a player can't strip a collection down to one strong card and get it every run. Collected cards are
  typically stronger items (and the remaining characters), which is why players want them. **Size and shape:** each
  item card already carries the room pool it spawns in (`Pool.Treasure`, `Pool.Shop`, `Pool.Boss`, `Pool.Void`,
  `Pool.Food`, `Pool.Chest`). The core set gives the standard pools (item room and shop) **30 cards each** and the Void pool
  **15** (decided 2026-11-09; no outside benchmark). **There is no Vault pool** (decided 2026-11-09, after this section was first
  written): the Vault floor's treasure rooms draw from `Pool.Treasure` like any item room, and `Pool.Vault` was removed from the
  content and the tag registry, so there is no pool to size and no new Vault items to make.
  The existing demo items become the first cards: the core cards are picked from them, the rest are collectible, so
  a collected card adds to a pool the core set already fills. Only the room pools carry a size
  target; `Pool.Food` and `Pool.Chest` are plain tagged pools with no minimum. Today's demo pools hold 77 Treasure, 39
  Shop, 21 Boss, 15 Void and 4 Food items (and, before the Vault pool was removed, 10 Vault). Decided 2026-11-09: **Boss stays at 21**
  (all core, no 30 target for now) and **Void starts entirely core** (it already meets its 15).
  **Which items are core:** by lowest rarity first (Common, then Rare, then Epic, then Legendary), so the collected
  cards are the stronger ones; an item counts in every pool it belongs to, so the picks are made against the 30 / 15
  targets jointly, with ties broken in the spec. Boss and Void are all core, so their Epic and Legendary items are core
  by exception. A pool that already hits its mark grows later: new cards arrive as **expansion sets** (a card set tag,
  like Hearthstone's expansions and booster sets), which is new content with no schema change, and packs can draw per
  set. Collected cards add to the pools. Which cards are core
  is content (a card set tag beside the pool tags); the balance gate is tuned on the core pool alone, the worst case for
  a new account (the retune is slice 5c, below).
- **Pity timers (Hearthstone-style; decided 2026-11-09):** per pack type and rarity, for Epic, Legendary and Mythic: the Nth pack since that rarity last dropped contains one, and a player's first packs of a type guarantee an Epic within 5, a Legendary within 10 and a character (Mythic) within 15. Set 2026-11-09: Epic pity 10, Legendary pity 20, Mythic pity 30 (Hearthstone: Epic 10, Legendary 40, first set 10); fine-tuned in 5c.
- **Core characters:** 6 starter characters are core. A won run that is still Verifying keeps its lock and the client cannot leave to the main menu until the run is accepted. In server mode all currency and ownership live on the server; local mode only has a configurable test pool.
- **Two currencies:** **gems** (from completion marks) buy **packs**; **dust** comes only from dusting cards.
- **Packs:** several pack types, each with its own card list and rarity odds. Opening is server-side, on a pack RNG
  separate from combat RNG, recorded for audit.
- **Dust:** any collected (non-core) card can be dusted for a flat rate per rarity, also during a run (7e2). Dusting
  removes the card from the account (as in Hearthstone); there is no trading between players. Auto-dusted duplicates are
  the main source of dust.
- **Crafting (Hearthstone-style):** any card can be crafted for dust at a fixed cost per rarity, whatever set it is from,
  so every card is reachable without trading. Dusting pays a fraction of the craft cost (Hearthstone: a quarter), so
  crafting is a dust sink. The costs and refunds live in a server-owned, versioned table like the reward rules, so
  retuning never changes the ruleset version.
- **Run lock (removal only; decided 2026-11-09):** cards can always be acquired (packs, crafting) while a run is active,
  and a card acquired after the run started never affects it. Every card acquired before the run started is locked: it
  can't be dusted until the run ends or is cancelled, because the run's pools and party were built from it. Each card has
  one acquisition time, compared with `runs.started_at`. The lock **never expires**: an idle or abandoned run keeps
  it until the player cancels the run. Trying to dust while a run is active gets a `409` naming the run, and the client
  shows a pop-up offering to cancel it (the cancel path ends the run as abandoned, not as a death; starting a new run
  already abandons the previous one). A duplicate that arrives during a run is auto-dusted as usual, which never touches
  the locked copy. Verification does not depend on the lock (the run's start inputs are stored at run start); the lock
  stops a player taking dust from cards the run is built on.

Server: account collection (one row per player and card, with its acquisition time), currency ledgers and pack catalog in Postgres; collection, pack, dust and
craft endpoints (blocking account actions, idempotent by request key); currency changes and card moves in one
transaction with an outbox row (pack opened, card dusted, card crafted). Contracts: the collection, plus the unlocked
characters and items (the run's pool) in the run's starting state.
Redis: **pack catalog cache** (pack types, odds and card lists; Postgres is the source; invalidated when a pack
changes).

**Account rules** (requirements of this slice): ownership is one row per player and card with the time it was acquired
(the run lock compares it with the run's start), and every card move is also a ledger row; every gem or dust change is a ledger row with a reason, a
reference id and an idempotency key (the wallet ledger pattern, extended to dust); account actions (pack open, dust,
craft) are idempotent by request key, like the run endpoints; every card or currency move writes an outbox event, so
analytics needs no backfill.

> 🎨 Suggested design break 3, card feel: sets and rarities, dust rates and craft costs, pack odds, which cards are core and their sizes per room pool,
> pack-opening animation.

### 5a2. `vfx-content-pass`
Added 2026-11-09, right after slice 5a. Adds effects to the abilities, statuses, items and events made before the FX framework
existed, by a proposal pass the user approves (it edits existing content).

**Requirement from the user (2026-11-09):** the generic hit spark that slice 5a put on `content/demo/effects/damage.tres`
(`Cue.Fx.HitSpark` in `application_cue_tags`, so every damage application sparks the same way) was accepted for now and must
be **tuned in this slice**. There must be no one generic effect on every damage proc: poison, bleed, burn and other DoTs show
their own effects, and hits differ by damage type (and crit, weakness, break). A cue only receives its target, so per-hit
variants need either separate damage effect variants with their own cue tags, or a listener on `Message.Battle.Damage` (it
carries the hit tags) with a tag filter, which `FxListener` does not have yet. Decide the approach in this slice's spec.

### 5a3. `vfx-stencil`
**Done 2026-11-12** (PRs #21–#24). The experiment, its findings and the open items are in `specs/vfx-stencil.md`; the technique as a reusable reference is `specs/design/stencil-over-own-unit.md`. The text below is the original plan.

Added 2026-11-10 from the VFX playtest (`playtest-fixes` B14), as the user's next task. Stencil buffer support for the project,
with effects as its first user. Today an effect on a unit is kept from being cut by that unit's own mesh by a depth bias (the
unit's radius, Unreal's Pixel Depth Offset), so it still shows through a unit standing less than the bias in front of it. With
stencils, each unit view writes its own value, and an effect on a unit draws over pixels holding its unit's value whatever their
depth, and everywhere else with the normal depth test and no bias. It then draws over its own unit and is hidden by every other
unit, wall and the floor at any distance.

**Reference design: Unreal's Custom Depth-Stencil, as Lyra uses it.** Lyra turns it on (`Config/DefaultEngine.ini`:
`r.CustomDepth=3`, enabled with stencil) and marks its damage-number meshes with `SetRenderCustomDepth(true)` and
`SetCustomDepthStencilValue(123)` so post-process materials can opt them out (`LyraNumberPopComponent_MeshText.cpp`). The model:
a value 0–255 per object, set as data on the object; a buffer of those values that materials **read like a texture** and decide
about in their own code (outlines, x-ray silhouettes, masks). We follow it: a value per unit view set as data, a named table of
values (no magic numbers like Lyra's 123), and readers that decide in their own shader. Using it to draw an effect over its own
unit is our own use: Unreal effects usually do that with Pixel Depth Offset (what we have), a camera offset or no depth test.

**Two implementations, both prototyped and compared (user, 2026-11-10: test both):**
- **(a) Godot's built-in stencil test** (`stencil_mode` in spatial shaders, present in 4.7.2): the units write their value; an
  effect draws in two passes (its own unit's pixels with no depth test, everything else with the depth test). Simple and fast,
  but the comparison is fixed render state, and the reference value may be baked into the shader code (per-slot shader variants).
- **(b) An Unreal-style readable stencil texture:** the unit views' values rendered into a texture of their own (for example
  through a `CompositorEffect` or an extra pass), which effect shaders sample next to the scene depth. One pass, the unit's value
  an ordinary parameter, closest to Lyra; more to build. A Godot shader cannot read the stencil buffer as a texture as far as
  we know (to confirm).

The spec decides:
- a system table of stencil values (units by battle slot, reserved ranges for later outlines, target highlights and silhouettes
  behind walls), so features never collide;
- how a unit view carries and writes its value (as data on the view; the cube material in `presentation/` changes with the
  user's OK; humanoid materials later);
- how an effect knows its unit (its anchor), and effects with no unit (the depth bias stays as the fallback);
- the depth fade away from its own unit as classic soft particles;
- how Godot sets the stencil reference (in shader code or per material) and whether a shader can read stencil values;
- proof: both prototypes in the gallery on the same scene (two cubes close together, an effect on the back one, a floor ring,
  a big disc into the floor), compared on look, cost (passes, shader variants, frame time) and how well each serves later
  outlines and silhouettes; the user picks one; then battle shots and tests.

### 5a4. `cube-style`
Added 2026-11-12. The units stay cubes as an art choice (no humanoids; Mixamo and Quaternius characters were weighed and
rejected: mixed styles and a cost per unit that would shrink the cast). An art experiment in rounds, each ending at a user gate
with comparison shots: the stage (lighting and a mood per chapter, bevelled cubes with rim light), attachments built from
primitives (hats, crowns, horns, wings, weapons), downloaded single models (Poly Pizza, recoloured) only if wanted, then the
roll-out. Presentation only: the data lives in `presentation/`, outside the ruleset version. Spec: `specs/cube-style.md`.
Card art is decided separately (5b): data-driven frames, game-icons glyphs, the existing effects.

### 5a5. `floor-chests`
Added 2026-11-13 at the user's request. **Order (user, 2026-11-13):** right after 5a4 `cube-style`, before 5e `audio-pass`. A dropped chest stays in the room where it dropped and is
opened there, like Isaac's chests, instead of going straight to the chest inventory (spec `keys-and-gear`). **A chest works like a
shop (user, 2026-11-13):** paying its key opens it, and its rewards spawn as pickups inside the chest, in that room, the way a shop
slot holds an item for a price; taking them is a separate choice, so the player may leave an item in the chest (it stays there,
like an unbought shop item). Only items and armor wait in the chest; a reward that is not an item (keys, coins, a golden key, a
map reveal) is given as soon as the chest opens (user, 2026-11-13). The chest shows open and filled while it holds something, open and empty after. A rule change: the
room holds the chest and its pickups (run state and hash), `open_chest` names the room's chest, the bots and the console follow,
and the run goldens are re-recorded. It reuses the shop's pickup path, so most of the machinery exists. The 3D chest (closed, open and filled, open and empty) is drawn in 5a4 `cube-style` (Set K). **Review (user, 2026-11-14):** the rewards pop out of the chest onto the floor next to it (the chest stays, open and empty; the filled state is not used), old saves are refused, a chest with no room is a validator error, `open_chest` reports its offers (`OfferSource.Chest`), and the map tints a room holding a closed chest or a free untaken pickup.

### 5b0. `pack-shop`
Added 2026-11-15 at the user's request, split out of 5b `card-ui` and built before it. Hearthstone's pack model: packs are bought
with gems in a shop and owned unopened; opening spends one owned pack (today an open charges gems). Server half only: the pack
inventory and its ledger, `POST /packs/{id}/buy`, open spending an owned pack (409 1411 when there is none), the owned packs in the
collection, the `PackPurchased` event, metrics and tests, plus `ServerLink.buy_pack` and the console's `packs buy`. The Shop and
Open packs screens are 5b. Spec: `specs/pack-shop.md`.

### 5b. `card-ui`
Added 2026-11-09, right after slice 5. The screens for the card system, built on the UI framework and the FF7 theme:
the collection (browse by set, rarity and room pool, a core badge, owned or not), pack opening, dust and craft with their
costs, and the pop-up that offers to cancel the active run when a dust is refused by the run lock (409 naming the run).
Local mode keeps working without cards (the core set only).

**Look and feel (user, 2026-11-09), carry into the `card-ui` spec:**
- Aim for an almost 1-to-1 mapping of **Hearthstone's** collection viewer and pack opening: browsing the collection
  (card grid with page turning, set/cost/rarity filters, owned and golden-style states, a crafting/dust side panel)
  and the pack opening (the pack bursts, cards fan out face-down, flip one at a time with a rarity-colored flash,
  extra drama on Epic/Legendary/Mythic and on pity hits).
- It reaches the player only through **Open packs** and **View collection**. The **main menu is not redesigned**;
  the new screens keep the **current FF7 window theme** (`ui_theme.tres`, Chakra Petch) for chrome, buttons and text.
- Hearthstone's card screens have **3D elements** (cards and packs are 3D objects that tilt, flip and catch light).
  So these screens are **hybrid**: a 3D stage (`FxStage`, a SubViewport) under 2D chrome. Our own art and layout in
  that style; Hearthstone's assets are not copied.
- All glow, burst, flip and shake effects come from **`vfx-framework` (5a)** as `FxDefinition` data; this slice authors
  effect data (rarity colors and parameters, the pack-opening choreography), not a new effects system.
- Built on the UI framework (`UIPolicy` states, `UIScreen`s, shared components, Back top left, hover previews, click
  selects) and the server calls already in `ServerLink`.

### 5b2. `item-cards`
Added 2026-11-13 at the user's request, a small slice right after 5b `card-ui` (it reuses that slice's card look). Items on
the floor (pedestals, shop shelves, drops) show as **floating cards** that turn and bob up and down with a particle effect around
them, in the style of Risk of Rain 2's item pickups (the user brings reference screenshots when this slice is specced). The card
face comes from 5b's data-driven frames and icons; the motion and particles are `vfx-framework` data.
**Rarity outline (user, 2026-11-13; references `H:\assets\references\ror\`: white, green, red, void):** every floor item has a
silhouette outline in its rarity's colour, and the effect around it grows with the tier, as in Risk of Rain 2: Common a thin plain
outline; Rare a glowing outline; Epic adds sparks; Legendary adds rising ribbon trails and a glow pool on the floor. Corrupted
`Pool.Void` items use a magenta outline (RoR's void tier) whatever their rarity (confirmed by the user, 2026-11-13). One outline and one
aura effect with a `color` and a tier parameter, not one per rarity. Keys and armor pickups got
their own 3D icons in 5a4 `cube-style` (Set K). Presentation only.

### 5b3. `floor-rooms`
Added 2026-11-15 at the user's request, **its own slice before 5c `card-balance`** (the room changes first, then 5d `unique-events`, then the balance on top).
The user's playtest note: players barely get the chance to find items, and the floors are too small. Room changes:
- **Bigger floors**: more rooms per floor (the floor generator's room counts per chapter or floor).
- **A challenge room on every floor**: three waves of enemies, one after another; it **spawns on every floor except the
  last one (the Vault or the Void, by route)** (guaranteed, user 2026-11-21; was "has a chance to spawn"), and clearing it **rewards an item**.
- **An armory wherever the item room or shop spawns** (user, 2026-11-21; key-locked like them): it gives an **armor piece or a weapon** (equipment only).
- **Item rooms give items only** (today item rooms and pedestals draw from one pool with equipment; the armory takes over the
  equipment).
A rule change: the floor generator, the run hash and the run goldens change, the bots learn the new rooms, and the balance gate is
re-measured afterwards in 5c. Rooms need looks (the challenge room, the armory) in the cube style.

### 5g-5j. `bot-play`, `item-power`, `level-cap`, `second-pack`
Added 2026-11-22 at the user's request, **before 5c**, in this order:
- **5g `bot-play`** (`specs/bot-play.md`): the smart run bot explores, places items, wears and upgrades gear, shops and
  uses field actions by role and fit tags, measured as spread vs carry profiles. No rule change; the `auto` policy and
  the run goldens stay as they are.
- **5h `item-power`** (`specs/item-power.md`): about 40 new run-winning and stronger base items and gear, with the
  kernel hooks the procs need; the weak items stay (5c may revisit them).
- **5i `level-cap`** (`specs/level-cap.md`): cap 50, typical end level about 30, tapering growth, moves to 50.
- **5j `second-pack`** (`specs/second-pack.md`): the Blood Moon pack (24 cards, the Vampire, the Lifebinder, a third
  character to design in its own chat), on the real card backend.

### 5c. `card-balance`
Added 2026-11-09, after 5b. **Now after 5g-5j (2026-11-22)**: the gate is re-measured with the new bots, items, levels
and pack in place. The game balancing pass for cards: retune the win-rate gate on the core pool alone (30 / 30 / 21
/ 15 / 15 per room pool; the 31.8% figure was measured on the full item pool), then pack odds and prices in gems, dust
and craft costs and refunds, and the gem income per run against them. Also here (decided 2026-11-09): **four new Food items** (Food holds 4, all core, today; this takes it to 8). Design break 3 (card feel) belongs here. Also here (user, 2026-11-15): **more player agency over items** (players barely get the chance to find items today) and **more keys in a run** (keys are very scarce), measured on top of 5b3 `floor-rooms`. **Start from 5d's measured balance (2026-11-22, `specs/event-pass.md` section 8):** the smart gate fell from 31.2% (`main`) to 11.8% with the event pass; event frequency explains about a third (18.3% with the nook back at weight 1), healing diluted among 50 events and event fights most of the rest; 3-4 lone-survivor battles per 600 runs hit the turn cap.

### 5d. `unique-events`
Added 2026-11-09, next to 5c (the gate moves, so both are measured together). **Order (user, 2026-11-15):** its own slice
after 5b3 `floor-rooms` and **before 5c `card-balance`**, since it changes the balance before the last tweaks. Spec `specs/unique-events.md`: an event picked
from a chapter's event query appears at most once per run (seen = placed on a floor, so it holds inside a floor too; an exhausted
pool gives a normal room of the same type (user, 2026-11-21; first an empty room); fixed room events and the rest stop stay repeatable), and a drained item pool gives a food item instead of the
fallback item (like Isaac's drops; named items may repeat, user 2026-11-21). Decided 2026-11-09; implemented before 5c (user, 2026-11-15). **More events** in the demo content come with it (moved here from
5c, user 2026-11-15), so the one-event-per-run rule rarely runs a chapter dry. **2026-11-21 (user):** the events are spec `specs/event-pass.md` (part 1 of 5d): 50 events (general, found, per chapter), event rooms cut from 40-50 to ~15 per run, class choices (FTL-style), choice tags for the bots, and event-only curse and boon items. Client only; the run hash gains `events_seen=`
when not empty, so the committed run goldens may change and the balance gate is re-measured.

### 5e. `audio-pass`
Added 2026-11-13 at the user's request, a small slice of its own (to be discussed in a separate chat before `/spec`).
**Order (user, 2026-11-13):** after the 5a4 `cube-style` roll-out to the remaining units and 5a5 `floor-chests` (added 2026-11-13), before 5b `card-ui`. A new
sound-effect bank to replace or extend the RTP pack in `presentation/audio/rtp/`, plus **volume sliders** on the Settings
screen (Master and effects, a music bus only if music comes later; Godot audio buses, saved in the Settings). **No music is
needed** (user, 2026-11-13). Licence first: only CC0 or clearly redistributable packs (the repo is public), each credited in
`CREDITS.md` (spec `cube-style` 3.7). OFF (Mortis Ghost, 2008) was raised and ruled out: its soundtrack by Alias Conrad
Coldwood is a free download (2017) but carries no reuse licence, and the 2025 remaster itself replaced it because the
composer would not sign the rights over; its sound effects only if they come from an openly licensed source. Also check
where the shipped RTP pack comes from: RPG Maker's RTP is licensed for games made with RPG Maker. Candidates: Kenney's
audio packs (CC0), OpenGameArt filtered to CC0, the Sonniss GDC bundles (royalty-free; check redistribution in a public repo).

### 6. `observability`
End-to-end traces HTTP → outbox → RabbitMQ → worker → Postgres (no Redpanda since spec `drop-kafka`; Kafka on Redpanda
in place of RabbitMQ since spec `kafka-jobs`). Metrics: verify latency, queue age,
`error_code="2002"` rejections, outbox lag, battles started and verified per minute. Grafana dashboards provisioned
as code, including **battles per minute against server load** (CPU, memory, latency, queue age) on one panel.

### 7. `live-dashboard`
**Superseded by `specs/live-dashboard.md` (reviewed 2026-12-13).** The text below is the pre-split plan, kept for history.
React/TS `web-dashboard` that **polls** the API (no push channel: SignalR dropped, user 2026-11-28; the game already polls
its verdicts): a live feed of battles, packs opened and rollbacks, read from the tables (`battle_sessions`, `pack_openings`,
`run_rollbacks`; spec `drop-kafka`).
**Live monitoring** (players online, players in a battle, runs in progress, service health) and **player analytics
pages** over the `game-analytics` read API: characters and parties, moves, items picked up, event decisions, runs,
encounters, packs and dust flows, leaderboards.
The compose demo runs two API replicas behind a load balancer: any replica serves the dashboard, since it reads shared
state (Postgres, Redis), never a socket it holds.

### 7b. `data-retention`
Added 2026-11-08, before load testing so slice 8 measures table growth. Nothing is ever purged today: published `outbox`
rows, `run_steps`, the voided archives (`run_actions_voided`, `battle_sessions_voided`), settled `battle_sessions` and
`run_actions` of finished runs, and the ledger all grow without bound. For each table a decision (spec first): the outbox
(verification jobs only since drop-kafka) is purged once published; the voided archives and `run_rollbacks` are evidence
(the rollback trail) and are kept N days, then moved to cold storage or dropped; `run_steps` and the claimed logs of verified, finished runs
can be dropped after the analytics projection (4b) has read them; the wallet ledger and completion marks are never purged
(they are the account's record). **Rule (user, 2026-11-29): no history is purged before 4b's aggregates or an
archive cover it.** The tables are the only record of what happened (drop-kafka removed the event copies), so the
retention job deletes a row only once analytics has read it or an archive holds it. A retention job (a BackgroundService with a lease, batches, metrics) and a test per
table, including that a purge never touches a row a verifier or the relay can still read.
**Also (spec `challenges` 12, 2026-12-09):** the services' processed-events tables (`challenge_processed_events`, Economy's and
the Inbox's) and the Challenges outbox grow too; the same rule applies.

### 7b3. `topic-ids`
Added 2026-12-15 (user, during the `apache-kafka` review, its Q2): a follow-up to `data-retention` that closes its F12
known limit. Today a consumer that is down while its topic is deleted, recreated and refilled past the old offset sees no
gap and skips the new messages up to its watermark (DR6). Fix: a `topic_id` column in the four watermark tables
(`economy_consumer_offsets`, `challenge_consumer_offsets`, `inbox_consumer_offsets`, Analytics' `consumer_offsets`);
`FactConsumerHost<T>` looks up the topic's id on partition assignment (`DescribeTopicsAsync`), and a changed id resets
that topic's watermark and counts as `topic_recreated` with its own alert (spec `topic-ids` Q2, in place of `watermark_gap`). Docker test: the consumer stopped, its topic deleted, recreated and
refilled past the old offset, then started: every message is processed. F12's known-limit text in `specs/data-retention.md`
is updated. 7b2's spike checks first that Confluent.Kafka 2.16 gets a topic id from the pinned Kafka 4.x.

### 7b4. `api-gateway`
Added 2026-12-16 (user): `Rpg.GameServerApi` is Runs **and** the edge (authentication, rate limits, presence, the YARP
proxies to Economy, Inbox and Challenges), so a Runs outage takes the wallet, inbox and challenges with it and another
team's endpoint is a Runs change. Split: a thin config-driven YARP `Rpg.Gateway` on :5000 (the game's URL, unchanged)
with early token validation, the per-player rate limits, a coarse body cap, presence and 503 1501 per service; Runs
behind it on :5600, keeping its exact upload limits and decompression. Every service still validates tokens. No logic in
the gateway, no rename of `Rpg.GameServerApi` in this slice. Before 7c so slice 8 measures the final topology. Spec:
`specs/api-gateway.md`.

### 7c. `data-lake`
Added 2026-12-14 (user, during the `data-retention` review, its DR10): a local data lake, so the fact topics can expire
like most companies' do. Object storage (MinIO in compose, S3 in the cloud), a sink that copies every fact
(`run.actions`, `run.facts`, `run.verified`, `economy.facts`, `challenge.facts`) into files by topic and day, a way to
read it (replay into a consumer for a rebuild; a query engine such as DuckDB to look), and then a finite retention on
the topics. **Rule:** no topic gets a retention before the lake holds all of it and a rebuild of Analytics from the lake
is proven. Open for its spec: the sink (Kafka Connect's S3 sink or Redpanda Connect, licences checked), the file format
(Parquet or JSON), the topics' new retention.
**Rule (user, 2026-12-16, spec `topic-ids` L1):** a restore from the lake goes only into fresh consumers (an empty
database), never into a recreated live topic: a consumer's watermark starts fresh on a new topic id, so old facts copied
there would apply twice once their receipts are purged. The same rule prevents `topic-ids` L4 and L5: copied into a live topic faster
than a running consumer fetches, facts below its old position are never read.

### 7e. `read-optimization`
(Was 8a `redis-per-service`; a slice of its own since 2026-12-26, user. This section is the first plan; the spec decides.)
Added 2026-12-16 (user): then the first part of 8, so its load runs can measure how often each service's cache misses and the
caches can be adjusted. Today one Redis instance is shared by the gateway (rate limits, presence), Runs (run and battle
caches, locks, floor read model, verdict cache) and Analytics (leaderboards): the one store the teams still share, so one
service's memory pressure or a flush reaches the others.
- **One Redis per service** that uses one (the gateway, Runs, Analytics, and Economy, Inbox and Challenges once they cache):
  compose, the dev stack, e2e, an exporter each, Grafana. **The existing Redis becomes Runs' own** (user, 2026-12-16):
  Runs keeps it and its keys as they are; the gateway (rate limits, presence) and Analytics (leaderboards) move to new
  instances of their own, starting cold (Redis is never the source of correctness, so a cold start is enough).
- **Shared cache helpers in `Rpg.Hosting`**: write-through and cache-aside (below), the versioned compare-and-set, and
  `rpg_cache_requests_total{cache, result}` (`hit`, `miss`, `error`; `cache` a fixed name, never an id).
- **Which strategy where (user, 2026-12-16; never write-behind: Redis would hold the only copy until a flush):**

  | Cache | Strategy |
  |---|---|
  | Runs' run summary (`GET /runs/{id}`, `/runs/current`) | **Write-through** after the Postgres commit, with a **versioned compare-and-set** (below); moves from cache-aside to this. The one hot cache in Runs: the game polls it while it waits, at the stairs, at a run's end and on resume, and it is the roll-up of the verdicts (`VerifiedSeq`, `Epoch`, `Final`). The client sends the version of the summary it last saw (a version token, below); Redis answers if its copy is at least that, otherwise Postgres answers and refreshes Redis. |
  | Runs' verdicts (`GET /runs/{id}/battles/{seq}`) and floor read model (`GET /runs/{id}/floors/{n}`) | **No reader in normal play**: the game reads verdicts only from dev commands (it watches the summary since `run-verify`); the floor read model is read by nothing but `Rpg.Client`'s unused `GetFloorDigestAsync` and the tests (the dashboard's floor view and analytics' cross-check that `run-verify` 2.7 planned were built from Analytics' own facts; Analytics never calls Runs). There is no load to measure, so 8a's spec may remove both caches and keep the endpoints for the dev tools; whether the endpoints stay is slice 10's. |
  | Economy's card catalog and pack types; Challenges' catalog | **Cache-aside**, deleted on an admin change: the same for every player, read-mostly. |
  | Economy's wallet and owned cards | **No cache.** Read only when a screen opens or after the player's own action (the game never polls `GET /wallet`), one indexed row in Economy's own Postgres, and a balance must never be stale. 8 measures their request rate and Postgres latency; a cache, with an account-version token, only if those numbers ask for it. |
  | Inbox's main-menu summary | A candidate (the menu polls it); its spec decides. |

- **The version rules** (user, 2026-12-16, the six points agreed): (1) the compare-and-set is one Lua script, never a
  `GET` then a `SET`; (2) write-through is not atomic with Postgres, so a failed cache write trips the breaker and readers
  go to Postgres (as `VerdictCache.Trip` today); (3) an evicted or expired key loses its version, so TTLs stay short;
  (4) a delete is versioned too (the voided marker carries the epoch), so a late write of a voided value is refused;
  (5) write-through costs a Redis write per change, read or not, so every cache shows its hit ratio; (6) "consistent"
  means never older than the last commit the client saw, never newer than Postgres; decisions read Postgres.
  The summary's token must move on everything the player waits for and survive a Redis flush, so it comes from Postgres.
  Two ways, for the spec to decide: (a) **the summary's own fields** (user's idea): the client sends back the `Epoch`,
  `LastSeq`, `VerifiedSeq`, `Final` (and `Status`) it last saw; Redis's copy is at least as new if its epoch is higher, or
  in the same epoch every field is at least as high; no new column, but every change must move one of those fields (an
  abandon moves only `Status`, so the status counts); (b) **a version column** on the run, raised by every upload,
  verdict, rollback and status change in their transactions: one number, simpler to compare. The summary cache's change
  counter (spec `run-completion`, #152) lives in Redis and cannot be the token; the spec decides whether the chosen
  version replaces it. A forged token higher than Postgres gets Postgres'
  answer, which fills the cache; a rate limit on run reads at the gateway (none today) bounds what a player can force.
- **Contract:** an optional version parameter on the run summary reads (`Rpg.Contracts`, `Rpg.Client`, the game's polls).
- **Every cache** has its Postgres fallback tested like scenario 4 (Redis flushed or down). A cache only answers reads:
  a decision (a purchase's balance, a claim) still reads Postgres.
- **Grafana:** a hit ratio per cache, on the Overview and each team's dashboard, ready for 8's runs.
Open for its spec: the TTLs, the Inbox summary, the read bucket's size, one instance per service or a shared one with
ACL users per service if a reason appears.

### 8b. `leaderboards`
Added 2026-12-26 (user): a player-facing leaderboard, opened from the main menu.
- **In the Challenges service** (user): it already faces players through the gateway and reads `run.verified`, which carries the status, moves, floor and
  characters. Not a service of its own (too heavy for a few lists), and not Analytics, which stays internal (staff only, may lag or be rebuilt).
- **Light version:** one table of each player's value per board, filled from the topic's history; one read (the top entries plus
  the caller's own rank); a Leaderboard button and screen. No Redis at first: 8 measures it.
- **Boards (user, 2026-12-26):** fewest moves, most clears, most damage done, most healing done, most enemy kills, most boss kills. No deepest floor.
  - Moves and clears: from `RunVerified`. Kills and boss kills: the run stats `Stat.Enemies.Defeated` and `Stat.Bosses.Defeated` on `ActionVerified`
    (since 4l; older facts carry none).
  - **Damage and healing are in no fact today:** two new run stats, reported by the verifier's replay as the others are (4l), counted from the release on.
- Analytics keeps its own boards for the staff dashboard, as a materialized view (7e, RS15).
Open for its spec: whether damage, healing and kills are lifetime totals or the best single run; whether overkill and overhealing count; whether boards
are also per character (the run stats are per party); which name players see (the username is also the sign-in name, `specs/email-login.md` section W), where Challenges gets it, the
filling of history beside the existing consumer group (which counts only from its cutover), ruleset changes, the gateway's rate limit.

### 8. `load-and-chaos`
Locust profiles (`/stress`); scripted chaos runs for scenarios 2, 3, 4; **scenario 7** (spike → backpressure →
recovery in Grafana). This is the demo. Locust also trips the 2b rate limiter, and a slow verifier pool shows up as
players waiting at the stairs gate.
**Baseline first (user, 2026-11-29):** a first part of this slice runs before 4i, against today's monolith on RabbitMQ: replays per
verifier core, uploads per second until the Postgres primary saturates, run size over a full Descent run, queue age in a
spike and the recovery time. Every step of the target architecture is then measured against it. **Folded into 4i
`kafka-jobs` (user, 2026-11-29):** a fixed server-mode bot workload (`tools/load_baseline.sh`, spec `kafka-jobs` 5.3) on
RabbitMQ and on Kafka, measured 2026-11-30 (spec `kafka-jobs` 5.4). Locust and the full chaos runs stay here.
- **From slice 7 (user, 2026-12-13):** two replicas behind a load balancer (moved from 7, spec `live-dashboard` L14).
- **From slice 6 (user, 2026-12-13):** decide on Tempo 3.x only if these runs need it (spec `observability` D9).
- **Redis per service and the caches: slice 7e** (user, 2026-12-16), built before these runs; the runs measure each
  cache's hit ratio, and a cache that does not earn its keep is removed.
- **Consideration: verifier cost per battle.** Measured 2026-10-21 on the ult fixture battles (headless 4.7.2 mono):
  one state hash 0.3–0.4 ms, so the per-party-action checkpoints took ~5 ms of a ~12 ms simulation (30–50%). Almost
  all of it is GDScript building the canonical text, not the SHA-256. **1c4b removed them** (one final hash per
  battle; the opt-in trace locates a false 2002 instead). Measured 2026-10-22 on `ult-seed-7` (16 log entries, 13
  turns; median of 20 in-process runs, before = `f09ddff`, after = `5aadf0e`): turn loop **10.6 → 5.2 ms**; the
  whole in-process job (content index ~6 ms + battle setup ~2 ms + turn loop) **~19 → ~13 ms**. What remains per job:
  `ContentIndex` is built from scratch for every request (~6 ms, now the largest in-process cost) and headless process
  startup (~1 s if the worker launches one per battle) dwarfs everything. If load shows verifier CPU matters, in this
  order: (1) keep warm verifier processes that take many jobs and reuse one `ContentIndex` per ruleset (no contract
  change); (2) faster canonical text for the one final hash (cache unchanged units' lines; `hash-v1` output
  unchanged).
- **To explore with warm processes (user, 2026-12-01): scaling the verifiers on demand.** Today a worker has a fixed
  `Verifier:Segment:Concurrency` (2) and the count of workers is fixed by hand; the baseline (spec `kafka-jobs` 5.4) ran 2
  slots on a 16-thread machine. Two directions, measured against that baseline: **Kubernetes**, the verifier as a
  Deployment scaled on consumer lag or oldest-pending age (for example KEDA's Kafka scaler; the replica count stays at
  most the partition count, 64), with what that costs (a static member's 10 s handover on every scale-down, F18; pod
  start time against a burst); and **dynamic slots**, a worker that grows and shrinks its own slot count with the backlog
  and the CPU it has. Questions to settle first: one slot per pod or several (spec `kafka-jobs` 5.4: slots share the .NET
  host and consumer, never a Godot process), and the slot ceiling on one machine (the slot sweep below).
- **Verifier capacity measurements (user, 2026-12-01)**, with `tools/load_baseline.sh` on Kafka, before any scaling work:
  - **Slot sweep:** the same load at 2, 4, 8, 12 and 16 slots per worker, 3 passes each, recording CPU (host and
    containers), Postgres load (transactions/s, active connections, lock waits), slot utilization (busy slots, and the
    worker's `step_outside_godot` / `slot_handback` / `slot_idle` timers), throughput and time to verdict. The point
    where throughput stops rising is the machine's capacity. **The workload must grow with the slots** (more parallel
    bots): it is closed-loop, so at 4 slots and R=4 / P=2 the slots already sat half idle (C2 in 5.4); a plateau caused
    by too few bots would read as the machine's limit. Check each pass that a backlog stood (slots, not bots, were the
    bottleneck).
  - **Split test:** at a fixed total of slots, compare layouts such as 1 worker x 12 slots against 2 x 6 (and 3 x 4),
    to show what each extra worker costs (its .NET host, consumer and group member).
  - **Crash test at higher slot counts:** spec 5.4's recovery (5.8 s with a restart, 1.6 s with a second worker) was
    measured with 2 slots, where a kill loses at most 2 jobs. Repeat profiles C and C2 at the larger counts, and record
    beside the first verdict the time until every step that was running at the kill has its verdict (full recovery).

### 9. `ruleset-versioning` (later milestone)
Multiple verifier versions; jobs routed by `ruleset_version`. **Scenario 6** (ruleset changes while a battle is open).

> 🎨 Suggested design break 4, polish: UI, audio, balance pass. Safe to rebalance freely once slice 9 lands.

### 10. `cleanup`
Added 2026-12-14 (user, during the `data-retention` review): one slice that collects outstanding cleanups, simplifications
that work today and change nothing for the player, so they are not lost and not done in the middle of another slice.
Add a note here whenever one comes up; the slice's spec takes them all.
- **Review the "Open issues" section** (above, after the slice table) when this slice is specced: take in the ones
  still open, and leave the rest parked there.
- **Analytics' receipts table** (from `data-retention`, 2026-12-14): Analytics' tables already refuse a duplicate fact by
  their natural key (spec `game-analytics` G6), and the saved positions (`data-retention` DR6) cover Kafka's redeliveries,
  so `processed_events` (and its retention rule) could go, with a test per table that a duplicate is dropped.
- **`POST /api/v1/runs/{id}/abandon`** (from 7e2, 2027-01-01): without the run-lock pop-up only the console's `abandon` command calls it. Keep it, or remove it with its session fence call to Economy.
- **Runs' two dev-only read endpoints** (from 7e, user 2026-12-16): assess `GET /api/v1/runs/{id}/battles/{seq}` (the
  battle verdict: read only by the dev console's `server` and `wait` commands and the e2e checks since the game watches the
  run summary, spec `run-verify`) and `GET /api/v1/runs/{id}/floors/{n}` (the floor read model, `run-verify` 2.7: no
  reader but `Rpg.Client.GetFloorDigestAsync`, unused, and the tests). Keep each for the dev tools, move it under the
  admin endpoints, or remove it with its client method, cache and tests; check the e2e scenarios and dev commands that
  read them first.
