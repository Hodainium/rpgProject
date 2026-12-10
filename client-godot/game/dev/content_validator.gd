## Content validator (spec dev-tools 3.7): broken references, empty pools, unsatisfiable doors, bad placements, layouts,
## events and items. Pure: reads a ContentIndex, writes nothing. Never checks balance, so tuning can't fail it.
##   ContentValidator.validate(content, {"generate_seeds": 20})  → every issue, errors first
##   ContentValidator.check_room(room, content)                  → the room grid's live check
class_name ContentValidator
extends RefCounted

const SETTINGS := preload("res://addons/GodotGAS/utilities/project_settings.gd")
const TAG_HINT: String = "gas::tag"
## Tag prefix reserved for dev decisions in battle logs (spec dev-tools 3.6).
const RESERVED_TAG_PREFIX: String = "Dev."
const SINGLE_DOOR_MASKS: Array[int] = [1, 2, 4, 8]
## Spec level-cap 2.3: a class whose next level skill is further away than this learns nothing for too long.
const LEVEL_GAP: int = 10
## Spec item-pass 3.5: a trigger in one of the battle's event families must be an event the battle sends (typos such as
## Event.Damage.Delt never fire). Other triggers (e.g. an effect's own event_tags) aren't checked.
const BATTLE_EVENT_PREFIXES: Array[String] = ["Event.Damage.", "Event.Unit.", "Event.Battle.", "Event.Turn.",
	"Event.Ability.", "Event.Attack.", "Event.Status.", "Event.Ally."]
## Spec content-pass 2.4: affinity tag prefixes, one per damage type each (Drain > Weak > Resist in the ExecCalc).
const AFFINITY_PREFIXES: Array[String] = ["Weakness.", "Resist.", "Drain."]

var content: ContentIndex
var issues: Array[ValidationIssue] = []
var _visited: Dictionary = {}
var _known_events: Dictionary = {}
var _triggers: Dictionary = {}  # PackedScene -> trigger_event_tag
var _ults: Dictionary = {}  # PackedScene -> true when the ability is tagged Ability.Type.Ultimate
var _tag_scenes: Dictionary = {}  # ability tag -> the first scene path seen with it (ability_tag_shared)


func _init(content_index: ContentIndex) -> void:
	content = content_index


## Every issue in the content root. options: {"generate_seeds": int (0 = skip generation), "tags": bool (default true)}.
static func validate(content_index: ContentIndex, options: Dictionary = {}) -> Array[ValidationIssue]:
	var validator := ContentValidator.new(content_index)
	validator._check_index()
	for id in _sorted(content_index.units):
		validator._check_unit(content_index.units[id])
	validator._check_overtime()
	for id in _sorted(content_index.loadouts):
		validator._check_loadout(content_index.loadouts[id], null)
	for id in _sorted(content_index.encounters):
		validator._check_encounter(content_index.encounters[id])
	for id in _sorted(content_index.rooms):
		validator._check_room(content_index.rooms[id])
	for id in _sorted(content_index.chapters):
		validator._check_chapter(content_index.chapters[id])
	for id in _sorted(content_index.items):
		validator._check_item(content_index.items[id])
	for id in _sorted(content_index.equipment):
		validator._check_equipment(content_index.equipment[id])
	for id in _sorted(content_index.events):
		validator._check_event(content_index.events[id])
	for id in _sorted(content_index.layouts):
		validator._check_layout(content_index.layouts[id])
	for id in _sorted(content_index.chests):
		validator._check_chest(content_index.chests[id])
	for id in _sorted(content_index.challenges):
		validator._check_challenge(content_index.challenges[id])
	# Spec challenges 3.3: the run milestones and the catalog the Challenges service counts against.
	for id in _sorted(content_index.milestones):
		var milestone: RunMilestone = content_index.milestones[id]
		if milestone.conditions.is_empty() or milestone.conditions.has(null):
			validator._error("bad_run_milestone", milestone.resource_path, "milestone %s needs conditions (and no empty slot)" % id)
	for id in _sorted(content_index.challenge_catalogs):
		var catalog: ChallengeCatalog = content_index.challenge_catalogs[id]
		for problem in catalog.problems(content_index):
			validator._error("bad_challenge_catalog", catalog.resource_path, problem)
	for id in _sorted(content_index.runs):
		validator._check_run(content_index.runs[id], int(options.get("generate_seeds", 0)))
	validator._check_default_run()
	validator._check_cards()
	validator._check_bot_tags()
	if options.get("tags", true):
		validator._check_tags()
	return validator._sorted_issues()


## The checks the room grid shows live (content may be null: then references aren't resolved).
static func check_room(room: RoomDefinition, content_index: ContentIndex) -> Array[ValidationIssue]:
	var validator := ContentValidator.new(content_index)
	validator._check_room(room)
	return validator._sorted_issues()


static func check_layout(layout: FloorLayout, content_index: ContentIndex) -> Array[ValidationIssue]:
	var validator := ContentValidator.new(content_index)
	validator._check_layout(layout)
	return validator._sorted_issues()


static func error_count(found: Array[ValidationIssue]) -> int:
	return found.filter(func(issue: ValidationIssue) -> bool: return issue.is_error()).size()


## One line per issue, errors first.
static func report(found: Array[ValidationIssue]) -> String:
	var lines := PackedStringArray(["%d error(s), %d warning(s)" % [error_count(found), found.size() - error_count(found)]])
	for issue in found:
		lines.append("  " + str(issue))
	return "\n".join(lines)


# --- Checks ----------------------------------------------------------------------------------------------------------

func _check_index() -> void:
	for problem in content.problems:
		if problem.contains(" has no id"):
			_error("missing_id", content.root, problem)
		else:
			_error("content_index", content.root, problem)


func _check_unit(unit: UnitDefinition) -> void:
	var path := unit.resource_path
	if unit.attribute_set == null:
		_error("dangling_ref", path + "::attribute_set", "%s has no attribute_set" % unit.id)
	if unit.abilities.is_empty():
		_warning("incomplete", path + "::abilities", "%s has no abilities yet" % unit.id)
	for index in unit.abilities.size():
		_check_skill_scene(unit.abilities[index], "%s::abilities[%d]" % [path, index], unit.id, unit is CharacterDefinition)
	if unit is CharacterDefinition:
		_check_growth_bands(unit)
	if unit is CharacterDefinition and unit.level_effect != null and not _stacks(unit.level_effect):
		_error("level_not_stacking", path + "::level_effect", "%s's level effect refreshes instead of stacking; it would count once" % unit.id)
	if unit is CharacterDefinition:
		for index in unit.learnable_skills.size():
			_check_skill_scene(unit.learnable_skills[index], "%s::learnable_skills[%d]" % [path, index], unit.id, true)
		_check_basic(unit)
	if unit is EnemyDefinition:
		for index in unit.variants.size():
			if unit.variants[index] == null:
				_error("dangling_ref", "%s::variants[%d]" % [path, index], "%s has an empty variant entry" % unit.id)
		# Spec playable-demo 3.8 H10: the per-item effect is applied once per piece held, so it must stack.
		if unit.per_item_effect != null and not _stacks(unit.per_item_effect):
			_error("per_item_not_stacking", path + "::per_item_effect", "%s's per-item effect refreshes instead of stacking; it would count once" % unit.id)
	if unit.default_loadout != null and _is_inline(unit.default_loadout):
		_check_loadout(unit.default_loadout, unit)
	elif unit.default_loadout != null and unit is CharacterDefinition:
		_check_loadout_skills(unit.default_loadout, unit, path + "::default_loadout")
	if unit is CharacterDefinition and int(unit.stats_x100.get("max_toughness", 0)) > 0:
		_warning("party_toughness", path + "::stats", "%s has toughness, but party characters are never Broken (a weakness hit knocks them down)" % unit.id)
	if unit is EnemyDefinition:
		_check_enemy_charge(unit)
		_check_phases(unit)
		_check_pattern(unit)
	_check_level_skills(unit)
	if unit is CharacterDefinition:
		_check_sp(unit)
	for pair in [["level_effect", unit.get("level_effect")], ["per_item_effect", unit.get("per_item_effect")]]:
		if pair[1] is GameplayEffect:
			_check_level_writes(pair[1], "%s::%s" % [path, pair[0]])
	_check_affinities(unit)
	_check_view(unit)


## Spec overtime-all: the battle rules' overtime clock. Its effects are applied once per turn in overtime, so they must
## add up (max_stacks other than 1); content with enemies but no clock (or a clock with no party effect, which never wears
## a party down) can stall a battle to the turn cap.
func _check_overtime() -> void:
	var rules := content.battle_rules_first()
	if rules != null:
		var path := rules.resource_path
		for field in ["overtime_effect", "overtime_party_effect"]:
			var effect: GameplayEffect = rules.get(field)
			# Free stacks (GodotGAS reads max_stacks only on REFRESH_DURATION) or a counted stack (REFRESH_DURATION with
			# max_stacks other than 1, like Exhausted) both add up.
			if effect != null and effect.stacking_policy == GameplayEffect.StackingPolicy.REFRESH_DURATION and effect.max_stacks == 1:
				_error("overtime_not_stacking", path + "::" + field, "the battle rules' %s refreshes instead of stacking; it would count once" % field)
			# Spec overtime-all D6: a clock a cleanse, dispel or death can remove lets a battle stall again.
			if effect != null and not CombatASC.is_unremovable(effect):
				_warning("overtime_removable", path + "::" + field,
					"the battle rules' %s does not grant %s, so a cleanse, dispel or death resets the clock" % [field, CombatASC.UNREMOVABLE_TAG])
			# A dead unit keeps the clock (unremovable); suppressed while dead it shows no aura and does not tick on the body.
			if effect != null and CombatASC.is_unremovable(effect) and not (effect.ongoing_suppression_query != null
					and effect.ongoing_suppression_query.require_any_tags.has(BattleUnit.DEAD_TAG)):
				_warning("overtime_on_dead", path + "::" + field,
					"the battle rules' %s is not suppressed on %s, so a dead unit keeps showing it" % [field, BattleUnit.DEAD_TAG])
	if rules != null and rules.overtime_turn > 0 and rules.overtime_turn < Battle.TURN_LIMIT and rules.overtime_party_effect != null:
		return
	for id in _sorted(content.units):
		if content.units[id] is EnemyDefinition:
			_warning("no_overtime_clock", rules.resource_path if rules != null else content.root,
				"the battle rules have no overtime clock (overtime_turn 0 or past the turn cap, or no overtime_party_effect): a battle nobody can win runs to the turn cap")
			return


## Spec level-cap 2.2: growth bands rise by level, and each has an effect that stacks into one active effect for the whole
## battle (infinite, REFRESH_DURATION, no stack limit), so its stack count is the band's levels.
func _check_growth_bands(character: CharacterDefinition) -> void:
	var path := character.resource_path + "::growth_bands"
	if not character.growth_bands.is_empty() and character.level_effect != null:
		_warning("level_effect_ignored", character.resource_path + "::level_effect",
			"%s has growth bands, so its level_effect does nothing: remove one of them" % character.id)
	var last := 1
	for index in character.growth_bands.size():
		var band: GrowthBand = character.growth_bands[index]
		var where := "%s[%d]" % [path, index]
		if band == null or band.effect == null:
			_error("growth_band_without_effect", where, "%s has a growth band without an effect" % character.id)
		else:
			if _is_inline(band.effect):
				_error("inline_effect", where, "%s's growth band effect is built into the file: save it as a .tres, the state hash needs its path"
					% character.id)
			if not CombatASC.stacks_into_one(band.effect):
				_error("growth_band_not_stacking", where,
					"%s's growth band effect must be INFINITE with REFRESH_DURATION stacking and no stack limit, with typed modifiers only"
					% character.id)
			_check_level_writes(band.effect, where)
		if band != null:
			if band.from_level <= last:
				_error("growth_band_order", where, "%s's band from level %d does not rise above %d" % [character.id, band.from_level, last])
			last = band.from_level


## Spec skill-points D17, D24: a level row from level 2 up (a level-1 skill belongs in abilities), reachable for a
## character (at most the max level of a run that uses it), an ability once in the unit's kit, and the usual checks on
## its scene. An enemy's row is reachable when some depth, variant or slot level can reach it.
func _check_level_skills(unit: UnitDefinition) -> void:
	var path := unit.resource_path + "::level_skills"
	var kit := {}
	for scene in unit.abilities:
		if scene != null:
			kit[SkillTags.tag_of(scene)] = true
	for index in unit.level_skills.size():
		var row: LevelSkill = unit.level_skills[index]
		var where := "%s[%d]" % [path, index]
		if row == null or row.ability == null:
			_error("dangling_ref", where, "%s has an empty level skill entry" % unit.id)
			continue
		var tag := SkillTags.tag_of(row.ability)
		if row.level < 2:
			_error("level_skill_bad_level", where, "%s learns %s at level %d: level-1 skills belong in abilities" % [unit.id, tag, row.level])
		elif unit is CharacterDefinition and _max_level() > 0 and row.level > _max_level():
			_error("level_skill_bad_level", where, "%s learns %s at level %d, above every run's max level (%d)" % [unit.id, tag,
				row.level, _max_level()])
		elif unit is EnemyDefinition and row.level > _max_enemy_level():
			_warning("secret_skill_unreachable", where, "%s's %s needs level %d; no depth, variant or slot reaches more than %d"
				% [unit.id, tag, row.level, _max_enemy_level()])
		if kit.has(tag):
			_error("level_skill_duplicate", where, "%s already has %s in its abilities" % [unit.id, tag])
		kit[tag] = true
		_check_skill_scene(row.ability, where + ".ability", unit.id, unit is CharacterDefinition)
	if unit is CharacterDefinition:
		_check_level_gaps(unit, path)


## Spec level-cap 2.3: a class with no row between two rows more than LEVEL_GAP levels apart learns nothing for too long.
func _check_level_gaps(unit: CharacterDefinition, path: String) -> void:
	var levels: Array[int] = []
	for row in unit.level_skills:
		if row != null and row.ability != null:
			levels.append(row.level)
	levels.sort()
	for index in range(1, levels.size()):
		if levels[index] - levels[index - 1] > LEVEL_GAP:
			_warning("level_skill_gap", path, "%s learns nothing between level %d and level %d" % [unit.id, levels[index - 1],
				levels[index]])


