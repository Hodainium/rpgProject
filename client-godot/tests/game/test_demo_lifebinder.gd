## Content test for spec descent-lifebinder (slice 5j2): the Lifebinder and its three items are Descent cards, and the kit does
## what section 2a says (by direction, never by the tuned number): healing the party receives from any source fills its ult bar,
## Bloom casts itself at a full bar and Verdant Lash rides on it, their heals never refill a meter, Deep Roots raises the share,
## Evergreen hits every enemy, Verdant Heart's energy_regen speeds the heal-fed bar, the Lifebloom Crown fires on its own meter.
## Skipped without the content.
extends TestCase

const DEMO: String = "res://content/demo/"

static var _demo: ContentIndex


static func _content_index() -> ContentIndex:
	if _demo == null:
		_demo = ContentIndex.new("res://content/")
	return _demo


func _ready_to_test() -> bool:
	if ResourceLoader.exists(DEMO + "characters/lifebinder.tres"):
		return true
	print("    skipped: no Lifebinder content under ", DEMO)
	return false


## `members` ([class, level, items], P1 first) against two slimes made sturdy, every member at half HP, no ult charge.
func _battle(members: Array) -> Battle:
	var party: Array = []
	for index in members.size():
		var member: Array = members[index]
		var items: Array = (member[2] if member.size() > 2 else []).map(func(name: String) -> String: return "demo.item." + name)
		party.append({"slot": index + 1, "unitDefId": "demo.character." + member[0], "level": member[1], "energy": 0,
			"skills": [], "equipmentIds": [], "items": items, "useSlots": []})
	var battle := Battle.new()
	host.add_child(battle)
	_battles.append(battle)
	var error := battle.setup({"schemaVersion": 2, "battleId": "demo-lifebinder", "seed": "5",
		"encounterId": "demo.encounter.slime_pair", "party": party}, _content_index())
	check(error == "", "demo battle setup: " + error)
	for unit in battle.units():
		if not unit.is_party():
			_set_stat(unit, "max_hp", 1000000)
			_set_stat(unit, "hp", 1000000)
		elif unit.asc.has_attribute(BattleUnit.MAX_MP):
			_set_stat(unit, BattleUnit.MP, unit.stat(BattleUnit.MAX_MP))
	battle._started = true
	return battle


static func _set_stat(unit: BattleUnit, attribute_name: String, value: int) -> void:
	unit.asc.initialize_attribute_overrides({attribute_name: float(value)} as Dictionary[String, float])


@warning_ignore("integer_division")
static func _hurt(battle: Battle) -> void:
	for unit in battle.units():
		if unit.is_party():
			_set_stat(unit, BattleUnit.HP, unit.stat(BattleUnit.MAX_HP) / 2)


func _act(battle: Battle, actor: StringName, ability: StringName, target: StringName = &"") -> bool:
	var unit := battle.unit_by_id(actor)
	var done: bool = await battle._activate(unit, unit.ability_by_tag(ability), battle.unit_by_id(target) if target != &"" else null)
	await battle._drain_triggers()
	return done


func _start(battle: Battle) -> void:
	for unit in battle.units():
		unit.asc.send_gameplay_event(Battle.EVENT_BATTLE_START, {"source": unit, "target": unit})
	await battle._drain_triggers()
	_hurt(battle)
	for unit in battle.units():
		if unit.is_party():
			_set_stat(unit, BattleUnit.ENERGY, 0)


func _fired(battle: Battle) -> Array:
	var fired := []
	battle.trigger_activated.connect(func(unit_id, tag, _event): fired.append("%s %s" % [unit_id, tag]))
	return fired


func _total_enemy_hp(battle: Battle) -> int:
	var total := 0
	for unit in battle.units():
		if not unit.is_party():
			total += unit.stat(BattleUnit.HP)
	return total


func test_the_lifebinder_and_its_items_are_descent_cards() -> void:
	if not _ready_to_test():
		return
	var lifebinder: CharacterDefinition = _content_index().characters.get(&"demo.character.lifebinder")
	check(lifebinder != null, "the Lifebinder exists")
	if lifebinder == null:
		return
	for tag in [&"Card.Set.Descent", &"Character.Lifebinder", &"Unit.Role.Healer", &"Unit.Role.Support", &"Unit.Role.FollowUp"]:
		check(lifebinder.tags.has(tag), "the Lifebinder carries %s" % tag)
	eq(lifebinder.growth_bands.size(), 3, "it grows in three bands")
	check(lifebinder.level_skills.size() >= 10, "level rows up to 50: %d" % lifebinder.level_skills.size())
	var expected := {&"demo.item.seedling_charm": [&"Item.Rarity.Common", [&"Pool.Treasure", &"Pool.Shop", &"Pool.Chest"]],
		&"demo.item.verdant_heart": [&"Item.Rarity.Epic", [&"Pool.Treasure"]],
		&"demo.item.lifebloom_crown": [&"Item.Rarity.Legendary", [&"Pool.Boss"]]}
	for id in expected:
		var item: ItemDefinition = _content_index().items.get(id)
		check(item != null, "%s exists" % id)
		if item == null:
			continue
		check(item.tags.has(&"Card.Set.Descent"), "%s is a Descent card" % id)
		check(item.tags.has(expected[id][0]), "%s is %s" % [id, expected[id][0]])
		var pools: Array = item.tags.filter(func(tag): return String(tag).begins_with("Pool."))
		pools.sort_custom(func(a, b) -> bool: return String(a) < String(b))
		var want: Array = expected[id][1].duplicate()
		want.sort_custom(func(a, b) -> bool: return String(a) < String(b))
		eq(pools, want, "%s pools" % id)


