## Spec overtime-all: the overtime clock of every battle lives in BattleRules (from `overtime_turn` on, an enemy gets
## `overtime_effect` at each of its turns, a party unit `overtime_party_effect` at each of its own). Fixtures only; each
## battle gets its own copy of the rules (SkillPoints.overtime_rules), so the fixture clock (turn 100) stays untouched.
extends TestCase

const SkillPoints := preload("res://tests/combat/test_skill_points.gd")
const Bosses := preload("res://tests/combat/test_bosses.gd")
const BOOST := "per_item_boost.tres"  # a FREE stacking +5% ATK: one instance per application


## Plays `snap` with the given clock and returns {"battle", "turns": {unit id: [battle turns it started]}}. A One More's
## extra action has its own turn number but no turn start (no ticks, no clock, as before this spec): it is left out.
func _play(snap: Dictionary, rules: BattleRules) -> Dictionary:
	var battle := new_battle(snap)
	battle.rules = rules
	var turns := {}
	battle.turn_started.connect(func(unit_id: StringName, at: int) -> void: turns.get_or_add(unit_id, []).append(at))
	battle.one_more_started.connect(func(unit_id: StringName) -> void: turns[unit_id].erase(battle.turn))
	await battle.run(ScriptedController.new())
	eq(battle.runner_error, "", "no runner error")
	return {"battle": battle, "turns": turns}


## The turns of `unit_id` at or after `from`.
static func _turns_from(played: Dictionary, unit_id: StringName, from: int) -> int:
	return played["turns"].get(unit_id, []).filter(func(at: int) -> bool: return at >= from).size()


## D2 / D3: one clock for every fight. A boss and a regular encounter both enter overtime at the rules' turn: each enemy
## is in overtime (the log's "<id> is in overtime", which comes with each application) at exactly its own turns from
## that turn on, never before; a living one holds one stack per such turn.
func test_overtime_same_turn_for_boss_and_regular() -> void:
	check(not ("overtime_turn" in EnemyDefinition.new()), "an enemy carries no clock of its own")
	var boost: GameplayEffect = load("res://tests/fixtures/effects/" + BOOST)
	for snap in [SkillPoints.sp_snapshot(), Bosses.boss_snapshot()]:
		var lines: Array = []
		var was := BattleLog.enabled
		BattleLog.enabled = true
		BattleLog.sink = lines
		var played := await _play(snap, SkillPoints.overtime_rules(5, boost, null))
		BattleLog.enabled = was
		BattleLog.sink = null
		var battle: Battle = played["battle"]
		check(battle.turn >= 5, "%s reached overtime (%d turns)" % [snap["battleId"], battle.turn])
		for unit in battle.units():
			if unit.is_party():
				continue
			var logged: Array = []
			for text in lines:
				if text.ends_with("] %s is in overtime" % unit.unit_id):
					logged.append(int(text.get_slice(" t", 1).get_slice("]", 0)))
			var expected: Array = played["turns"].get(unit.unit_id, []).filter(func(at: int) -> bool: return at >= 5)
			eq(logged, expected, "%s %s: in overtime at each own turn from turn 5" % [snap["battleId"], unit.unit_id])
			if unit.alive:
				eq(SkillPoints.stacks_of(unit, BOOST), expected.size(), "%s %s: one stack each" % [snap["battleId"], unit.unit_id])


## D1: a party unit gets the party effect once per own turn and never at an enemy's turn, with two enemies and with three
## (the pace does not depend on the enemy count).
func test_overtime_party_once_per_own_turn() -> void:
	var boost: GameplayEffect = load("res://tests/fixtures/effects/" + BOOST)
	for snap in [SkillPoints.sp_snapshot(), squad_snapshot()]:
		var played := await _play(snap, SkillPoints.overtime_rules(1, null, boost))
		var battle: Battle = played["battle"]
		var enemies := 0
		for unit in battle.units():
			if not unit.is_party():
				enemies += 1
				eq(SkillPoints.stacks_of(unit, BOOST), 0, "%s gets nothing (no enemy effect)" % unit.unit_id)
			elif unit.alive:
				eq(SkillPoints.stacks_of(unit, BOOST), _turns_from(played, unit.unit_id, 1),
					"%s %s: one stack per own turn" % [snap["battleId"], unit.unit_id])
		check(enemies >= 2, "%s has %d enemies" % [snap["battleId"], enemies])


## No rules clock (overtime_turn 0): nothing is applied and nothing logged, even with both effects set.
func test_overtime_off_by_default() -> void:
	eq(BattleRules.new().overtime_turn, 0, "off by default")
	var boost: GameplayEffect = load("res://tests/fixtures/effects/" + BOOST)
	var lines: Array = []
	var was := BattleLog.enabled
	BattleLog.enabled = true
	BattleLog.sink = lines
	var played := await _play(SkillPoints.sp_snapshot(), SkillPoints.overtime_rules(0, boost, boost))
	BattleLog.enabled = was
	BattleLog.sink = null
	for unit in (played["battle"] as Battle).units():
		eq(SkillPoints.stacks_of(unit, BOOST), 0, "%s has no stack" % unit.unit_id)
	check(not lines.any(func(text) -> bool: return text.contains("in overtime")), "no overtime line")


