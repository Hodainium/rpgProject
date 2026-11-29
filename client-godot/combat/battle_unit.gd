## One combatant: a node holding its CombatASC (named "AbilitySystemComponent", as GodotGAS looks it up) and its
## granted BattleAbilities. Unit ids are assigned by the battle: P<slot> for the party, E<slot> for enemies.
class_name BattleUnit
extends Node

enum Side { PARTY, ENEMY }

const HP: String = "hp"
const MAX_HP: String = "max_hp"
const MP: String = "mp"
const MAX_MP: String = "max_mp"
const SPD: String = "spd"
const ENERGY: String = "energy"
const MAX_ENERGY: String = "max_energy"
## Spec skill-points D22: the read-only level attribute (×100), where the unit's AttributeSet has one.
const LEVEL: String = "level"
## Loose tag on dead units in v2 battles and the field (spec game-skeleton 3.4).
const DEAD_TAG: StringName = &"State.Dead"

var unit_id: StringName
var side: Side
var slot: int
## Spec skill-points D21: the unit's real level (party: the snapshot's; enemies: from depth, variant and slot, D19).
## The read-only `level` attribute holds it ×100 where the AttributeSet has one.
var level: int
## The GAS ability and effect level (party: = level; enemies: 1), so levels never change an effect's numbers.
var effect_level: int
var definition: UnitDefinition
var asc: CombatASC
var alive: bool = true
## v2: ability tag → item id, for usable items granted to this unit.
var item_abilities: Dictionary = {}
## Spec item-power K8: ability tag → [the item or piece it was granted from, the grant it came with], to tell another copy
## of an item (granted again) from a duplicate tag of a different source (skipped).
var _granted_by: Dictionary = {}
## Content warnings raised while building the unit (e.g. a duplicate ability tag skipped).
var warnings := PackedStringArray()
## The unit whose effect last lowered this unit's HP (a hit or a DoT tick), for Event.Unit.Killed (spec item-pass 3.1).
## Not hashed: replay recomputes it, and it changes nothing the hash covers.
var last_hit_by: BattleUnit = null
## Spec overtime-all: the Status.* tags of the effect behind that same HP loss (e.g. Status.Debuff.Exhausted for the overtime
## clock, which has no killer: the unit is its own instigator). Sent as the "cause" of Event.Unit.Dying / Died. Not hashed.
var last_hit_cause: Array[StringName] = []
## Spec content-pass: actions a PatternBrain has chosen for this unit (its place in the pattern), and the boss phases
## it has entered. Hashed only when non-zero, so units without them hash as before.
var pattern_step: int = 0
## Spec playable-demo 3.7: an encounter slot's brain override (null: the definition's brain).
var brain_override: EnemyBrain = null
var phase_index: int = 0


## Builds the unit under `parent` (which must be inside the scene tree so GodotGAS's _ready hooks run).
##
## `kit` is empty for v1 snapshots, which build exactly as in slice 1. For v2 (spec game-skeleton 3.4) the battle
## builds it from the snapshot:
##   "stats": {attribute: int} overrides (enemy loadouts), "skills": Array[PackedScene] (learned skills / loadout
##   skills), "grants": Array of {"set": AbilitySet, "ability": PackedScene, "item": StringName} in grant order
##   (equipment, items, use slots, variant), "extra_effects": Array[GameplayEffect] (floor scaling),
##   "carry": {"hp": int or null, "mp": .., "energy": ..}.
static func create(parent: Node, id: StringName, unit_side: int, unit_slot: int, unit_def: UnitDefinition,
		unit_level: int, kit: Dictionary = {}, unit_effect_level: int = -1) -> BattleUnit:
	var unit := BattleUnit.new()
	unit.name = String(id)
	unit.unit_id = id
	unit.side = unit_side as Side
	unit.slot = unit_slot
	unit.level = unit_level
	unit.effect_level = unit_effect_level if unit_effect_level >= 0 else unit_level
	unit.definition = unit_def
	parent.add_child(unit)

	unit.asc = CombatASC.new()
	unit.asc.name = "AbilitySystemComponent"
	# Playtest-fixes B22: a field battle is a bookkeeping copy of the party; building it re-applies every gear and level effect,
	# which must not play cues on the party's views. Battle opens them around an explicit field action.
	unit.asc.cues_closed = parent is Battle and (parent as Battle).field_mode
	var sets: Array[AttributeSet] = [unit_def.attribute_set.new()]
	unit.asc.attribute_sets = sets
	unit.add_child(unit.asc)
	# Spec skill-points D22: the read-only level, written once the ASC holds its own copy of the set and before any
	# effect runs (construction, not gameplay); the AttributeSet refuses every later change.
	var level_data := unit.asc.get_attribute(LEVEL) if unit.asc.has_attribute(LEVEL) else null
	if level_data != null:
		level_data.base_value = float(unit_level * 100)
		level_data.current_value = float(unit_level * 100)

	if kit.is_empty():
		for scene in unit_def.abilities:
			var ability := scene.instantiate() as BattleAbility
			ability.ability_level = unit.effect_level
			unit.asc.add_child(ability)  # GameplayAbility._ready grants itself to its parent ASC.
		unit._apply_stats({})
		return unit

	# v2, steps 1-5 of spec game-skeleton 3.4.
	var grants: Array = kit.get("grants", [])
	# Spec skill-points D17, D24: the level skills reached; a row's `replaces` keeps the superseded ability out.
	var learned := unit_def.level_skills_at(unit_level)
	var replaced: Array[StringName] = learned["replaced"]
	for scene in unit_def.abilities:
		unit._grant_ability(scene, &"", replaced)
	for scene in kit.get("skills", []):
		unit._grant_ability(scene, &"", replaced)
	for scene in learned["grant"]:
		unit._grant_ability(scene, &"", replaced)
	for index in grants.size():
		var grant: Dictionary = grants[index]
		var ability_set: AbilitySet = grant.get("set")
		if ability_set != null:
			for scene in ability_set.abilities:
				unit._grant_ability(scene, &"", [], StringName(grant.get("source", &"")), index)
		if grant.get("ability") != null:
			unit._grant_ability(grant["ability"], StringName(grant.get("item", &"")))
	unit._apply_stats(kit.get("stats", {}))
	for grant in grants:
		var ability_set: AbilitySet = grant.get("set")
		if ability_set != null:
			for effect in ability_set.effects:
				unit.asc.apply_gameplay_effect(effect, unit.asc, unit.effect_level)
	# Spec level-cap 2.2: the levels of one growth band follow each other and stack into one active effect, in one step.
	var extra: Array = kit.get("extra_effects", [])
	var index := 0
	while index < extra.size():
		var effect: GameplayEffect = extra[index]
		var count := 1
		while CombatASC.stacks_into_one(effect) and index + count < extra.size() and extra[index + count] == effect:
			count += 1
		if effect != null:
			unit.asc.apply_stacks(effect, count, unit.effect_level)
		index += count
	for tag in unit_def.tags:
		unit.asc.add_tag(tag)
	for grant in grants:
		var ability_set: AbilitySet = grant.get("set")
		if ability_set != null:
			for tag in ability_set.tags:
				unit.asc.add_tag(tag)
	unit._apply_carry(kit.get("carry", {}))
	return unit


