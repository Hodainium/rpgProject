## Spec descent-lifebinder 6 and D5, on fixtures only. Row aims (`ExecutionRow.aim`): a row may work on its own list instead of
## its ability's (SELF, ALL_ALLIES, LOWEST_ALLY, ALL_ENEMIES, RANDOM_ENEMY), the default ABILITY changing nothing. And the
## verdant (a fixture Lifebinder on FixtureBloodAttributeSet) beside the leecher against the two keepers of the SP trial: heals
## the party receives fill its meter; a full meter fires the bloom, one self-cast follow-up that strikes a random enemy and heals
## the party, its heals carrying Hit.Meter, so it never refills the meter. The golden `lifebinder-seed-53` and its tampered
## copy come from here.
extends TestCase

const Statuses := preload("res://tests/combat/test_statuses.gd")


## The golden (test_golden): the verdant (P1) and the leecher (P2) against the SP trial, seed 53.
static func lifebinder_golden() -> Dictionary:
	var snap: Dictionary = Statuses.status_snapshot(["verdant", "leecher"], "sp_trial", "53")
	snap["battleId"] = "lifebinder-seed-53"
	return snap


func _started() -> Battle:
	var battle := new_battle(lifebinder_golden())
	battle._started = true  # the hooks announce only inside a running battle
	return battle


func _fired(battle: Battle) -> Array:
	var fired := []
	battle.trigger_activated.connect(func(unit_id, tag, _event): fired.append("%s %s" % [unit_id, tag]))
	return fired


static func _set_stat(unit: BattleUnit, attribute_name: String, value: int) -> void:
	unit.asc.initialize_attribute_overrides({attribute_name: float(value)} as Dictionary[String, float])


static func _hp(battle: Battle) -> Dictionary:
	var hp := {}
	for unit in battle.units():
		hp[unit.unit_id] = unit.stat(BattleUnit.HP)
	return hp


## The units whose HP changed between `before` and now, sorted by id.
static func _changed(battle: Battle, before: Dictionary) -> Array:
	var ids: Array = []
	for unit in battle.units():
		if unit.stat(BattleUnit.HP) != before[unit.unit_id]:
			ids.append(String(unit.unit_id))
	ids.sort()
	return ids


## Resolves one row of `effect` with `aim` for P1, with E1 as the ability's own target (a single-enemy move).
func _resolve(battle: Battle, effect: String, aim: ExecutionRow.Aim, targets := ExecutionRow.Targets.ALL) -> void:
	var row := ExecutionRow.new()
	row.id = &"row"
	row.effect = load("res://tests/fixtures/effects/%s.tres" % effect)
	row.aim = aim
	row.targets = targets
	if effect == "damage":
		row.damage_mode = ExecutionRow.DamageMode.FLAT
		row.flat_damage_x100 = 2000
	var unit := battle.unit_by_id(&"P1")
	var enemy := battle.unit_by_id(&"E1")
	var action := {"primary": enemy, "targets": [enemy] as Array[BattleUnit]}
	await battle.resolve_execution(unit, unit.ability_by_tag(&"Fixture.Ability.VdMend"), row, action)


func _hurt_party(battle: Battle) -> void:
	_set_stat(battle.unit_by_id(&"P1"), BattleUnit.HP, 60000)
	_set_stat(battle.unit_by_id(&"P2"), BattleUnit.HP, 50000)  # the leecher is the most hurt (500 of 1100)


# --- Row aims (D5) -----------------------------------------------------------------------------------------------------------

func test_the_default_aim_is_the_abilitys_targets() -> void:
	var battle := _started()
	_hurt_party(battle)
	var before := _hp(battle)
	await _resolve(battle, "damage", ExecutionRow.Aim.ABILITY)
	eq(_changed(battle, before), ["E1"], "an unaimed row works on the ability's target only")


func test_a_row_aimed_at_all_allies_heals_the_party_from_an_enemy_move() -> void:
	var battle := _started()
	_hurt_party(battle)
	var before := _hp(battle)
	await _resolve(battle, "heal", ExecutionRow.Aim.ALL_ALLIES)
	eq(_changed(battle, before), ["P1", "P2"], "every living ally, not the enemy the move aims at")