## The highest level any run's XP curve reaches (0: no run has levels).
func _max_level() -> int:
	var best := 0
	for id in content.runs:
		var structure: RunStructure = content.runs[id]
		if not structure.xp_to_level.is_empty():
			best = maxi(best, structure.xp_to_level.size() + 1)
	return best


## The highest enemy level content can produce: the best depth level plus the biggest variant and slot bonuses.
func _max_enemy_level() -> int:
	var depth := 1
	for id in content.scaling:
		for value in (content.scaling[id] as ScalingRules).enemy_level_by_depth:
			depth = maxi(depth, value)
	var variant := 0
	for id in content.variants:
		variant = maxi(variant, (content.variants[id] as EnemyVariant).level_bonus)
	var slot := 0
	for id in content.encounters:
		for encounter_slot in (content.encounters[id] as EncounterDefinition).slots:
			if encounter_slot != null:
				slot = maxi(slot, encounter_slot.level_bonus)
	return depth + variant + slot


## Spec skill-points 3.2: a character with a basic attack and a costed ability gains SP through a passive on
## Event.Ability.Used.Basic (sp_gain_missing); a basic attack never costs SP (basic_costed); an SP cost goes through a
## cost ExecCalc (cost_of) so sp_cost items reach it (cost_unscaled).
func _check_sp(unit: CharacterDefinition) -> void:
	var path := unit.resource_path + "::abilities"
	var has_basic := false
	var has_costed := false
	var has_gain := false
	var scenes: Array = unit.abilities.duplicate()
	for row in unit.level_skills:
		if row != null and row.ability != null:
			scenes.append(row.ability)
	for scene in scenes:
		var ability := scene.instantiate() as BattleAbility if scene != null else null
		if ability == null:
			continue
		var sp := CostReader.sp_cost(ability)
		if ability.trigger_event_tag == &"Event.Ability.Used.Basic":
			has_gain = true
		if ability.asset_tags.has(&"Ability.Type.Basic"):
			has_basic = true
			if sp > 0:
				_error("basic_costed", path, "%s's basic attack %s costs SP" % [unit.id, ability.ability_tag])
		elif sp > 0:
			has_costed = true
		if ability.cost_effect != null and ability.cost_effect.modifiers.any(
				func(modifier) -> bool: return modifier is CombatModifier and modifier.attribute_name == BattleUnit.MP and modifier.value_x100 < 0):
			_warning("cost_unscaled", path, "%s costs SP through a plain modifier: SP cost items don't reach it (use the cost ExecCalc)"
				% ability.ability_tag)
		ability.free()
	if has_basic and has_costed and not has_gain:
		_warning("sp_gain_missing", path, "%s has a basic attack and costed abilities but no passive on Event.Ability.Used.Basic: its basics give no SP"
			% unit.id)


## Spec skill-points D22: the level attribute is read-only; an effect that targets it does nothing in battle.
func _check_level_writes(effect: GameplayEffect, where: String) -> void:
	if effect == null:
		return
	for modifier in effect.modifiers:
		if modifier != null and modifier.attribute_name == BattleUnit.LEVEL:
			_error("level_attribute_modified", where, "%s changes the read-only level attribute" % effect.resource_path)
			return


## Spec ult-interrupts: an enemy with an ult needs something that charges it (a triggered passive on the enemy or in
## its default loadout), or its ult never fires. A warning: content may charge it some other way.
func _check_enemy_charge(enemy: EnemyDefinition) -> void:
	var scenes: Array = enemy.abilities.duplicate()
	if enemy.default_loadout != null:
		scenes.append_array(enemy.default_loadout.skills)
		for item in enemy.default_loadout.items:
			if item != null and item.grants != null:
				scenes.append_array(item.grants.abilities)
	scenes = scenes.filter(func(scene) -> bool: return scene != null and SkillTags.tag_of(scene) != &"")
	if scenes.any(func(scene) -> bool: return _is_ult(scene)) \
			and not scenes.any(func(scene) -> bool: return _trigger_of(scene) != &""):
		_warning("ult_no_charge", enemy.resource_path, "%s has an ult but no triggered passive to charge it" % enemy.id)


## Spec content-pass H5: phases in order of strictly decreasing hp_below, each between 0 and 100%.
func _check_phases(enemy: EnemyDefinition) -> void:
	var previous := Fixed.ONE_HUNDRED_PERCENT + 1
	for index in enemy.phases.size():
		var phase: BossPhase = enemy.phases[index]
		var where := "%s::phases[%d]" % [enemy.resource_path, index]
		if phase == null:
			_error("dangling_ref", where, "%s has an empty phase entry" % enemy.id)
			continue
		if phase.hp_below_x100 <= 0 or phase.hp_below_x100 >= previous:
			_error("phase_order", where, "%s's phase %d (below %s%%) must be above 0%% and below the phase before it"
				% [enemy.id, index + 1, Fixed.to_display(phase.hp_below_x100)])
		previous = phase.hp_below_x100
		_check_ability_set(phase.ability_set, where + ".ability_set")


## Spec content-pass 2.2: every PatternBrain step names a turn action the enemy has (its abilities, a phase's or, spec
## skill-points D19, a level skill: below its level the step falls back to the default choice). An ult or a triggered
## passive in the pattern would stop the battle with a runner error.
func _check_pattern(enemy: EnemyDefinition) -> void:
	var scenes: Array = enemy.abilities.duplicate()
	for phase in enemy.phases:
		if phase != null and phase.ability_set != null:
			scenes.append_array(phase.ability_set.abilities)
	for row in enemy.level_skills:
		if row != null and row.ability != null:
			scenes.append(row.ability)
	if enemy.brain != null:
		_check_target_rules(enemy.brain, scenes, enemy.resource_path + "::brain", enemy.id)
	var brain := enemy.brain as PatternBrain
	if brain == null:
		return
	_check_pattern_steps(brain, scenes, enemy.resource_path + "::brain", enemy.id)


func _check_pattern_steps(brain: PatternBrain, scenes: Array, where_brain: String, owner: StringName) -> void:
	for index in brain.pattern.size():
		var tag := brain.pattern[index]
		var where := "%s.pattern[%d]" % [where_brain, index]
		var found: Array = scenes.filter(func(scene) -> bool: return scene != null and SkillTags.tag_of(scene) == tag)
		if found.is_empty():
			_error("pattern_unknown_ability", where, "%s's pattern step %s is not one of its abilities" % [owner, tag])
		elif _is_ult(found[0], true) or _trigger_of(found[0]) != &"":
			_error("pattern_unknown_ability", where, "%s's pattern step %s is an ult or a passive, not a turn action" % [owner, tag])


## Playtest-fixes B30: every target rule names a turn action the enemy has, one that takes a target, and at least one tag.
func _check_target_rules(brain: EnemyBrain, scenes: Array, where_brain: String, owner: StringName) -> void:
	for index in brain.target_rules.size():
		var rule := brain.target_rules[index]
		var where := "%s.target_rules[%d]" % [where_brain, index]
		if rule == null:
			_error("target_rule_invalid", where, "%s has an empty target rule" % owner)
			continue
		var found: Array = scenes.filter(func(scene) -> bool: return scene != null and SkillTags.tag_of(scene) == rule.ability)
		if found.is_empty():
			_error("target_rule_invalid", where, "%s's target rule ability %s is not one of its abilities" % [owner, rule.ability])
		elif _is_ult(found[0], true) or _trigger_of(found[0]) != &"":
			_error("target_rule_invalid", where, "%s's target rule ability %s is an ult or a passive, not a turn action" % [owner, rule.ability])
		if rule.target_has.is_empty():
			_error("target_rule_invalid", where, "%s's target rule for %s names no tag, so it never fires" % [owner, rule.ability])


## Spec content-pass 2.4: a definition whose own tags give one damage type two affinities (Drain wins over Weak, Weak
## over Resist, so one tag is dead). Items and effects combining at run time are fine.
func _check_affinities(unit: UnitDefinition) -> void:
	var by_type := {}
	for tag in unit.tags:
		for prefix in AFFINITY_PREFIXES:
			if String(tag).begins_with(prefix):
				var damage_type := String(tag).trim_prefix(prefix)
				by_type[damage_type] = by_type.get(damage_type, []) + [String(tag)]
	for damage_type in by_type:
		if by_type[damage_type].size() > 1:
			_warning("affinity_conflict", unit.resource_path + "::tags", "%s has %s: only one affinity per damage type counts (Drain > Weak > Resist)"
				% [unit.id, ", ".join(by_type[damage_type])])


## Spec animation-sets: the unit's view scene, its animation set and its abilities' tracks against the view. Warnings
## only: a look can't break a run. Units without a view use the game's default (the demo cube) and are skipped.
func _check_view(unit: UnitDefinition) -> void:
	if unit.view == "":
		return
	var where := unit.resource_path + "::view"
	var scene: PackedScene = load(unit.view) as PackedScene if ResourceLoader.exists(unit.view) else null
	if scene == null:
		_warning("view_missing", where, "%s's view %s is not a scene; the default view is used" % [unit.id, unit.view])
		return
	var root := scene.instantiate()
	if not root is UnitAnimator:
		_warning("view_missing", where, "%s's view %s has no UnitAnimator root; the default view is used" % [unit.id, unit.view])
		root.free()
		return
	_check_animation_set((root as UnitAnimator).animation_set, unit.view + "::animation_set")
	for index in unit.abilities.size():
		var ability := unit.abilities[index].instantiate() as BattleAbility if unit.abilities[index] != null else null
		if ability == null:
			continue
		if ability.animation != null:
			for track in ability.animation.get_track_count():
				var names := NodePath(ability.animation.track_get_path(track).get_concatenated_names())
				if ability.animation.track_get_type(track) != Animation.TYPE_METHOD and not names.is_empty() \
						and root.get_node_or_null(names) == null:
					_warning("ability_montage_path", "%s::abilities[%d]" % [unit.resource_path, index],
						"%s's animation moves %s, which %s doesn't have" % [ability.ability_tag, names, unit.view])
					break
		ability.free()
	root.free()


func _check_animation_set(animation_set: UnitAnimationSet, where: String) -> void:
	if animation_set == null or _visited.has(animation_set):
		return
	_visited[animation_set] = true
	for slot in UnitAnimationSet.LOOPING:
		var animation := animation_set.animation_for(slot)
		if animation != null and animation.loop_mode == Animation.LOOP_NONE:
			_warning("animation_set_loop", where, "%s's %s doesn't loop (it plays until something else happens)" % [animation_set.resource_path, slot])
	if animation_set.skeleton_profile != null:
		for slot in animation_set.own_slots():
			var animation: Animation = animation_set.get(slot)
			for track in animation.get_track_count():
				if not String(animation.track_get_path(track)).begins_with("%GeneralSkeleton"):
					_warning("animation_set_profile", where, "%s's %s has a track outside %%GeneralSkeleton (%s) but the set uses a skeleton profile" % [animation_set.resource_path, slot, animation.track_get_path(track)])
					break


## `party`: a party member can use it (spec auto-battle: then it needs an Ability.Role.* tag).
func _check_skill_scene(scene: PackedScene, path: String, owner: StringName, party: bool = false) -> void:
	if scene == null:
		_error("dangling_ref", path, "%s has an empty ability entry" % owner)
	elif SkillTags.tag_of(scene) == &"":
		_error("bad_skill", path, "%s is not a BattleAbility scene" % scene.resource_path)
	else:
		_check_tag_shared(scene, path)
		var trigger := _trigger_of(scene)
		if BATTLE_EVENT_PREFIXES.any(func(prefix: String) -> bool: return String(trigger).begins_with(prefix)) \
				and not _battle_events().has(trigger):
			_warning("trigger_unregistered", path, "%s triggers on %s, which the battle never sends" % [scene.resource_path, trigger])
		_check_ult(scene, path)
		_check_rows(scene, path)
		_check_roles(scene, path, party)


## Spec descent-lifebinder review: an ability tag names one ability. Two scenes with one tag (the Lifebinder's first Grace beside
## the Cleric's Ability.Passive.Grace) mix up what reads the tag: `replaces`, `ability_by_tag`, Event.Ability.Used, the play report.
func _check_tag_shared(scene: PackedScene, path: String) -> void:
	if scene.resource_path == "":
		return
	var tag := SkillTags.tag_of(scene)
	var first: String = _tag_scenes.get(tag, "")
	if first == "":
		_tag_scenes[tag] = scene.resource_path
	elif first != scene.resource_path and not _visited.has("tag_shared|" + scene.resource_path):
		_visited["tag_shared|" + scene.resource_path] = true
		_error("ability_tag_shared", path, "%s has the ability tag %s, which %s already has: every ability needs its own" % [
			scene.resource_path, tag, first])


## Spec ff7-ui F4: Attack is the class's ability tagged Ability.Type.Basic: none hides Attack (basic_ability_missing,
## warning), more than one is ambiguous (basic_ability_multiple, error).
func _check_basic(unit: CharacterDefinition) -> void:
	var basics := PackedStringArray()
	for scene in unit.abilities:
		var ability := scene.instantiate() as BattleAbility if scene != null else null
		if ability == null:
			continue
		if ability.asset_tags.has(&"Ability.Type.Basic"):
			basics.append(String(ability.ability_tag))
		ability.free()
	var path := unit.resource_path + "::abilities"
	if basics.is_empty():
		_warning("basic_ability_missing", path, "%s has no Ability.Type.Basic ability: the battle's Attack is hidden" % unit.id)
	elif basics.size() > 1:
		_error("basic_ability_multiple", path, "%s has %d Ability.Type.Basic abilities (%s): Attack needs one" % [unit.id,
			basics.size(), ", ".join(basics)])