## Applies the definition's stats (stored ×100) through GodotGAS, with a loadout's overrides on top. max_* attributes
## (GodotGAS's naming for maxima) first, so clamps like hp ≤ max_hp see the final maximum.
func _apply_stats(overrides: Dictionary) -> void:
	var stats: Dictionary = definition.stats_x100.duplicate()
	for attribute_name in overrides:
		stats[attribute_name] = overrides[attribute_name]
	var maxima: Dictionary[String, float] = {}
	var others: Dictionary[String, float] = {}
	var names := stats.keys()
	names.sort_custom(func(a, b) -> bool: return String(a) < String(b))  # by name, never by StringName pointer (B24)
	for attribute_name in names:
		var value := float(stats[attribute_name])
		if String(attribute_name).begins_with("max_"):
			maxima[attribute_name] = value
		else:
			others[attribute_name] = value
	asc.initialize_attribute_overrides(maxima)
	asc.initialize_attribute_overrides(others)


## v2 step 5: carried HP/MP/Energy. A null HP or MP means full (the current maximum, after item and equipment
## effects); null Energy keeps the attribute's value.
func _apply_carry(carry: Dictionary) -> void:
	var values: Dictionary[String, float] = {}
	for pair in [[HP, MAX_HP], [MP, MAX_MP]]:
		if not asc.has_attribute(pair[0]):
			continue
		var carried: Variant = carry.get(pair[0])
		if carried != null:
			values[pair[0]] = float(carried)
		elif asc.has_attribute(pair[1]):
			values[pair[0]] = asc.get_attribute(pair[1]).current_value
	if asc.has_attribute(ENERGY) and carry.get(ENERGY) != null:
		values[ENERGY] = float(carry[ENERGY])
	# Spec item-pass 3.3: toughness always starts full, after bonuses (an elite's extra toughness counts).
	if asc.has_attribute(Battle.TOUGHNESS) and asc.has_attribute(Battle.MAX_TOUGHNESS):
		values[Battle.TOUGHNESS] = asc.get_attribute(Battle.MAX_TOUGHNESS).current_value
	asc.initialize_attribute_overrides(values)


## Spec item-power K8: `source` is the item or piece of a grant and `grant` its place in the grant list. A tag the unit
## already has is granted again when it comes from another copy of the same source; anything else is a duplicate.
func _grant_ability(scene: PackedScene, item_id: StringName, skip: Array[StringName] = [], source: StringName = &"",
		grant: int = -1) -> void:
	if scene == null:
		return
	var ability := scene.instantiate() as BattleAbility
	if ability == null:
		warnings.append("%s: %s is not a BattleAbility scene" % [unit_id, scene.resource_path])
		return
	if skip.has(ability.ability_tag):
		ability.free()
		return
	if ability_by_tag(ability.ability_tag) != null and not _is_copy(ability.ability_tag, source, grant):
		warnings.append("%s already has %s; the duplicate grant is skipped" % [unit_id, ability.ability_tag])
		ability.free()
		return
	_granted_by[ability.ability_tag] = [source, grant]
	ability.ability_level = effect_level
	asc.add_child(ability)
	if item_id != &"":
		item_abilities[ability.ability_tag] = item_id