func test_a_row_aimed_at_the_lowest_ally_heals_the_most_hurt() -> void:
	var battle := _started()
	_hurt_party(battle)
	var before := _hp(battle)
	await _resolve(battle, "heal", ExecutionRow.Aim.LOWEST_ALLY)
	eq(_changed(battle, before), ["P2"], "the leecher, the lowest HP share")


func test_a_row_aimed_at_self_works_on_the_caster() -> void:
	var battle := _started()
	_hurt_party(battle)
	var before := _hp(battle)
	await _resolve(battle, "heal", ExecutionRow.Aim.SELF)
	eq(_changed(battle, before), ["P1"], "the caster")


func test_a_row_aimed_at_all_enemies_hits_each_enemy_once() -> void:
	var battle := _started()
	var before := _hp(battle)
	await _resolve(battle, "damage", ExecutionRow.Aim.ALL_ENEMIES)
	eq(_changed(battle, before), ["E1", "E2"], "both keepers")
	eq(before[&"E1"] - battle.unit_by_id(&"E1").stat(BattleUnit.HP), before[&"E2"] - battle.unit_by_id(&"E2").stat(BattleUnit.HP),
		"once each")


func test_a_row_aimed_at_a_random_enemy_draws_one_and_replays_the_same() -> void:
	var picks: Array = []
	for run in 2:
		var battle := _started()
		var before := _hp(battle)
		await _resolve(battle, "damage", ExecutionRow.Aim.RANDOM_ENEMY)
		var hit := _changed(battle, before)
		eq(hit.size(), 1, "one enemy")
		check(hit.all(func(id: String) -> bool: return id.begins_with("E")), "an enemy: %s" % [hit])
		picks.append(hit)
	eq(picks[0], picks[1], "the same seed draws the same enemy")


func test_a_random_enemy_row_skips_the_fallen() -> void:
	var battle := _started()
	_set_stat(battle.unit_by_id(&"E1"), BattleUnit.HP, 0)
	var before := _hp(battle)
	await _resolve(battle, "damage", ExecutionRow.Aim.RANDOM_ENEMY)
	eq(_changed(battle, before), ["E2"], "only an enemy that is up")


func test_the_role_pass_and_the_restore_reader_read_the_aim() -> void:
	var battle := _started()
	var verdant := battle.unit_by_id(&"P1")
	var mend := verdant.ability_by_tag(&"Fixture.Ability.VdMend")
	var roles := RolePass.roles_of(mend)
	check(roles.has(AutoPolicy.ROLE_DAMAGE) and roles.has(AutoPolicy.ROLE_HEAL), "the hit and the aimed heal both count: %s" % [roles])
	_hurt_party(battle)
	var leecher := battle.unit_by_id(&"P2")
	eq(RestoreReader.hp_restore(mend, verdant, leecher), 0, "a LOWEST_ALLY heal counts nowhere without knowing who is lowest")
	eq(battle.lowest_ally(verdant), leecher, "the leecher is the most hurt")
	check(RestoreReader.hp_restore(mend, verdant, leecher, true, true, leecher) > 0, "it counts on the lowest ally")
	eq(RestoreReader.hp_restore(mend, verdant, verdant, true, true, leecher), 0, "and on no other ally")
	check(RestoreReader.reads_hp(mend), "the validator and Auto read the aimed heal of a move aimed at the enemies")
	var bloom := verdant.ability_by_tag(&"Fixture.Ability.VdBloom")
	check(RestoreReader.hp_restore(bloom, verdant, leecher) > 0, "an ALL_ALLIES heal counts on every ally")


## Final review (item 1 b): a move aimed at the enemies heals an ally only through its aimed rows, so an unaimed heal row
## there is never read as healing the party (Battle applies it to the enemy).
func test_an_unaimed_heal_on_an_enemy_move_is_not_read_as_a_party_heal() -> void:
	var mend := _verdant("vd_mend")
	var heal: ExecutionRow = mend.executions[1].duplicate()
	heal.aim = ExecutionRow.Aim.ABILITY
	mend.executions = [mend.executions[0], heal] as Array[ExecutionRow]
	check(not RestoreReader.reads_hp(mend), "the heal row would land on the enemy")
	mend.free()