## Spec ult-interrupts: an ult (asset tag Ability.Type.Ultimate) is cast out of turn, so it can't be a triggered
## passive, and without a cost (ult charge) it could fire at every window.
func _check_ult(scene: PackedScene, path: String) -> void:
	if _visited.has(scene) or not _is_ult(scene, true):
		return
	_visited[scene] = true
	var ability := scene.instantiate() as BattleAbility
	if ability.is_triggered():
		_error("ult_triggered", path, "%s is tagged %s but is a triggered passive" % [scene.resource_path, BattleAbility.ULTIMATE_TAG])
	else:
		if ability.cost_effect == null:
			_warning("ult_no_cost", path, "%s is an ult without a cost effect: it would fire at every ult window" % scene.resource_path)
		# Spec content-pass D3: a controlled unit can't ult because each ult's activation query says so.
		var query := ability.activation_query
		if query == null or not (query.ignore_tags.has(Battle.CONTROLLED_TAG) or query.ignore_exact_tags.has(Battle.CONTROLLED_TAG)):
			_warning("ult_ignores_control", path, "%s doesn't require lacking %s: it fires while frozen or stunned (a breakout ult?)"
				% [scene.resource_path, Battle.CONTROLLED_TAG])
	ability.free()


## Spec auto-battle: roles say what an ability does, for AutoPolicy. A party action ability or ult needs one
## (role_missing); a tagged ability's roles must be known ones and fit the targeting: Revive exactly on dead-ally targeting, Damage /
## Debuff / Dispel on enemy moves (Damage with a damage row), Heal / Buff / Cleanse / RestoreMP on ally moves (role_mismatch).
## Triggered passives need none. Checked once per scene, with `party` from any use.
func _check_roles(scene: PackedScene, path: String, party: bool) -> void:
	var checked := _visited.has("roles|" + scene.resource_path)
	var party_checked := _visited.has("roles_party|" + scene.resource_path)
	if checked and (party_checked or not party):
		return
	_visited["roles|" + scene.resource_path] = true
	if party:
		_visited["roles_party|" + scene.resource_path] = true
	var ability := scene.instantiate() as BattleAbility
	if ability == null:
		return
	var roles: Array = ability.asset_tags.filter(func(tag) -> bool: return String(tag).begins_with(AutoPolicy.ROLE_PREFIX))
	# Spec ff7-ui F5: the battle hint and the Status screen show it (game/tools/build_description_pass.tscn drafts one).
	if party and not party_checked and ability.description == "" and not ability.is_triggered():
		_warning("ability_description_missing", path, "%s has no description (game/tools/build_description_pass.tscn drafts one)"
			% ability.ability_tag)
	if party and not party_checked and not ability.is_triggered():
		_check_usage(ability, path)
	if party and roles.is_empty() and not ability.is_triggered():
		_error("role_missing", path, "%s has no %s* tag: Auto can't tell what it does (game/tools/build_role_pass.tscn proposes one)"
			% [ability.ability_tag, AutoPolicy.ROLE_PREFIX])
	# Spec auto-support 4: Auto picks a heal by what RestoreReader says it restores; one it can't read is never picked.
	# Once per scene used by the party (Auto never plays enemies). A move aimed at the enemies heals only through rows aimed
	# at allies (D5), which reads_hp reads too.
	if party and not party_checked and roles.has(AutoPolicy.ROLE_HEAL) and not ability.targets_dead() \
			and not RestoreReader.reads_hp(ability):
		_warning("heal_unreadable", path, "%s has %s but no effect whose HP restore RestoreReader can read (an ExecCalc with "
			% [ability.ability_tag, AutoPolicy.ROLE_HEAL] + "restore_of, or a positive hp modifier): Auto never picks it to heal")
	if checked or roles.is_empty():
		ability.free()
		return
	var problems := PackedStringArray()
	# Spec descent-lifebinder D5: a role fits a side some row works on (its own aim, else the ability's targeting). A row on
	# the ability's own allied targets counts as helping, as before; a row aimed at allies must heal, buff or cleanse.
	var rows := ability.executions.filter(func(row) -> bool: return row != null)
	var hits_enemies := ability.targets_enemies() if rows.is_empty() \
		else rows.any(func(row) -> bool: return row.aims_enemies(ability))
	var helps_allies := not ability.targets_enemies() if rows.is_empty() else rows.any(func(row) -> bool:
		return not row.aims_enemies(ability) and (row.aim == ExecutionRow.Aim.ABILITY or _row_helps(row)))
	for role in roles:
		if not AutoPolicy.ROLES.has(role):
			problems.append("%s is not a role (%s)" % [role, ", ".join(AutoPolicy.ROLES)])
		elif role in [AutoPolicy.ROLE_DAMAGE, AutoPolicy.ROLE_DEBUFF, AutoPolicy.ROLE_DISPEL] and not hits_enemies:
			problems.append("%s on a move that doesn't target enemies" % role)
		elif role in [AutoPolicy.ROLE_HEAL, AutoPolicy.ROLE_BUFF, AutoPolicy.ROLE_CLEANSE, AutoPolicy.ROLE_RESTORE_MP,
				AutoPolicy.ROLE_GUARD] and not helps_allies:
			problems.append("%s on a move that targets enemies" % role)
	if ability.targets_dead() and not roles.has(AutoPolicy.ROLE_REVIVE):
		problems.append("targets dead allies but has no %s" % AutoPolicy.ROLE_REVIVE)
	elif roles.has(AutoPolicy.ROLE_REVIVE) and not ability.targets_dead():
		problems.append("%s on a move that doesn't target dead allies" % AutoPolicy.ROLE_REVIVE)
	if roles.has(AutoPolicy.ROLE_DAMAGE) and not ability.executions.any(func(row) -> bool:
			return row != null and (row.damage_mode != ExecutionRow.DamageMode.USE_EFFECT
				or row.effect != null and not row.effect.executions.is_empty())):
		problems.append("%s but no row deals damage" % AutoPolicy.ROLE_DAMAGE)
	for problem in problems:
		_error("role_mismatch", path, "%s: %s" % [ability.ability_tag, problem])
	ability.free()


## Spec content-pass: a status chance on a damage row (H2 would skip the damage on a miss); a control effect without
## a Status.Debuff.* tag (nothing shows why the unit lost its turn).
func _check_rows(scene: PackedScene, path: String) -> void:
	var key := "rows|" + scene.resource_path
	if _visited.has(key):
		return
	_visited[key] = true
	var ability := scene.instantiate() as BattleAbility
	if ability == null:
		return
	_check_procs(ability, path)
	for row in ability.executions:
		if row == null or row.effect == null:
			continue
		var effect := row.effect
		if row.chance_x100 > 0 and effect.policy == GameplayEffect.DurationPolicy.INSTANT and not effect.executions.is_empty():
			_warning("chance_on_damage", path, "%s's row %s rolls a status chance on an instant damage effect" % [ability.ability_tag, row.id])
		if effect.granted_tags.has(Battle.CONTROLLED_TAG) \
				and not effect.granted_tags.any(func(tag) -> bool: return String(tag).begins_with(Battle.DEBUFF_TAG + ".")):
			_warning("controlled_without_status", path, "%s grants %s without a %s.* tag" % [effect.resource_path,
				Battle.CONTROLLED_TAG, Battle.DEBUFF_TAG])
		_check_immunity(effect, path)
		_check_level_writes(effect, path)
	ability.free()


## Spec item-power 6: a trigger chance on an ability that is no trigger (trigger_chance_on_action), a random enemy target on a
## move that heals or buffs (random_target_on_ally), an echo that no Ability.Used event triggers or without its tag or scale
## (echo_without_trigger), an event amount where no event carries one (event_amount_outside_trigger), and a row applying the
## event's effect where the event has none (event_effect_outside_tick, a warning).
func _check_procs(ability: BattleAbility, path: String) -> void:
	var trigger := String(ability.trigger_event_tag)
	if ability.trigger_chance_x100 > 0 and not ability.is_triggered():
		_error("trigger_chance_on_action", path, "%s has a trigger chance but no trigger" % ability.ability_tag)
	# Spec second-pack B3 (review fix): a meter fires from its meter alone, and needs a threshold, or it silently never fires.
	if ability.is_meter():
		if trigger != "":
			_error("meter_with_trigger", path, "%s is a meter ability and also names a trigger event" % ability.ability_tag)
		var no_flat := ability.meter_threshold_of == "" and ability.meter_threshold_x100 <= 0
		var no_share := ability.meter_threshold_of != "" and ability.meter_threshold_percent_x100 <= 0
		if no_flat or no_share:
			_error("meter_threshold_missing", path, "%s: a meter needs a threshold (meter_threshold, or meter_threshold_of and a percent)"
				% ability.ability_tag)
	var echo_tag := ability.asset_tags.has(BattleAbility.ECHO_TAG)
	if echo_tag or ability.echo_scale_x100 > 0:
		var used := trigger.begins_with(String(Battle.EVENT_ABILITY_USED)) or trigger == String(Battle.EVENT_ALLY_ULTIMATE) \
				or trigger == String(Battle.EVENT_ATTACK_FOLLOW_UP)  # spec second-pack: Twin Blades repeats a follow-up
		if not used or not echo_tag or ability.echo_scale_x100 <= 0:
			_error("echo_without_trigger", path, "%s: an echo needs a trigger on %s*, the tag %s and an echo scale" % [
				ability.ability_tag, Battle.EVENT_ABILITY_USED, BattleAbility.ECHO_TAG])
	for row in ability.executions:
		if row == null:
			continue
		var helps := _row_helps(row)
		if ability.picks_own_targets() and ability.targets_enemies() and row.aim == ExecutionRow.Aim.ABILITY and helps:
			_error("random_target_on_ally", path, "%s's row %s helps its target, but it aims at enemies" % [ability.ability_tag, row.id])
		# Spec descent-lifebinder D5: a row with its own aim. A one-unit aim (SELF, LOWEST_ALLY, RANDOM_ENEMY) has nobody
		# besides its primary, so ADJACENT never lands; a heal or buff aimed at the enemies helps them.
		if row.aim in [ExecutionRow.Aim.SELF, ExecutionRow.Aim.LOWEST_ALLY, ExecutionRow.Aim.RANDOM_ENEMY] \
				and row.targets == ExecutionRow.Targets.ADJACENT:
			_error("row_aim_never_lands", path, "%s's row %s aims at one unit and keeps only the others (ADJACENT)" % [
				ability.ability_tag, row.id])
		if row.aim in [ExecutionRow.Aim.ALL_ENEMIES, ExecutionRow.Aim.RANDOM_ENEMY] and helps:
			_error("row_aim_helps_enemy", path, "%s's row %s heals, buffs or cleanses, but it aims at enemies" % [
				ability.ability_tag, row.id])
		# Spec second-pack: HP costs (B1) and heals (B2) carry the amount paid or restored too.
		if row.damage_mode == ExecutionRow.DamageMode.EVENT_AMOUNT and not (trigger.begins_with(String(Battle.EVENT_DAMAGE_DEALT))
				or trigger.begins_with(String(Battle.EVENT_DAMAGE_TAKEN)) or trigger == String(Battle.EVENT_ALLY_DAMAGE_TAKEN)
				or trigger in [String(Battle.EVENT_COST_HP), String(Battle.EVENT_ALLY_COST_HP), String(Battle.EVENT_HEAL_GIVEN),
					String(Battle.EVENT_HEAL_RECEIVED), String(Battle.EVENT_ALLY_HEAL_RECEIVED)]):
			_error("event_amount_outside_trigger", path, "%s's row %s reads the event's amount, but %s carries none" % [
				ability.ability_tag, row.id, "no event" if trigger == "" else trigger])
		if row.event_effect and not trigger.ends_with(".Dot"):
			_warning("event_effect_outside_tick", path, "%s's row %s applies the event's effect, which only a DoT tick has" % [
				ability.ability_tag, row.id])


## A row that helps whoever it lands on: a heal, a buff, a cleanse of debuffs (any Status.Debuff or Status.Debuff.* purge)
## or an SP restore, as the role pass reads Heal, Buff, Cleanse and RestoreMP (review fix: the same breadth).
static func _row_helps(row: ExecutionRow) -> bool:
	var effect := row.effect
	if effect == null:
		return false
	var restores_mp := effect.modifiers.any(func(modifier) -> bool:
			return modifier != null and modifier.attribute_name == BattleUnit.MP and modifier.get("value_x100") != null \
				and int(modifier.get("value_x100")) > 0) \
		or effect.executions.any(func(calc) -> bool:
			return calc != null and calc.get("attribute") == BattleUnit.MP and calc.get("percent_x100") != null \
				and int(calc.get("percent_x100")) > 0)
	return FitProposal._heals(effect) or restores_mp \
		or effect.granted_tags.any(func(tag) -> bool: return String(tag).begins_with("Status.Buff.")) \
		or effect.remove_effects_with_tags.any(func(tag) -> bool:
			return String(tag) == Battle.DEBUFF_TAG or String(tag).begins_with(Battle.DEBUFF_TAG + "."))


## Spec playable-demo 3.9 (D22): a debuff effect refuses units immune to it, as GAS data: its application_query ignores
## Immune.<Status> (the last segment of its Status.Debuff.* tag) and Immune.Debuff.
func _check_immunity(effect: GameplayEffect, path: String) -> void:
	var key := "immunity|" + effect.resource_path
	if _visited.has(key):
		return
	_visited[key] = true
	for tag in effect.granted_tags:
		if not String(tag).begins_with(Battle.DEBUFF_TAG + "."):
			continue
		var own := StringName("Immune." + String(tag).get_slice(".", String(tag).get_slice_count(".") - 1))
		var ignored: Array = effect.application_query.ignore_tags if effect.application_query != null else []
		var missing := [own, &"Immune.Debuff"].filter(func(needed) -> bool: return not ignored.has(needed))
		if not missing.is_empty():
			_warning("status_without_immunity", path, "%s grants %s but its application_query doesn't ignore %s" % [
				effect.resource_path, tag, ", ".join(missing)])


func _trigger_of(scene: PackedScene) -> StringName:
	if not _triggers.has(scene):
		var ability := scene.instantiate() as BattleAbility
		_triggers[scene] = ability.trigger_event_tag if ability != null else &""
		_ults[scene] = ability != null and ability.asset_tags.has(BattleAbility.ULTIMATE_TAG)
		if ability != null:
			ability.free()
	return _triggers[scene]


## True when the scene's ability carries Ability.Type.Ultimate (`tagged_only`: even when it is a triggered passive).
func _is_ult(scene: PackedScene, tagged_only: bool = false) -> bool:
	_trigger_of(scene)
	return _ults[scene] and (tagged_only or _triggers[scene] == &"")