func test_heals_from_any_source_fill_the_ult_bar() -> void:
	if not _ready_to_test():
		return
	var battle := _battle([["cleric", 1], ["lifebinder", 1], ["vampire", 1]])
	await _start(battle)
	var lifebinder := battle.unit_by_id(&"P2")
	eq(lifebinder.ultimate_abilities().size(), 0, "no ult to press: Bloom casts itself (D1)")
	var before := lifebinder.stat(BattleUnit.ENERGY)
	await _act(battle, &"P1", &"Ability.Heal", &"P3")  # the Cleric heals another ally
	check(lifebinder.stat(BattleUnit.ENERGY) > before, "a Cleric's heal on an ally fills the Lifebinder's bar")
	before = lifebinder.stat(BattleUnit.ENERGY)
	await _act(battle, &"P3", &"Ability.Fang", &"E1")  # Vlad's lifesteal heals Vlad
	check(lifebinder.stat(BattleUnit.ENERGY) > before, "an ally's lifesteal fills it")
	before = lifebinder.stat(BattleUnit.ENERGY)
	await _act(battle, &"P2", &"Ability.Lifeline", &"P2")  # its own heal on itself
	check(lifebinder.stat(BattleUnit.ENERGY) > before, "its own heal fills it")


func test_a_full_bar_casts_bloom_then_verdant_lash_and_never_refills() -> void:
	if not _ready_to_test():
		return
	var battle := _battle([["cleric", 1], ["lifebinder", 1]])
	await _start(battle)
	var lifebinder := battle.unit_by_id(&"P2")
	var cleric := battle.unit_by_id(&"P1")
	var fired := _fired(battle)
	var enemies_before := _total_enemy_hp(battle)
	var cleric_hp := cleric.stat(BattleUnit.HP)
	_set_stat(lifebinder, BattleUnit.ENERGY, lifebinder.stat("max_energy"))
	await battle._drain_triggers()
	eq(fired.filter(func(line: String) -> bool: return line.contains("Ult.Bloom")), ["P2 Ability.Ult.Bloom"],
		"a full bar casts Bloom once: %s" % [fired])
	check(_total_enemy_hp(battle) < enemies_before, "Verdant Lash hit an enemy")
	check(cleric.stat(BattleUnit.HP) > cleric_hp, "the party healed")
	check(cleric.asc.has_tag(&"Status.Buff.AttackUp"), "the party got +ATK")
	check(not fired.any(func(line: String) -> bool: return line.contains("Passive.Overflowinggrace")),
		"Bloom's heals never refill the bar (Hit.Meter): %s" % [fired])
	check(lifebinder.stat(BattleUnit.ENERGY) < lifebinder.stat("max_energy"), "the cast took the charge off")


## The ult charge one heal gives per HP restored (×10000), for the Lifebinder in slot 2 at `level` holding `items`.
func _charge_per_hp(level: int, items: Array = []) -> int:
	var battle := _battle([["cleric", 1], ["lifebinder", level, items]])
	await _start(battle)
	var lifebinder := battle.unit_by_id(&"P2")
	var cleric := battle.unit_by_id(&"P1")
	var hp := cleric.stat(BattleUnit.HP)
	var charge := lifebinder.stat(BattleUnit.ENERGY)
	await _act(battle, &"P1", &"Ability.Heal", &"P1")
	var healed := cleric.stat(BattleUnit.HP) - hp
	check(healed > 0, "the heal restored HP")
	@warning_ignore("integer_division")
	return (lifebinder.stat(BattleUnit.ENERGY) - charge) * 10000 / maxi(healed, 1)