## Final review (item 1 b): Auto heals with a strike whose aimed row heals the most hurt ally (the Lifebinder's Mending
## Strike), aimed at the enemy it scores best.
func test_auto_heals_with_a_strike_that_heals_the_lowest_ally() -> void:
	var battle := _started()
	var verdant := battle.unit_by_id(&"P1")
	_hurt_party(battle)
	var options := AutoPolicy.Options.new()
	var policy := AutoPolicy.new(options, fixtures())
	var pick := policy.choose(battle, verdant)
	eq(policy.last_reason, "heal", "picked as a heal while the party is hurt")
	eq(pick["ability"], &"Fixture.Ability.VdMend", "the strike")
	check(String(pick["target"]).begins_with("E"), "aimed at an enemy: %s" % [pick])
	var leecher := battle.unit_by_id(&"P2")
	eq(policy.last_healing, mini(RestoreReader.hp_restore(verdant.ability_by_tag(&"Fixture.Ability.VdMend"), verdant, leecher,
		true, true, leecher), leecher.stat(BattleUnit.MAX_HP) - leecher.stat(BattleUnit.HP)), "its healing: the lowest ally's")


# --- The verdant -------------------------------------------------------------------------------------------------------------

func test_the_basic_hits_an_enemy_heals_the_most_hurt_ally_and_fills_the_meter() -> void:
	var battle := _started()
	var verdant := battle.unit_by_id(&"P1")
	_set_stat(battle.unit_by_id(&"P2"), BattleUnit.HP, 100000)  # 1000 of 1100: a 100 HP heal, under the 200 threshold
	var before := _hp(battle)
	await battle._activate(verdant, verdant.ability_by_tag(&"Fixture.Ability.VdMend"), battle.unit_by_id(&"E1"))
	await battle._drain_triggers()
	eq(_changed(battle, before), ["E1", "P2"], "the hit on E1, the heal on the leecher")
	eq(verdant.stat("meter"), battle.unit_by_id(&"P2").stat(BattleUnit.HP) - 100000, "the HP the leecher received filled the meter")


func test_a_full_meter_blooms_once_and_never_refills() -> void:
	var battle := _started()
	var verdant := battle.unit_by_id(&"P1")
	_hurt_party(battle)
	var fired := _fired(battle)
	var before := _hp(battle)
	_set_stat(verdant, "meter", 20000)  # exactly 20% of 1000 max HP
	await battle._drain_triggers()
	eq(fired, ["P1 Fixture.Ability.VdBloom"], "one bloom, and no fill passive answered its heals: %s" % [fired])
	var changed := _changed(battle, before)
	check(changed.has("P1") and changed.has("P2"), "the party healed: %s" % [changed])
	eq(changed.filter(func(id: String) -> bool: return id.begins_with("E")).size(), 1, "one enemy struck: %s" % [changed])
	eq(verdant.stat("meter"), 0, "the bloom spent the meter and its Hit.Meter heals never refilled it")


## The golden must show the meter firing in its own simulation.
func test_the_golden_battle_blooms() -> void:
	var battle := new_battle(lifebinder_golden())
	var fired := _fired(battle)
	await battle.run(ScriptedController.new())
	eq(battle.runner_error, "", "no runner error")
	check(fired.has("P1 Fixture.Ability.VdBloom"), "the meter fired in the golden battle: %s" % [fired])


# --- Validator (D5) ----------------------------------------------------------------------------------------------------------

func _codes(ability: BattleAbility) -> Array:
	var validator := ContentValidator.new(fixtures())
	validator._check_procs(ability, "test")
	ability.free()
	return validator.issues.map(func(issue: ValidationIssue) -> String: return issue.code)


func _verdant(scene: String) -> BattleAbility:
	return load("res://tests/fixtures/abilities/%s.tscn" % scene).instantiate()