## Every event the battle can send: its fixed events, plus Event.Damage.Dealt/Taken.<X> for each Damage.Type.<X> and
## Hit.<X> in the tag registry (and the hit tags the battle injects itself).
func _battle_events() -> Dictionary:
	if not _known_events.is_empty():
		return _known_events
	for tag in [Battle.EVENT_BATTLE_START, Battle.EVENT_TURN_START, Battle.EVENT_TURN_END, Battle.EVENT_DAMAGE_DEALT,
			Battle.EVENT_DAMAGE_TAKEN, Battle.EVENT_UNIT_DIED, Battle.EVENT_ABILITY_USED, Battle.EVENT_ATTACK_FOLLOW_UP,
			Battle.EVENT_UNIT_KILLED, Battle.EVENT_ONE_MORE, Battle.EVENT_TURN_SKIPPED, Battle.EVENT_STATUS_RESISTED,
			Battle.EVENT_BATTLE_INTERRUPT, Battle.EVENT_PHASE_CHANGED, Battle.EVENT_ALLY_DAMAGE_TAKEN, Battle.EVENT_ALLY_ULTIMATE,
			Battle.EVENT_DOT_DEALT, Battle.EVENT_DOT_TAKEN, Battle.EVENT_SKILL_USED, Battle.EVENT_UNIT_DYING,
			# Spec second-pack B1, B2, B3, B5.
			Battle.EVENT_COST_HP, Battle.EVENT_ALLY_COST_HP, Battle.EVENT_HEAL_GIVEN, Battle.EVENT_HEAL_RECEIVED,
			Battle.EVENT_ALLY_HEAL_RECEIVED, Battle.EVENT_METER_FULL, Battle.EVENT_HEALTH_LOW, Battle.EVENT_HEALTH_CRITICAL,
			Battle.EVENT_ALLY_HEALTH_LOW]:
		_known_events[tag] = true
	var kinds: Array = [Battle.HIT_BREAK, Battle.HIT_FOLLOW_UP, Battle.HIT_DRAINED, Battle.HIT_ECHO, BattleAbility.ULTIMATE_TAG,
		BattleAbility.FOLLOW_UP_TAG]
	var registry: GameplayTagRegistry = load(SETTINGS.get_registry_tag_path())
	if registry != null:
		kinds.append_array(registry.tags)
	for tag in kinds:
		for prefix in [Battle.DAMAGE_TYPE_PREFIX, Battle.HIT_TAG_PREFIX]:
			if String(tag).begins_with(prefix):
				var suffix := String(tag).trim_prefix(prefix)
				_known_events[StringName("%s.%s" % [Battle.EVENT_DAMAGE_DEALT, suffix])] = true
				_known_events[StringName("%s.%s" % [Battle.EVENT_DAMAGE_TAKEN, suffix])] = true
				# Spec content-pass H4: a breaking hit of a damage type.
				if prefix == Battle.DAMAGE_TYPE_PREFIX:
					_known_events[StringName("%s.Break.%s" % [Battle.EVENT_DAMAGE_DEALT, suffix])] = true
					_known_events[StringName("%s.Break.%s" % [Battle.EVENT_DAMAGE_TAKEN, suffix])] = true
		if String(tag).begins_with(Battle.ABILITY_TYPE_PREFIX):
			_known_events[StringName("%s.%s" % [Battle.EVENT_ABILITY_USED, String(tag).trim_prefix(Battle.ABILITY_TYPE_PREFIX)])] = true
	return _known_events


## A loadout (a saved file, or inline on `unit`).
func _check_loadout(loadout: Loadout, unit: UnitDefinition) -> void:
	var path := loadout.resource_path if not _is_inline(loadout) else unit.resource_path + "::default_loadout"
	for index in loadout.skills.size():
		_check_skill_scene(loadout.skills[index], "%s::skills[%d]" % [path, index], loadout.id)
	for index in loadout.items.size():
		if loadout.items[index] == null:
			_error("dangling_ref", "%s::items[%d]" % [path, index], "an empty item entry")
	for index in loadout.equipment.size():
		if loadout.equipment[index] == null:
			_error("dangling_ref", "%s::equipment[%d]" % [path, index], "an empty equipment entry")
	if unit is CharacterDefinition:
		_check_loadout_skills(loadout, unit, path)


func _check_loadout_skills(loadout: Loadout, character: CharacterDefinition, path: String) -> void:
	for index in loadout.skills.size():
		var tag := SkillTags.tag_of(loadout.skills[index])
		if tag != &"" and character.skill_scene(tag) == null:
			_error("bad_skill", "%s::skills[%d]" % [path, index],
				"%s's loadout gives %s, which is not in its abilities or learnable_skills" % [character.id, tag])


## Spec economy-challenges: the id is what the server's reward ladder is keyed by (key-safe, not in the server's own
## `boss/` namespace), the encounter exists, and the stars are real conditions.
func _check_challenge(challenge: ChallengeDefinition) -> void:
	var path := challenge.resource_path
	var id := str(challenge.id)
	if id.length() > 200 or id.contains(":") or id.contains(" ") or id.contains("\t") or id.contains("\n"):
		_error("bad_challenge", path + "::id", "challenge id '%s' must be 1-200 characters with no ':' and no whitespace" % id)
	if id.begins_with("boss/"):
		_error("bad_challenge", path + "::id", "challenge id '%s' uses the reserved boss/ prefix (the server's own namespace)" % id)
	if not content.encounters.has(challenge.encounter_id):
		_error("dangling_ref", path + "::encounter_id", "challenge %s names unknown encounter '%s'" % [id, challenge.encounter_id])
	if challenge.stars.is_empty():
		_error("bad_challenge", path + "::stars", "challenge %s has no stars" % id)
	var star_ids := {}
	for index in challenge.stars.size():
		var star: ChallengeStar = challenge.stars[index]
		var where := "%s::stars[%d]" % [path, index]
		if star == null:
			_error("bad_challenge", where, "star %d of %s is empty" % [index + 1, id])
			continue
		var star_id := str(star.id)
		if star_id == "" or star_id.length() > 100 or star_id.contains(":") or star_id.contains("/") or star_id.contains(" ") or star_id.contains("\t"):
			_error("bad_challenge", where + ".id", "star %d of %s needs an id of 1-100 characters with no ':', '/' or whitespace" % [index + 1, id])
		elif star_ids.has(star_id):
			_error("bad_challenge", where + ".id", "star %d of %s repeats the star id '%s'" % [index + 1, id, star_id])
		star_ids[star_id] = true
		if id.length() + 1 + star_id.length() > 200:
			_error("bad_challenge", where + ".id", "the reward id of star %d of %s passes 200 characters" % [index + 1, id])
		for slot in star.conditions.size():
			var condition: ChallengeCondition = star.conditions[slot]
			if condition == null:
				_error("bad_challenge", "%s.conditions[%d]" % [where, slot], "star %d of %s has an empty condition" % [index + 1, id])
				continue
			for problem in condition.problems():
				_error("bad_challenge", "%s.conditions[%d]" % [where, slot], "star %d of %s, %s: %s" % [index + 1, id, condition.describe(), problem])


func _check_encounter(encounter: EncounterDefinition) -> void:
	var path := encounter.resource_path
	if encounter.slots.is_empty():
		_warning("incomplete", path + "::slots", "%s has no enemies yet" % encounter.id)
	for index in encounter.slots.size():
		var slot: EncounterSlot = encounter.slots[index]
		var where := "%s::slots[%d]" % [path, index]
		if slot == null or slot.enemy == null:
			_error("dangling_ref", where, "slot %d of %s has no enemy" % [index + 1, encounter.id])
			continue
		_check_loadout_ref(slot.loadout, encounter.id, str(index + 1), where + ".loadout")
		# Spec playable-demo 3.7: per-slot grants and brain (its pattern may use the slot's loadout skills and grants).
		if slot.grants != null:
			_check_ability_set(slot.grants, where + ".grants")
		var pattern := slot.brain as PatternBrain
		if pattern != null:
			var scenes: Array = slot.enemy.abilities.duplicate()
			if slot.loadout != null:
				scenes.append_array(slot.loadout.skills)
			for ability_set in [encounter.grants, slot.grants]:
				if ability_set != null:
					scenes.append_array(ability_set.abilities)
			if slot.enemy is EnemyDefinition:
				for phase in slot.enemy.phases:
					if phase != null and phase.ability_set != null:
						scenes.append_array(phase.ability_set.abilities)
			_check_pattern_steps(pattern, scenes, where + ".brain", slot.enemy.id)
	if encounter.grants != null:
		_check_ability_set(encounter.grants, path + "::grants")
	if encounter.party_grants != null:
		# Spec event-pass 2.4: on the party at battle start; real-time durations never run in a turn-based battle.
		_check_ability_set(encounter.party_grants, path + "::party_grants")
		for index in encounter.party_grants.effects.size():
			var granted: GameplayEffect = encounter.party_grants.effects[index]
			var realtime: bool = granted != null and (granted.policy == GameplayEffect.DurationPolicy.DURATION
				or (granted.period > 0.0 and granted.policy != GameplayEffect.DurationPolicy.TURN_BASED))
			if realtime:
				_error("party_grants_not_turn_based", "%s::party_grants.effects[%d]" % [path, index],
					"%s's party_grants effect %d uses a real-time duration or period; use TURN_BASED" % [encounter.id, index])
	if encounter.tags.has(EVENT_ENCOUNTER_TAG):
		# Spec event-pass 2.4 (D3, F10): an event boss is an elite with a level bonus, never an Enemy.Boss unit, so a win
		# pays no boss gems (settlement pays only Enemy.Boss in the battle's facts) and boss rotation is untouched.
		for index in encounter.slots.size():
			var slot: EncounterSlot = encounter.slots[index]
			if slot != null and slot.enemy != null and slot.enemy.tags.has(&"Enemy.Boss"):
				_warning("event_encounter_boss", "%s::slots[%d]" % [path, index],
					"%s is an event encounter but %s is an Enemy.Boss unit (a win would pay that boss's gems)" % [encounter.id, slot.enemy.id])
	if encounter.tags.has(EVENT_ENCOUNTER_TAG) and content != null:
		# Spec event-pass 2.4: an event-only encounter is started by its event, never picked by a query: a chapter's
		# encounter and boss queries, an ENCOUNTER_QUERY room's own query, or a challenge wave's query.
		var pickers: Array = []
		for chapter_id in content.chapters:
			var chapter: ChapterDefinition = content.chapters[chapter_id]
			pickers.append(["chapter " + String(chapter_id), chapter.encounter_query])
			pickers.append(["chapter " + String(chapter_id), chapter.boss_encounter_query])
		for room_id in content.rooms:
			var room: RoomDefinition = content.rooms[room_id]
			if room.content_mode == RoomDefinition.ContentMode.ENCOUNTER_QUERY:
				pickers.append(["room " + String(room_id), room.content_query])
			for wave in room.waves:
				if wave != null and wave.encounter == null:
					pickers.append(["room %s's waves" % room_id, wave.content_query])
		for picker in pickers:
			if picker[1] != null and TagMatch.matches(picker[1], encounter.tags):
				_error("event_encounter_in_pool", path,
					"%s is an event encounter (%s) but %s's query picks it" % [encounter.id, EVENT_ENCOUNTER_TAG, picker[0]])
				break
	for index in encounter.rewards.size():
		var reward_outcome: RunOutcome = encounter.rewards[index]
		if reward_outcome is GiveItem and (reward_outcome.recipient != GiveItem.Recipient.FIRST or reward_outcome.character != null):
			# Spec boss-drops 3.4: a battle's reward item lands on its room's floor and the taker is picked at take().
			_warning("reward_recipient_ignored", "%s::rewards[%d]" % [path, index],
				"%s's reward item lands on the room's floor; its recipient and character are ignored (they count only in the battle that wins the run)" % encounter.id)
		# A CHOOSE reward is no error (it lands on the floor, reward_recipient_ignored above).
		_check_outcome(encounter.rewards[index], "%s::rewards[%d]" % [path, index], null, true)
	_check_weight(encounter, path)


const EVENT_ENCOUNTER_TAG: StringName = &"Encounter.Event"
const EVENT_ITEM_TAGS: Array[StringName] = [&"Item.Curse", &"Item.Boon"]


func _check_loadout_ref(loadout: Loadout, owner_id: StringName, number: String, where: String) -> void:
	if loadout == null or content == null:
		return
	var ref := ContentIndex.loadout_ref(loadout, owner_id, number)
	if content.resolve_loadout(ref) == null:
		_error("bad_loadout_ref", where, "loadout ref '%s' does not resolve (is the loadout file under %s?)" % [ref, content.root])


## A GameplayEffect that adds an instance per application (FREE stacking, no cap of 1).
static func _stacks(effect: GameplayEffect) -> bool:
	return effect.stacking_policy == GameplayEffect.StackingPolicy.FREE and effect.max_stacks != 1


