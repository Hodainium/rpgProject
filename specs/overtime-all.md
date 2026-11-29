# Spec: overtime-all (slice 5j3)

Status: spec revised 2026-11-29 after the user's review (D1-D5 decided; D3 waits for its measurement). Roadmap row 5j3;
first in "Next up".

## 1. Purpose & enterprise mapping

**What it does.** Overtime becomes **one battle rule for every fight**: from one battle turn on, every enemy grows
stronger at each of its turns and every party unit grows more exhausted at each of its own turns. Bosses and regular
fights run the same clock from the same turn; there is no per-enemy overtime any more.

Today overtime is scattered: 14 enemy files (the bosses and the Reflection) each carry their own `overtime_turn` 50,
`overtime_effect` (`enrage.tres`) and `overtime_party_effect` (`exhaustion.tres`) (spec `skill-points`, "Soft enrage";
`second-pack` D30), and a regular or elite encounter has none, so a party that cannot hurt its enemies plays to the
500-turn cap (`Battle.TURN_LIMIT`). Two known cases, each about 1 seed in 600 and already a verified loss:

- seed 137548 (`auto-support`): the drain stalemate on a regular encounter;
- seed 211944 (`second-pack`): a lone Pyromancer against the Bound Demon (`Drain.Fire`, `demo.encounter.familiars`, floor 9),
  Auto Blocks to the cap.

The clock moves into `BattleRules`, the content-wide battle settings that already hold Bleed, lifesteal and the HP lines
(spec `second-pack` B5-B7). The three fields leave `EnemyDefinition`, and the 14 enemy files lose them (user, 2026-11-29).

**Why it matters to the system.** A 500-turn battle is the worst case for every part of the pipeline: the longest
headless replay a verifier worker runs per step, the largest action log in an upload, the longest local play. Capping
battle length bounds verifier time per step, which the load-test baseline (next in "Next up") measures. That is the only
backend link.

**Backend components used:** none directly. No endpoint, contract, table, queue, cache key or metric changes. The content
hash changes, so `ruleset_version` changes (as with any content slice); runs started on the old version are a case of
acceptance scenario 6 (routing by ruleset version, slice 9), not of this slice.

## 2. Sequence flow

Offline and server mode are identical: the clock is a battle rule, so the client and the verifier run it the same way.

1. `Battle` setup reads `rules = content.battle_rules_first()` (unchanged). No rules, or `rules.overtime_turn` 0: no clock.
2. At each turn start (the `Battle` main loop, where the per-enemy clock is applied today), after `actor.asc.turn_start()`,
   when the actor is up (`is_up()`: alive and above 0 HP, so a unit its own ticks just took to 0 gets no stack; build
   review) and `turn >= rules.overtime_turn` (`Battle._overtime`):
   - the actor is an enemy → `rules.overtime_effect` on itself (instigator: itself, its `effect_level`);
   - the actor is a party unit → `rules.overtime_party_effect` on itself (D1; instigator: itself, level 1).
   - `BattleLog.line`: `"<id> is in overtime"`, as today.
   A One More's extra action has its own turn number but no turn start (no ticks), so it applies nothing, as before;
   ult interrupts take no turn at all.
3. The effects tick and stack by GodotGAS as today (`enrage.tres` raises the enemy's ATK a stack at a time,
   `exhaustion.tres` takes a share of max HP a turn per stack; their values live in the files; D4). Their cues already exist (`Cue.Fx.Buff.Enrage`, `Cue.Fx.Debuff.Exhausted`, `Cue.Sfx.Overtime`).