func test_validator_row_aims() -> void:
	eq(_codes(_verdant("vd_bloom")), [], "the bloom's aims are fine")
	eq(_codes(_verdant("vd_mend")), [], "a hit with an aimed heal is fine")
	var narrowed := _verdant("vd_mend")
	var lonely: ExecutionRow = narrowed.executions[1].duplicate()
	lonely.targets = ExecutionRow.Targets.ADJACENT
	narrowed.executions = [narrowed.executions[0], lonely] as Array[ExecutionRow]
	eq(_codes(narrowed), ["row_aim_never_lands"], "ADJACENT on a one-unit aim")
	var kind := _verdant("vd_mend")
	var helping: ExecutionRow = kind.executions[1].duplicate()
	helping.aim = ExecutionRow.Aim.ALL_ENEMIES
	kind.executions = [kind.executions[0], helping] as Array[ExecutionRow]
	eq(_codes(kind), ["row_aim_helps_enemy"], "a heal aimed at the enemies")


# --- Review fixes (round 3) ----------------------------------------------------------------------------------------------

func test_an_echo_of_a_meter_ability_never_refills_the_meter() -> void:
	var battle := _started()
	var verdant := battle.unit_by_id(&"P1")
	_hurt_party(battle)
	var bloom := verdant.ability_by_tag(&"Fixture.Ability.VdBloom")
	var heal: ExecutionRow = bloom.executions[1]  # the ALL_ALLIES heal
	var before := _hp(battle)
	var action := {"primary": verdant, "targets": [verdant] as Array[BattleUnit], "echo": bloom, "echo_scale": 10000}
	await battle.resolve_execution(verdant, bloom, heal, action)
	await battle._drain_triggers()
	check(_changed(battle, before).has("P2"), "the echo healed the party")
	eq(verdant.stat("meter"), 0, "an echo of a meter ability heals like the meter: it never refills it")


## Review fix (final review, nit 3): only a follow-up whose every row strikes holds; one with a row for its own side fires.
func test_a_strike_only_meter_holds_while_no_enemy_is_up() -> void:
	var battle := _started()
	var verdant := battle.unit_by_id(&"P1")
	var bloom := verdant.ability_by_tag(&"Fixture.Ability.VdBloom")
	bloom.executions = [bloom.executions[0]] as Array[ExecutionRow]  # the Lash alone
	for id in [&"E1", &"E2"]:
		_set_stat(battle.unit_by_id(id), BattleUnit.HP, 0)
	var fired := _fired(battle)
	_set_stat(verdant, "meter", 20000)
	await battle._drain_triggers()
	eq(fired, [], "a follow-up that only strikes through its aims holds while every enemy is at 0 HP: %s" % [fired])
	eq(verdant.stat("meter"), 20000, "the meter is kept, not spent on nobody")


func test_a_meter_with_a_party_heal_fires_while_no_enemy_is_up() -> void:
	var battle := _started()
	var verdant := battle.unit_by_id(&"P1")
	_hurt_party(battle)
	for id in [&"E1", &"E2"]:
		_set_stat(battle.unit_by_id(id), BattleUnit.HP, 0)
	var fired := _fired(battle)
	var before := _hp(battle)
	_set_stat(verdant, "meter", 20000)
	await battle._drain_triggers()
	eq(fired, ["P1 Fixture.Ability.VdBloom"], "the bloom's heal row still has someone to work on: %s" % [fired])
	eq(_changed(battle, before), ["P1", "P2"], "the party healed, no enemy touched")


## Review fix (open item 3): Bloom is self-cast, so its Event.Attack.FollowUp named the verdant; it names the enemy its Lash
## struck, so Alpha's Mark ("a second random enemy") spares that enemy.
func test_a_self_cast_follow_up_names_the_enemy_its_rows_struck() -> void:
	var battle := _started()
	var verdant := battle.unit_by_id(&"P1")
	_hurt_party(battle)
	var events := []
	verdant.asc.gameplay_event_received.connect(func(tag, payload): if tag == Battle.EVENT_ATTACK_FOLLOW_UP: events.append(payload))
	var before := _hp(battle)
	_set_stat(verdant, "meter", 20000)
	await battle._drain_triggers()
	var struck: Array = _changed(battle, before).filter(func(id: String) -> bool: return id.begins_with("E"))
	eq(events.size(), 1, "one follow-up event")
	eq(String(events[0]["primary"].unit_id), struck[0], "its primary is the enemy the Lash struck")
	eq(String(events[0]["target"].unit_id), struck[0], "and so is its target")
	eq(events[0]["targets"].map(func(unit: BattleUnit) -> String: return String(unit.unit_id)), struck, "its targets: the struck enemies")