func _check_room(room: RoomDefinition) -> void:
	var path := room.resource_path if room.resource_path != "" else "room " + String(room.id)
	# Spec playable-demo 3.8: a curse paid as a price is meant to add up, so its effects must stack.
	for index in room.placements.size():
		var placement: RoomPlacement = room.placements[index]
		if placement == null or placement.price_item == null:
			continue
		var curse := placement.price_item
		var effects: Array = curse.grants.effects if curse.grants != null else []
		if effects.any(func(effect: GameplayEffect) -> bool: return effect != null and not _stacks(effect)):
			_warning("price_item_not_stacking", "%s::placements[%d].price_item" % [path, index],
				"%s refreshes instead of stacking, so a second purchase costs nothing" % curse.id)
	if room.id == &"":
		_error("missing_id", path, "the room has no id")
	if room.min_doors > RoomDefinition.door_count(room.doors):
		_error("doors_unsatisfiable", path + "::min_doors",
			"%s needs %d doors but has %d" % [room.id, room.min_doors, RoomDefinition.door_count(room.doors)])
	match room.content_mode:
		RoomDefinition.ContentMode.ENCOUNTER:
			if room.encounter == null:
				_error("dangling_ref", path + "::encounter", "%s is an encounter room without an encounter" % room.id)
		RoomDefinition.ContentMode.EVENT:
			if room.event == null:
				_error("dangling_ref", path + "::event", "%s is an event room without an event" % room.id)
		RoomDefinition.ContentMode.ENCOUNTER_QUERY:
			if room.content_query != null and content != null:
				_check_pool(content.encounters, room.content_query, path + "::content_query", "encounter")
		RoomDefinition.ContentMode.EVENT_QUERY:
			if room.content_query != null and content != null:
				_check_pool(content.events, room.content_query, path + "::content_query", "event")
		RoomDefinition.ContentMode.WAVES:
			# Spec floor-rooms 3.1: a challenge room fights at least two waves.
			if room.waves.size() < 2:
				_error("waves_too_few", path + "::waves", "%s is a WAVES room with %d wave(s); it needs at least 2"
					% [room.id, room.waves.size()])
			for number in room.waves.size():
				var wave: RoomWave = room.waves[number]
				if wave == null:
					_error("dangling_ref", "%s::waves[%d]" % [path, number], "an empty wave entry")
				elif wave.encounter == null and wave.content_query != null and content != null:
					_check_pool(content.encounters, wave.content_query, "%s::waves[%d].content_query" % [path, number],
						"encounter")
	if not room.waves.is_empty() and room.content_mode != RoomDefinition.ContentMode.WAVES:
		_warning("waves_outside_mode", path + "::waves", "%s lists waves but its content mode is not WAVES" % room.id)
	var used_cells := {}
	var enemy_spawns := 0
	var player_spawns := 0
	for index in room.placements.size():
		var placement: RoomPlacement = room.placements[index]
		var where := "%s::placements[%d]" % [path, index]
		if placement == null:
			_error("dangling_ref", where, "an empty placement entry")
			continue
		if placement.cell.x < 0 or placement.cell.y < 0 or placement.cell.x >= RoomDefinition.GRID.x \
				or placement.cell.y >= RoomDefinition.GRID.y:
			_error("placement_outside", where, "cell %s is outside the %s room grid" % [placement.cell, RoomDefinition.GRID])
		if used_cells.has(placement.cell):
			_error("placement_overlap", where, "cell %s is already used by placement %d" % [placement.cell, used_cells[placement.cell]])
		else:
			used_cells[placement.cell] = index
		var K := RoomPlacement.Kind
		match placement.kind:
			RoomPlacement.Kind.ENEMY_SPAWN:
				enemy_spawns += 1
				_check_loadout_ref(placement.loadout, room.id, str(index + 1), where + ".loadout")
			RoomPlacement.Kind.PLAYER_SPAWN:
				player_spawns += 1
			RoomPlacement.Kind.ITEM_PEDESTAL, RoomPlacement.Kind.SHOP_SLOT:
				if placement.item == null and placement.equipment == null and placement.item_query != null and content != null:
					_check_item_pool(placement.item_query, where + ".item_query", placement.offers)
		# Spec floor-rooms 3.1: a fixed pick must be what the placement offers.
		if (placement.offers == RoomPlacement.Offers.ITEMS and placement.equipment != null) \
				or (placement.offers == RoomPlacement.Offers.EQUIPMENT and placement.item != null):
			_error("offers_mismatch", where, "the placement's fixed pick is not what its offers field allows")
		if placement.item != null and placement.equipment != null:
			_error("placement_both", where, "a placement offers one thing: an item or a piece of equipment, not both")
		if placement.price >= 0 and placement.kind != K.SHOP_SLOT:
			_warning("placement_kind", where, "a price only matters on a shop slot")
		if (placement.item != null or placement.equipment != null or placement.item_query != null) \
				and not placement.kind in [K.ITEM_PEDESTAL, K.SHOP_SLOT]:
			_warning("placement_kind", where, "an item only matters on an item pedestal or shop slot")
		if placement.loadout != null and placement.kind != K.ENEMY_SPAWN:
			_warning("placement_kind", where, "a loadout only matters on an enemy spawn")
	var has_encounter := room.content_mode in [RoomDefinition.ContentMode.ENCOUNTER, RoomDefinition.ContentMode.ENCOUNTER_QUERY,
		RoomDefinition.ContentMode.WAVES]
	if room.content_mode == RoomDefinition.ContentMode.ENCOUNTER and room.encounter != null \
			and enemy_spawns < room.encounter.slots.size():
		_warning("spawn_mismatch", path + "::placements",
			"%s has %d enemy spawn(s) for %d encounter slot(s)" % [room.id, enemy_spawns, room.encounter.slots.size()])
	if room.content_mode == RoomDefinition.ContentMode.WAVES:
		for wave in room.waves:
			if wave != null and wave.encounter != null and enemy_spawns < wave.encounter.slots.size():
				_warning("spawn_mismatch", path + "::placements", "%s has %d enemy spawn(s) for wave %s's %d slot(s)"
					% [room.id, enemy_spawns, wave.encounter.id, wave.encounter.slots.size()])
	if has_encounter and player_spawns == 0:
		_warning("spawn_mismatch", path + "::placements", "%s has an encounter but no player spawn" % room.id)


func _check_item_pool(query: GameplayTagQuery, where: String, offers: int = RoomPlacement.Offers.ANY) -> void:
	if offers != RoomPlacement.Offers.EQUIPMENT:
		for id in content.items:
			if TagMatch.matches(query, content.items[id].tags):
				return
	if offers != RoomPlacement.Offers.ITEMS:
		for id in content.equipment:
			var piece: EquipmentDefinition = content.equipment[id]
			# What pick_pickup can offer: pooled, unlocked, not a dev piece.
			if not piece.tags.is_empty() and TagMatch.matches(query, piece.tags) and Unlocks.is_unlocked(piece) \
					and not TagMatch.has(piece.tags, FloorGenerator.DEV_TAG):
				return
	if offers == RoomPlacement.Offers.EQUIPMENT:
		# Spec floor-rooms 3.1: an equipment-only pedestal never falls back to an item.
		_error("offers_equipment_no_pool", where, "no pooled equipment matches this pool")
		return
	# Spec unique-events 2.4: a drained pick gives food first, then the run's fallback item.
	if _has_food():
		_warning("empty_item_pool", where, "no item matches this pool; a food item (Pool.Food) is given, else the run's fallback_item")
	elif _has_fallback_item():
		_warning("empty_item_pool", where, "no item matches this pool and there is no food (Pool.Food); the run's fallback_item is given")
	else:
		_error("empty_item_pool", where, "no item matches this pool, there is no food (Pool.Food) and the run structure has no fallback_item")


func _has_food() -> bool:
	for id in content.items:
		var item: ItemDefinition = content.items[id]
		if TagMatch.has(item.tags, FloorGenerator.FOOD_POOL) and Unlocks.is_unlocked(item) and item.weight_x100 > 0 \
				and not TagMatch.has(item.tags, FloorGenerator.DEV_TAG):
			return true
	return false


func _has_fallback_item() -> bool:
	for id in content.runs:
		if content.runs[id].fallback_item != null:
			return true
	return false


## The first floor (0-based) a run structure plays `chapter` on; 0 when no run lists it (a sandbox or a test may).
func _shallowest_depth(chapter: ChapterDefinition) -> int:
	var depth := -1
	for id in _sorted(content.runs):
		var structure: RunStructure = content.runs[id]
		for index in structure.floors.size():
			var slot: FloorSlot = structure.floors[index]
			if slot != null and slot.chapters.any(func(other: ChapterDefinition) -> bool: return other != null and other.id == chapter.id):
				depth = index if depth == -1 else mini(depth, index)
	return maxi(depth, 0)


func _check_chapter(chapter: ChapterDefinition) -> void:
	var path := chapter.resource_path
	var rules := chapter.floor_gen_rules
	if rules == null:
		_error("dangling_ref", path + "::floor_gen_rules", "%s has no floor_gen_rules" % chapter.id)
	if chapter.scaling == null:
		_error("dangling_ref", path + "::scaling", "%s has no scaling" % chapter.id)
	if rules == null:
		return
	var roles := [["start", rules.start_room_tag, range(1, 16)], ["normal", rules.normal_room_tag, range(1, 16)],
		["boss", rules.boss_room_tag, SINGLE_DOOR_MASKS]]
	for tag in rules.special_room_tags:
		roles.append(["special", tag, SINGLE_DOOR_MASKS])
	# Spec keys-and-gear 2.2: only special rooms lock; the boss room never does (a floor must stay finishable).
	for tag in rules.locked_room_tags:
		if tag == rules.boss_room_tag or tag == rules.start_room_tag or tag == rules.normal_room_tag:
			_error("locked_room_tag_bad", rules.resource_path + "::locked_room_tags",
				"%s locks %s rooms; only special rooms may be locked" % [rules.id, tag])
		elif not rules.special_room_tags.has(tag):
			_warning("locked_room_tag_unknown", rules.resource_path + "::locked_room_tags",
				"%s locks %s, which is not one of its special_room_tags" % [rules.id, tag])
	# Spec floor-rooms D4: an armory only beside an item room or a shop. Room types are read by their tag's last segment, as
	# the map names them (MapCells), so a content set's own room-type tags (fixtures: Fixture.Room.Type.*) follow the rule.
	var kinds: Array = rules.special_room_tags.map(func(tag: StringName) -> String: return RunWire.room_kind(tag))
	if kinds.has(RunWire.ARMORY_KIND) and not kinds.has("Treasure") and not kinds.has("Shop"):
		_error("armory_without_item_room", rules.resource_path + "::special_room_tags",
			"%s places an armory but no item room or shop" % rules.id)
	# Spec floor-rooms 5: every special room and the boss need a dead end; fewer rooms than that plus the start and one
	# corridor never fit (the generator would fail after max_attempts).
	var needed := 1 + rules.special_room_tags.size()
	var depth := _shallowest_depth(chapter)
	var fewest := mini(rules.max_rooms, rules.base_rooms + rules.rooms_per_depth * depth)
	if fewest < needed + 2:
		_warning("floor_rules_too_small", rules.resource_path + "::base_rooms",
			"%s can roll %d rooms on floor %d for %d dead ends (the boss and %d special rooms)"
			% [rules.id, fewest, depth + 1, needed, needed - 1])
	var uses_encounter_query := {"normal": false, "boss": false}
	var uses_event_query := false
	for role in roles:
		var candidates: Array = []
		for id in _sorted(content.rooms):
			var room: RoomDefinition = content.rooms[id]
			if TagMatch.has(room.tags, role[1]) and TagMatch.matches(chapter.room_query, room.tags):
				candidates.append(room)
		if candidates.is_empty():
			_error("empty_query", path + "::room_query", "%s has no %s room (tag %s)" % [chapter.id, role[0], role[1]])
			continue
		if candidates.all(func(room: RoomDefinition) -> bool: return room.weight_x100 <= 0):
			_error("zero_weights", path + "::room_query", "every %s room of %s has weight 0" % [role[0], chapter.id])
		var unmet := PackedStringArray()
		for mask in role[2]:
			if not candidates.any(func(room: RoomDefinition) -> bool: return room.fits(mask)):
				unmet.append(_mask_name(mask))
		if not unmet.is_empty():
			_warning("doors_unsatisfiable", path + "::room_query", "no %s room of %s fits doors %s; a seed needing one fails"
				% [role[0], chapter.id, ", ".join(unmet)])
		for room in candidates:
			if role[0] == "boss" and room.content_mode == RoomDefinition.ContentMode.WAVES:
				_error("waves_boss_room", room.resource_path + "::content_mode",
					"%s is a boss room of %s in WAVES mode; a boss room fights its boss encounter" % [room.id, chapter.id])
			if role[0] == "start" and room.content_mode == RoomDefinition.ContentMode.WAVES:
				_error("waves_start_room", room.resource_path + "::content_mode",
					"%s is a start room of %s in WAVES mode; the waves would start before the first move" % [room.id, chapter.id])
			if room.content_mode == RoomDefinition.ContentMode.ENCOUNTER_QUERY and room.content_query == null:
				uses_encounter_query["boss" if role[0] == "boss" else "normal"] = true
			if room.content_mode == RoomDefinition.ContentMode.EVENT_QUERY and room.content_query == null:
				uses_event_query = true
			if room.content_mode == RoomDefinition.ContentMode.WAVES and room.waves.any(func(wave: RoomWave) -> bool:
					return wave != null and wave.encounter == null and wave.content_query == null):
				uses_encounter_query["normal"] = true
	if uses_encounter_query["normal"]:
		_check_pool(content.encounters, chapter.encounter_query, path + "::encounter_query", "encounter")
	if uses_encounter_query["boss"]:
		_check_pool(content.encounters, chapter.boss_encounter_query, path + "::boss_encounter_query", "boss encounter")
	if uses_event_query:
		_check_pool(content.events, chapter.event_query, path + "::event_query", "event")
	_check_event_fallback(chapter)


## Spec unique-events 2.2: an event room whose events run out becomes a non-event Normal room of its chapter fitting its doors.
## event_fallback_room_missing: some door set an event room fits that no such room fits (that cell would stay empty).
## Checked per room type as the swap picks (the normal tag and each special tag; special rooms sit in dead ends, one door), with
## the chapter's own rooms (a rooms_from_any_chapter floor may have more to swap in). Event rooms of weight 0 are never placed.
func _check_event_fallback(chapter: ChapterDefinition) -> void:
	var rules := chapter.floor_gen_rules
	var types: Array = [[rules.normal_room_tag, range(1, 16)]]
	for tag in rules.special_room_tags:
		types.append([tag, SINGLE_DOOR_MASKS])
	for type in types:
		var event_rooms: Array = []
		var others: Array = []
		for id in _sorted(content.rooms):
			var room: RoomDefinition = content.rooms[id]
			if not TagMatch.has(room.tags, type[0]) or not TagMatch.matches(chapter.room_query, room.tags) or room.weight_x100 <= 0:
				continue
			if room.content_mode == RoomDefinition.ContentMode.EVENT_QUERY:
				event_rooms.append(room)
			elif room.content_mode != RoomDefinition.ContentMode.EVENT:
				others.append(room)
		for room in event_rooms:
			var unmet := PackedStringArray()
			for mask in type[1]:
				if room.fits(mask) and not others.any(func(other: RoomDefinition) -> bool: return other.fits(mask)):
					unmet.append(_mask_name(mask))
			if not unmet.is_empty():
				_warning("event_fallback_room_missing", room.resource_path + "::doors",
					"%s (a %s event room of %s) fits doors %s, which no other %s room of %s fits; once its events run out such a cell stays empty"
					% [room.id, type[0], chapter.id, ", ".join(unmet), type[0], chapter.id])