4. The exhaustion ticks are not DoTs anyone deals. A self-instigated tick is own-side HP, for which
   `Battle._on_stack_damaged` already sends no `Event.Damage.*.Dot`. Its old explicit check on the instigating enemy's
   `overtime_party_effect` is gone (no effect-identity check: the same file applied by an enemy's move is that enemy's
   ordinary DoT); the clock stays nobody's DoT because each unit is its own instigator (`test_overtime_is_no_dot`).
   **Kill credit (D7):** an exhaustion tick is the unit's own HP loss, so `_on_attribute_changed` sets `last_hit_by` to
   the unit itself and a party unit the clock kills has no killer (no `Event.Unit.Killed` for an enemy, `Event.Unit.Died`
   without an instigator). Before, the boss whose clock it was got the kill. Instead the death names its **cause**:
   `BattleUnit.last_hit_cause` holds the `Status.*` tags of the effect behind the last HP loss (set beside `last_hit_by`,
   cleared on a revive, not hashed), sent as `"cause"` on `Event.Unit.Dying` and `Event.Unit.Died`, as `data.cause` on
   `Message.Battle.UnitDied` (`BattleMessages`) and in the battle log's death line (`P1 died (killer none, cause
   Status.Debuff.Exhausted)`). Any DoT death carries its status the same way; a plain hit's cause is empty.
   **No removal (D6), a GAS tag:** an effect that grants `Effect.Unremovable` (`CombatASC.UNREMOVABLE_TAG`,
   `CombatASC.is_unremovable`) is removed by nothing but its own end: `CombatASC.remove_effects_with_tag` (every cleanse,
   dispel and boss phase `clear_debuffs`, GodotGAS's `remove_effects_with_tags` included) skips it, and a death keeps it
   (`Battle._lay_down`), so a revive does not reset the clock either. `enrage.tres` and `exhaustion.tres` grant it. The
   Auto's cleanse check (`AutoPolicy._afflicted`) does not count an unremovable debuff, and the dev invariant
   `dead_with_statuses` ignores unremovable effects. Any effect that grants the tag behaves the same way, so a cleansable
   Exhausted on a move would be its own effect file.
   **On a dead unit (the user's preview, 2026-11-29):** both effects carry a GodotGAS `ongoing_suppression_query` on
   `State.Dead`, so a dead unit keeps the clock suspended: no aura (its persistent cue paused), no tick, no tags, and
   `BattleUnit.statuses()` skips suppressed effects, so no HUD chip either. A revive clears `State.Dead` and the clock is
   back with its stacks. The validator warns `overtime_on_dead` for a clock effect without that query.
5. The battle ends by the normal win or loss check. Its action log, end hash and upload are unchanged in form; the verifier
   (`StepConsumer` → `GodotStepRunner` → `ReplayRunner`) re-simulates the same clock from the same content.

**What changes for bosses (D1 and D3 applied to them too):** the party's exhaustion now lands once per party unit's own
turn instead of on the whole party at every boss turn. A single boss that is faster or slower than the party exhausts
it at a slightly different pace than today; the three-body Mother Heart fight (`heart_left`, `heart_right`,
`mother_heart`) exhausts it a third as fast. The start turn stays 50 (D3). The gate measures the effect (8).

## 3. Data contracts

**`src/Rpg.Contracts/`: N/A**, no wire change. **RabbitMQ / Redis / event topics: N/A.**

Godot data, `client-godot/combat/battle_rules.gd`, three new exports (off by default):

```gdscript
## Spec overtime-all: the overtime clock of every battle. From battle turn `overtime_turn` on (0 = no clock):
## at each enemy's turn start it gets `overtime_effect` (a stacking effect, e.g. an ATK buff);
## at each party unit's turn start it gets `overtime_party_effect` (a stacking effect, e.g. Exhausted).
@export var overtime_turn: int = 0
@export var overtime_effect: GameplayEffect
@export var overtime_party_effect: GameplayEffect
```

Removed from `client-godot/game/defs/enemy_definition.gd`: `overtime_turn`, `overtime_effect`, `overtime_party_effect`.
Removed from the 14 enemy files (their three lines and the unused `enrage` / `exhaustion` ext_resources, edited as text so
no stale property is left behind): `bone_warden`, `brass_colossus`, `collector`, `forgemaster`, `golem`, `hallowed_judge`,
`heart_left`, `heart_right`, `high_witch`, `lich`, `mother_heart`, `nameless`, `rat_king`, `reflection`.

Content, `content/demo/rules/battle_rules.tres` (user's OK, D5): `overtime_turn` = 50 (D3),
`overtime_effect` = `effects/enrage.tres`, `overtime_party_effect` = `effects/exhaustion.tres`. `game/tools/build_second_pack.gd`,
which creates that file when it is missing, sets the same three fields.

`ContentValidator`:
- `overtime_not_stacking` checks `BattleRules.overtime_effect` and `overtime_party_effect` (it checked the enemy's
  `overtime_effect` before);
- new warning `no_overtime_clock`: content with enemies whose battle rules have no clock (none, `overtime_turn` 0, or no
  `overtime_party_effect`, which never wears a party down), so new content cannot silently reopen the stall.

Fixtures (built; a deviation from the first draft, which kept the fixture rules clock-free): the goldens replay in a fresh
process against the fixture content root, so a golden that enters overtime needs the clock in the fixture rules
themselves. `tests/fixtures/scaling/fixture_battle_rules.tres` runs it from **turn 100** (`FIXTURE_OVERTIME_TURN` in
`tests/tools/build_fixtures.gd`; the longest older golden ends at turn 80, so none moved) with two new fixture effects,
`effects/ot_enrage.tres` (an ATK buff, a free stack) and `effects/ot_exhaustion.tres` (a counted HP-loss stack), both
granting `Effect.Unremovable`; their values live in the builder and the files. `test_turn_limit` still proves the 500-turn cap, on an overlay index whose rules copy has no clock.

## 4. Failure modes

- **Battle that cannot end** (the purpose): from the clock's turn, every enemy's ATK and the party's exhaustion grow every
  turn, so a stalemate ends in a loss well before 500. `TURN_LIMIT` stays as the last guard and the `turn_limit`
  invariant stays a violation.
- **A clock that never ends a battle (known consequence, the user 2026-11-29):** `exhaustion.tres` keeps its immunity
  query, so a party unit with `Immune.Exhausted` or `Immune.Debuff` gets no party clock, and such a party facing an enemy
  that cannot hurt it could still reach the cap. Nothing in the demo grants either tag and no new content is planned, so it
  stays as is; content that adds such an immunity should know it also blocks the clock. The gate's `turnLimits` shows it.
- **Boss difficulty moves:** see the last paragraph of 2. Measured, not hidden: the gate reports per boss encounter before
  and after; a boss that becomes much easier or harder is tuned in 5c, not here.
- **Determinism:** the clock reads only `turn`, the actor's side and content; no RNG, no dictionary or StringName ordering.
  Same on client and verifier.
- **Tampered action log:** unchanged path; a tampered log of a battle that reached overtime is rejected with a 2002 verdict
  (`MismatchReason` as for any battle), covered by the new golden's tampered copy (6).
- **Idempotency, retries, DLQ:** N/A, no new messages.
- **Acceptance scenarios (root `CLAUDE.md`):** scenario 5 is exercised by the new golden's tampered copy; scenario 6 is
  touched (the ruleset version changes) but stays the later milestone; scenarios 1-4 and 7 are not affected. A bounded
  battle length helps scenario 7 (verifier time per step) but is not its test.

## 5. Observability

**Prometheus: N/A**, nothing new on the server. Encounter ids never become labels.

Dev reports (existing fields, read in the gate): `turnLimits` must be empty; `turnsPerBattle` per encounter shows the
clock's effect; `BattleLog` (`RPG_BATTLE_LOG=1`, `seed_report --battle-log`) logs each overtime application as today.

## 6. Test plan

GDScript (`tests/`, the in-house runner), on fixtures. The fixture rules carry a clock from turn 100 (section 3); tests
that need another clock give one battle a duplicate of the rules (`battle.rules`) or use an overlay index, and never
change the shared fixtures. No older golden reaches turn 100, so none moved; the suite proves it.

Moved or changed tests:
- `test_skill_points.gd` `test_overtime_enrage` and `test_overtime_party_effect` read the clock from the rules instead of
  `keeper.overtime_*`; the party test checks D1 (below).
- `test_item_power.gd` `test_overtime_is_no_dot` sets `rules.overtime_party_effect` instead of the enemy's.
- `test_route_enemies.gd` line 289: the elite check keeps `not elite.mirror_party_items`; the `overtime_turn` part goes (the
  field is gone; every fight has the clock).

New tests (as built; `tests/combat/test_overtime.gd` unless named otherwise):
1. `test_overtime_same_turn_for_boss_and_regular` (plan items 1 and 3 in one): an enemy carries no clock of its own; in a
   regular fixture battle (`sp_trial`) and a boss battle (`lich_court`) every enemy is in overtime exactly at its own turns
   from the rules' turn on (the battle log's line per application), never before, and a living one holds one stack per
   such turn. A One More's extra action has a turn number but no turn start, so it gets nothing.
2. `test_overtime_party_once_per_own_turn`: with two enemies (`sp_trial`) and with three (`squad`), each living party unit
   holds exactly one stack per own turn and the enemies none (D1).
3. `test_overtime_off_by_default`: `overtime_turn` 0 → nothing applied, no log line, even with both effects set.
4. `test_fixture_rules_have_the_clock`: the fixture rules' turn 100 and both effects.
5. `test_replay.gd` `test_stalemate_ends_before_the_cap`: the existing no-damage stalemate (`stalemate`, `pacifist`
   against `wall`) ends in a verified Defeat in overtime (165 turns) with the fixture clock; `test_turn_limit` keeps
   proving the 500-turn cap on a clockless copy of the rules. (Planned: a drain stalemate with Auto Blocking; the
   no-damage stalemate already exists and isolates the clock, and the drain case is covered by the demo seeds below.)
6. `test_validator_overtime`: `overtime_not_stacking` for a REFRESH_DURATION effect with `max_stacks` 1 (not for a FREE
   one: GodotGAS reads `max_stacks` only on REFRESH_DURATION); `no_overtime_clock` for turn 0, a turn at or past the cap,
   or no party effect.
7. `tests/game/test_overtime_content.gd`: `test_demo_battle_rules_have_the_clock` (turn > 0, both effects set and adding
   up) and `test_no_enemy_carries_overtime` (no demo enemy file names `overtime_`).
8. `test_overtime_survives_cleanse_and_dispel` (D6): a cleanse keeps the clock's (unremovable) party effect and a dispel
   the enemy effect, while each still removes an ordinary debuff / buff beside it.
9. `test_overtime_death_names_its_cause` (D6, D7): a party unit the clock's tick kills has no instigator, nobody gets
   `Event.Unit.Killed`, `Event.Unit.Died` names the clock's status as its cause, and the dead unit keeps the clock but
   drops an ordinary buff. `test_cause_follows_the_last_hp_loss`: an HP loss with no effect behind it clears the cause.
10. `test_auto_ignores_the_clock`: an unremovable debuff plus one debuff is not "afflicted" for the Auto; two ordinary
   ones are. `test_validator_overtime` adds the warning `overtime_removable` (a clock effect without the tag), and
   `test_demo_battle_rules_have_the_clock` checks the demo effects grant it. The fixture clock effects grant it too.
11. **Golden** `overtime-seed-59` (the stalemate of test 5: Verified, Defeat, turn 165) and
   `overtime-seed-59-tampered-outcome` (claims `TurnLimit`: Rejected 2002, `OutcomeMismatch`); `BattleGoldenTests`
   counts 40 requests and results.

Tools and gate:
- **D3 first, on `main` before any change:** one 600-seed smart gate (`seed_report --play`, `game/dev/balance_seeds.json`)
  to read `turnsPerBattle` per encounter (median, p90, max) for regular, elite and boss encounters. The numbers go into
  section 8 with a recommendation; the user picks 50 or 100 before the content is set.
- After the change: the 600-seed gate again (a rule on every battle and every boss: a large change). Target
  `turnLimits` empty; win rate against the 344/600 baseline; losses per attempt per boss encounter before and after; the
  change in `turnsPerBattle` maxima. Seeds 137548 and 211944 replayed alone: no turn limit.
- `tools/godot_tests.sh` and `tools/dotnet_test.sh` both green (the .NET side is untouched but must stay green).

## 7. Decisions (user, 2026-11-29)

- **D1. The party's effect lands on each party unit at its own turn start**, for every fight, bosses included; the enemy's
  at each enemy's own turn start. The pace does not depend on how many enemies there are.
- **D2. One system:** the clock is one configurable rule in `BattleRules` that every fight runs. No per-enemy or
  per-encounter overtime; the bosses that had their own are moved onto the rule (their fields removed).
- **D3. One turn for bosses and regular fights: 50** (the user's pick, 2026-11-29, from the measurement in 8: no regular
  or elite battle reached 50; the bosses keep the start they had).
- **D4. Reuse `enrage.tres` and `exhaustion.tres`**: no new effect, cue or sound.
- **D5. Approved:** Claude sets the three fields in `content/demo/rules/battle_rules.tres` and removes the overtime lines
  from the 14 enemy files.
- **D6. No cleanse, dispel or death removes the clock** (the build review's open question; the user: "fix the
  cleanse/dispel that shouldn't be allowed", then "use the gas solution"): a GAS tag, `Effect.Unremovable`, granted by
  the two effects beside their Status tags (icons, cues, immunity queries unchanged), respected by the removal code (2,
  step 4). A first build compared effect identities in kernel code; the user rejected that hard check for the tag.
- **D7. A clock death has no killer and names its cause** (the user: "mark the killer as exhaustion, it doesn't need to be
  the boss or enemy"): 2, step 4.

**Known consequence (not open):** an immunity to Exhausted or to every debuff also keeps the party clock off (4).

**Stays out:** a per-encounter override, retuning bosses (5c), Auto playing around the clock (beyond not cleansing for it), a HUD clock or turn counter, field
battles.

## 8. Measurements

**Before, on `main` (2026-11-29, `feat/overtime-all` at `18fe847`, unchanged):** the smart gate (600 seeds of
`game/dev/balance_seeds.json`, party size 4, `--check`): **344 of 600 won (57.33%)**, the recorded baseline; `turnLimits`
empty; 0 script or engine errors. The report keeps min / median / average / max of `Battle.turn` (the counter the clock
reads) per encounter, no p90:

| Encounters | Count | Longest battle | Typical (median of medians) | Longest five |
|---|---|---|---|---|
| Regular and elite | 56 | **41** | 3 | wraiths 41, abyss 38, echoes 37, deep_hulk 31, event_reflection_broken 27 |
| Boss | 12 | **103** | 5 | nameless 103 (median 10), collector 76 (median 9), twin_hearts 24, hallowed_judge 20, mother_heart 20 |

(Elites are counted with the regular fights: their rank tag is on the enemy, not the encounter.) No regular or elite
battle reached turn 50 in 600 seeds; two bosses, the Nameless and the Collector, already reach their overtime at 50.

**After, on `feat/overtime-all` (2026-11-29, the final code after three review rounds), clock from turn 50:** the same gate
won **344 of 600 (57.33%), unchanged**; `turnLimits` empty; 0 script or engine errors; losses per attempt identical on
every encounter (the Collector 51.57%, the Nameless 10.16%, every regular fight as before). Only the two bosses that reach
overtime changed length: the Nameless longest battle 103 → 86 turns, the Collector 76 → 97 (medians 10 and 9, unchanged);
every other encounter's spread is unchanged, the longest regular or elite battle still 41. Seeds 137548 and 211944 played
alone (smart, party size 4): no turn limit, no violation (137548 lost on floor 6, 211944 won). Neither seed's original
stall reproduces on today's `main` with this bot, so they show only that no turn limit appears; the clock ending a
stalemate is proven by the fixture test and golden (6).

Suites: `tools/godot_tests.sh` 1495 passed, 0 failed; `validate_content.tscn` clean; `tools/dotnet_test.sh` 658 of 658.

**After D6 / D7 (2026-11-29, `Effect.Unremovable`, the death cause, the Auto skipping unremovable debuffs):** a 100-seed
smart gate (the first 100 of `balance_seeds.json`, the user's size for this change) won **51 of 100, the same as those
seeds in the 600-seed run above**; `turnLimits` empty, 0 violations. (A 600-seed run of the first, rejected build of D6,
the effect-identity check, had given 344 of 600 with only two runs played differently, both still lost on floor 10.)
Golden `overtime-seed-59` re-recorded on purpose: the fixture clock effects now grant the tag, which the state hash
covers, so its final hash moved; still Defeat at turn 165, the tampered copy still 2002 `OutcomeMismatch`; no other
golden moved. Suites: `tools/godot_tests.sh` 1499 passed, 0 failed; `validate_content.tscn` 0 errors (16 stale card
portrait warnings, unrelated); `tools/dotnet_test.sh` 658 of 658.