## Review fix (final review, nit 6): an ability whose every row aims names what its rows struck on Event.Ability.Used too.
func test_an_aimed_action_names_the_enemies_its_rows_struck_on_used() -> void:
	var battle := _started()
	var verdant := battle.unit_by_id(&"P1")
	var mend := verdant.ability_by_tag(&"Fixture.Ability.VdMend")
	var sweep: ExecutionRow = mend.executions[0].duplicate()
	sweep.aim = ExecutionRow.Aim.ALL_ENEMIES
	mend.executions = [sweep, mend.executions[1]] as Array[ExecutionRow]
	var events := []
	verdant.asc.gameplay_event_received.connect(func(tag, payload): if tag == Battle.EVENT_ABILITY_USED: events.append(payload))
	await battle._activate(verdant, mend, battle.unit_by_id(&"E1"))
	eq(events.size(), 1, "one used event")
	eq(events[0]["targets"].map(func(unit: BattleUnit) -> String: return String(unit.unit_id)), ["E1", "E2"],
		"both enemies the sweep struck, not only the ability's own target")
	eq(String(events[0]["primary"].unit_id), "E1", "the first enemy struck")


## Review fix (final review, nit 4): a role fits a side some row really works on; a self-cast whose rows all strike can't Heal.
func test_role_mismatch_reads_the_rows_not_the_self_targeting() -> void:
	var codes := func(rows: Array) -> Array:
		var bloom := _verdant("vd_bloom")
		bloom.asset_tags = [AutoPolicy.ROLE_DAMAGE, AutoPolicy.ROLE_HEAL] as Array[StringName]
		var kept: Array[ExecutionRow] = []
		for i in rows:
			kept.append(bloom.executions[i])
		bloom.executions = kept
		var scene := PackedScene.new()
		scene.pack(bloom)
		bloom.free()
		var validator := ContentValidator.new(fixtures())
		validator._check_roles(scene, "test", false)
		return validator.issues.map(func(issue: ValidationIssue) -> String: return issue.code)
	eq(codes.call([0, 1]), [], "the Lash strikes and the party heal helps")
	eq(codes.call([0]), ["role_mismatch"], "the Lash alone: Heal on a move that only strikes")


## Review fix (final review, nit 5): a cleanse aimed at the enemies strips what the party put on them.
func test_validator_refuses_a_cleanse_aimed_at_enemies() -> void:
	var mend := _verdant("vd_mend")
	var cleanse := GameplayEffect.new()
	cleanse.remove_effects_with_tags = [Battle.DEBUFF_TAG] as Array[StringName]
	var row := ExecutionRow.new()
	row.id = &"cleanse"
	row.effect = cleanse
	row.aim = ExecutionRow.Aim.ALL_ENEMIES
	mend.executions = [mend.executions[0], row] as Array[ExecutionRow]
	eq(_codes(mend), ["row_aim_helps_enemy"], "a cleanse aimed at the enemies")


## Final review (item 2, the user's call 2026-11-28): Auto reads where each row is aimed, and a move that strikes and heals
## is worth both.
func _mend_with(aim: ExecutionRow.Aim) -> BattleAbility:
	var mend := _verdant("vd_mend")
	var hit: ExecutionRow = mend.executions[0].duplicate()
	hit.aim = aim
	mend.executions = [hit, mend.executions[1]] as Array[ExecutionRow]
	return mend