## Spec unique-events 3: event_pool_short (a warning, about variety): a chapter of `structure` whose event query matches fewer
## events than its floors' event rooms are expected to ask for. Expected per floor: the floor's normal rooms (the rules' room
## count at that depth with half the random extra, less the start, the boss and the special rooms) times the event rooms'
## share of the chapter's normal-room weight; summed over every floor slot of the structure that lists the chapter. Review: the
## seen list is run-wide and chapters may share events, so the run is checked as a whole too (the events any chapter matches
## against every floor's expected event rooms, a floor offering several chapters counted at its largest).
@warning_ignore("integer_division")
func _check_event_pools(structure: RunStructure) -> void:
	var expected_x100 := {}
	var chapters := {}
	var run_expected_x100 := 0
	for depth in structure.floors.size():
		var floor_most_x100 := 0
		var slot: FloorSlot = structure.floors[depth]
		if slot == null or slot.layout != null:
			continue
		for chapter in slot.chapters:
			if chapter == null or chapter.floor_gen_rules == null or chapter.event_query == null:
				continue
			var rules := chapter.floor_gen_rules
			var total := 0
			var events := 0
			for id in _sorted(content.rooms):
				var room: RoomDefinition = content.rooms[id]
				if TagMatch.has(room.tags, rules.normal_room_tag) and TagMatch.matches(chapter.room_query, room.tags):
					total += maxi(room.weight_x100, 0)
					if room.content_mode == RoomDefinition.ContentMode.EVENT_QUERY and room.content_query == null:
						events += maxi(room.weight_x100, 0)
			if total <= 0 or events <= 0:
				continue
			var rooms := mini(rules.max_rooms, rules.base_rooms + rules.rooms_per_depth * depth
				+ maxi(rules.random_extra_rooms, 0) / 2)
			var normal := maxi(rooms - 2 - rules.special_room_tags.size(), 0)
			expected_x100[chapter.id] = int(expected_x100.get(chapter.id, 0)) + normal * events * 100 / total
			floor_most_x100 = maxi(floor_most_x100, normal * events * 100 / total)
			chapters[chapter.id] = chapter
		run_expected_x100 += floor_most_x100
	var union := {}
	for id in _sorted(chapters):
		var chapter: ChapterDefinition = chapters[id]
		var matching := 0
		for event_id in content.events:
			var event: EventDefinition = content.events[event_id]
			if event.weight_x100 > 0 and TagMatch.matches(chapter.event_query, event.tags):
				matching += 1
				union[event_id] = true
		var wanted: int = (int(expected_x100[id]) + 99) / 100
		if matching < wanted:
			_warning("event_pool_short", chapter.resource_path + "::event_query",
				"%s's event query matches %d events, but %s's floors of it are expected to hold about %d event rooms; the rest become normal rooms"
				% [chapter.id, matching, structure.id, wanted])
	var run_wanted: int = (run_expected_x100 + 99) / 100
	if not chapters.is_empty() and union.size() < run_wanted:
		_warning("event_pool_short", structure.resource_path + "::floors",
			"%s's chapters match %d events in all, but its floors are expected to hold about %d event rooms; the rest become normal rooms"
			% [structure.id, union.size(), run_wanted])


## A query a floor depends on: no matches → empty_query; all weights 0 → zero_weights. Spec unique-events (user, 2026-11-22): for
## events both are warnings: an event room with nothing to draw becomes a normal room of its type, like a drained pool's food.
func _check_pool(index: Dictionary, query: GameplayTagQuery, where: String, what: String) -> void:
	var matches: Array = []
	for id in _sorted(index):
		if TagMatch.matches(query, index[id].tags):
			matches.append(index[id])
	var report := func(code: String, message: String) -> void:
		if what == "event":
			_warning(code, where, message + "; its event rooms become normal rooms")
		else:
			_error(code, where, message)
	if matches.is_empty():
		report.call("empty_query", "no %s matches this query" % what)
	elif matches.all(func(entry) -> bool: return int(entry.get("weight_x100")) <= 0):
		report.call("zero_weights", "every %s matching this query has weight 0" % what)


func _check_weight(resource: Resource, path: String) -> void:
	if int(resource.get("weight_x100")) < 0:
		_error("zero_weights", path + "::weight", "a negative weight")


## Spec item-pass 3.5: a slot, and one the run structures offer (when any lists its slots); pickup fields as for items.
func _check_equipment(piece: EquipmentDefinition) -> void:
	var path := piece.resource_path
	if piece.slot == &"":
		_error("bad_equipment", path + "::slot", "%s has no slot" % piece.id)
	else:
		var listed := false
		var any_list := false
		for id in content.runs:
			var slots: Array[StringName] = content.runs[id].equipment_slots
			any_list = any_list or not slots.is_empty()
			listed = listed or slots.has(piece.slot)
		if any_list and not listed:
			_error("bad_equipment_slot", path + "::slot", "%s's slot %s is in no run structure's equipment_slots" % [piece.id, piece.slot])
	if piece.description == "":
		_warning("no_description", path + "::description", "%s has no description" % piece.id)
	_check_weight(piece, path)
	_check_ability_set(piece.grants, path + "::grants", true)
	_check_run_modifiers(piece.tags, path + "::tags")


func _check_item(item: ItemDefinition) -> void:
	var path := item.resource_path
	if item.description == "" and not TagMatch.has(item.tags, FloorGenerator.DEV_TAG):
		_warning("no_description", path + "::description", "%s has no description" % item.id)
	if item.tags.any(func(tag: StringName) -> bool: return EVENT_ITEM_TAGS.has(tag)) \
			and item.tags.any(func(tag: StringName) -> bool: return String(tag).begins_with("Pool.")):
		# Spec event-pass 2.6: a curse or boon only an event gives; a pool tag would offer it (and make it a card).
		_warning("event_item_pooled", path + "::tags", "%s is a curse or boon but has a Pool.* tag" % item.id)
	if item.kind == ItemDefinition.Kind.USABLE:
		if item.use_ability == null:
			_error("bad_item", path + "::use_ability", "%s is USABLE but has no use_ability" % item.id)
		elif SkillTags.tag_of(item.use_ability) == &"":
			_error("bad_item", path + "::use_ability", "%s's use_ability is not a BattleAbility scene" % item.id)
		else:
			_check_roles(item.use_ability, path + "::use_ability", true)
		if item.use_mode == ItemDefinition.UseMode.COOLDOWN and item.cooldown_battles <= 0:
			_error("bad_item", path + "::cooldown_battles", "%s has a COOLDOWN use mode with %d battles" % [item.id, item.cooldown_battles])
	_check_ability_set(item.grants, path + "::grants", true)
	_check_run_modifiers(item.tags, path + "::tags")
	if TagMatch.has(item.tags, RunController.DROP_FOOD_POOL):
		# Spec food-items D1, D2: food is passive and is eaten on pickup.
		if item.kind == ItemDefinition.Kind.USABLE:
			_error("food_usable", path + "::kind", "%s is food (Pool.Food) but USABLE; food is passive" % item.id)
		if item.on_pickup.filter(func(outcome) -> bool: return outcome != null).is_empty():
			_error("food_no_pickup", path + "::on_pickup", "%s is food (Pool.Food) but has no on_pickup outcome" % item.id)
	for hook in ["on_pickup", "on_floor_start", "on_room_cleared"]:
		var outcomes: Array = item.get(hook)
		for index in outcomes.size():
			_check_outcome(outcomes[index], "%s::%s[%d]" % [path, hook, index], null, false, true)


func _check_ability_set(ability_set: AbilitySet, path: String, party: bool = false) -> void:
	if ability_set == null:
		return
	for index in ability_set.abilities.size():
		_check_skill_scene(ability_set.abilities[index], "%s.abilities[%d]" % [path, index], &"an ability set", party)
	for index in ability_set.effects.size():
		var effect: GameplayEffect = ability_set.effects[index]
		if effect == null:
			_error("dangling_ref", "%s.effects[%d]" % [path, index], "an empty effect entry")
		elif effect.resource_path == "" or effect.resource_path.contains("::"):
			# The state hash names active effects by file (spec combat-replay-core): an inline one can't replay.
			_error("inline_effect", "%s.effects[%d]" % [path, index],
				"a granted effect must be its own .tres file, not an inline sub-resource (battles with it can't replay)")
		else:
			_check_level_writes(effect, "%s.effects[%d]" % [path, index])


func _check_event(event: EventDefinition) -> void:
	var path := event.resource_path
	if event.pages.is_empty():
		_error("bad_event", path + "::pages", "%s has no pages" % event.id)
	for page_index in event.pages.size():
		var page: EventPage = event.pages[page_index]
		var where := "%s::pages[%d]" % [path, page_index]
		if page == null:
			_error("dangling_ref", where, "an empty page entry")
			continue
		if page.choices.is_empty():
			_error("bad_event", where, "page %d of %s has no choices" % [page_index, event.id])
		for choice_index in page.choices.size():
			var choice: EventChoice = page.choices[choice_index]
			if choice == null:
				_error("dangling_ref", "%s.choices[%d]" % [where, choice_index], "an empty choice entry")
				continue
			for index in choice.outcomes.size():
				_check_outcome(choice.outcomes[index], "%s.choices[%d].outcomes[%d]" % [where, choice_index, index], event,
					true)
			_check_choice(event, choice, "%s.choices[%d]" % [where, choice_index])
			_check_conditions(choice.conditions, "%s.choices[%d]" % [where, choice_index])
			_check_ending(choice, page_index, "%s.choices[%d]" % [where, choice_index])
		for index in page.on_enter.size():
			var entered: RunOutcome = page.on_enter[index]
			var at := "%s.on_enter[%d]" % [where, index]
			_check_outcome(entered, at, event, true)
			if entered is GoToPage or entered is GoToRandomPage or entered is StartEncounter:
				_error("page_outcome_directive", at, "%s's page %d: on_enter cannot go to a page or start a fight (the choice that leads here decides that)" % [event.id, page_index])
		if page_index == 0 and not page.on_enter.is_empty():
			_warning("on_enter_first_page", where, "%s: page 0's on_enter never runs (an event opens on page 0 without a choice)" % event.id)
		for text in [page.text] + Array(page.text_variants):
			for token in EventText.unknown_tokens(text):
				_warning("event_text_token_unknown", where, "%s's page %d has the unknown token %s" % [event.id, page_index, token])
	_check_weight(event, path)


## Spec event-pass 2.8 and 2.9: a choice's Choice.* tags against its outcomes (and those of the pages it leads to, one
## level deep), class choices, WHEN_MET, and its label's tokens.
func _check_choice(event: EventDefinition, choice: EventChoice, where: String) -> void:
	for token in EventText.unknown_tokens(choice.label):
		_warning("event_text_token_unknown", where, "the choice '%s' has the unknown token %s" % [choice.label, token])
	if choice.tags.has(EventScorer.CLASS_TAG) and EventText.characters_named(choice.conditions).is_empty():
		_error("class_choice_without_character", where,
			"'%s' is a class choice (Choice.Class) but none of its conditions is a HasCharacter" % choice.label)
	if choice.show == EventChoice.Show.WHEN_MET and choice.conditions.filter(func(c) -> bool: return c != null).is_empty():
		_warning("when_met_without_conditions", where, "'%s' is WHEN_MET but has no conditions, so it is never hidden" % choice.label)
	if choice.outcomes.is_empty():
		if not choice.tags.has(EventScorer.LEAVE_TAG):
			_warning("choice_tag_mismatch" if not choice.tags.is_empty() else "choice_tags_missing", where,
				"'%s' ends the event with no outcome but has no Choice.Leave tag" % choice.label)
		return
	if choice.tags.is_empty():
		_warning("choice_tags_missing", where, "'%s' has outcomes but no Choice.* tags (the bots read them)" % choice.label)
		return
	var outcomes: Array = choice.outcomes.duplicate()
	for outcome in choice.outcomes:
		var pages: Array = []
		if outcome is GoToPage:
			pages = [outcome.page]
		elif outcome is GoToRandomPage:
			pages = outcome.pages
		for page_index in pages:
			if page_index >= 0 and page_index < event.pages.size() and event.pages[page_index] != null:
				outcomes.append_array(event.pages[page_index].on_enter)  # event endings: what the page itself does
				for next in event.pages[page_index].choices:
					if next != null and next != choice:
						outcomes.append_array(next.outcomes)
	var missing := PackedStringArray()
	for outcome in outcomes:
		for tag in choice_tags_for(outcome):
			if not choice.tags.has(tag) and not missing.has(String(tag)):
				missing.append(String(tag))
	if not missing.is_empty():
		_warning("choice_tag_mismatch", where, "'%s' lacks %s for what its outcomes do" % [choice.label, ", ".join(missing)])


## A first-page choice labelled exactly this starts its fight with no page of its own (the page sets the scene).
const FIGHT_LABEL: String = "Fight!"


## Event endings (user, 2026-11-22): every choice ends with a page that tells what happened. A first-page choice must
## lead to a page (a fight first to a page that sets it up); a later page's choice that still changes something must too
## (or start the fight its page set up).
func _check_ending(choice: EventChoice, page_index: int, where: String) -> void:
	var leads := choice.outcomes.any(func(outcome) -> bool: return outcome is GoToPage or outcome is GoToRandomPage)
	if leads:
		return
	var fights := choice.outcomes.any(func(outcome) -> bool: return outcome is StartEncounter)
	if page_index == 0 and fights and choice.label == FIGHT_LABEL:
		return  # user, 2026-11-22: a plain "Fight!" on the first page; the page itself sets the fight up
	if page_index == 0:
		_warning("fight_without_intro" if fights else "event_ending_missing", where,
			"'%s' %s" % [choice.label, "starts a fight with no page setting it up" if fights
				else "ends the event without a page telling what happened"])
		return
	var changes := choice.outcomes.any(func(outcome) -> bool: return outcome != null and not outcome is StartEncounter)
	if changes:
		_warning("event_ending_missing", where, "'%s' changes the run and ends the event without a page telling what happened"
			% choice.label)