## The fixture rules carry the clock the goldens replay with (turn 100, past every older golden's last turn).
func test_fixture_rules_have_the_clock() -> void:
	var rules := fixtures().battle_rules_first()
	eq(rules.overtime_turn, 100, "the fixture clock's turn")
	check(rules.overtime_effect != null and rules.overtime_party_effect != null, "both effects set")


## `path` (a fixture effect) as a copy that grants Effect.Unremovable too (its own tag array: duplicate() shares it).
static func _unremovable(path: String) -> GameplayEffect:
	var effect: GameplayEffect = load(path).duplicate()
	var granted: Array[StringName] = effect.granted_tags.duplicate()
	granted.append(CombatASC.UNREMOVABLE_TAG)
	effect.granted_tags = granted
	var while_dead := GameplayTagQuery.new()
	while_dead.require_any_tags.assign([BattleUnit.DEAD_TAG])
	effect.ongoing_suppression_query = while_dead
	return effect


static func _active(unit: BattleUnit, effect: GameplayEffect) -> ActiveGameplayEffect:
	for active in unit.asc._active_effects:
		if active.get_effect_def() == effect:
			return active
	return null


## A battle of sp_snapshot whose clock (from turn 1) is an unremovable Ward on enemies and an unremovable st_poison (a tagged
## DoT) on the party, already at turn 1, so `_overtime` applies them.
func _clock_battle() -> Battle:
	var battle := new_battle(SkillPoints.sp_snapshot())
	battle.rules = SkillPoints.overtime_rules(1, _unremovable("res://tests/fixtures/effects/st_ward.tres"),
		_unremovable("res://tests/fixtures/effects/st_poison.tres"))
	battle.turn = 1
	return battle


static func _has(unit: BattleUnit, effect: GameplayEffect) -> bool:
	return unit.asc._active_effects.any(func(active: ActiveGameplayEffect) -> bool: return active.get_effect_def() == effect)


## User 2026-11-29 (D6, GAS: Effect.Unremovable): no cleanse or dispel removes an effect that grants the tag, like the clock's,
## while each still removes an ordinary debuff / buff beside it.
func test_overtime_survives_cleanse_and_dispel() -> void:
	var cleanse: GameplayEffect = load("res://tests/fixtures/effects/st_cleanse.tres")
	var dispel: GameplayEffect = cleanse.duplicate()
	var purged: Array[StringName] = [&"Status.Buff"]
	dispel.remove_effects_with_tags = purged  # a new array: duplicate() shares the cached cleanse's
	var other_debuff: GameplayEffect = load("res://tests/fixtures/effects/st_poison.tres").duplicate()
	var other_buff: GameplayEffect = load("res://tests/fixtures/effects/st_ward.tres").duplicate()
	var battle := _clock_battle()
	var ally := battle.unit_by_id(&"P1")
	var enemy := battle.unit_by_id(&"E1")
	battle._overtime(ally)
	battle._overtime(enemy)
	ally.asc.apply_gameplay_effect(other_debuff, ally.asc, 1)
	enemy.asc.apply_gameplay_effect(other_buff, enemy.asc, 1)
	ally.asc.apply_gameplay_effect(cleanse, ally.asc, 1)
	enemy.asc.apply_gameplay_effect(dispel, enemy.asc, 1)
	check(_has(ally, battle.rules.overtime_party_effect), "the clock's party effect survives a cleanse")
	check(_has(enemy, battle.rules.overtime_effect), "the clock's enemy effect survives a dispel")
	check(not _has(ally, other_debuff), "an ordinary debuff beside it is cleansed")
	check(not _has(enemy, other_buff), "an ordinary buff beside it is dispelled")