func test_auto_scores_an_aimed_hit_on_the_enemies_it_reaches() -> void:
	var battle := _started()
	var verdant := battle.unit_by_id(&"P1")
	var plain := _verdant("vd_mend")
	var e1 := battle.unit_by_id(&"E1")
	var e2 := battle.unit_by_id(&"E2")
	var on_e1 := AutoPolicy.score_of(battle, verdant, plain, e1)
	var on_e2 := AutoPolicy.score_of(battle, verdant, plain, e2)
	check(on_e1 > 0 and on_e2 > 0, "the plain hit scores")
	var sweep := _mend_with(ExecutionRow.Aim.ALL_ENEMIES)
	eq(AutoPolicy.score_of(battle, verdant, sweep, e1), on_e1 + on_e2, "a row aimed at every enemy counts on each")
	var random := _mend_with(ExecutionRow.Aim.RANDOM_ENEMY)
	@warning_ignore("integer_division")
	var average := (on_e1 + on_e2) / 2
	eq(AutoPolicy.score_of(battle, verdant, random, e1), average, "a row aimed at a random enemy: the average over them")
	var bloom := verdant.ability_by_tag(&"Fixture.Ability.VdBloom")
	check(AutoPolicy.score_of(battle, verdant, bloom, null) > 0, "a self-cast scores the Lash it aims at an enemy")
	check(AutoPolicy.damage_estimate(battle, verdant, bloom, e1) > 0, "and expects its damage (for lifesteal)")
	for ability in [plain, sweep, random]:
		ability.free()


func test_auto_counts_what_a_strike_also_heals() -> void:
	var battle := _started()
	var verdant := battle.unit_by_id(&"P1")
	var mend := verdant.ability_by_tag(&"Fixture.Ability.VdMend")
	eq(AutoPolicy.party_healing(battle, verdant, mend), 0, "a full party: the heal adds nothing")
	_hurt_party(battle)
	var leecher := battle.unit_by_id(&"P2")
	eq(AutoPolicy.party_healing(battle, verdant, mend), mini(RestoreReader.hp_restore(mend, verdant, leecher, true, true, leecher),
		leecher.stat(BattleUnit.MAX_HP) - leecher.stat(BattleUnit.HP)), "a hurt party: the heal on the lowest ally")
	var bloom := verdant.ability_by_tag(&"Fixture.Ability.VdBloom")
	check(AutoPolicy.party_healing(battle, verdant, bloom) > 0, "the self-cast's party heal counts")


func test_auto_reads_a_buff_row_where_it_is_aimed() -> void:
	var anthem: GameplayEffect = load("res://tests/fixtures/effects/as_anthem.tres")
	var mend := _verdant("vd_mend")
	var buff := ExecutionRow.new()
	buff.id = &"buff"
	buff.effect = anthem
	buff.aim = ExecutionRow.Aim.ALL_ALLIES
	mend.executions = [mend.executions[0], buff] as Array[ExecutionRow]
	check(not AutoPolicy._buff_tags(mend, true).is_empty(), "a strike's ALL_ALLIES buff row reaches the whole party")
	buff.aim = ExecutionRow.Aim.SELF
	check(AutoPolicy._buff_tags(mend, true).is_empty(), "a SELF buff row is no party buff")
	check(not AutoPolicy._buff_tags(mend).is_empty(), "but it buffs someone")
	buff.aim = ExecutionRow.Aim.ABILITY
	check(AutoPolicy._buff_tags(mend).is_empty(), "an unaimed buff row on a strike lands on the enemy")
	mend.free()


## Final review (option 2, the user's pick): under HEAL_URGENT_BELOW the heal step ranks by healing alone (a pure party heal
## beats the strike that heals one ally), above it by healing plus the hit.
func _pure_party_heal() -> BattleAbility:
	var heal := _verdant("vd_mend")
	var row: ExecutionRow = heal.executions[1].duplicate()
	row.aim = ExecutionRow.Aim.ABILITY
	heal.targeting = BattleAbility.Targeting.ALL_ALLIES
	heal.asset_tags = [AutoPolicy.ROLE_HEAL] as Array[StringName]
	heal.ability_tag = &"Fixture.Ability.TestPartyHeal"
	heal.executions = [row] as Array[ExecutionRow]
	return heal