func _is_copy(tag: StringName, source: StringName, grant: int) -> bool:
	if source == &"" or not _granted_by.has(tag):
		return false
	return _granted_by[tag][0] == source and _granted_by[tag][1] != grant


## Spec content-pass H5: grants an AbilitySet mid-battle (a boss phase): its abilities, then its effects, then its tags,
## in the same order a battle start grants sets.
func grant_set(ability_set: AbilitySet) -> void:
	for scene in ability_set.abilities:
		_grant_ability(scene, &"")
	for effect in ability_set.effects:
		if effect != null:
			asc.apply_gameplay_effect(effect, asc, effect_level)
	for tag in ability_set.tags:
		asc.add_tag(tag)


## Spec content-pass: the unit's active statuses (effects granting a Status.* tag), sorted by tag, for presentation, the
## console's `status` and the dev report: [{"tag", "turns": remaining (-1 if not turn-based), "stacks"}].
func statuses() -> Array[Dictionary]:
	var result: Array[Dictionary] = []
	for active_effect in asc._active_effects:
		# Spec overtime-all: a suppressed effect (GodotGAS ongoing_suppression_query, e.g. the clock on a dead unit) is
		# suspended, its tags off the unit, so it shows no chip. Read by the HUD and dev tools only, never hashed.
		if active_effect.is_suppressed:
			continue
		var effect := active_effect.get_effect_def()
		for tag in effect.granted_tags:
			if String(tag).begins_with("Status."):
				var turn_based := effect.policy == GameplayEffect.DurationPolicy.TURN_BASED
				result.append({"tag": String(tag), "turns": active_effect.spec.remaining_turns if turn_based else -1,
					"stacks": active_effect.stack_count, "effect": effect.resource_path})  # effect: which one, for the UI's merge
	result.sort_custom(func(a: Dictionary, b: Dictionary) -> bool: return a["tag"] < b["tag"])  # sort-ok: "tag" holds a String
	return result


## Removes an ability for the rest of the battle (a usable item after its one use).
func revoke_ability(ability: BattleAbility) -> void:
	asc.remove_ability(ability)
	asc.remove_child(ability)


func is_party() -> bool:
	return side == Side.PARTY


## Current value of an attribute as a whole number (stored ×100).
func stat(attribute_name: String) -> int:
	var data := asc.get_attribute(attribute_name)
	return int(data.current_value) if data else 0


## Alive and above 0 HP. Executions skip targets that are down even before the end-of-turn death check.
func is_up() -> bool:
	return alive and stat(HP) > 0


## Granted abilities in grant order.
func abilities() -> Array[BattleAbility]:
	var result: Array[BattleAbility] = []
	for child in asc.get_children():
		if child is BattleAbility:
			result.append(child)
	return result


## Abilities the unit can choose as its action: everything except triggered passives and ults.
func action_abilities() -> Array[BattleAbility]:
	var result: Array[BattleAbility] = []
	for ability in abilities():
		if not ability.is_triggered() and not ability.is_ultimate():
			result.append(ability)
	return result


## Ults (spec ult-interrupts): cast only as interrupts, never as turn actions. Grant order; a rank (spec level-cap) keeps the place
## of the ult it replaced, so the chooser and Auto see the same order at every level.
func ultimate_abilities() -> Array[BattleAbility]:
	var result: Array[BattleAbility] = []
	for ability in abilities():
		if ability.is_ultimate():
			result.append(ability)
	if result.size() > 1 and definition != null and not definition.level_skills.is_empty():
		var granted := result.duplicate()
		result.sort_custom(func(a: BattleAbility, b: BattleAbility) -> bool:  # sort-ok: by place (ints), then by grant order
			var place_a := _base_place(a.ability_tag)
			var place_b := _base_place(b.ability_tag)
			return place_a < place_b or (place_a == place_b and granted.find(a) < granted.find(b)))
	return result


## Where the definition lists the ability `tag` is a rank of (following the level rows' `replaces`); past the end when it lists none.
func _base_place(tag: StringName) -> int:
	var base := tag
	for index in range(definition.level_skills.size() - 1, -1, -1):  # a rank replaces an earlier row
		var row := definition.level_skills[index]
		if row != null and row.replaces != &"" and SkillTags.tag_of(row.ability) == base:
			base = row.replaces
	for place in definition.abilities.size():
		if SkillTags.tag_of(definition.abilities[place]) == base:
			return place
	return definition.abilities.size()


## True when the unit holds an ability listening to `event_tag`.
func listens_to(event_tag: StringName) -> bool:
	for ability in abilities():
		if ability.trigger_event_tag == event_tag:
			return true
	return false


func ability_by_tag(tag: StringName) -> BattleAbility:
	for ability in abilities():
		if ability.ability_tag == tag:
			return ability
	return null