## User 2026-11-29 (D7): a death to the clock has no killer (no enemy is credited, no Event.Unit.Killed) and names the
## clock's status as its cause on Event.Unit.Died. D6: the dead unit keeps the unremovable clock, so a revive does not
## reset it, while its ordinary debuffs go as before.
func test_overtime_death_names_its_cause() -> void:
	var battle := _clock_battle()
	var ally := battle.unit_by_id(&"P1")
	var enemy := battle.unit_by_id(&"E1")
	var received := []
	enemy.asc.gameplay_event_received.connect(func(tag, payload): received.append([tag, payload]))
	var ordinary: GameplayEffect = load("res://tests/fixtures/effects/st_ward.tres").duplicate()
	ally.asc.apply_gameplay_effect(ordinary, ally.asc, 1)
	battle._overtime(ally)
	ally.asc.initialize_attribute_overrides({"hp": 100.0})
	ally.asc.turn_start()  # the clock's tick takes the last HP
	eq(ally.stat(BattleUnit.HP), 0, "the clock's tick kills")
	battle._check_deaths()
	var died := received.filter(func(event): return event[0] == Battle.EVENT_UNIT_DIED)
	eq(died.size(), 1, "the enemy hears the death")
	eq(died[0][1]["instigator"], null, "no killer")
	eq(died[0][1]["cause"], [&"Status.Debuff.Poison"], "the clock's status is the cause")
	eq(received.filter(func(event): return event[0] == Battle.EVENT_UNIT_KILLED), [], "nobody gets the kill")
	check(not ally.alive, "dead")
	check(_has(ally, battle.rules.overtime_party_effect), "a death keeps the unremovable clock")
	check(not _has(ally, ordinary), "and drops an ordinary buff")
	var clock := _active(ally, battle.rules.overtime_party_effect)
	check(clock.is_suppressed, "suppressed while dead (State.Dead): no aura, no tick on the body")
	eq(ally.statuses(), [], "and no status chip on the body")
	ally.asc.initialize_attribute_overrides({"hp": 5000.0})
	battle._check_revives()
	check(ally.alive, "revived")
	check(not clock.is_suppressed, "back on revive")
	eq(clock.stack_count, 1, "with its stacks")
	eq(ally.statuses().map(func(status: Dictionary) -> String: return status["tag"]), ["Status.Debuff.Poison"], "and its chip")


## A death's cause is the HP loss that took the unit down: an HP loss with no effect behind it clears an earlier cause.
func test_cause_follows_the_last_hp_loss() -> void:
	var battle := _clock_battle()
	var ally := battle.unit_by_id(&"P1")
	battle._overtime(ally)
	ally.asc.turn_start()
	eq(ally.last_hit_cause, [&"Status.Debuff.Poison"], "the tick sets the cause")
	ally.asc.initialize_attribute_overrides({"hp": 100.0})  # no spec behind it
	eq(ally.last_hit_cause, [], "a later HP loss without an effect clears it")


## The Auto does not cleanse for an unremovable debuff (the clock): the clock plus one debuff is not afflicted; the same
## debuff without the tag plus one debuff is.
func test_auto_ignores_the_clock() -> void:
	for unremovable in [true, false]:
		var battle := _clock_battle()
		var ally := battle.unit_by_id(&"P1")
		if unremovable:
			battle._overtime(ally)
		else:
			ally.asc.apply_gameplay_effect(load("res://tests/fixtures/effects/st_poison.tres").duplicate(), ally.asc, 1)
		ally.asc.apply_gameplay_effect(load("res://tests/fixtures/effects/st_poison.tres").duplicate(), ally.asc, 1)
		eq(ally.statuses().filter(func(status) -> bool: return String(status["tag"]).begins_with("Status.Debuff.")).size(), 2,
			"two debuff statuses")
		eq(AutoPolicy._afflicted(ally), not unremovable, "unremovable %s: afflicted only without the tag" % unremovable)


# --- Validator ---------------------------------------------------------------------------------------------------------------

## The validator's overtime codes for the fixtures with a copy of the rules whose clock fields are set as given (an
## overlay index: the shared fixtures stay untouched).
func _overtime_codes(turn_at: int, party_effect: GameplayEffect) -> Array:
	var rules: BattleRules = fixtures().battle_rules_first().duplicate()
	rules.overtime_turn = turn_at
	rules.overtime_party_effect = party_effect
	var validator := ContentValidator.new(fixtures().overlay([rules]))
	validator._check_overtime()
	return validator.issues.map(func(issue: ValidationIssue) -> String: return issue.code)


func test_validator_overtime() -> void:
	var counted: GameplayEffect = load("res://tests/fixtures/effects/ot_exhaustion.tres")
	eq(_overtime_codes(100, counted), [], "a counted, unremovable stack (max_stacks 99) adds up")
	var removable: GameplayEffect = counted.duplicate()
	var granted: Array[StringName] = []
	removable.granted_tags = granted
	eq(_overtime_codes(100, removable), ["overtime_removable"], "a clock a cleanse could remove")
	var shown: GameplayEffect = counted.duplicate()
	shown.ongoing_suppression_query = null
	eq(_overtime_codes(100, shown), ["overtime_on_dead"], "a clock a dead unit keeps showing")
	var once: GameplayEffect = counted.duplicate()
	once.max_stacks = 1
	eq(_overtime_codes(100, once), ["overtime_not_stacking"], "a refreshing effect would count once")
	eq(_overtime_codes(0, counted), ["no_overtime_clock"], "enemies but no clock")
	eq(_overtime_codes(100, null), ["no_overtime_clock"], "a clock with no party effect never ends a stalemate")
	eq(_overtime_codes(Battle.TURN_LIMIT, counted), ["no_overtime_clock"], "a clock past the turn cap never runs")
	var free: GameplayEffect = load("res://tests/fixtures/effects/ot_enrage.tres").duplicate()
	free.max_stacks = 1
	eq(_overtime_codes(100, free), [], "a FREE effect stacks whatever its max_stacks (GodotGAS ignores it)")