func test_urgent_healing_ranks_by_healing_alone() -> void:
	for urgent in [true, false]:
		var battle := _started()
		var verdant := battle.unit_by_id(&"P1")
		var leecher := battle.unit_by_id(&"P2")
		_set_stat(verdant, BattleUnit.HP, 60000 if urgent else 100000)  # mild: only the leecher needs healing, from either
		_set_stat(leecher, BattleUnit.HP, 33000 if urgent else 50000)  # 30% or 45% of 1100
		var mend := verdant.ability_by_tag(&"Fixture.Ability.VdMend")
		var party_heal := _pure_party_heal()
		var policy := AutoPolicy.new(AutoPolicy.Options.new(), fixtures())
		var actions: Array[BattleAbility] = [mend, party_heal]
		var pick := policy._heal(battle, verdant, actions)
		var strike := AutoPolicy.score_of(battle, verdant, mend, AutoPolicy._best_scored_target(battle, verdant, mend))
		var mend_value := AutoPolicy.party_healing(battle, verdant, mend) + (0 if urgent else strike)
		var party_value := AutoPolicy.party_healing(battle, verdant, party_heal)
		check(party_value >= AutoPolicy.party_healing(battle, verdant, mend), "the party heal heals at least as much")
		var expected := mend.ability_tag if mend_value > party_value else party_heal.ability_tag
		if urgent:
			eq(pick["ability"], party_heal.ability_tag, "urgent: the most healing wins over the strike")
		else:
			eq(pick["ability"], mend.ability_tag, "mild: the strike's heal plus its hit wins")
		eq(pick["ability"], expected, "%s: the higher value (%d vs %d)" % ["urgent" if urgent else "mild", mend_value, party_value])
		party_heal.free()


## Last review, finding 1: a strike that also heals is never cast into enemies that drain its hit, for its heal.
func test_auto_never_feeds_a_drain_for_a_strikes_heal() -> void:
	var battle := _started()
	var verdant := battle.unit_by_id(&"P1")
	_hurt_party(battle)
	for id in [&"E1", &"E2"]:
		battle.unit_by_id(id).asc.add_tag(&"Drain.Physical")
	var mend := verdant.ability_by_tag(&"Fixture.Ability.VdMend")
	eq(AutoPolicy._best_scored_target(battle, verdant, mend), null, "no enemy is worth the hit")
	var policy := AutoPolicy.new(AutoPolicy.Options.new(), fixtures())
	var actions: Array[BattleAbility] = [mend]
	eq(policy._heal(battle, verdant, actions), {}, "the heal step skips it")
	var pick := policy.choose(battle, verdant)
	check(policy.last_reason != "heal" and policy.last_reason != "best", "not picked for its heal: %s (%s)" % [pick,
		policy.last_reason])


## Last review, finding 2: an aimed row narrowed by its targets is scored the way Battle resolves it.
func test_auto_scores_narrowed_aimed_rows_as_they_land() -> void:
	var battle := _started()
	var verdant := battle.unit_by_id(&"P1")
	var e1 := battle.unit_by_id(&"E1")
	var e2 := battle.unit_by_id(&"E2")
	var plain := _verdant("vd_mend")
	var on_e1 := AutoPolicy.score_of(battle, verdant, plain, e1)
	var on_e2 := AutoPolicy.score_of(battle, verdant, plain, e2)
	var random := _mend_with(ExecutionRow.Aim.RANDOM_ENEMY)
	random.executions[0].targets = ExecutionRow.Targets.RANDOM
	@warning_ignore("integer_division")
	var average := (on_e1 + on_e2) / 2
	eq(AutoPolicy.score_of(battle, verdant, random, e1), average, "a random enemy, RANDOM-narrowed: still one full hit")
	var first := _mend_with(ExecutionRow.Aim.ALL_ENEMIES)
	first.executions[0].targets = ExecutionRow.Targets.PRIMARY
	eq(AutoPolicy.score_of(battle, verdant, first, e2), on_e1, "every enemy, PRIMARY-narrowed: only the first enemy")
	for ability in [plain, random, first]:
		ability.free()