## Spec event-pass 2.8: the Choice.* tags an outcome calls for (any one of a pair is enough is not modelled: each listed
## tag is required).
static func choice_tags_for(outcome: RunOutcome) -> Array[StringName]:
	var tags: Array[StringName] = []
	if outcome is GiveItem:
		if outcome.item != null and outcome.item.tags.has(&"Item.Curse"):
			tags.append(&"Choice.Cost.Curse")
		elif _query_names(outcome.item_query, &"Pool.Boss"):
			tags.append(&"Choice.Gain.BossItem")
		else:
			tags.append(&"Choice.Gain.Item")
	elif outcome is GiveEquipment:
		tags.append(&"Choice.Gain.Armor")
	elif outcome is GainCoins:
		tags.append(&"Choice.Gain.Coins")
	elif outcome is LoseCoins:
		tags.append(&"Choice.Cost.Coins")
	elif outcome is GainKeys or outcome is GiveGoldenKey:
		tags.append(&"Choice.Gain.Keys")
	elif outcome is LoseKeys:
		tags.append(&"Choice.Cost.Keys")
	elif outcome is GiveChest:
		tags.append(&"Choice.Gain.Chest")
	elif outcome is GainXp:
		tags.append(&"Choice.Gain.Xp")
	elif outcome is GainLevel:
		tags.append(&"Choice.Gain.Level")
	elif outcome is RevealRooms:
		tags.append(&"Choice.Gain.Reveal")
	elif outcome is StartEncounter:
		tags.append(&"Choice.Fight")
	elif outcome is GoToRandomPage:
		tags.append(&"Choice.Gamble")
	elif outcome is RemoveItem and not (outcome.item == null and _query_names(outcome.item_query, &"Item.Curse")):
		tags.append(&"Choice.Cost.Item")
	elif outcome is ApplyPartyEffect or outcome is ApplyMemberEffect:
		match effect_kind(outcome.effect):
			"slay":
				tags.append(&"Choice.Cost.Life")
			"hurt":
				tags.append(&"Choice.Cost.Hp")
			"heal":
				tags.append(&"Choice.Gain.Heal")
	return tags


## "slay", "hurt", "heal" or "" for an effect's HP change: an hp modifier (OVERRIDE to 0 or less slays, ADD below 0
## hurts, above 0 heals) or an execution with a percent_x100 (ExecCalcPercentOfMax: -100% or less slays).
static func effect_kind(effect: GameplayEffect) -> String:
	if effect == null:
		return ""
	for modifier in effect.modifiers:
		if modifier == null or modifier.attribute_name != "hp":
			continue
		# CombatModifier (the project's decimal modifier) keeps its amount in value_x100; magnitude is unused there.
		var amount: float = float(modifier.get("value_x100")) if "value_x100" in modifier else modifier.magnitude
		var fixed: bool = modifier.magnitude_calculation == GameplayEffectModifier.MagnitudeCalculationType.STATIC
		if modifier.operation == GameplayEffectModifier.Operation.OVERRIDE:
			if fixed:
				return "slay" if amount <= 0.0 else "heal"
			return "heal"  # an override from an attribute (back to max HP)
		if modifier.operation == GameplayEffectModifier.Operation.ADD and fixed and amount != 0.0:
			return "hurt" if amount < 0.0 else "heal"
	for execution in effect.executions:
		if execution == null or not "percent_x100" in execution:
			continue
		if "attribute" in execution and str(execution.get("attribute")) != "hp":
			continue
		var percent := int(execution.get("percent_x100"))
		if percent <= -10000:
			return "slay"
		if percent != 0:
			return "hurt" if percent < 0 else "heal"
	return ""


static func _query_names(query: GameplayTagQuery, tag: StringName) -> bool:
	return query != null and (query.require_all_tags.has(tag) or query.require_any_tags.has(tag)
		or query.require_exact_tags.has(tag))


## `can_choose`: the outcome runs in an event choice, a chest or an encounter reward, where the player can pick an
## item's holder (in a chest at take(), spec floor-chests).
## `item_hook`: the outcome runs in an item's on_pickup / on_floor_start / on_room_cleared, where it has a holder.
func _check_outcome(outcome: RunOutcome, where: String, event: EventDefinition, can_choose: bool = false,
		item_hook: bool = false) -> void:
	if outcome is ApplyHolderEffect and not item_hook:
		# Spec food-items 3.1: the holder is the member whose item hook runs; elsewhere there is none.
		_error("holder_effect_outside_item", where, "ApplyHolderEffect only works in an item's run hooks")
	if outcome is GiveItem and outcome.recipient == GiveItem.Recipient.CHOOSE and not can_choose:
		# Spec event-items D3: no screen can ask who gets it in an item hook (an encounter reward lands on the floor,
		# spec boss-drops: reward_recipient_ignored).
		_error("give_choose_outside_event", where,
			"GiveItem recipient CHOOSE only works in an event choice (a chest's or an encounter reward's item lands on the floor)")
	if outcome is GiveItem and outcome.recipient == GiveItem.Recipient.HOLDER and not item_hook:
		_error("give_holder_outside_item", where, "GiveItem recipient HOLDER only works in an item's run hooks")
	if outcome == null:
		_error("dangling_ref", where, "an empty outcome entry")
	elif outcome is GiveItem and outcome.item == null and outcome.item_query == null:
		_error("dangling_ref", where, "GiveItem has neither an item nor an item query")
	elif outcome is StartEncounter and outcome.encounter == null:
		_error("dangling_ref", where, "StartEncounter has no encounter")
	elif outcome is GiveEquipment and outcome.equipment == null and outcome.query == null:
		_error("dangling_ref", where, "GiveEquipment has neither a piece nor a query")
	elif outcome is GiveChest and outcome.chest == null:
		_error("dangling_ref", where, "GiveChest has no chest")
	elif outcome is ApplyPartyEffect and outcome.effect == null:
		_error("dangling_ref", where, "ApplyPartyEffect has no effect")
	elif outcome is ApplyHolderEffect and outcome.effect == null:
		_error("dangling_ref", where, "ApplyHolderEffect has no effect")
	elif outcome is GoToPage and event != null and (outcome.page < 0 or outcome.page >= event.pages.size()):
		_error("bad_event", where, "GoToPage %d, but %s has %d page(s)" % [outcome.page, event.id, event.pages.size()])
	elif outcome is ApplyMemberEffect and outcome.effect == null:
		_error("dangling_ref", where, "ApplyMemberEffect has no effect")
	elif outcome is ApplyMemberEffect and outcome.target == ApplyMemberEffect.Target.CHARACTER and outcome.character == null:
		_error("dangling_ref", where, "ApplyMemberEffect targets CHARACTER but names none")
	elif outcome is RemoveItem and outcome.item == null and outcome.item_query == null and not item_hook:
		_error("dangling_ref", where, "RemoveItem has neither an item nor an item query (only an item hook removes its own item)")
	elif outcome is GoToRandomPage:
		var count: int = event.pages.size() if event != null else 0
		var bad: bool = outcome.pages.is_empty() or outcome.weights_x100.size() != outcome.pages.size() \
			or outcome.weights_x100.any(func(weight: int) -> bool: return weight <= 0) \
			or (event != null and outcome.pages.any(func(page: int) -> bool: return page < 0 or page >= count))
		if event == null:
			_error("random_page_invalid", where, "GoToRandomPage only works in an event choice")
		elif bad:
			_error("random_page_invalid", where, "GoToRandomPage needs one weight above 0 per page, pages 0..%d" % (count - 1))
	# Spec event-pass 2.1-2.3: party positions are 1..4.
	var named_slot := -1
	if outcome is GiveItem and outcome.recipient == GiveItem.Recipient.SLOT:
		named_slot = outcome.slot
	elif outcome is ApplyMemberEffect and outcome.target == ApplyMemberEffect.Target.SLOT:
		named_slot = outcome.slot
	elif outcome is RemoveItem and outcome.from == RemoveItem.From.SLOT:
		named_slot = outcome.slot
	if named_slot != -1 and (named_slot < 1 or named_slot > MAX_PARTY):
		_error("member_slot_out_of_range", where, "party place %d is outside 1..%d" % [named_slot, MAX_PARTY])
	if outcome is GiveItem and outcome.recipient == GiveItem.Recipient.FLOOR and outcome.character != null:
		# User, 2026-11-22 (option a): FLOOR wins, so the character the gift names would be silently ignored.
		_warning("floor_ignores_character", where,
			"this gift lands on the floor (recipient FLOOR), so its character %s is ignored" % outcome.character.id)
	if outcome is GiveItem and outcome.recipient == GiveItem.Recipient.HOLDER and outcome.character != null:
		_warning("holder_ignores_character", where,
			"this gift goes to the item's holder (recipient HOLDER), so its character %s is ignored" % outcome.character.id)
	if item_hook and _puts_on_floor(outcome):
		_warning("give_floor_outside_room", where,
			"FLOOR / on_floor in an item hook lands on the floor only while an event is open; otherwise it is given directly")


## Spec event-pass 2.1: a FLOOR gift or an on_floor piece (it needs an event room to land in).
static func _puts_on_floor(outcome: RunOutcome) -> bool:
	var floor_gift: bool = outcome is GiveItem and outcome.recipient == GiveItem.Recipient.FLOOR
	return floor_gift or (outcome is GiveEquipment and outcome.on_floor)


## Spec event-pass 2.1: the largest party (MemberAt, SLOT recipients and targets name places 1..4).
const MAX_PARTY: int = 4


## Spec event-pass 2.3: conditions that name a party place, checked wherever choices are.
func _check_conditions(conditions: Array, where: String) -> void:
	for condition in conditions:
		if condition is MemberAt and (condition.slot < 1 or condition.slot > MAX_PARTY):
			_error("member_slot_out_of_range", where, "MemberAt names party place %d, outside 1..%d" % [condition.slot, MAX_PARTY])
		elif condition is HoldsItemTag and (condition.slot < 0 or condition.slot > MAX_PARTY):
			_error("member_slot_out_of_range", where, "HoldsItemTag names party place %d, outside 0..%d" % [condition.slot, MAX_PARTY])
		elif condition is HoldsItemTag and condition.query == null:
			_error("dangling_ref", where, "HoldsItemTag has no query")
		elif condition is AnyOf:
			_check_conditions(condition.conditions, where)
		elif condition is NotCondition and condition.condition != null:
			_check_conditions([condition.condition], where)


func _check_layout(layout: FloorLayout) -> void:
	var problem := FloorGenerator.check_layout(layout)
	if problem != "":
		_error("bad_layout", layout.resource_path, problem)


## Spec keys-and-gear 2.6: a party action ability (or use item) says where it works; the tags must agree with what it
## can do (usage_missing warns; usage_mismatch: a Field tag on a move that targets enemies or whose query forbids
## State.Infield, a Battle-only tag on a move whose query requires State.Infield).
func _check_usage(ability: BattleAbility, path: String) -> void:
	if not ability.has_usage_tag():
		_warning("usage_missing", path, "%s has no Ability.Usage.* tag (game/tools/build_usage_pass.tscn proposes one)"
			% ability.ability_tag)
		return
	var query := ability.activation_query
	var forbids := query != null and (query.ignore_tags.has(Battle.IN_FIELD_TAG) or query.ignore_exact_tags.has(Battle.IN_FIELD_TAG))
	var requires := query != null and (query.require_all_tags.has(Battle.IN_FIELD_TAG)
		or query.require_any_tags.has(Battle.IN_FIELD_TAG) or query.require_exact_tags.has(Battle.IN_FIELD_TAG))
	var usage := ability.usage()
	var problem := ""
	if usage != BattleAbility.USAGE_BATTLE and ability.targets_enemies():
		problem = "is tagged for the field but targets enemies (there are none on the map)"
	elif usage != BattleAbility.USAGE_BATTLE and forbids:
		problem = "is tagged for the field but its activation query forbids %s" % Battle.IN_FIELD_TAG
	elif usage != BattleAbility.USAGE_FIELD and requires:
		problem = "is tagged for battles but its activation query requires %s" % Battle.IN_FIELD_TAG
	if problem != "":
		_error("usage_mismatch", path, "%s %s" % [ability.ability_tag, problem])


## Spec keys-and-gear 3.2: Run.* tags on items and equipment are run modifiers; only the known ones do anything.
func _check_run_modifiers(tags: Array[StringName], path: String) -> void:
	for tag in tags:
		if String(tag).begins_with("Run.") and not tag in [RunController.KEYS_DOUBLE_TAG, RunController.CHEST_DOUBLE_TAG,
				RunController.CHEST_NO_KEY_TAG]:
			_error("run_modifier_unknown", path, "%s is not a run modifier (%s, %s, %s)" % [tag,
				RunController.KEYS_DOUBLE_TAG, RunController.CHEST_DOUBLE_TAG, RunController.CHEST_NO_KEY_TAG])


## Spec keys-and-gear 2.3: a chest has rewards with positive weights and outcomes.
func _check_chest(chest: ChestDefinition) -> void:
	var path := chest.resource_path
	if chest.rewards.is_empty():
		_error("bad_chest", path + "::rewards", "%s has no rewards" % chest.id)
	if chest.description == "":
		_warning("no_description", path + "::description", "%s has no description" % chest.id)
	for index in chest.rewards.size():
		var reward: ChestReward = chest.rewards[index]
		var where := "%s::rewards[%d]" % [path, index]
		if reward == null:
			_error("bad_chest", where, "an empty reward entry")
			continue
		if reward.weight_x100 <= 0:
			_error("bad_chest", where, "%s's reward %d has weight %s" % [chest.id, index, Fixed.to_display(reward.weight_x100)])
		if reward.outcomes.is_empty() or reward.rolls_max < 1 or reward.rolls_min > reward.rolls_max:
			_error("bad_chest", where, "%s's reward %d has no outcomes or bad rolls (%d-%d)" % [chest.id, index,
				reward.rolls_min, reward.rolls_max])
		for outcome_index in reward.outcomes.size():
			var outcome: RunOutcome = reward.outcomes[outcome_index]
			_check_outcome(outcome, "%s::outcomes[%d]" % [where, outcome_index], null, true)
			if outcome is GiveItem and (outcome.recipient != GiveItem.Recipient.FIRST or outcome.character != null):
				# Spec floor-chests 3.4: a chest's item lands beside it and the taker is picked at take().
				_warning("chest_recipient_ignored", "%s::outcomes[%d]" % [where, outcome_index],
					"%s's item lands beside the chest; its recipient and character are ignored" % chest.id)