func test_deep_roots_raises_the_share() -> void:
	if not _ready_to_test():
		return
	var low := await _charge_per_hp(1)
	var high := await _charge_per_hp(20)
	check(low > 0, "a heal gives charge at level 1")
	check(high > low, "Deep Roots (level 20) gives more charge per HP healed: %d > %d" % [high, low])
	var lifebinder := _battle([["lifebinder", 20]]).unit_by_id(&"P1")
	check(lifebinder.ability_by_tag(&"Ability.Passive.Deeproots") != null, "Deep Roots is granted at 20")
	check(lifebinder.ability_by_tag(&"Ability.Passive.Overflowinggrace") == null, "and replaces Overflowing Grace")


func test_verdant_heart_speeds_the_heal_fed_bar() -> void:
	if not _ready_to_test():
		return
	var plain := await _charge_per_hp(1)
	var held := await _charge_per_hp(1, ["verdant_heart"])
	var holder := _battle([["cleric", 1, ["verdant_heart"]]]).unit_by_id(&"P1")
	eq(holder.stat("energy_regen"), 13000, "+30% energy_regen on any holder (D2)")
	check(held > plain, "the heal-fed charge reads energy_regen: %d > %d" % [held, plain])


func test_evergreen_lashes_every_enemy_once() -> void:
	if not _ready_to_test():
		return
	var battle := _battle([["cleric", 1], ["lifebinder", 40]])
	await _start(battle)
	var lifebinder := battle.unit_by_id(&"P2")
	check(lifebinder.ability_by_tag(&"Ability.Ult.Evergreen") != null, "Evergreen at 40")
	var hp := {}
	for unit in battle.units():
		if not unit.is_party():
			hp[unit.unit_id] = unit.stat(BattleUnit.HP)
	var fired := _fired(battle)
	var hits := {}
	battle.damage_dealt.connect(func(source_id, target_id, _amount, _tags) -> void:
		if source_id == &"P2":
			hits[target_id] = int(hits.get(target_id, 0)) + 1)
	_set_stat(lifebinder, BattleUnit.ENERGY, lifebinder.stat("max_energy"))
	await battle._drain_triggers()
	eq(fired.filter(func(line: String) -> bool: return line.contains("Ult.Evergreen")).size(), 1, "one cast: %s" % [fired])
	eq(hits.values(), [1, 1], "one hit on each enemy: %s" % [hits])
	var lost: Array = []
	for unit in battle.units():
		if not unit.is_party():
			lost.append(hp[unit.unit_id] - unit.stat(BattleUnit.HP))
	check(lost.all(func(amount: int) -> bool: return amount > 0), "Evergreen hit every enemy: %s" % [lost])


func test_the_lifebloom_crown_fires_on_its_own_meter() -> void:
	if not _ready_to_test():
		return
	var battle := _battle([["cleric", 1, ["lifebloom_crown"]], ["warrior", 1]])
	await _start(battle)
	var cleric := battle.unit_by_id(&"P1")
	var warrior := battle.unit_by_id(&"P2")
	var before := cleric.stat("bloom_meter")
	await _act(battle, &"P1", &"Ability.Heal", &"P2")
	check(cleric.stat("bloom_meter") > before, "healing the party fills the Crown")
	var fired := _fired(battle)
	var enemies_before := _total_enemy_hp(battle)
	var hp := warrior.stat(BattleUnit.HP)
	_set_stat(cleric, "bloom_meter", cleric.stat(BattleUnit.MAX_HP))
	await battle._drain_triggers()
	eq(fired, ["P1 Ability.Passive.Ilifebloom"], "a full Crown strikes and heals in one cast, and its heal fills nothing: %s" % [fired])
	check(_total_enemy_hp(battle) < enemies_before, "it hit the enemies")
	check(warrior.stat(BattleUnit.HP) > hp, "it healed an ally")
	eq(cleric.stat("bloom_meter"), 0, "the strike took the meter off")


func test_auto_heals_with_the_lifebinder() -> void:
	if not _ready_to_test():
		return
	var battle := _battle([["lifebinder", 30], ["warrior", 30], ["ranger", 30]])
	for id in [&"P2", &"P3"]:
		var unit := battle.unit_by_id(id)
		_set_stat(unit, BattleUnit.HP, unit.stat(BattleUnit.MAX_HP) * 40 / 100)
	var policy := AutoPolicy.new(AutoPolicy.Options.new(), _content_index())
	var pick := policy.choose(battle, battle.unit_by_id(&"P1"))
	eq(policy.last_reason, "heal", "two allies under 70%%: a heal (%s)" % pick)


func test_every_ult_charge_from_an_event_reads_energy_regen() -> void:
	if not _ready_to_test():
		return
	# spec descent-lifebinder review: the Bloodbinder's Blood Pool fill ignored energy_regen, so Deep Pool did nothing.
	for name in ["bm_pool_fill", "lb_grace_fill"]:
		var effect: GameplayEffect = load(DEMO + "effects/%s.tres" % name)
		eq(String(effect.executions[0].get("target_bonus")), "energy_regen", "%s reads energy_regen" % name)