## Last review, finding 3: the validator reads "helps" as broadly as the role pass: a purge of one debuff, an SP restore.
func test_validator_refuses_a_one_debuff_purge_or_sp_restore_aimed_at_enemies() -> void:
	var purge := GameplayEffect.new()
	purge.remove_effects_with_tags = [&"Status.Debuff.Bleed"] as Array[StringName]
	var sp := GameplayEffect.new()
	var restore := CombatModifier.new()
	restore.attribute_name = BattleUnit.MP
	restore.operation = GameplayEffectModifier.Operation.ADD
	restore.value_x100 = 1000
	sp.modifiers = [restore]
	for effect in [purge, sp]:
		var mend := _verdant("vd_mend")
		var row := ExecutionRow.new()
		row.id = &"help"
		row.effect = effect
		row.aim = ExecutionRow.Aim.ALL_ENEMIES
		mend.executions = [mend.executions[0], row] as Array[ExecutionRow]
		eq(_codes(mend), ["row_aim_helps_enemy"], "%s aimed at the enemies" % ("a Bleed purge" if effect == purge else "an SP restore"))


## Last review, finding 4: a party buff never counts a RANDOM row (it reaches one ally).
func test_a_random_buff_row_is_no_party_buff() -> void:
	var mend := _verdant("vd_mend")
	var buff := ExecutionRow.new()
	buff.id = &"buff"
	buff.effect = load("res://tests/fixtures/effects/as_anthem.tres")
	buff.aim = ExecutionRow.Aim.ALL_ALLIES
	buff.targets = ExecutionRow.Targets.RANDOM
	mend.executions = [mend.executions[0], buff] as Array[ExecutionRow]
	check(AutoPolicy._buff_tags(mend, true).is_empty(), "one random ally is not the party")
	mend.free()


## Last review, finding 5: a targeted heal with a party-aimed heal row counts that row on every other ally too, and only
## that row (its own row lands on its target alone).
func test_a_targeted_heal_counts_its_party_aimed_row_on_everyone() -> void:
	var battle := _started()
	var verdant := battle.unit_by_id(&"P1")
	var leecher := battle.unit_by_id(&"P2")
	_hurt_party(battle)
	var heal := _verdant("vd_mend")
	var own: ExecutionRow = heal.executions[1].duplicate()
	own.aim = ExecutionRow.Aim.ABILITY
	var party: ExecutionRow = heal.executions[1].duplicate()
	party.aim = ExecutionRow.Aim.ALL_ALLIES
	heal.targeting = BattleAbility.Targeting.SINGLE_ALLY
	heal.asset_tags = [AutoPolicy.ROLE_HEAL] as Array[StringName]
	heal.executions = [own, party] as Array[ExecutionRow]
	var one := RestoreReader.hp_restore(heal, verdant, verdant, false, true, null, true)
	check(one > 0, "the party row alone counts on another ally")
	var both := RestoreReader.hp_restore(heal, verdant, leecher)
	check(both > one, "both rows count on its target")
	var missing_p1 := verdant.stat(BattleUnit.MAX_HP) - verdant.stat(BattleUnit.HP)
	var missing_p2 := leecher.stat(BattleUnit.MAX_HP) - leecher.stat(BattleUnit.HP)
	eq(AutoPolicy.party_healing(battle, verdant, heal, leecher), mini(both, missing_p2) + mini(one, missing_p1),
		"aimed at the leecher: its full heal plus the party row on the verdant")
	heal.free()


## Review fix (open item 8): two ability scenes with one ability tag are an error (the first Grace beside the Cleric's).
func test_validator_refuses_a_shared_ability_tag() -> void:
	var validator := ContentValidator.new(fixtures())
	var mend: PackedScene = load("res://tests/fixtures/abilities/vd_mend.tscn")
	validator._check_skill_scene(mend, "a", &"test")
	validator._check_skill_scene(mend, "b", &"test")
	eq(validator.issues.filter(func(issue: ValidationIssue) -> bool: return issue.code == "ability_tag_shared"), [],
		"one scene reached twice is fine")
	validator._tag_scenes[SkillTags.tag_of(mend)] = "res://elsewhere/other.tscn"
	validator._visited.clear()
	validator._check_skill_scene(mend, "c", &"test")
	validator._check_skill_scene(mend, "d", &"test")
	var shared := validator.issues.filter(func(issue: ValidationIssue) -> bool: return issue.code == "ability_tag_shared")
	eq(shared.size(), 1, "another scene with the same tag: one error, not one per owner")
	check(shared.size() == 1 and shared[0].is_error(), "it is an error")