func _check_run(structure: RunStructure, generate_seeds: int) -> void:
	var path := structure.resource_path
	_check_rarity_weights(structure)
	for index in structure.chest_drops.size():
		var drop: ChestDrop = structure.chest_drops[index]
		if drop == null or drop.chest == null or drop.weight_x100 <= 0:
			_error("bad_chest", "%s::chest_drops[%d]" % [path, index], "a chest drop with no chest or a weight ≤ 0")
	if structure.chest_drop_chance_x100 > 0 and structure.chest_drops.is_empty():
		_error("bad_chest", path + "::chest_drops", "%s drops chests but lists no chest_drops" % structure.id)
	_check_routes(structure)
	_check_event_pools(structure)
	# Spec playable-demo 3.11: the XP curve rises; a rest stop can't start a fight (it has no room).
	for index in range(1, structure.xp_to_level.size()):
		if structure.xp_to_level[index] <= structure.xp_to_level[index - 1]:
			_error("xp_curve_order", path + "::xp_to_level", "level %d needs %d XP, not more than level %d's %d" % [
				index + 2, structure.xp_to_level[index], index + 1, structure.xp_to_level[index - 1]])
			break
	if structure.xp_to_level.size() + 1 > CharacterDefinition.MAX_LEVEL:  # spec level-cap: growth and level skills stop there
		_error("xp_curve_too_long", path + "::xp_to_level", "%s reaches level %d; classes grow up to level %d" % [structure.id,
			structure.xp_to_level.size() + 1, CharacterDefinition.MAX_LEVEL])
	if structure.rest_event != null:
		for page in structure.rest_event.pages:
			# Event endings: a page's on_enter runs at the rest stop too, so it is checked like a choice's outcomes.
			var entered := EventChoice.new()
			entered.outcomes.assign(page.on_enter if page != null else [])
			for choice in (page.choices if page != null else []) + [entered]:
				if choice != null and choice.outcomes.any(func(outcome) -> bool: return outcome is StartEncounter):
					_error("rest_event_encounter", path + "::rest_event", "%s starts an encounter; a rest stop has no room" % structure.rest_event.id)
				if choice != null and choice.outcomes.any(_puts_on_floor):
					# Spec event-pass 2.1: FLOOR needs a room to land in, and a rest stop has none.
					_warning("give_floor_outside_room", path + "::rest_event",
						"%s puts something on the floor; a rest stop has no room, so it is given directly" % structure.rest_event.id)
				if choice != null and choice.outcomes.any(func(outcome) -> bool: return outcome is GiveChest):
					# Spec floor-chests 2.1 (Q2): a chest lands in the current room, and a rest stop has none.
					_error("give_chest_outside_room", path + "::rest_event",
						"%s gives a chest; a rest stop has no room for it to land in" % structure.rest_event.id)
	if structure.floors.is_empty():
		_error("dangling_ref", path + "::floors", "%s has no floors" % structure.id)
	for floor_index in structure.floors.size():
		var slot: FloorSlot = structure.floors[floor_index]
		var where := "%s::floors[%d]" % [path, floor_index]
		if slot == null or slot.chapters.is_empty() or slot.chapters.has(null):
			_error("dangling_ref", where, "floor %d of %s has no chapters (or an empty entry)" % [floor_index, structure.id])
			continue
		if generate_seeds <= 0 or slot.layout != null:
			continue
		for chapter in slot.chapters:
			if chapter.floor_gen_rules == null:
				continue
			for seed_value in range(1, generate_seeds + 1):
				var generator := FloorGenerator.new(content, structure, seed_value, floor_index)
				var result: Dictionary = generator.generate(chapter, slot.rooms_from_any_chapter, {"party": [], "held": [], "seen": [], "seen_events": []})
				if result["error"] != "":
					_error("generation_fails", where, "floor %d, chapter %s, seed %d: %s" % [floor_index, chapter.id, seed_value, result["error"]])
					break


## Spec playable-demo 3.8: choice slots offer a choice, route slots can follow every route their previous slot gives,
## and a rotating chapter has a boss for each of its floors in the run.
func _check_routes(structure: RunStructure) -> void:
	var path := structure.resource_path
	var floors_of := {}
	for index in structure.floors.size():
		var slot: FloorSlot = structure.floors[index]
		if slot == null or slot.chapters.has(null):
			continue
		var where := "%s::floors[%d]" % [path, index]
		for chapter in slot.chapters:
			floors_of[chapter] = int(floors_of.get(chapter, 0)) + 1
		if slot.pick == FloorSlot.Pick.CHOICE and slot.chapters.size() < 2:
			_warning("choice_slot_single", where, "floor %d is a choice with one chapter" % (index + 1))
		if slot.pick == FloorSlot.Pick.ROUTE:
			var previous: FloorSlot = structure.floors[index - 1] if index > 0 else null
			var routes: Array = previous.chapters.map(func(chapter) -> StringName: return chapter.route_tag) if previous != null else [&""]
			for route in routes:
				if not slot.chapters.any(func(chapter) -> bool: return chapter.route_tag == route):
					_error("route_unmatched", where, "floor %d has no chapter for route '%s' from floor %d" % [index + 1, route, index])
	for chapter in floors_of:
		if not chapter.boss_rotation:
			continue
		var bosses := 0
		for id in _sorted(content.encounters):
			if TagMatch.matches(chapter.boss_encounter_query, content.encounters[id].tags) and content.encounters[id].weight_x100 > 0:
				bosses += 1
		if bosses < floors_of[chapter]:
			_warning("boss_rotation_short", chapter.resource_path + "::boss_rotation",
				"%s has %d floor(s) in %s but %d boss(es); a boss repeats" % [chapter.id, floors_of[chapter], structure.id, bosses])


## Spec playable-demo 3.7: rarity weights name Item.Rarity.* tags some item or piece has; with weights, every pooled
## item and piece should have a rarity (it keeps its own weight otherwise).
func _check_rarity_weights(structure: RunStructure) -> void:
	if structure.rarity_weights_x100.is_empty():
		return
	var where := structure.resource_path + "::rarity_weights"
	var used := {}
	var unrated := PackedStringArray()
	for table in [content.items, content.equipment]:
		for id in _sorted(table):
			var entry: Resource = table[id]
			var rated := false
			for tag in entry.tags:
				if String(tag).begins_with(RunStructure.RARITY_PREFIX):
					used[tag] = true
					rated = true
			var pooled: bool = not entry.tags.is_empty() if table == content.equipment else entry.tags.any(
				func(tag) -> bool: return String(tag).contains("Pool."))
			if pooled and not rated and not entry.tags.has(&"Dev"):
				unrated.append(String(id))
	for tag in structure.rarity_weights_x100:
		if not String(tag).begins_with(RunStructure.RARITY_PREFIX):
			_warning("rarity_unknown", where, "%s is not an %s* tag" % [tag, RunStructure.RARITY_PREFIX])
		elif not used.has(tag):
			_warning("rarity_unknown", where, "no item or piece has %s" % tag)
	for id in unrated:
		_warning("no_rarity", where, "%s is in a pool but has no %s* tag, so it keeps its own weight" % [id, RunStructure.RARITY_PREFIX])


## Spec card-collection 3.6: card sets, rarities, the starter characters and the core set of every room pool. Only when the content
## root has a CardRules resource (older content and the fixtures have none, so they get no card checks).
func _check_cards() -> void:
	for problem in CardCatalog.problems(content):
		_error(problem[0], problem[1] if problem[1] != "" else content.root, problem[2])
	var counts := CardCatalog.pool_counts(content)
	for pool in counts:
		if counts[pool][0] < counts[pool][1]:
			_warning("core_pool_short", pool, "%s holds %d core cards, its target is %d" % [pool, counts[pool][0], counts[pool][1]])


## Spec bot-play 2.3: the run bots' tags. Content opts in by using them (the fit pass has run once any item or piece
## carries an Item.Fit.*; any character a Unit.Role.*), so a root without them (the fixtures) is not checked:
## fit_missing (a pooled item or piece with no Item.Fit.*: an error), fit_mismatch (the pass would propose a fit or grant
## the tags lack: a warning), role_tag_missing (a selectable character with no Unit.Role.*: an error), grant_unknown (an
## Item.Grants.* with no Unit.Role.* twin: an error).
func _check_bot_tags() -> void:
	var things: Array = []
	for id in _sorted(content.items):
		things.append(content.items[id])
	for id in _sorted(content.equipment):
		things.append(content.equipment[id])
	var fits_used := things.any(func(thing: Resource) -> bool:
		return thing.tags.any(func(tag) -> bool: return String(tag).begins_with(LootScorer.FIT_PREFIX)))
	for thing in things:
		var path: String = thing.resource_path + "::tags"
		for tag in thing.tags:
			if String(tag).begins_with(LootScorer.GRANT_PREFIX) \
					and not LootScorer.ROLES.has(StringName(LootScorer.ROLE_PREFIX + String(tag).trim_prefix(LootScorer.GRANT_PREFIX))):
				_error("grant_unknown", path, "%s: %s names no %s* role" % [thing.id, tag, LootScorer.ROLE_PREFIX])
		if not fits_used or TagMatch.has(thing.tags, FloorGenerator.DEV_TAG):
			continue
		var pooled: bool = thing.tags.any(func(tag) -> bool: return String(tag).begins_with("Pool."))
		var has_fit: bool = thing.tags.any(func(tag) -> bool: return String(tag).begins_with(LootScorer.FIT_PREFIX))
		if pooled and not has_fit:
			_error("fit_missing", path, "%s is in a pool but has no %s* tag: the bots can't tell who should hold it (game/tools/build_fit_pass.tscn proposes one)"
				% [thing.id, LootScorer.FIT_PREFIX])
		var missing := FitProposal.missing(thing)
		if not missing.is_empty():
			_warning("fit_mismatch", path, "%s: the fit pass would add %s" % [thing.id, ", ".join(missing)])
	var characters: Array = []
	for id in _sorted(content.characters):
		characters.append(content.characters[id])
	var roles_used := characters.any(func(character: CharacterDefinition) -> bool:
		return character.tags.any(func(tag) -> bool: return String(tag).begins_with(LootScorer.ROLE_PREFIX)))
	if not roles_used:
		return
	for character in characters:
		if character.selectable and not character.tags.any(func(tag) -> bool: return String(tag).begins_with(LootScorer.ROLE_PREFIX)):
			_error("role_tag_missing", character.resource_path + "::tags",
				"%s is selectable but has no %s* tag: the bots can't tell what it does" % [character.id, LootScorer.ROLE_PREFIX])


## Spec playable-demo 2.2: with several runs, exactly one should be default_run (an empty run id starts it).
func _check_default_run() -> void:
	var defaults: Array = []
	for id in _sorted(content.runs):
		if content.runs[id].default_run:
			defaults.append(content.runs[id])
	for structure in defaults.slice(1):
		_error("run_default_twice", structure.resource_path + "::default_run", "%s and %s are both default_run"
			% [defaults[0].id, structure.id])
	if content.runs.size() > 1 and defaults.is_empty():
		_warning("run_no_default", "", "%d runs and none is default_run: the menu and `new` must name one"
			% content.runs.size())


## Every gas::tag value in the content against the registry; Dev.* is reserved for dev decisions.
func _check_tags() -> void:
	var registry: GameplayTagRegistry = load(SETTINGS.get_registry_tag_path())
	var registered := {}
	if registry != null:
		for tag in registry.tags:
			registered[tag] = true
	var used := {}  # tag -> first path
	for index in [content.units, content.encounters, content.loadouts, content.variants, content.equipment, content.items,
			content.events, content.rooms, content.chapters, content.scaling, content.floor_rules, content.runs, content.layouts]:
		for id in _sorted(index):
			_collect_tags(index[id], index[id].resource_path, used)
	var tags: Array = used.keys()
	tags.sort()
	for tag in tags:
		if String(tag).begins_with(RESERVED_TAG_PREFIX):
			_error("reserved_tag", used[tag], "%s uses the reserved prefix %s (dev decisions)" % [tag, RESERVED_TAG_PREFIX])
		elif registry != null and not registered.has(tag):
			_warning("unknown_tag", used[tag], "%s is not in the tag registry (run game/tools/sync_tags.tscn)" % tag)


func _collect_tags(object: Object, path: String, used: Dictionary) -> void:
	if _visited.has(object.get_instance_id()):
		return
	_visited[object.get_instance_id()] = true
	for property in object.get_property_list():
		if not (property["usage"] & PROPERTY_USAGE_STORAGE):
			continue
		var value: Variant = object.get(property["name"])
		if property["hint_string"] == TAG_HINT:
			var values: Array = value if value is Array else [value]
			for tag in values:
				if StringName(tag) != &"" and not used.has(StringName(tag)):
					used[StringName(tag)] = path + "::" + property["name"]
		elif value is Array:
			for element in value:
				if _is_inline(element):
					_collect_tags(element, path, used)
		elif _is_inline(value):
			_collect_tags(value, path, used)


# --- Helpers ---------------------------------------------------------------------------------------------------------

func _error(code: String, path: String, message: String) -> void:
	issues.append(ValidationIssue.new(ValidationIssue.ERROR, code, path, message))


func _warning(code: String, path: String, message: String) -> void:
	issues.append(ValidationIssue.new(ValidationIssue.WARNING, code, path, message))


func _sorted_issues() -> Array[ValidationIssue]:
	var result := issues.duplicate()
	result.sort_custom(func(a: ValidationIssue, b: ValidationIssue) -> bool:
		if a.severity != b.severity:
			return a.is_error()
		if a.path != b.path:
			return a.path < b.path
		return a.code < b.code)
	return result


## A sub-resource saved inside another file (or not saved at all), as opposed to its own file.
static func _is_inline(value: Variant) -> bool:
	return value is Resource and not (value is Script or value is PackedScene or value is Texture or value is Mesh) \
		and (value.resource_path == "" or value.resource_path.contains("::"))


static func _mask_name(mask: int) -> String:
	var sides := ""
	for pair in [[1, "N"], [2, "E"], [4, "S"], [8, "W"]]:
		if mask & pair[0]:
			sides += pair[1]
	return sides


static func _sorted(index: Dictionary) -> Array:
	var ids := index.keys()
	ids.sort_custom(func(a, b) -> bool: return String(a) < String(b))
	return ids
