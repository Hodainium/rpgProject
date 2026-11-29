## The deterministic battle kernel shared by the client (record) and the verifier (replay).
## Spec: specs/combat-replay-core.md.
##
## A controller supplies party decisions (the player through presentation, or a replayed action log); enemy turns
## come from EnemyBrain. Presentation only listens to the signals and opens the presentation gate; it never changes
## combat state.
##
## Controller interface (duck-typed):
##   choose(battle, unit) -> {"ability": StringName, "target": StringName}   (may await; the client waits for input)
##       or, at a DECISION ult window, {"interrupt": true, "unit", "ability", "target"} (spec ult-interrupts)
##   on_invalid(battle, unit, reason, detail) -> bool                         (true: ask again; false: stop)
##   after_party_turn(battle, unit, action) -> void
##   interrupt(battle) -> {"interrupt": true, "unit", "ability", "target"} or {}   (BETWEEN window; never awaits)
##   after_interrupt(battle, unit, action) -> void
## A battle is hashed once, at its end (spec atomic-battles); attach a BattleTrace to hash after every action.
class_name Battle
extends Node

signal turn_started(unit_id: StringName, turn: int)
signal execution_resolved(unit_id: StringName, row_id: StringName, target_ids: Array[StringName])
signal unit_died(unit_id: StringName)
signal unit_revived(unit_id: StringName)
signal battle_ended(outcome: String, final_hash: String)
## Spec item-pass: a damaging hit with its Hit.* tags (Critical, Weakness, Break, FollowUp…), for presentation.
## `hit_tags` are the hit's Hit.* tags (sorted) followed by the row's Damage.Type.<X> tags (spec vfx-content-pass 3.3): the
## presentation reads the type from here. The log, the trace and the hash never read this signal.
signal damage_dealt(source_id: StringName, target_id: StringName, amount: int, hit_tags: Array[StringName])
## Spec vfx-content-pass 2.5: an HP change that is not already a row hit's damage (a heal, a DoT / HoT tick, a cost, a dev
## effect). `delta_x100` is negative for a loss; `cause_tags` are the Status.* tags the effect grants (empty for a plain
## heal). Presentation only: nothing in the kernel listens.
signal hp_changed(unit_id: StringName, delta_x100: int, cause_tags: Array[StringName])
## A triggered passive activated (logged by the dev report so a headless check can see it fire).
signal trigger_activated(unit_id: StringName, ability_tag: StringName, event_tag: StringName)
signal unit_broken(unit_id: StringName, breaker_id: StringName)
signal unit_recovered(unit_id: StringName)
signal one_more_started(unit_id: StringName)
## Spec ult-interrupts: a unit (party or enemy) casts its ult out of turn.
signal interrupt_started(unit_id: StringName, ability_tag: StringName)
## Spec content-pass (read-only, for presentation and the dev report): a controlled unit lost its turn (H1); a status
## roll missed (H2); a hit was drained and healed its target (2.4); a boss entered a phase (H5); an action value moved (H6).
signal turn_skipped(unit_id: StringName)
signal status_resisted(source_id: StringName, target_id: StringName, effect_path: String)
## `tags`: Hit.Drained plus the row's Damage.Type.<X> tags (spec vfx-content-pass: the presentation shows what the target absorbed). Never read by the log, the trace or the hash.
signal damage_drained(source_id: StringName, target_id: StringName, amount: int, tags: Array[StringName])
signal phase_changed(unit_id: StringName, phase: int)
signal action_delayed(unit_id: StringName, percent: int)
## Spec content-pass H7: an enemy hit a party unit's weakness (the attacker is owed a One More).
signal unit_downed(unit_id: StringName, by_id: StringName)
## Spec ff7-ui 2.2 (read-only, for the battle feed): an action ability was activated by a unit, at a target ("" when
## it has none). Emitted after activation; nothing in combat listens.
signal ability_activated(unit_id: StringName, ability_tag: StringName, target_id: StringName)

## Spec skill-points D15: a battle with no outcome after this many turns ends as TurnLimit, a loss for the run.
const TURN_LIMIT: int = 500
const ONGOING: String = "Ongoing"
const VICTORY: String = "Victory"
const DEFEAT: String = "Defeat"
const TURN_LIMIT_OUTCOME: String = "TurnLimit"

## Events the battle sends (spec game-skeleton 3.4). Triggered passives listen with GodotGAS's trigger_event_tag.
const EVENT_BATTLE_START: StringName = &"Event.Battle.Start"
const EVENT_TURN_START: StringName = &"Event.Turn.Start"
const EVENT_TURN_END: StringName = &"Event.Turn.End"
const EVENT_DAMAGE_DEALT: StringName = &"Event.Damage.Dealt"
const EVENT_DAMAGE_TAKEN: StringName = &"Event.Damage.Taken"
const EVENT_UNIT_DIED: StringName = &"Event.Unit.Died"
## Sent to a unit after it uses an ability as its action in battle (not triggered passives, not on the map).
## Payload: {"source", "target": the unit, "ability": the ability tag}. Ult charge listens to it.
const EVENT_ABILITY_USED: StringName = &"Event.Ability.Used"
## A row tagged Damage.Type.<X> also sends Event.Damage.Dealt.<X> / Event.Damage.Taken.<X>.
const DAMAGE_TYPE_PREFIX: String = "Damage.Type."
## Spec item-pass 3.1: every Hit.<X> tag on a hit's spec (injected by the ExecCalc or the battle) also sends
## Event.Damage.Dealt.<X> / Event.Damage.Taken.<X>. The battle never keeps a list of hit kinds.
const HIT_TAG_PREFIX: String = "Hit."
const HIT_BREAK: StringName = &"Hit.Break"
const HIT_FOLLOW_UP: StringName = &"Hit.FollowUp"
## Sent to a follow-up's unit after it fires. Payload: {"source", "target": its primary target, "ability"}.
const EVENT_ATTACK_FOLLOW_UP: StringName = &"Event.Attack.FollowUp"
## Sent to the unit whose effect last lowered a dead unit's HP. Payload: {"source": killer, "target": the dead unit}.
const EVENT_UNIT_KILLED: StringName = &"Event.Unit.Killed"
## Sent to a unit as its One More action starts. Payload: {"source", "target": the unit}.
const EVENT_ONE_MORE: StringName = &"Event.Battle.OneMore"
## Spec item-pass 3.2 (HSR break): a unit whose toughness a hit empties is Broken until its next turn starts.
const BROKEN_TAG: StringName = &"State.Broken"
const TOUGHNESS: String = "toughness"
const MAX_TOUGHNESS: String = "max_toughness"
## A Broken unit's action is delayed by this share of its full action value (25.00%).
const BREAK_DELAY: int = 2500
## Loose tag on every unit in field mode; abilities use it in their activation_query (map-only / battle-only).
const IN_FIELD_TAG: StringName = &"State.Infield"
## Spec content-pass H1: a unit with this rule tag (granted by Freeze, Stun… beside their Status.Debuff.* tag) loses
## its turn: no action, nothing logged, but its turn ticks and countdowns still run.
const CONTROLLED_TAG: StringName = &"State.Controlled"
## Sent to a controlled unit whose turn was skipped. Payload: {"source", "target": the unit}.
const EVENT_TURN_SKIPPED: StringName = &"Event.Turn.Skipped"
## Spec content-pass H2: a status roll missed. Sent to source and target. Payload: {"source", "target", "row", "tags",
## "effect": the effect's resource path}.
const EVENT_STATUS_RESISTED: StringName = &"Event.Status.Resisted"
## Spec content-pass 2.4: a hit the target drains (Hit.Drained, from the damage ExecCalc) heals it instead.
const HIT_DRAINED: StringName = &"Hit.Drained"
## Spec content-pass H4: a breaking hit also sends Event.Damage.Dealt/Taken.Break.<DamageType>; an action also sends
## Event.Ability.Used.<X> for each Ability.Type.<X> asset tag; an out-of-turn ult sends Event.Battle.Interrupt to its
## caster ({"source", "target": the caster, "ability"}).
const ABILITY_TYPE_PREFIX: String = "Ability.Type."
const EVENT_BATTLE_INTERRUPT: StringName = &"Event.Battle.Interrupt"
## Spec content-pass H5: sent to a boss as it enters a phase. Payload: {"source", "target": the unit, "phase": n (1-based)}.
const EVENT_PHASE_CHANGED: StringName = &"Event.Unit.PhaseChanged"
## Spec content-pass 2.2: while a party unit has this rule tag (Taunt), enemies' single-target actions must target a
## taunting unit.
const TAUNTING_TAG: StringName = &"State.Taunting"
## Prefix of the debuff tags a boss phase's clear_debuffs removes.
const DEBUFF_TAG: StringName = &"Status.Debuff"
## Spec content-pass H7 (Persona): party units are never Broken. An enemy hit on a party unit's weakness downs it
## (this rule tag) and gives the attacker a One More; a Downed unit grants no other until its next turn starts.
const DOWNED_TAG: StringName = &"State.Downed"
## Spec content-pass H8: extra turns (whole turns, ×100) on the turn-based debuffs a unit's rows apply.
const DEBUFF_TURNS: String = "debuff_turns"
const HIT_WEAKNESS: StringName = &"Hit.Weakness"
## Spec item-power K1: after Event.Damage.Taken of a hit from the other side, every other living unit on the hit unit's side
## gets this one (same payload), in slot order; the same way after Event.Ability.Used.Ultimate.
const EVENT_ALLY_DAMAGE_TAKEN: StringName = &"Event.Ally.Damage.Taken"
const EVENT_ALLY_ULTIMATE: StringName = &"Event.Ally.Ability.Used.Ultimate"
const ALLY_EVENT_PREFIX: String = "Event.Ally."
## Spec item-power K2: one stack of a damage over time ticked. Payload: {"source": the unit that applied it, "target": the
## ticked unit, "amount", "effect", "spec"}. Only these two, never the generic Event.Damage.*.
const EVENT_DOT_DEALT: StringName = &"Event.Damage.Dealt.Dot"
const EVENT_DOT_TAKEN: StringName = &"Event.Damage.Taken.Dot"
## Spec item-power: an action that is a skill: it has a cost and is no basic attack, ult or item.
const EVENT_SKILL_USED: StringName = &"Event.Ability.Used.Skill"
## Spec item-power K5: sent to a unit at 0 HP that listens to it, before it dies. Payload: {"source", "target": the unit,
## "instigator": who brought it down}. A unit whose HP is above 0 afterwards does not die.
const EVENT_UNIT_DYING: StringName = &"Event.Unit.Dying"
## Spec item-power K5: the tag a once-per-battle save grants (content: its activation query refuses a unit that has it).
const DEATH_SAVED_TAG: StringName = &"State.DeathSaved"
## Spec item-power K7: the hits of an echo (beside Hit.FollowUp).
const HIT_ECHO: StringName = &"Hit.Echo"
## Spec item-power (user, 2026-11-23): a unit casts at most this many ults until the next turn (anyone's) starts. Ults use no turn,
## so charge refunds that add up to a full bar would otherwise cast for ever.
const ULTS_PER_TURN: int = 3
## Spec second-pack B1: an HP cost paid (the caster) and paid by an ally (the caster's living allies, K1).
const EVENT_COST_HP: StringName = &"Event.Cost.Hp"
const EVENT_ALLY_COST_HP: StringName = &"Event.Ally.Cost.Hp"
## Spec second-pack B2: HP an effect restored (overheal left out): to its source, its target and the target's living allies.
const EVENT_HEAL_GIVEN: StringName = &"Event.Heal.Given"
const EVENT_HEAL_RECEIVED: StringName = &"Event.Heal.Received"
const EVENT_ALLY_HEAL_RECEIVED: StringName = &"Event.Ally.Heal.Received"
## Spec second-pack B3: a meter ability's queue entries come from this event; their hits and heals carry Hit.Meter.
const EVENT_METER_FULL: StringName = &"Event.Meter.Full"
const HIT_METER: StringName = &"Hit.Meter"
const METER_FIRES_PER_CHECK: int = 3
## Spec second-pack B5: HP threshold states (only on tracked units).
const HEALTH_LOW_TAG: StringName = &"State.Health.Low"
## Spec second-pack: the Bleed status tag (B6's stack room, Bleed turns, lifesteal on Bleeding targets).
const BLEED_TAG: StringName = &"Status.Debuff.Bleed"
## Spec second-pack (Stake of Dawn): an effect that grants this tag earns its unit a One More.
const ONE_MORE_GRANT_TAG: StringName = &"State.OneMore"
const BLEED_LIFESTEAL: String = "bleed_lifesteal"
const BLEED_STACKS: String = "bleed_stacks"
const BLEED_TURNS: String = "bleed_turns"
const OVERHEAL_SHIELD: String = "overheal_shield"
const SHIELD: String = "shield"
const HEALTH_CRITICAL_TAG: StringName = &"State.Health.Critical"
const HEALTH_TRACKED_TAG: StringName = &"State.Health.Tracked"
const EVENT_HEALTH_LOW: StringName = &"Event.Health.Low"
const EVENT_HEALTH_CRITICAL: StringName = &"Event.Health.Critical"
const EVENT_ALLY_HEALTH_LOW: StringName = &"Event.Ally.Health.Low"
## Spec second-pack attribute names the kernel reads (absent on an AttributeSet that lacks them: read as 0).
const HEALTH_LOW_AT: String = "health_low_at"
const BLEED_CHANCE: String = "bleed_chance"
const LIFESTEAL: String = "lifesteal"

## The battle's single seeded RNG. Combat draws from nothing else.
var rng := RandomNumberGenerator.new()
var gate: PresentationGate = HeadlessGate.new()
var turn_manager := TurnManager.new()
var battle_id: String = ""
var turn: int = 0
var outcome: String = ONGOING
## Set when content is broken (exit code 1 in the runner; never a verdict).
var runner_error: String = ""
## Set when a controller rejects the battle ({"reason", "turn", "detail"}); stops the battle.
var mismatch: Dictionary = {}
var final_hash: String = ""
## 1 or 2. v2 adds the run fields (spec game-skeleton 3.4/3.5): inventory capture, enemy loadouts, scaling, death and
## revive. A v1 snapshot runs exactly the slice 1 path.
var schema_version: int = 1
## Field mode: party only, no turn loop; perform() runs single out-of-battle actions.
var field_mode: bool = false
var triggers := TriggerQueue.new()
## Content warnings (duplicate ability grants, trigger chains cut short). Never a verdict.
var content_warnings := PackedStringArray()
## Usable items used in this battle, in order: [{"unit": unit id, "item": item id}].
var used_items: Array[Dictionary] = []
## Dev decisions (spec dev-tools 3.6) are applied only when set: the run sets it in local mode; replay never does, so a
## logged dev decision is an IllegalAbility (2002) there.
var allow_dev: bool = false
## Spec item-pass 3.2: units owed a One More (they broke a unit), in break order; each acts once more before the turn
## queue moves on. Hashed (only when not empty).
var one_more_queue: Array[BattleUnit] = []
## True while the current decision is a One More action; the log entry carries "extra": true.
var extra_action: bool = false
## True while an ult cast out of turn resolves (spec ult-interrupts).
var in_interrupt: bool = false
## Spec atomic-battles: the determinism trace (tests and dev tools only). null = no trace and no hashing before the end.
var trace: BattleTrace = null

var _units: Array[BattleUnit] = []  # sorted by unit id
## unit_id -> how many rows are applying their effect to it right now: an HP loss of THAT unit then is the row's own hit
## (damage_dealt carries it), not an hp_changed. Any other unit's loss in that moment (a side effect of the row) is reported.
var _row_targets: Dictionary = {}
## unit_id -> {sum, cause}: the HP changes of the periodic effect that is ticking on that unit, reported as one hp_changed.
var _tick_open: Dictionary = {}
## Instant effect that refills a recovering unit's toughness (amount by SetByCaller); built in code, never persisted.
var _refill_effect: GameplayEffect
var _started: bool = false
## Spec item-power K5: the units whose Event.Unit.Dying triggers are resolving: at 0 HP, still able to react and be healed.
var _dying: Array[BattleUnit] = []
## Review fix (spec second-pack B3): meter entries turned down in the current outermost drain (_meter_key), and whether one runs.
var _meters_refused: Dictionary = {}
var _meter_drain: bool = false
## Review fix (spec second-pack B5): the health-state tags the battle itself granted ("<unit id>|<tag>").
var _health_granted: Dictionary = {}
## Ults each unit has cast since the last turn (or One More) started: BattleUnit -> count (ULTS_PER_TURN). Not hashed: replay
## recounts it.
var _ults_cast: Dictionary = {}
## Spec item-power 5: trigger chains the depth cap stopped (reported; never hashed).
var chain_cap_hits: int = 0
## Spec second-pack B6 / B7: the content's battle rules (null: no Bleed on hit, no lifesteal).
var rules: BattleRules = null


## Builds the battle from a snapshot dictionary (BattleSnapshot JSON shape). Returns "" or a runner error.
func setup(snapshot: Dictionary, content: ContentIndex, presentation_gate: PresentationGate = null) -> String:
	assert(is_inside_tree(), "Battle.setup: add the Battle to the scene tree first")
	var error := _setup_common(snapshot, content, presentation_gate)
	if error != "":
		return error

	var encounter: EncounterDefinition = content.encounters.get(StringName(str(snapshot.get("encounterId", ""))))
	# Spec event-pass 2.4: the encounter's party_grants go to every living party member, from content by encounter id.
	var party_error := _add_party(snapshot.get("party", []), content,
		encounter.party_grants if encounter != null and schema_version >= 2 else null)
	if party_error != "":
		return party_error

	if encounter == null:
		return _fail("unknown encounterId '%s'" % snapshot.get("encounterId"))
	if schema_version < 2:
		var enemies := encounter.enemies()
		for index in enemies.size():
			_add_unit(StringName("E%d" % (index + 1)), BattleUnit.Side.ENEMY, index + 1, enemies[index], 1)
	else:
		var enemy_error := _add_enemies_v2(snapshot, encounter, content)
		if enemy_error != "":
			return enemy_error
	return _finish_setup()


## Field mode (spec game-skeleton 3.4): builds only the party from a v2 snapshot (no encounter, no turn loop) and tags
## every unit State.Infield. Run single actions with perform().
func setup_field(snapshot: Dictionary, content: ContentIndex, presentation_gate: PresentationGate = null) -> String:
	assert(is_inside_tree(), "Battle.setup_field: add the Battle to the scene tree first")
	field_mode = true
	var error := _setup_common(snapshot, content, presentation_gate)
	if error != "":
		return error
	schema_version = maxi(schema_version, 2)
	var party_error := _add_party(snapshot.get("party", []), content)
	if party_error != "":
		return party_error
	for unit in _units:
		unit.asc.add_tag(IN_FIELD_TAG)
	return _finish_setup()


func _setup_common(snapshot: Dictionary, content: ContentIndex, presentation_gate: PresentationGate) -> String:
	if presentation_gate != null:
		gate = presentation_gate
	if not content.problems.is_empty():
		return _fail("content problems: " + "; ".join(content.problems))
	battle_id = str(snapshot.get("battleId", ""))
	schema_version = int(snapshot.get("schemaVersion", 1))
	var seed_text := str(snapshot.get("seed", ""))
	if not seed_text.is_valid_int() or seed_text.begins_with("-") or seed_text.begins_with("+"):
		return _fail("seed must be a decimal string, got '%s'" % seed_text)
	rng.seed = seed_text.to_int()
	rules = content.battle_rules_first()
	return ""


func _add_party(party: Array, content: ContentIndex, party_grants: AbilitySet = null) -> String:
	# Party-wide passives from every member, in slot order (spec 3.4 step 2).
	var party_sets: Array = []
	if schema_version >= 2:
		var by_slot := party.duplicate()
		by_slot.sort_custom(func(a, b) -> bool: return int(a.get("slot", 0)) < int(b.get("slot", 0)))
		for member in by_slot:
			for item_id in _list(member, "items"):
				var item: ItemDefinition = content.items.get(StringName(str(item_id)))
				if item == null:
					return _fail("unknown item '%s'" % item_id)
				if item.applies_to == ItemDefinition.AppliesTo.PARTY and item.grants != null:
					party_sets.append({"set": item.grants, "source": item.id})
	for member in party:
		var definition: UnitDefinition = content.units.get(StringName(str(member.get("unitDefId", ""))))
		if definition == null:
			return _fail("unknown unitDefId '%s'" % member.get("unitDefId"))
		var kit := {}
		if schema_version >= 2:
			kit = _party_kit(member, definition, content, party_sets)
			if runner_error != "":
				return runner_error
			if party_grants != null and (member.get("hp") == null or int(member.get("hp")) > 0):
				kit["grants"].append({"set": party_grants})
		var slot := int(member.get("slot", 0))
		_add_unit(StringName("P%d" % slot), BattleUnit.Side.PARTY, slot, definition, int(member.get("level", 1)), kit)
	return ""


## v2 party member: the capture of its run state (skills, equipment, passives, use slots, carried HP/MP/Energy).
func _party_kit(member: Dictionary, definition: UnitDefinition, content: ContentIndex, party_sets: Array) -> Dictionary:
	var skills: Array[PackedScene] = []
	for tag in _list(member, "skills"):
		var character := definition as CharacterDefinition
		var scene: PackedScene = character.skill_scene(StringName(str(tag))) if character != null else null
		if scene == null:
			_fail("%s cannot know skill '%s'" % [definition.id, tag])
			return {}
		skills.append(scene)
	var grants: Array = []
	var gear: Array[EquipmentDefinition] = []
	for equipment_id in _list(member, "equipmentIds"):
		var piece: EquipmentDefinition = content.equipment.get(StringName(str(equipment_id)))
		if piece == null:
			_fail("unknown equipment '%s'" % equipment_id)
			return {}
		gear.append(piece)
	gear.sort_custom(func(a, b) -> bool: return String(a.slot) < String(b.slot))
	for piece in gear:
		grants.append({"set": piece.grants, "source": piece.id})
	grants.append_array(party_sets)
	for item_id in _list(member, "items"):
		var item: ItemDefinition = content.items.get(StringName(str(item_id)))
		if item == null:
			_fail("unknown item '%s'" % item_id)
			return {}
		if item.applies_to == ItemDefinition.AppliesTo.HOLDER:
			grants.append({"set": item.grants, "source": item.id})
	for use_slot in _list(member, "useSlots"):
		var usable: ItemDefinition = content.items.get(StringName(str(use_slot.get("itemId", ""))))
		if usable == null or not usable.is_usable():
			_fail("'%s' is not a usable item" % use_slot.get("itemId"))
			return {}
		grants.append({"set": usable.grants, "source": usable.id})
		if bool(use_slot.get("ready", false)):
			grants.append({"ability": usable.use_ability, "item": usable.id})
	# Spec playable-demo 3.11 (D28): the class's growth, once per level above 1, from the snapshot's level (spec level-cap 2.2:
	# by band, so it can taper).
	var growth: Array = []
	var character := definition as CharacterDefinition
	if character != null:
		growth.append_array(character.growth_at(int(member.get("level", 1))))
	return {
		"skills": skills,
		"grants": grants,
		"extra_effects": growth,
		"carry": {
			BattleUnit.HP: member.get("hp"),
			BattleUnit.MP: member.get("mp"),
			BattleUnit.ENERGY: member.get("energy"),
		},
	}


func _add_enemies_v2(snapshot: Dictionary, encounter: EncounterDefinition, content: ContentIndex) -> String:
	var scaling_effect: GameplayEffect = null
	var depth_level := 1  # spec skill-points D19: the enemies' level before variant and slot bonuses
	if snapshot.get("scalingId") != null:
		var rules: ScalingRules = content.scaling.get(StringName(str(snapshot["scalingId"])))
		if rules == null:
			return _fail("unknown scaling '%s'" % snapshot["scalingId"])
		scaling_effect = rules.effect_for_depth(int(snapshot.get("depth", 0)))
		depth_level = rules.level_for_depth(int(snapshot.get("depth", 0)))
	var entries: Array = []
	if snapshot.get("enemies") != null:
		for entry in snapshot["enemies"]:
			var definition: UnitDefinition = content.units.get(StringName(str(entry.get("unitDefId", ""))))
			if definition == null:
				return _fail("unknown unitDefId '%s'" % entry.get("unitDefId"))
			var loadout: Loadout = null
			if entry.get("loadoutRef") != null:
				loadout = content.resolve_loadout(str(entry["loadoutRef"]))
				if loadout == null:
					return _fail("unknown loadoutRef '%s'" % entry["loadoutRef"])
			var variant: EnemyVariant = null
			if entry.get("variantId") != null:
				variant = content.variants.get(StringName(str(entry["variantId"])))
				if variant == null:
					return _fail("unknown variant '%s'" % entry["variantId"])
			entries.append({"slot": int(entry.get("slot", 0)), "definition": definition, "loadout": loadout, "variant": variant})
	else:
		for index in encounter.slots.size():
			var slot: EncounterSlot = encounter.slots[index]
			var loadout: Loadout = slot.loadout if slot.loadout != null else slot.enemy.default_loadout
			entries.append({"slot": index + 1, "definition": slot.enemy, "loadout": loadout, "variant": slot.variant})
	var mirrored := entries.any(func(entry: Dictionary) -> bool:
		return entry["definition"] is EnemyDefinition and entry["definition"].mirror_party_items)
	# Spec skill-points D14: the pieces a mirror boss of this encounter never copies.
	var skip: Array[StringName] = []
	var limit := 0  # spec skill-points D13 (b): the smallest mirror_limit set in the encounter (0 = none)
	for entry in entries:
		if entry["definition"] is EnemyDefinition and entry["definition"].mirror_party_items:
			for tag in entry["definition"].mirror_skip_tags:
				if not skip.has(tag):
					skip.append(tag)
			var own: int = entry["definition"].mirror_limit
			if own > 0 and (limit == 0 or own < limit):
				limit = own
	var mirror := _mirror_of_party(snapshot, content, skip, limit)
	if runner_error != "":
		return runner_error
	for entry in entries:
		var kit := _enemy_kit(entry["loadout"], entry["variant"], scaling_effect)
		# Spec playable-demo 3.8: H9 a mirror boss takes every held item's and armor piece's passives (party-wide ones
		# go to every enemy of its encounter); H10 its per-item effect once per piece held.
		var enemy := entry["definition"] as EnemyDefinition
		if mirrored:
			kit["grants"].append_array(mirror["party"])
		if enemy != null and enemy.mirror_party_items:
			kit["grants"].append_array(mirror["holder"])
		if enemy != null and enemy.per_item_effect != null:
			for count in mirror["count"]:
				kit["extra_effects"].append(enemy.per_item_effect)
		# Spec playable-demo 3.7: the encounter's grants, then its slot's (from content, by encounter id and slot number).
		var encounter_slot: EncounterSlot = null
		var number: int = entry["slot"]
		if number >= 1 and number <= encounter.slots.size():
			encounter_slot = encounter.slots[number - 1]
		for ability_set in [encounter.grants, encounter_slot.grants if encounter_slot != null else null]:
			if ability_set != null:
				kit["grants"].append({"set": ability_set})
		var id := StringName("E%d" % number)
		# Spec skill-points D19, D21: the enemy's level (secret skills) from depth, variant and slot; its GAS level stays 1.
		_add_unit(id, BattleUnit.Side.ENEMY, number, entry["definition"], enemy_level(depth_level, entry["variant"], encounter_slot),
			kit, 1)
		if encounter_slot != null and encounter_slot.brain != null:
			unit_by_id(id).brain_override = encounter_slot.brain
	return ""


## Spec skill-points D19: an enemy's level from its floor depth's level, its variant and its encounter slot.
static func enemy_level(depth_level: int, variant: EnemyVariant, slot: EncounterSlot) -> int:
	var level := depth_level
	if variant != null:
		level += variant.level_bonus
	if slot != null:
		level += slot.level_bonus
	return maxi(level, 1)


## Spec playable-demo 3.8 (H9, H10): the party's held items and armor from the snapshot, in party slot order, then
## each member's items, armor (by slot tag) and use slots. {"holder": grants of holder items, armor and use slots,
## "party": grants of party-wide items, "count": pieces held}. Use abilities are never copied.
func _mirror_of_party(snapshot: Dictionary, content: ContentIndex, skip: Array[StringName] = [], limit: int = 0) -> Dictionary:
	var result := {"holder": [], "party": [], "count": 0}
	var by_slot: Array = snapshot.get("party", []).duplicate()
	by_slot.sort_custom(func(a, b) -> bool: return int(a.get("slot", 0)) < int(b.get("slot", 0)))
	for member in by_slot:
		for item_id in _list(member, "items"):
			var item: ItemDefinition = content.items.get(StringName(str(item_id)))
			if item == null:
				_fail("unknown item '%s'" % item_id)
				return result
			if limit > 0 and result["count"] >= limit:
				continue
			result["count"] += 1
			if item.grants != null and not _carries(item.grants, skip):
				result["party" if item.applies_to == ItemDefinition.AppliesTo.PARTY else "holder"].append({"set": item.grants,
						"source": item.id})
		var gear: Array[EquipmentDefinition] = []
		for equipment_id in _list(member, "equipmentIds"):
			var piece: EquipmentDefinition = content.equipment.get(StringName(str(equipment_id)))
			if piece == null:
				_fail("unknown equipment '%s'" % equipment_id)
				return result
			gear.append(piece)
		gear.sort_custom(func(a, b) -> bool: return String(a.slot) < String(b.slot))
		for piece in gear:
			if limit > 0 and result["count"] >= limit:
				continue
			result["count"] += 1
			if piece.grants != null and not _carries(piece.grants, skip):
				result["holder"].append({"set": piece.grants, "source": piece.id})
		for use_slot in _list(member, "useSlots"):
			var usable: ItemDefinition = content.items.get(StringName(str(use_slot.get("itemId", ""))))
			if usable == null:
				_fail("unknown item '%s'" % use_slot.get("itemId"))
				return result
			if limit > 0 and result["count"] >= limit:
				continue
			result["count"] += 1
			if usable.grants != null and not _carries(usable.grants, skip):
				result["holder"].append({"set": usable.grants, "source": usable.id})
	return result


## Spec skill-points D14: true when the set's tags or its effects' granted tags hold one of `tags` or a tag under one.
static func _carries(grants: AbilitySet, tags: Array[StringName]) -> bool:
	if tags.is_empty():
		return false
	var carried: Array[StringName] = grants.tags.duplicate()
	for effect in grants.effects:
		if effect != null:
			carried.append_array(effect.granted_tags)
	for tag in carried:
		for wanted in tags:
			if tag == wanted or String(tag).begins_with(String(wanted) + "."):
				return true
	return false


## v2 enemy: its loadout (stats, skills, items, equipment), variant and floor scaling.
static func _enemy_kit(loadout: Loadout, variant: EnemyVariant, scaling_effect: GameplayEffect) -> Dictionary:
	var grants: Array = []
	var skills: Array[PackedScene] = []
	var stats := {}
	if loadout != null:
		skills = loadout.skills
		stats = loadout.stats_x100
		for piece in loadout.equipment:
			if piece != null:
				grants.append({"set": piece.grants, "source": piece.id})
		for item in loadout.items:
			if item == null:
				continue
			grants.append({"set": item.grants, "source": item.id})
			if item.is_usable():
				grants.append({"ability": item.use_ability, "item": item.id})
	if variant != null:
		grants.append({"set": variant.grants})
	return {"stats": stats, "skills": skills, "grants": grants, "extra_effects": [scaling_effect], "carry": {}}


func _finish_setup() -> String:
	_units.sort_custom(func(a: BattleUnit, b: BattleUnit) -> bool: return String(a.unit_id) < String(b.unit_id))
	for unit in _units:
		content_warnings.append_array(unit.warnings)
		var problem := _unit_problem(unit)
		if problem != "":
			return _fail(problem)
		if not field_mode:
			turn_manager.add(unit)
		unit.asc.attribute_changed.connect(_on_attribute_changed.bind(unit))
		(unit.asc as CombatASC).tick_started.connect(_on_tick_started.bind(unit))
		(unit.asc as CombatASC).tick_finished.connect(_on_tick_finished.bind(unit))
		(unit.asc as CombatASC).stack_damaged.connect(_on_stack_damaged.bind(unit))
		unit.asc.tag_added.connect(_on_tag_added.bind(unit))
	if schema_version >= 2:
		for unit in _units:
			if unit.stat(BattleUnit.HP) <= 0:
				unit.alive = false
				turn_manager.remove(unit)
				_lay_down(unit)
	return runner_error


static func _list(source: Dictionary, key: String) -> Array:
	var value: Variant = source.get(key)
	return value if value is Array else []


func units() -> Array[BattleUnit]:
	return _units


func unit_by_id(id: StringName) -> BattleUnit:
	for unit in _units:
		if unit.unit_id == id:
			return unit
	return null


func is_running() -> bool:
	return outcome == ONGOING and runner_error == "" and mismatch.is_empty()


## Stops the battle with a replay mismatch (verdict 2002). Only the first call counts.
func reject(reason: String, detail: String) -> void:
	if mismatch.is_empty():
		mismatch = {"reason": reason, "turn": turn, "detail": detail}


## Runs the turn loop until the battle ends or is stopped (spec "Turn order", steps 1-11). Triggered passives
## (spec game-skeleton 3.4) are drained after battle start, turn start, the action and turn end.
func run(controller: Object) -> void:
	if not _started:
		_started = true
		for unit in _units:
			_update_health_state(unit, false)  # spec second-pack B5: the states a unit starts in, never announced
		for unit in _units:
			if unit.alive:
				unit.asc.send_gameplay_event(EVENT_BATTLE_START, {"source": unit, "target": unit})
		await _drain_triggers()
		await _settle_deaths()
		_check_end()
		_trace_point("start")
	while is_running():
		await _ult_window(controller)
		if not is_running():
			break
		while not one_more_queue.is_empty() and not one_more_queue[0].alive:
			one_more_queue.pop_front()
		if not one_more_queue.is_empty():
			await _extra_action(one_more_queue.pop_front(), controller)
			continue
		var actor := turn_manager.next_actor()
		turn_manager.elapse(actor)
		turn += 1
		_ults_cast.clear()
		turn_started.emit(actor.unit_id, turn)

		if actor.asc.has_tag_exact(BROKEN_TAG):
			_recover(actor)
		if actor.asc.has_tag_exact(DOWNED_TAG):
			actor.asc.clear_tag(DOWNED_TAG)
		actor.asc.turn_start()
		_overtime(actor)
		actor.asc.send_gameplay_event(EVENT_TURN_START, {"source": actor, "target": actor})
		await _drain_triggers()
		await _settle_deaths()
		_check_end()

		var action: Dictionary = {}
		if actor.alive and outcome == ONGOING:
			if actor.asc.has_tag_exact(CONTROLLED_TAG):
				# Spec content-pass H1: no decision is asked for (nothing logged); the turn's ticks still run below.
				turn_skipped.emit(actor.unit_id)
				BattleLog.line(self, "%s is controlled: turn skipped" % actor.unit_id)
				actor.asc.send_gameplay_event(EVENT_TURN_SKIPPED, {"source": actor, "target": actor})
			else:
				action = await _take_action(actor, controller)
			if not is_running() and outcome == ONGOING:
				break
			await _drain_triggers()
			if actor.alive:
				actor.asc.turn_end()
				actor.asc.send_gameplay_event(EVENT_TURN_END, {"source": actor, "target": actor})
				await _drain_triggers()
		await _settle_deaths()
		_check_end()
		if actor.alive:
			turn_manager.reset(actor)
			var spd_problem := TurnManager.spd_problem(actor)
			if spd_problem != "":
				_fail(spd_problem)
				break
		await _play_aftermath()
		if outcome == ONGOING and turn >= TURN_LIMIT:
			outcome = TURN_LIMIT_OUTCOME

		if actor.is_party() and not action.is_empty():
			controller.after_party_turn(self, actor, action)
		_trace_point("turn", actor.unit_id, action)

	if runner_error == "":
		final_hash = state_hash()
		_trace_point("end")
	BattleLog.line(self, "ended: %s%s" % [outcome, " (%s)" % runner_error if runner_error != "" else ""])
	for unit in _units:  # playtest-fixes B22: the teardown after this plays no removal cues
		unit.asc.cues_closed = true
	battle_ended.emit(outcome, final_hash)


## Playtest-fixes B22: a battle (a fight or a field battle) is deleted before its units' ability system components, which then
## remove every effect and would play its removal cue; close their cues first. Presentation only.
func _notification(what: int) -> void:
	if what == NOTIFICATION_PREDELETE:
		for unit in _units:
			if unit != null and is_instance_valid(unit.asc):
				unit.asc.cues_closed = true


## Spec item-pass 3.2 (One More): the unit acts again at once, outside the turn order. It gets its own turn number (so
## the log entry is unique), no turn_start/turn_end ticks and no action value change; it can take any action.
func _extra_action(unit: BattleUnit, controller: Object) -> void:
	turn += 1
	_ults_cast.clear()
	extra_action = true
	turn_started.emit(unit.unit_id, turn)
	one_more_started.emit(unit.unit_id)
	unit.asc.begin_extra_action()
	unit.asc.send_gameplay_event(EVENT_ONE_MORE, {"source": unit, "target": unit})
	await _drain_triggers()
	await _settle_deaths()
	_check_end()
	var action: Dictionary = {}
	if unit.alive and outcome == ONGOING:
		action = await _take_action(unit, controller)
		if is_running() or outcome != ONGOING:
			await _drain_triggers()
	unit.asc.end_extra_action()
	if not is_running() and outcome == ONGOING:
		extra_action = false
		return
	await _settle_deaths()
	_check_end()
	await _play_aftermath()
	if outcome == ONGOING and turn >= TURN_LIMIT:
		outcome = TURN_LIMIT_OUTCOME
	if unit.is_party() and not action.is_empty():
		controller.after_party_turn(self, unit, action)
	_trace_point("extra", unit.unit_id, action)
	extra_action = false


## A hit emptied the target's toughness: Broken (a GAS tag content can query), its action delayed, and the unit that
## broke it owed a One More.
func _break(target: BattleUnit, breaker: BattleUnit) -> void:
	target.asc.add_tag(BROKEN_TAG)
	turn_manager.delay(target, BREAK_DELAY)
	if not one_more_queue.has(breaker):
		one_more_queue.append(breaker)
	unit_broken.emit(target.unit_id, breaker.unit_id)


## Spec content-pass H7: a party unit hit on its weakness is Downed and the enemy that hit it is owed a One More.
func _down(target: BattleUnit, attacker: BattleUnit) -> void:
	target.asc.add_tag(DOWNED_TAG)
	if not one_more_queue.has(attacker):
		one_more_queue.append(attacker)
	unit_downed.emit(target.unit_id, attacker.unit_id)


## At a Broken unit's next turn start: toughness back to its maximum (through an instant effect), Broken removed.
func _recover(unit: BattleUnit) -> void:
	var missing := unit.stat(MAX_TOUGHNESS) - unit.stat(TOUGHNESS)
	if missing > 0:
		if _refill_effect == null:
			_refill_effect = GameplayEffect.new()
			_refill_effect.policy = GameplayEffect.DurationPolicy.INSTANT
			var modifier := GameplayEffectModifier.new()
			modifier.attribute_name = TOUGHNESS
			modifier.magnitude_calculation = GameplayEffectModifier.MagnitudeCalculationType.SET_BY_CALLER
			modifier.set_by_caller_tag = ExecutionRow.TOUGHNESS_TAG
			_refill_effect.modifiers.append(modifier)
		var spec := GameplayEffectSpec.new(_refill_effect, GameplayEffectContext.new(unit, unit), unit.effect_level)
		spec.set_set_by_caller_magnitude(ExecutionRow.TOUGHNESS_TAG, float(missing))
		unit.asc.apply_effect_spec(spec)
	unit.asc.clear_tag(BROKEN_TAG)
	unit_recovered.emit(unit.unit_id)


## Units an ability could target, in slot order: living ones, or for the dead-ally modes only dead allies.
func target_candidates(actor: BattleUnit, ability: BattleAbility) -> Array[BattleUnit]:
	var result := _side_candidates(actor, ability)
	# Spec content-pass 2.2 (Taunt): an enemy's single-target or blast ability may only aim at taunting party units
	# while one is up (one at 0 HP whose death is not settled yet taunts no more). (A blast still splashes onto the taunter's neighbours: _expand_targets reads every unit.)
	if not actor.is_party() and ability.targets_enemies() and ability.needs_target():
		var taunting := result.filter(func(unit: BattleUnit) -> bool:
			return unit.is_up() and unit.asc.has_tag_exact(TAUNTING_TAG))
		if not taunting.is_empty():
			result.assign(taunting)
	return result


## Living units on the side an ability reaches (or dead allies for the dead-ally modes), in slot order.
func _side_candidates(actor: BattleUnit, ability: BattleAbility) -> Array[BattleUnit]:
	var opposing := ability.targets_enemies()
	var want_dead := ability.targets_dead()
	var result: Array[BattleUnit] = []
	for unit in _units:
		if unit.alive != want_dead and (unit.side != actor.side) == opposing:
			result.append(unit)
	result.sort_custom(func(a: BattleUnit, b: BattleUnit) -> bool: return a.slot < b.slot)  # sort-ok: slot is an int
	return result


## Checks a decision. Returns [] when legal, else [reason, detail] (MismatchReason names).
func validate_action(actor: BattleUnit, choice: Dictionary) -> Array:
	var tag := StringName(str(choice.get("ability", "")))
	var ability := actor.ability_by_tag(tag)
	if ability == null:
		return ["IllegalAbility", "%s has no ability %s" % [actor.unit_id, tag]]
	if ability.is_triggered():
		return ["IllegalAbility", "%s is a triggered passive, not an action" % tag]
	if ability.is_ultimate():
		return ["IllegalAbility", "%s is an ult: it is cast out of turn, never as a turn action" % tag]
	if not actor.asc.can_activate_ability(ability):
		return ["IllegalAbility", "%s cannot activate %s now" % [actor.unit_id, tag]]
	return _target_problem(actor, ability, StringName(str(choice.get("target", ""))))


## Spec item-power: whether `unit` may cast another ult before the next turn starts (ULTS_PER_TURN). Read by
## CombatASC.can_activate_ability, so brains, Auto, the party window and the verifier all see it.
func ult_left(unit: BattleUnit) -> bool:
	return int(_ults_cast.get(unit, 0)) < ULTS_PER_TURN


## Checks an ult cast out of turn (spec ult-interrupts). `party`: the caster must be a party unit (log entries and
## presses), otherwise an enemy (brains). Returns [] when legal, else [reason, detail].
func validate_interrupt(caster: BattleUnit, choice: Dictionary, party: bool) -> Array:
	if caster == null or not caster.alive or caster.is_party() != party:
		return ["ActorMismatch", "%s can't cast an ult now (not a living %s unit)" % [choice.get("unit", ""),
			"party" if party else "enemy"]]
	var tag := StringName(str(choice.get("ability", "")))
	var ability := caster.ability_by_tag(tag)
	if ability == null:
		return ["IllegalAbility", "%s has no ability %s" % [caster.unit_id, tag]]
	if not ability.is_ultimate():
		return ["IllegalAbility", "%s is not an ult (Ability.Type.Ultimate), so it can't interrupt" % tag]
	if not caster.asc.can_activate_ability(ability):
		return ["IllegalAbility", "%s cannot activate %s now" % [caster.unit_id, tag]]
	return _target_problem(caster, ability, StringName(str(choice.get("target", ""))))


func _target_problem(actor: BattleUnit, ability: BattleAbility, target_id: StringName) -> Array:
	var tag := ability.ability_tag
	if ability.needs_target():
		var target := unit_by_id(target_id)
		if target == null or not target_candidates(actor, ability).has(target):
			return ["InvalidTarget", "%s is not a valid target for %s" % [target_id, tag]]
	elif target_id != &"":
		return ["InvalidTarget", "%s takes no target, got %s" % [tag, target_id]]
	return []


## Spec ult-interrupts, retargeting: the unit a single-target ult queued for `wanted` hits now: `wanted` if still
## valid, else the candidate nearest to its slot (ties: the lower slot), else null. Only for abilities that need a target.
func retarget(caster: BattleUnit, ability: BattleAbility, wanted: BattleUnit) -> BattleUnit:
	var candidates := target_candidates(caster, ability)
	if candidates.has(wanted):
		return wanted
	if candidates.is_empty():
		return null
	if wanted == null:
		return candidates[0]
	var best: BattleUnit = null
	for candidate in candidates:  # slot order, so the first of two equally near is the lower slot
		if best == null or absi(candidate.slot - wanted.slot) < absi(best.slot - wanted.slot):
			best = candidate
	return best


## Turns a player's ult press into an interrupt choice at the current window (client side, spec ult-interrupts):
## retargets a lost target, then checks it. Returns {"choice": {...}} or {"problem": [reason, detail]}.
func resolve_press(press: Dictionary) -> Dictionary:
	var unit_id := StringName(str(press.get("unit", "")))
	var caster := unit_by_id(unit_id)
	var choice := {"interrupt": true, "unit": unit_id, "ability": StringName(str(press.get("ability", ""))),
		"target": StringName(str(press.get("target", "")))}
	var ability := caster.ability_by_tag(choice["ability"]) if caster != null else null
	if ability != null and ability.needs_target():
		var target := retarget(caster, ability, unit_by_id(choice["target"]))
		if target == null:
			return {"problem": ["InvalidTarget", "no valid target left for %s" % choice["ability"]]}
		choice["target"] = target.unit_id
	var problem := validate_interrupt(caster, choice, true)
	return {"problem": problem} if not problem.is_empty() else {"choice": choice}


## Spec ult-interrupts, BETWEEN window (after an action, before the next turn or One More): first each living enemy
## in slot order may cast one ult (its brain decides from battle state, so replay re-simulates it; never logged), then
## the controller's party interrupts, one after another, until it has none.
func _ult_window(controller: Object) -> void:
	var enemies: Array[BattleUnit] = []
	for unit in _units:
		if not unit.is_party() and not unit.ultimate_abilities().is_empty():
			enemies.append(unit)
	enemies.sort_custom(func(a: BattleUnit, b: BattleUnit) -> bool: return a.slot < b.slot)  # sort-ok: slot is an int
	for enemy in enemies:
		if not is_running():
			return
		if not enemy.alive:
			continue
		var choice := _brain_of(enemy).choose_interrupt(enemy, self)
		if StringName(str(choice.get("ability", ""))) == &"":
			continue
		var problem := validate_interrupt(enemy, choice, false)
		if not problem.is_empty():
			_fail("enemy brain chose an illegal interrupt: " + problem[1])
			return
		await _interrupt(enemy, choice, controller)
	if not controller.has_method("interrupt"):
		return
	while is_running():
		var choice: Dictionary = controller.interrupt(self)
		if choice.is_empty():
			return
		if not await _party_interrupt(choice, controller):
			return


## A party interrupt from the controller (either window): checked, then cast. False when the battle stopped.
func _party_interrupt(choice: Dictionary, controller: Object) -> bool:
	var caster := unit_by_id(StringName(str(choice.get("unit", ""))))
	var problem := validate_interrupt(caster, choice, true)
	if not problem.is_empty():
		if caster == null or not controller.on_invalid(self, caster, problem[0], problem[1]):
			reject(problem[0], problem[1])
			return false
		return true
	await _interrupt(caster, choice, controller)
	return runner_error == "" and mismatch.is_empty()


## Casts an ult out of turn: no turn number, no turn ticks, no action value change. A break it causes queues a One
## More as any action does. A party cast is logged ("interrupt": true).
func _interrupt(caster: BattleUnit, choice: Dictionary, controller: Object) -> void:
	var ability := caster.ability_by_tag(StringName(str(choice["ability"])))
	var target_id := StringName(str(choice.get("target", "")))
	in_interrupt = true
	interrupt_started.emit(caster.unit_id, ability.ability_tag)
	var activated := await _activate(caster, ability, unit_by_id(target_id))
	if not activated:
		in_interrupt = false
		if caster.is_party():
			reject("IllegalAbility", "%s failed to activate" % ability.ability_tag)
		else:
			_fail("enemy ult %s failed to activate" % ability.ability_tag)
		return
	_ults_cast[caster] = int(_ults_cast.get(caster, 0)) + 1
	caster.asc.send_gameplay_event(EVENT_BATTLE_INTERRUPT, {"source": caster, "target": caster,
		"ability": ability.ability_tag})
	await _drain_triggers()
	await _settle_deaths()
	_check_end()
	await _play_aftermath()
	in_interrupt = false
	if caster.is_party() and runner_error == "" and mismatch.is_empty():
		controller.after_interrupt(self, caster, {"ability": ability.ability_tag, "target": target_id})
	if runner_error == "" and mismatch.is_empty():
		_trace_point("interrupt", caster.unit_id, {"ability": ability.ability_tag, "target": target_id})


## A dev decision (spec dev-tools 3.6): its GameplayEffect on the chosen living units through GAS, then the usual
## trigger, death and end handling. Logged as an ordinary action entry ({"ability": Dev.*, "target": targets}); it
## doesn't use up the actor's turn.
func _apply_dev(actor: BattleUnit, choice: Dictionary, controller: Object) -> void:
	var targets := str(choice.get("targets", "enemies"))
	var ids: Array[StringName] = []
	for unit in _units:
		if not unit.alive:
			continue
		if (targets == "enemies" and not unit.is_party()) or (targets == "party" and unit.is_party()) \
				or (targets.is_valid_int() and unit.unit_id == StringName("P" + targets)):
			ids.append(unit.unit_id)
	if choice.get("effect") is GameplayEffect:
		apply_to_units(choice["effect"], ids)
		await _settle_deaths()
	await _drain_triggers()
	await _settle_deaths()
	_check_end()
	controller.after_party_turn(self, actor, {"ability": StringName(str(choice["dev"])), "target": StringName(targets)})
	_trace_point("dev", actor.unit_id, {"ability": StringName(str(choice["dev"])), "target": StringName(targets)})


## Applies one execution-table row (called by BattleAbility for each entry of its execution sequence).
func resolve_execution(unit: BattleUnit, ability: BattleAbility, row: ExecutionRow, action: Dictionary) -> void:
	if row == null or row.effect == null:
		_fail("%s: execution row missing or without effect" % ability.ability_tag)
		return
	var primary: BattleUnit = action["primary"]
	var all_targets: Array[BattleUnit] = action["targets"]
	if row.aim != ExecutionRow.Aim.ABILITY:  # spec descent-lifebinder D5: the row's own list, built now
		var aimed := _aimed_targets(unit, row.aim)
		primary = aimed["primary"]
		all_targets = aimed["targets"]
	var hit: Array[BattleUnit] = []
	match row.targets:
		ExecutionRow.Targets.PRIMARY:
			var first: BattleUnit = primary if primary != null else (all_targets[0] if not all_targets.is_empty() else null)
			if first != null:
				hit.append(first)
		ExecutionRow.Targets.ADJACENT:
			for target in all_targets:
				if target != primary:
					hit.append(target)
		ExecutionRow.Targets.RANDOM:  # spec second-pack: one draw per row, only when some target is up
			var pool: Array[BattleUnit] = []
			for target in all_targets:
				if target.is_up():
					pool.append(target)
			if not pool.is_empty():  # review fix: field mode never draws from the battle RNG (the first unit that is up)
				hit.append(pool[0] if field_mode else pool[rng.randi_range(0, pool.size() - 1)])
		_:
			hit = all_targets.duplicate()
	var hit_ids: Array[StringName] = []
	var event: Variant = action.get("event")
	var effect := row.effect_for(event)
	var echo_scale := int(action.get("echo_scale", 0))  # spec item-power K7
	for target in hit:
		if ability.targets_dead() and row.aim == ExecutionRow.Aim.ABILITY:
			if target.alive:
				continue
		elif not target.is_up() and not _dying.has(target):
			continue
		var hp_before := target.stat(BattleUnit.HP)
		var shield_before := target.stat(SHIELD) if target.asc.has_attribute(SHIELD) else 0
		var toughness_before := target.stat(TOUGHNESS)
		# One spec per target: turn-based effects keep their spec, so sharing one would share the countdown.
		var context := GameplayEffectContext.new(unit, unit)
		context.target_data.append_node(target)
		var spec := GameplayEffectSpec.new(effect, context, ability.ability_level)
		row.apply_override(spec, event, echo_scale)
		var spread_turns := 0
		if row.event_effect:
			ExecutionRow.copy_event_values(spec, event)
			# Spec item-power: a DoT without a stack limit spreads one turn shorter than it came, so it can't multiply without end.
			spread_turns = ExecutionRow.spread_turns(spec, event)
			if spread_turns < 0:
				continue
		if echo_scale > 0:
			ExecutionRow.scale_modifiers(spec, echo_scale)
		if ability.is_follow_up() or echo_scale > 0:
			spec.inject_tag(HIT_FOLLOW_UP)
		if echo_scale > 0:
			spec.inject_tag(HIT_ECHO)
		if event is Dictionary and event.get("meter", false):
			spec.inject_tag(HIT_METER)  # spec second-pack B3: what a meter fires never fills a meter
		elif action.get("echo") is BattleAbility and (action["echo"] as BattleAbility).is_meter():
			spec.inject_tag(HIT_METER)  # spec descent-lifebinder review: nor does an echo of it (Twin Blades repeating Bloom)
		hit_ids.append(target.unit_id)
		if row.aim != ExecutionRow.Aim.ABILITY and target.side != unit.side:
			# Spec descent-lifebinder review: the enemies a row's own aim struck, so a self-cast follow-up's Event.Attack.FollowUp
			# can name them (Alpha's Mark spares the Lash's enemy).
			var struck: Array[BattleUnit] = action.get_or_add("struck", [] as Array[BattleUnit])
			if not struck.has(target):
				struck.append(target)
		if not _status_lands(unit, target, row, effect):
			continue
		_extend_debuff(unit, spec)
		if spread_turns > 0:
			spec.remaining_turns = spread_turns
		if not field_mode and not _bleed_has_room(unit, target, effect):
			_refresh_bleed(target, spec.remaining_turns)  # review fix: at the cap it still refreshes, without a stack
			continue
		_row_targets[target.unit_id] = int(_row_targets.get(target.unit_id, 0)) + 1
		var landed := unit.asc.apply_effect_spec_to_target(spec, target.asc)
		_row_targets[target.unit_id] -= 1
		if _row_targets[target.unit_id] <= 0:
			_row_targets.erase(target.unit_id)
		# Spec content-pass H6: a landed row with a delay moves the target's action value (negative = advance).
		if landed != null and row.delay_x100 != 0 and not field_mode and target.is_up():
			var moved := Fixed.pct(row.delay_x100, echo_scale) if echo_scale > 0 else row.delay_x100
			turn_manager.delay(target, moved)
			action_delayed.emit(target.unit_id, moved)
		# A break needs the target to survive the hit (a killing blow is just a kill). Party units never break (H7).
		if toughness_before > 0 and target.stat(TOUGHNESS) <= 0 and target.stat(BattleUnit.HP) > 0 \
				and not target.asc.has_tag_exact(BROKEN_TAG) and not field_mode and not target.is_party():
			_break(target, unit)
			spec.inject_tag(HIT_BREAK)
		if target.is_party() and not unit.is_party() and spec.dynamic_tags.has(HIT_WEAKNESS) \
				and target.stat(BattleUnit.HP) > 0 and not target.asc.has_tag_exact(DOWNED_TAG) and not field_mode:
			_down(target, unit)
		var damage := hp_before - target.stat(BattleUnit.HP)
		if shield_before > 0 and not spec.dynamic_tags.has(HIT_DRAINED):
			damage += shield_before - target.stat(SHIELD)  # review fix: what a shield soaked is still the hit's damage
		if spec.dynamic_tags.has(HIT_DRAINED):
			_send_drain_events(unit, target, -damage, row, spec)
		elif damage > 0:
			_send_damage_events(unit, target, damage, row, spec)
			_after_hit(unit, target, damage, spec.dynamic_tags.has(HIT_METER), spec.dynamic_tags.has(HIT_FOLLOW_UP))
	execution_resolved.emit(unit.unit_id, row.id, hit_ids)
	if schema_version >= 2:
		_check_revives()


## Spec content-pass H2 / D13: whether a row's status lands on `target`. A row without a chance, or with 100% or more,
## always lands and draws nothing; below 100% it takes one battle-RNG roll. An effect whose application_query refuses
## the target (immunity) draws nothing either (GodotGAS then refuses it). A miss sends Event.Status.Resisted to both units.
func _status_lands(source: BattleUnit, target: BattleUnit, row: ExecutionRow, applied: GameplayEffect = null) -> bool:
	var effect := applied if applied != null else row.effect  # an event_effect row applies the event's effect
	# Field mode never rolls: run-level randomness comes from RunSeeds streams only (client-godot/CLAUDE.md 3).
	if row.chance_x100 <= 0 or row.chance_x100 >= Fixed.ONE_HUNDRED_PERCENT or field_mode:
		return true
	if effect.application_query != null and not effect.application_query.matches(target.asc):
		return true
	if rng.randi_range(0, 9999) < row.chance_x100:
		return true
	var payload := {"source": source, "target": target, "row": row.id, "tags": row.tags,
		"effect": effect.resource_path}
	source.asc.send_gameplay_event(EVENT_STATUS_RESISTED, payload)
	if target != source:
		target.asc.send_gameplay_event(EVENT_STATUS_RESISTED, payload)
	status_resisted.emit(source.unit_id, target.unit_id, effect.resource_path)
	return false


## Spec content-pass H8: a turn-based debuff applied by a row lasts the source's debuff_turns more turns (whole turns
## only). Set on the spec before it lands, so a GodotGAS refresh copies the longer count.
@warning_ignore("integer_division")
func _extend_debuff(source: BattleUnit, spec: GameplayEffectSpec) -> void:
	if field_mode or spec.effect_def.policy != GameplayEffect.DurationPolicy.TURN_BASED \
			or not ExecutionRow.is_debuff(spec.effect_def):
		return
	var extra := source.stat(DEBUFF_TURNS) / 100
	if spec.effect_def.granted_tags.has(BLEED_TAG):
		extra += source.stat(BLEED_TURNS) / 100  # spec second-pack (Barbed Lancet)
	if extra > 0:
		spec.remaining_turns += extra


## Spec content-pass 2.4: a drained hit healed its target by `amount`. Only Event.Damage.Dealt.Drained (source) and
## Event.Damage.Taken.Drained (target): the plain Dealt/Taken events need damage, so "when hit" passives stay silent.
func _send_drain_events(source: BattleUnit, target: BattleUnit, amount: int, row: ExecutionRow,
		spec: GameplayEffectSpec) -> void:
	var payload := {"source": source, "target": target, "amount": amount, "row": row.id, "tags": row.tags,
		"hit_tags": Battle.hit_tags_of(spec)}
	source.asc.send_gameplay_event(StringName("%s.Drained" % EVENT_DAMAGE_DEALT), payload)
	target.asc.send_gameplay_event(StringName("%s.Drained" % EVENT_DAMAGE_TAKEN), payload)
	var tags: Array[StringName] = [HIT_DRAINED]
	for damage_type in row.damage_types():
		tags.append(StringName(DAMAGE_TYPE_PREFIX + damage_type))
	damage_drained.emit(source.unit_id, target.unit_id, amount, tags)


## Event.Damage.Dealt (source) and Event.Damage.Taken (target), plus .<X> for each Damage.Type.<X> row tag, then
## .<X> for each Hit.<X> tag on the spec (sorted), then (a breaking hit) .Break.<X> per damage type. Only queues
## triggers; they run when the battle drains the queue.
func _send_damage_events(source: BattleUnit, target: BattleUnit, damage: int, row: ExecutionRow,
		spec: GameplayEffectSpec) -> void:
	var hit_tags := Battle.hit_tags_of(spec)
	var payload := {"source": source, "target": target, "amount": damage, "row": row.id, "tags": row.tags,
		"hit_tags": hit_tags}
	source.asc.send_gameplay_event(EVENT_DAMAGE_DEALT, payload)
	target.asc.send_gameplay_event(EVENT_DAMAGE_TAKEN, payload)
	if source.side != target.side:
		# Spec item-power K1. Only a hit from the other side: an HP cost never sets off an ally's counter.
		_send_to_allies(target, EVENT_ALLY_DAMAGE_TAKEN, payload)
	for tag in row.tags:
		if String(tag).begins_with(DAMAGE_TYPE_PREFIX):
			var damage_type := String(tag).trim_prefix(DAMAGE_TYPE_PREFIX)
			source.asc.send_gameplay_event(StringName("%s.%s" % [EVENT_DAMAGE_DEALT, damage_type]), payload)
			target.asc.send_gameplay_event(StringName("%s.%s" % [EVENT_DAMAGE_TAKEN, damage_type]), payload)
	for tag in hit_tags:
		var hit_kind := String(tag).trim_prefix(HIT_TAG_PREFIX)
		source.asc.send_gameplay_event(StringName("%s.%s" % [EVENT_DAMAGE_DEALT, hit_kind]), payload)
		target.asc.send_gameplay_event(StringName("%s.%s" % [EVENT_DAMAGE_TAKEN, hit_kind]), payload)
	# Spec content-pass H4: per-type break effects listen to Event.Damage.Dealt.Break.<DamageType>.
	if hit_tags.has(HIT_BREAK):
		for damage_type in row.damage_types():
			source.asc.send_gameplay_event(StringName("%s.Break.%s" % [EVENT_DAMAGE_DEALT, damage_type]), payload)
			target.asc.send_gameplay_event(StringName("%s.Break.%s" % [EVENT_DAMAGE_TAKEN, damage_type]), payload)
	var signal_tags: Array[StringName] = []
	signal_tags.assign(hit_tags)
	for damage_type in row.damage_types():
		signal_tags.append(StringName(DAMAGE_TYPE_PREFIX + damage_type))
	damage_dealt.emit(source.unit_id, target.unit_id, damage, signal_tags)


## Spec second-pack B7 then B6, after a damaging hit (never a DoT tick, never an HP cost; those are not executions): the source
## heals its `lifesteal` share of the damage through the rules' lifesteal effect, then, with `bleed_chance` above 0, one roll on
## the battle RNG applies one Bleed stack to the target as the source's own DoT (no roll against a target its query refuses). Nothing happens (and nothing is drawn) for a unit
## without the attributes, so battles without them are unchanged.
func _after_hit(source: BattleUnit, target: BattleUnit, damage: int, meter_hit: bool = false, follow_up_hit: bool = false) -> void:
	if field_mode or rules == null:
		return
	var share := source.stat(LIFESTEAL)
	if target.asc.has_tag(BLEED_TAG):
		share += source.stat(BLEED_LIFESTEAL)  # spec second-pack (Crimson Letting): hits on a Bleeding enemy heal more
	if rules.lifesteal_effect != null and share > 0 and source.is_up():
		var heal := Fixed.pct(damage, share)
		var missing := source.stat(BattleUnit.MAX_HP) - source.stat(BattleUnit.HP)
		_overheal(source, _lifesteal_restores(source, heal) - missing)  # review fix: what the heal really restores
		if heal > 0:
			var heal_spec := GameplayEffectSpec.new(rules.lifesteal_effect, GameplayEffectContext.new(source, source),
				source.effect_level)
			heal_spec.set_set_by_caller_magnitude(ExecutionRow.EVENT_AMOUNT_TAG, float(heal))
			if meter_hit:
				heal_spec.inject_tag(HIT_METER)  # a meter's hit heals like a meter: it never fills a meter
			if follow_up_hit:
				heal_spec.inject_tag(HIT_FOLLOW_UP)  # a follow-up's heal feeds no follow-up (Thorned Rose)
			source.asc.apply_effect_spec(heal_spec)
	var chance := source.stat(BLEED_CHANCE)
	if rules.bleed_effect != null and chance > 0 and target.is_up():
		var query := rules.bleed_effect.application_query
		if query != null and not query.matches(target.asc):
			return  # a target that refuses Bleed draws nothing, as a status row's (_status_lands)
		if chance < Fixed.ONE_HUNDRED_PERCENT and rng.randi_range(0, 9999) >= chance:
			return
		var context := GameplayEffectContext.new(source, source)
		context.target_data.append_node(target)
		var bleed := GameplayEffectSpec.new(rules.bleed_effect, context, source.effect_level)
		_extend_debuff(source, bleed)
		if _bleed_has_room(source, target, rules.bleed_effect):
			source.asc.apply_effect_spec_to_target(bleed, target.asc)
		else:
			_refresh_bleed(target, bleed.remaining_turns)


## What the rules' lifesteal effect restores on `source` for an amount `heal` (×100): each of its execution calcs that offers
## amount_for (the content's ExecCalcEventAmount: heal_taken) scales it, the way cost_of reads a cost. None: `heal` as is.
func _lifesteal_restores(source: BattleUnit, heal: int) -> int:
	for execution in rules.lifesteal_effect.executions:
		if execution != null and execution.has_method("amount_for"):
			heal = int(execution.amount_for(heal, source.asc, source.asc))
	return heal


## Spec second-pack (Velvet Fangs): lifesteal past full HP becomes shield, up to the source's overheal_shield share of its
## max HP in all, through the rules' overheal effect (an instant +amount to `shield`).
func _overheal(source: BattleUnit, excess: int) -> void:
	var cap := Fixed.pct(source.stat(BattleUnit.MAX_HP), source.stat(OVERHEAL_SHIELD))
	if excess <= 0 or cap <= 0 or rules.overheal_effect == null or not source.asc.has_attribute(SHIELD):
		return
	var amount := mini(excess, cap - source.stat(SHIELD))
	if amount <= 0:
		return
	var spec := GameplayEffectSpec.new(rules.overheal_effect, GameplayEffectContext.new(source, source), source.effect_level)
	spec.set_set_by_caller_magnitude(ExecutionRow.EVENT_AMOUNT_TAG, float(amount))
	source.asc.apply_effect_spec(spec)


## Spec second-pack (Clotted Phial): Bleed holds the rules' bleed_stacks plus the source's bleed_stacks on one target, counted
## over every effect that grants Bleed. Rules without bleed_stacks (0) leave it to the effects' own max_stacks.
func _bleed_has_room(source: BattleUnit, target: BattleUnit, effect: GameplayEffect) -> bool:
	if rules == null or rules.bleed_stacks <= 0 or effect == null or not effect.granted_tags.has(BLEED_TAG):
		return true
	var held := 0
	for active_effect in target.asc._active_effects:
		if active_effect.get_effect_def().granted_tags.has(BLEED_TAG):
			held += active_effect.stack_count
	return held < rules.bleed_stacks + source.stat(BLEED_STACKS) / 100


## Review fix: a Bleed refused at the stack cap still refreshes, as a REFRESH_DURATION effect would: every active Bleed on
## `target` (whatever effect granted it, as the cap counts them all) keeps at least `turns` turns left. No stack is added.
func _refresh_bleed(target: BattleUnit, turns: int) -> void:
	for active_effect in target.asc._active_effects:
		if active_effect.get_effect_def().granted_tags.has(BLEED_TAG) and active_effect.spec.remaining_turns < turns:
			active_effect.spec.remaining_turns = turns


## Spec second-pack B1: `unit` paid `amount` HP for an ability: Event.Cost.Hp to it, Event.Ally.Cost.Hp to its living allies.
func on_hp_cost(unit: BattleUnit, amount: int) -> void:
	if field_mode or not _started:
		return
	var payload := {"source": unit, "target": unit, "amount": amount}
	unit.asc.send_gameplay_event(EVENT_COST_HP, payload)
	_send_to_allies(unit, EVENT_ALLY_COST_HP, payload)


## Spec item-power K1: sends an event about `unit` to every other living unit on its side, in slot order.
func _send_to_allies(unit: BattleUnit, event_tag: StringName, payload: Dictionary) -> void:
	var allies: Array[BattleUnit] = []
	for other in _units:
		if other != unit and is_instance_valid(other) and other.alive and other.side == unit.side:
			allies.append(other)
	allies.sort_custom(func(a: BattleUnit, b: BattleUnit) -> bool: return a.slot < b.slot)  # sort-ok: slot is an int
	for ally in allies:
		ally.asc.send_gameplay_event(event_tag, payload)


## Spec overtime-all: the overtime clock of every battle (BattleRules). From battle turn `rules.overtime_turn` on, an enemy
## gets `overtime_effect` at each of its turn starts and a party unit `overtime_party_effect` at each of its own (D1: the
## pace does not depend on how many enemies there are). Each unit is its own instigator; no rules or turn 0 = no clock.
func _overtime(actor: BattleUnit) -> void:
	# is_up: a unit its own turn-start ticks just took to 0 HP (deaths settle after) gets no stack.
	if rules == null or rules.overtime_turn <= 0 or turn < rules.overtime_turn or not actor.is_up():
		return
	var effect: GameplayEffect = rules.overtime_party_effect if actor.is_party() else rules.overtime_effect
	if effect == null:
		return
	actor.asc.apply_gameplay_effect(effect, actor.asc, 1 if actor.is_party() else actor.effect_level)
	BattleLog.line(self, "%s is in overtime" % actor.unit_id)


## Spec item-power K2: one stack of a DoT took HP from `unit`. The unit that applied it (its spec's instigator, while alive)
## gets Event.Damage.Dealt.Dot, the ticked unit Event.Damage.Taken.Dot; HP a unit's own side costs it sends neither.
func _on_stack_damaged(spec: GameplayEffectSpec, amount: int, unit: BattleUnit) -> void:
	var source: BattleUnit = spec.context.instigator as BattleUnit if spec.context != null else null
	if field_mode or source == null or source.side == unit.side:
		return
	# Spec overtime-all: the overtime clock is no DoT anyone deals: each unit applies it to itself (own side, returned above).
	# The same effect file applied by an enemy's ability is an ordinary DoT.
	var payload := {"source": source, "target": unit, "amount": amount, "effect": spec.effect_def, "spec": spec,
		"turns": spec.remaining_turns - 1}  # the turns left after this tick (the countdown follows it)
	if source.alive:
		source.asc.send_gameplay_event(EVENT_DOT_DEALT, payload)
	unit.asc.send_gameplay_event(EVENT_DOT_TAKEN, payload)


## The spec's Hit.* tags in sorted order (the order their events are sent in).
static func hit_tags_of(spec: GameplayEffectSpec) -> Array[StringName]:
	var result: Array[StringName] = []
	for tag in spec.dynamic_tags:
		if String(tag).begins_with(HIT_TAG_PREFIX):
			result.append(tag)
	result.sort_custom(func(a: StringName, b: StringName) -> bool: return String(a) < String(b))
	return result


## Spec atomic-battles: one trace point (kind start, turn, extra, interrupt, dev or end), only when a trace is attached.
## A hashing error there is a runner error, as it would be at the final hash.
func _trace_point(kind: String, actor: StringName = &"", action: Dictionary = {}) -> void:
	if trace == null:
		return
	var problem := trace.point(self, kind, actor, StringName(str(action.get("ability", ""))),
		StringName(str(action.get("target", ""))))
	if problem != "":
		_fail(problem)


## State hash v1 of the current state. Sets runner_error when the state can't be hashed.
func state_hash() -> String:
	var result := StateHasher.compute(self)
	if result["error"] != "":
		_fail(result["error"])
	return result["hash"]


## An enemy's brain: its encounter slot's override, else its definition's, else the default (spec playable-demo 3.7).
static func _brain_of(unit: BattleUnit) -> EnemyBrain:
	if unit.brain_override != null:
		return unit.brain_override
	return unit.definition.brain if unit.definition.brain != null else EnemyBrain.new()


func _take_action(actor: BattleUnit, controller: Object) -> Dictionary:
	var choice: Dictionary
	if actor.is_party():
		while true:
			choice = await controller.choose(self, actor)
			if not is_running():
				return {}
			# Spec ult-interrupts, DECISION window: any living party member's ult fires now; the turn isn't spent.
			if bool(choice.get("interrupt", false)):
				if not await _party_interrupt(choice, controller):
					return {}
				if not is_running() or not actor.alive:
					return {}
				continue
			if choice.has("dev") and allow_dev:
				await _apply_dev(actor, choice, controller)
				if not is_running():
					return {}
				continue
			var problem := validate_action(actor, choice)
			if problem.is_empty():
				break
			if not controller.on_invalid(self, actor, problem[0], problem[1]):
				reject(problem[0], problem[1])
				return {}
	else:
		choice = _brain_of(actor).choose(actor, self)
		if StringName(str(choice.get("ability", ""))) == &"":
			return {}
		var problem := validate_action(actor, choice)
		if not problem.is_empty():
			_fail("enemy brain chose an illegal action: " + problem[1])
			return {}

	var ability := actor.ability_by_tag(StringName(str(choice["ability"])))
	var target_id := StringName(str(choice.get("target", "")))
	var activated := await _activate(actor, ability, unit_by_id(target_id))
	if not activated:
		if actor.is_party():
			reject("IllegalAbility", "%s failed to activate" % ability.ability_tag)
		else:
			_fail("enemy ability %s failed to activate" % ability.ability_tag)
		return {}
	return {"ability": ability.ability_tag, "target": target_id}


## Activates an action ability. A usable item's ability works once per battle: afterwards it is revoked and recorded
## in used_items, so the game can consume the item or start its cooldown.
func _activate(actor: BattleUnit, ability: BattleAbility, target: BattleUnit) -> bool:
	var tag := ability.ability_tag
	var payload := _expand_targets(actor, ability, target)
	payload["battle"] = self
	payload["unit"] = actor
	# Before activation, so the feed's "X used Y" comes before the hits it causes (activation awaits the animation).
	if actor.asc.can_activate_ability(ability):
		ability_activated.emit(actor.unit_id, tag, target.unit_id if target != null else &"")
	var activated: bool = await ability.try_activate(payload)
	BattleLog.line(self, "%s %s -> %s%s" % [actor.unit_id, tag, target.unit_id if target != null else "-",
		"" if activated else " (refused)"])
	if activated and not field_mode:
		# Spec item-power: "primary" and "targets" say what the ability was aimed at (K7's echo, "every other enemy" procs).
		var hit := _named_targets(ability, payload)
		var used := {"source": actor, "target": actor, "ability": tag, "primary": hit["primary"], "targets": hit["targets"]}
		actor.asc.send_gameplay_event(EVENT_ABILITY_USED, used)
		# Spec content-pass H4: Event.Ability.Used.<X> per Ability.Type.<X> asset tag (sorted), e.g. Used.Ultimate.
		var types: Array[String] = []
		for asset_tag in ability.asset_tags:
			if String(asset_tag).begins_with(ABILITY_TYPE_PREFIX):
				types.append(String(asset_tag).trim_prefix(ABILITY_TYPE_PREFIX))
		types.sort()
		for type in types:
			actor.asc.send_gameplay_event(StringName("%s.%s" % [EVENT_ABILITY_USED, type]), used)
			if type == "Ultimate":
				_send_to_allies(actor, EVENT_ALLY_ULTIMATE, used)
		if _is_skill(actor, ability) and not types.has("Skill"):
			actor.asc.send_gameplay_event(EVENT_SKILL_USED, used)
	if activated and actor.item_abilities.has(tag):
		used_items.append({"unit": actor.unit_id, "item": actor.item_abilities[tag]})
		actor.item_abilities.erase(tag)
		actor.revoke_ability(ability)
	return activated


## Spec item-power: a skill is an action with a cost that is neither a basic attack, an ult nor an item's use ability.
static func _is_skill(actor: BattleUnit, ability: BattleAbility) -> bool:
	return ability.cost_effect != null and not ability.is_triggered() and not ability.is_ultimate() \
		and not ability.asset_tags.has(BattleAbility.BASIC_TAG) and not actor.item_abilities.has(ability.ability_tag)


## Field mode: applies one effect to each listed unit (event outcomes such as heals or revives), then settles deaths
## and revives. Effects come from content .tres files, never built in code.
func apply_to_units(effect: GameplayEffect, unit_ids: Array[StringName]) -> void:
	_field_cues(true)
	for id in unit_ids:
		var unit := unit_by_id(id)
		if unit != null:
			unit.asc.apply_gameplay_effect(effect, unit.asc, unit.effect_level)
	_check_revives()
	if field_mode:
		_check_deaths()  # in a battle the caller settles deaths, saves included (spec item-power K5)
	_field_cues(false)


## Playtest-fixes B22: a field battle's cues are open only while it carries out an explicit action (perform, apply_to_units),
## so a heal on the map still shows and the bookkeeping around it does not. Fights are untouched.
func _field_cues(open: bool) -> void:
	if not field_mode:
		return
	for unit in _units:
		unit.asc.cues_closed = not open


## Field mode: one out-of-battle action (spec game-skeleton 3.4). Returns [] on success, else [reason, detail].
## Only ally targeting works in the field; the actor must be alive.
func perform(actor_id: StringName, ability_tag: StringName, target_id: StringName = &"") -> Array:
	var actor := unit_by_id(actor_id)
	if actor == null or not actor.alive:
		return ["DeadActor", "%s can't act" % actor_id]
	var ability := actor.ability_by_tag(ability_tag)
	if ability != null and ability.targets_enemies():
		return ["InvalidTarget", "%s targets enemies; there are none outside battle" % ability_tag]
	var problem := validate_action(actor, {"ability": ability_tag, "target": target_id})
	if not problem.is_empty():
		return problem
	_field_cues(true)
	var activated := await _activate(actor, ability, unit_by_id(target_id))
	if not activated:
		_field_cues(false)
		return ["IllegalAbility", "%s failed to activate" % ability_tag]
	await _drain_triggers()
	_check_revives()
	_check_deaths()
	_field_cues(false)
	return []


## Expands the primary target into the full target list, in canonical slot order (spec "Targeting").
## Spec item-power K4: a RANDOM_* target is drawn here, one draw per activation; `event` (a trigger's payload) says which
## enemy the *_OTHER_* modes spare.
func _expand_targets(actor: BattleUnit, ability: BattleAbility, target: BattleUnit, event: Variant = null) -> Dictionary:
	var targets: Array[BattleUnit] = []
	var primary: BattleUnit = null
	match ability.targeting:
		BattleAbility.Targeting.SINGLE_ENEMY, BattleAbility.Targeting.SINGLE_ALLY, BattleAbility.Targeting.SINGLE_DEAD_ALLY:
			primary = target
			targets.append(target)
		BattleAbility.Targeting.ALL_DEAD_ALLIES:
			targets = target_candidates(actor, ability)
		BattleAbility.Targeting.BLAST_ENEMY:
			primary = target
			for candidate in _side_candidates(actor, ability):
				if absi(candidate.slot - target.slot) <= 1:
					targets.append(candidate)
		BattleAbility.Targeting.ALL_ENEMIES, BattleAbility.Targeting.ALL_ALLIES:
			targets = target_candidates(actor, ability)
		BattleAbility.Targeting.SELF:
			primary = actor
			targets.append(actor)
		BattleAbility.Targeting.RANDOM_ENEMY, BattleAbility.Targeting.RANDOM_OTHER_ENEMY:
			var pool := _own_target_pool(actor, ability, event)
			if not pool.is_empty():
				primary = pool[rng.randi_range(0, pool.size() - 1)]
				targets.append(primary)
		BattleAbility.Targeting.OTHER_ENEMIES:
			targets = _own_target_pool(actor, ability, event)
		BattleAbility.Targeting.LOWEST_ALLY:  # spec second-pack: no draw; the pool is in slot order, so a tie goes to the lowest slot
			for candidate in _own_target_pool(actor, ability, event):
				if primary == null or _hp_share(candidate) < _hp_share(primary):
					primary = candidate
			if primary != null:
				targets.append(primary)
	return {"primary": primary, "targets": targets}


## Spec descent-lifebinder D5: the list a row with an aim works on, by the rules of the ability targeting of that name:
## {"primary", "targets"}. ALL_ALLIES / ALL_ENEMIES: every living unit of that side in slot order (as target_candidates);
## RANDOM_ENEMY: one opposing unit that is up, drawn on the battle RNG (field mode: the first, no draw); LOWEST_ALLY: the
## living ally that is up with the lowest HP share, ties to the lowest slot; SELF: the caster.
func _aimed_targets(actor: BattleUnit, aim: int) -> Dictionary:
	var primary: BattleUnit = null
	var targets: Array[BattleUnit] = []
	if aim == ExecutionRow.Aim.SELF:
		primary = actor
		targets.append(actor)
		return {"primary": primary, "targets": targets}
	var opposing := aim in [ExecutionRow.Aim.ALL_ENEMIES, ExecutionRow.Aim.RANDOM_ENEMY]
	var side: Array[BattleUnit] = []
	for unit in _units:
		if unit.alive and (unit.side != actor.side) == opposing:
			side.append(unit)
	side.sort_custom(func(a: BattleUnit, b: BattleUnit) -> bool: return a.slot < b.slot)  # sort-ok: slot is an int
	match aim:
		ExecutionRow.Aim.ALL_ALLIES, ExecutionRow.Aim.ALL_ENEMIES:
			targets = side
		ExecutionRow.Aim.RANDOM_ENEMY:
			var pool := side.filter(func(unit: BattleUnit) -> bool: return unit.is_up())
			if not pool.is_empty():
				primary = pool[0] if field_mode else pool[rng.randi_range(0, pool.size() - 1)]
				targets.append(primary)
		ExecutionRow.Aim.LOWEST_ALLY:
			for candidate in side:
				if candidate.is_up() and (primary == null or _hp_share(candidate) < _hp_share(primary)):
					primary = candidate
			if primary != null:
				targets.append(primary)
	return {"primary": primary, "targets": targets}


## The ally a LOWEST_ALLY row of `actor` would land on now (no draw), or null; for readers such as AutoPolicy's heal choice.
func lowest_ally(actor: BattleUnit) -> BattleUnit:
	return _aimed_targets(actor, ExecutionRow.Aim.LOWEST_ALLY)["primary"]


## HP as a share of max HP, ×100 percent (0 for a unit without max HP).
@warning_ignore("integer_division")
static func _hp_share(unit: BattleUnit) -> int:
	var most := unit.stat(BattleUnit.MAX_HP)
	return unit.stat(BattleUnit.HP) * Fixed.ONE_HUNDRED_PERCENT / most if most > 0 else 0


## Spec item-power K4: the opposing units that are up, in slot order, without the one the event is about for the *_OTHER_*
## modes.
func _own_target_pool(actor: BattleUnit, ability: BattleAbility, event: Variant) -> Array[BattleUnit]:
	var spared: BattleUnit = _event_subject(actor, event) if ability.spares_event_target() else null
	var pool: Array[BattleUnit] = []
	for candidate in _side_candidates(actor, ability):
		if candidate.is_up() and candidate != spared:
			pool.append(candidate)
	return pool


## The other unit an event is about, from `unit`'s side: what an ability was aimed at (Event.Ability.Used.*), else the hit or
## hitting unit.
static func _event_subject(unit: BattleUnit, event: Variant) -> BattleUnit:
	if event is Dictionary:
		if event.get("primary") != null:
			return event["primary"]
		return event.get("target") if event.get("source") == unit else event.get("source")
	if event is GameplayEffectSpec and event.context != null:
		return event.context.instigator as BattleUnit
	return null


## `effect_level` -1: the same as `level` (spec skill-points D21; enemies pass 1).
func _add_unit(id: StringName, side: BattleUnit.Side, slot: int, definition: UnitDefinition, level: int,
		kit: Dictionary = {}, effect_level: int = -1) -> void:
	_units.append(BattleUnit.create(self, id, side, slot, definition, level, kit, effect_level))


func _unit_problem(unit: BattleUnit) -> String:
	for attribute_name in [BattleUnit.HP, BattleUnit.SPD]:
		if not unit.asc.has_attribute(attribute_name):
			return "%s (%s) has no %s attribute" % [unit.unit_id, unit.definition.id, attribute_name]
	var spd_problem := TurnManager.spd_problem(unit)
	if spd_problem != "":
		return spd_problem
	for ability in unit.abilities():
		var problems := ExecutionReader.validate(ability)
		if not problems.is_empty():
			return "; ".join(problems)
	return ""


## Spec item-power K5, at the start of the death check: each unit at 0 HP that listens to Event.Unit.Dying gets it, in unit
## order, and only the triggers this queues run (what was already waiting keeps waiting). A unit they bring back above 0 HP
## is not marked dead below. Repeats for units a save's own triggers bring down; each unit is asked once per check.
func _settle_deaths() -> void:
	if schema_version >= 2 and not field_mode:
		var asked: Array[BattleUnit] = []
		while is_running():
			var dying: Array[BattleUnit] = []
			for unit in _units:
				if unit.alive and unit.stat(BattleUnit.HP) <= 0 and not asked.has(unit) and unit.listens_to(EVENT_UNIT_DYING):
					dying.append(unit)
			if dying.is_empty():
				break
			asked.append_array(dying)
			var waiting := triggers
			triggers = TriggerQueue.new()
			_dying = dying
			for unit in dying:
				unit.asc.send_gameplay_event(EVENT_UNIT_DYING, {"source": unit, "target": unit, "instigator": _killer_of(unit),
					"cause": unit.last_hit_cause.duplicate()})
			await _drain_triggers()
			_dying = []
			triggers = waiting
	_check_deaths()


## Spec item-power D22: what the deaths of an action set off (Event.Unit.Killed, Event.Unit.Died, a phase) plays at once, before
## the next actor is chosen: an action advance on a kill (Reaper's Mark) counts for that choice, on the killer's fresh cycle.
## What it kills settles too, at most TriggerQueue.MAX_DEPTH times; anything left waits for the next drain.
func _play_aftermath() -> void:
	for round_number in TriggerQueue.MAX_DEPTH:
		if not is_running() or triggers.is_empty():
			return
		await _drain_triggers()
		await _settle_deaths()
		_check_end()


## Step 7: units at or below 0 HP die and leave the turn queue. v1: their ASC is cleaned up (slice 1). v2: they keep
## their node and ASC so they can be revived (spec game-skeleton 3.4), and every living unit gets Event.Unit.Died.
func _check_deaths() -> void:
	if schema_version >= 2:
		_check_revives()
	var died: Array[BattleUnit] = []
	for unit in _units:
		if unit.alive and unit.stat(BattleUnit.HP) <= 0:
			unit.alive = false
			turn_manager.remove(unit)
			if schema_version >= 2:
				_lay_down(unit)
			else:
				unit.asc.cleanup()
			unit_died.emit(unit.unit_id)
			died.append(unit)
	if schema_version >= 2:
		for dead in died:
			var killer := _killer_of(dead)
			if BattleLog.enabled:
				BattleLog.line(self, "%s died (killer %s, cause %s)" % [dead.unit_id, killer.unit_id if killer != null else "none",
					",".join(dead.last_hit_cause.map(func(tag: StringName) -> String: return String(tag)))])
			for unit in _units:
				if unit.alive:
					unit.asc.send_gameplay_event(EVENT_UNIT_DIED, {"source": dead, "target": dead, "instigator": killer,
						"cause": dead.last_hit_cause.duplicate()})
		# Spec item-pass 3.1: then each living killer gets Event.Unit.Killed, in unit order.
		for dead in died:
			var killer := _killer_of(dead)
			if killer != null and killer.alive:
				killer.asc.send_gameplay_event(EVENT_UNIT_KILLED, {"source": killer, "target": dead})
	_check_phases()


## Spec content-pass H5: each living enemy with boss phases enters every phase whose threshold its HP is now below, in
## order, once each (after deaths, so a killing blow starts no phase). Triggers queued here run at the next drain.
func _check_phases() -> void:
	if field_mode:
		return
	for unit in _units:
		var enemy := unit.definition as EnemyDefinition
		if enemy == null or enemy.phases.is_empty() or not unit.alive:
			continue
		while unit.phase_index < enemy.phases.size():
			var phase: BossPhase = enemy.phases[unit.phase_index]
			if phase == null or not phase.reached(unit.stat(BattleUnit.HP), unit.stat(BattleUnit.MAX_HP)):
				break
			unit.phase_index += 1
			if phase.clear_debuffs:
				unit.asc.remove_effects_with_tag(DEBUFF_TAG)
			if phase.ability_set != null:
				unit.grant_set(phase.ability_set)
			phase_changed.emit(unit.unit_id, unit.phase_index)
			unit.asc.send_gameplay_event(EVENT_PHASE_CHANGED, {"source": unit, "target": unit, "phase": unit.phase_index})


## The unit whose effect last lowered `dead`'s HP, or null (none, or the unit itself, e.g. a dev kill).
static func _killer_of(dead: BattleUnit) -> BattleUnit:
	var killer := dead.last_hit_by
	return killer if killer != null and killer != dead else null


## v2 death: State.Dead, and temporary effects (buffs, debuffs, DoTs) are dropped. Infinite effects from items and
## equipment stay, so a revived unit has them again.
func _lay_down(unit: BattleUnit) -> void:
	for i in range(unit.asc._active_effects.size() - 1, -1, -1):
		var active_effect: ActiveGameplayEffect = unit.asc._active_effects[i]
		if active_effect.get_effect_def().policy != GameplayEffect.DurationPolicy.INFINITE \
				and not CombatASC.is_unremovable(active_effect.get_effect_def()):
			unit.asc.remove_active_effect(active_effect)
	if not unit.asc.has_tag_exact(BattleUnit.DEAD_TAG):
		unit.asc.add_tag(BattleUnit.DEAD_TAG)
	unit.asc.clear_tag(BROKEN_TAG)
	unit.asc.clear_tag(DOWNED_TAG)


## v2: a dead unit whose HP an effect raised above 0 comes back, with a fresh action value.
func _check_revives() -> void:
	for unit in _units:
		if not unit.alive and unit.stat(BattleUnit.HP) > 0:
			unit.alive = true
			unit.last_hit_by = null
			unit.last_hit_cause = []
			unit.asc.clear_tag(BattleUnit.DEAD_TAG)
			if not field_mode:
				turn_manager.add(unit)
			unit_revived.emit(unit.unit_id)


## Runs queued triggered passives in FIFO order, awaiting each (spec game-skeleton 3.4, decision 10). Spec second-pack B3: when
## the queue is empty, full meters queue their abilities and the drain goes on, at most TriggerQueue.MAX_DEPTH rounds.
func _drain_triggers() -> void:
	triggers.draining = true
	triggers.attacks = 0
	var outer := not _meter_drain
	if outer:
		_meter_drain = true
	for meter_round in TriggerQueue.MAX_DEPTH + 1:
		await _drain_queue()
		triggers.current_depth = 0  # a meter starts its own chain, whatever filled it
		# Review fix: no meter inside a death-save window (_settle_deaths drains with _dying set); they wait for the outer drain.
		if not is_running() or not _dying.is_empty() or not _queue_meters():
			break
		if meter_round == TriggerQueue.MAX_DEPTH:
			chain_cap_hits += 1
			var warning := "meter chain longer than %d stopped" % TriggerQueue.MAX_DEPTH
			if not content_warnings.has(warning):
				content_warnings.append(warning)
			triggers.clear()
	triggers.draining = false
	triggers.current_depth = 0
	if outer:
		_meter_drain = false
		_meters_refused.clear()


## Spec second-pack B3: every living unit's meter abilities that can activate now, in unit then grant order: once per full
## threshold the meter holds (at most METER_FIRES_PER_CHECK), queue the ability. The threshold is taken off only when the entry
## activates (_drain_queue), so a refused or dropped entry costs nothing. Battles only. True when one was queued.
func _queue_meters() -> bool:
	if field_mode:
		return false
	var queued := false
	for unit in _units:
		if not unit.is_up():
			continue
		for ability in unit.abilities():
			if not ability.is_meter() or not unit.asc.has_attribute(ability.meter_attribute) \
					or not unit.asc.can_activate_ability(ability):
				continue
			var threshold := ability.meter_threshold_for(unit)
			if threshold <= 0 or _meters_refused.has(_meter_key(unit, ability)):
				continue
			var fires := mini(unit.stat(ability.meter_attribute) / threshold, METER_FIRES_PER_CHECK)
			for fire in fires:
				triggers.push(unit, ability, EVENT_METER_FULL, {"source": unit, "target": unit, "meter": true,
					"attribute": ability.meter_attribute, "spend": threshold})
				queued = true
	return queued


## Review fix: a meter entry that did not activate (no target, a failed roll or query, a refused activation) is not queued again in
## the same drain, so a full meter rolls once per check instead of once per round up to the chain cap. Not hashed: a set of keys
## that lives for one drain.
static func _meter_key(unit: BattleUnit, ability: BattleAbility) -> String:
	return "%s|%d" % [unit.unit_id, ability.get_instance_id()]  # each granted copy apart (K8); never hashed


## Takes `amount` off a unit's meter through an instant effect built in code (never persisted, so never hashed as an effect).
func _spend_meter(unit: BattleUnit, attribute_name: String, amount: int) -> void:
	var effect := GameplayEffect.new()
	effect.policy = GameplayEffect.DurationPolicy.INSTANT
	var modifier := GameplayEffectModifier.new()
	modifier.attribute_name = attribute_name
	modifier.magnitude_calculation = GameplayEffectModifier.MagnitudeCalculationType.SET_BY_CALLER
	modifier.set_by_caller_tag = ExecutionRow.EVENT_AMOUNT_TAG
	effect.modifiers.append(modifier)
	var spec := GameplayEffectSpec.new(effect, GameplayEffectContext.new(unit, unit), unit.effect_level)
	spec.set_set_by_caller_magnitude(ExecutionRow.EVENT_AMOUNT_TAG, float(-amount))
	unit.asc.apply_effect_spec(spec)


## One pass over the queue (the body of _drain_triggers before spec second-pack).
func _drain_queue() -> void:
	while is_running() and not triggers.is_empty():
		var entry := triggers.pop()
		if int(entry["depth"]) > TriggerQueue.MAX_DEPTH:
			chain_cap_hits += 1
			var warning := "trigger chain deeper than %d stopped at %s" % [TriggerQueue.MAX_DEPTH, entry["event_tag"]]
			if not content_warnings.has(warning):  # once per battle: an item may chain to the cap by design (Hollow Crown)
				content_warnings.append(warning)
			triggers.clear()
			break
		triggers.current_depth = int(entry["depth"])
		var unit: BattleUnit = entry["unit"]
		var ability: BattleAbility = entry["ability"]
		var meter_key := ""
		if StringName(entry["event_tag"]) == EVENT_METER_FULL and is_instance_valid(ability):
			meter_key = _meter_key(unit, ability)
			_meters_refused[meter_key] = true  # until it activates (below)
		if not is_instance_valid(ability) or not (unit.is_up() or _dying.has(unit)) \
				or not unit.asc.can_activate_ability(ability):
			continue
		# Review fix: a meter entry its meter can no longer pay (a copy or an earlier fire spent it) is dropped before any roll or
		# target draw, so it costs nothing, the RNG included; it is not a refusal either.
		if meter_key != "" and unit.stat(String(entry["payload"].get("attribute", ""))) < int(entry["payload"].get("spend", 0)):
			_meters_refused.erase(meter_key)
			continue
		# Spec item-pass 3.1 (HSR): a follow-up never fires from a follow-up's own hit, so follow-ups can't feed each other.
		if ability.is_follow_up() and entry["payload"] is Dictionary \
				and Array(entry["payload"].get("hit_tags", [])).has(HIT_FOLLOW_UP):
			continue
		var target := _trigger_target(unit, ability, entry["payload"], entry["event_tag"])
		if ability.needs_target() and target == null:
			continue
		# Spec item-power: a trigger that costs something never pays for a target that is already down (Void Tether).
		if ability.needs_target() and ability.cost_effect != null and not ability.targets_dead() and not target.is_up() \
				and not _dying.has(target):
			continue
		var echoed := _echoed(ability, entry["payload"])
		if ability.is_echo() and echoed == null:
			continue
		if ability.picks_own_targets() and _own_target_pool(unit, ability, entry["payload"]).is_empty():
			continue
		if ability.is_follow_up() and _aims_at_the_fallen(unit, ability, target):
			continue
		if ability.subject_query != null:  # spec second-pack: "a Bleeding enemy", "a Silvered target"
			var subject := _event_subject(unit, entry["payload"])
			if subject == null or not ability.subject_query.matches(subject.asc):
				continue
		if not _trigger_fires(ability):
			continue
		var payload := _expand_targets(unit, ability, target, entry["payload"])
		if echoed != null:
			payload = {"primary": entry["payload"].get("primary"), "targets": entry["payload"].get("targets"), "echo": echoed,
				"echo_scale": ability.echo_scale_x100}
		payload["battle"] = self
		payload["unit"] = unit
		payload["event"] = entry["payload"]
		# Spec second-pack B3: a meter entry takes its threshold off as it activates (and gives it back if it does not).
		var meter_spend := 0
		if StringName(entry["event_tag"]) == EVENT_METER_FULL:
			meter_spend = int(entry["payload"].get("spend", 0))
			var meter_attribute := String(entry["payload"].get("attribute", ""))
			if unit.stat(meter_attribute) < meter_spend:
				_meters_refused.erase(meter_key)  # review fix: only spent already (by a copy or an earlier fire), not refused
				continue
			_spend_meter(unit, meter_attribute, meter_spend)
		var activated: bool = await ability.try_activate(payload)
		if not activated and meter_spend > 0:
			_spend_meter(unit, String(entry["payload"]["attribute"]), -meter_spend)
		BattleLog.line(self, "  trigger %s %s on %s%s" % [unit.unit_id, ability.ability_tag, entry["event_tag"],
			"" if activated else " (did not activate)"])
		if not activated:
			continue
		if meter_key != "":
			_meters_refused.erase(meter_key)
		trigger_activated.emit(unit.unit_id, ability.ability_tag, StringName(entry["event_tag"]))
		if ability.is_follow_up():
			var hit := _named_targets(ability, payload)
			var primary_hit: BattleUnit = hit["primary"]
			var targets_hit: Array = hit["targets"]
			var aimed: BattleUnit = primary_hit if primary_hit != null else unit
			# Spec second-pack: what the follow-up hit, so an echo can repeat it (Twin Blades, Pack Sigil).
			unit.asc.send_gameplay_event(EVENT_ATTACK_FOLLOW_UP, {"source": unit, "target": aimed, "ability": ability.ability_tag,
				"primary": primary_hit, "targets": targets_hit})


## What an ability's Used / FollowUp event names as its primary and targets. Spec descent-lifebinder review: an ability whose
## every row aims on its own (Bloom, World Tree, the Lifebloom Crown) names the enemies those rows struck, not its own SELF
## target; an echo of it re-aims its rows, so it never reads them.
static func _named_targets(ability: BattleAbility, payload: Dictionary) -> Dictionary:
	var struck: Array[BattleUnit] = payload.get("struck", [] as Array[BattleUnit])
	if not struck.is_empty() and not ability.executions.any(func(row: ExecutionRow) -> bool:
			return row != null and row.aim == ExecutionRow.Aim.ABILITY):
		return {"primary": struck[0], "targets": struck}
	return {"primary": payload["primary"], "targets": payload["targets"]}


## Spec item-power D20: a follow-up never fires at enemies that are all at 0 HP: no attack, no roll, no Event.Attack.FollowUp.
## (The random targetings only ever draw from units that are up.)
func _aims_at_the_fallen(unit: BattleUnit, ability: BattleAbility, target: BattleUnit) -> bool:
	if not ability.targets_enemies():
		# Spec descent-lifebinder review: a follow-up that only strikes, through its rows' own aims, holds too while no enemy is
		# up, so it is not spent on nobody. One with any row for its own side (a heal, a buff) still fires for that row.
		var rows := ability.executions.filter(func(row: ExecutionRow) -> bool: return row != null)
		var strikes := not rows.is_empty() and rows.all(func(row: ExecutionRow) -> bool: return row.aims_enemies(ability))
		return strikes and not _units.any(func(other: BattleUnit) -> bool: return other.side != unit.side and other.is_up())
	if ability.picks_own_targets():
		return false
	var aimed: Array = _expand_targets(unit, ability, target)["targets"]
	return not aimed.any(func(enemy: BattleUnit) -> bool: return enemy.is_up())


## Spec item-power K3: whether a trigger that would activate fires. An ability without a chance, or at 100% or more, always
## fires and draws nothing (field mode never rolls); otherwise one battle-RNG roll.
func _trigger_fires(ability: BattleAbility) -> bool:
	var chance := ability.trigger_chance_x100
	if chance <= 0 or chance >= Fixed.ONE_HUNDRED_PERCENT or field_mode:
		return true
	return rng.randi_range(0, 9999) < chance


## Spec item-power K7: the ability an echo repeats: the one the event's source used (Event.Ability.Used.* payload), or null
## (not an echo, another event, the ability is gone, or none of its targets can be hit any more).
static func _echoed(ability: BattleAbility, event_payload: Variant) -> BattleAbility:
	if not ability.is_echo() or ability.echo_scale_x100 <= 0 or not event_payload is Dictionary \
			or not event_payload.has("targets"):
		return null
	var caster: BattleUnit = event_payload.get("source")
	var used := caster.ability_by_tag(StringName(str(event_payload.get("ability", "")))) if caster != null else null
	if used == null:
		return null
	for target in event_payload["targets"]:
		if (not target.alive) if used.targets_dead() else target.is_up():
			return used
	return null


## A triggered single-target ability aims at the event's other unit when that is a valid target, else the first valid
## candidate by slot (no RNG). Spec item-power: aiming at an ally on an Event.Ally.* event, it aims at the ally the event is
## about. Spec item-power D21: a counter (an Event.Damage.Taken* or Event.Ally.Damage.Taken trigger) answers its attacker, past
## any taunt; taunt draws the attacks an enemy chooses and the aimed triggers of its own hits (a random draw ignores it).
func _trigger_target(unit: BattleUnit, ability: BattleAbility, event_payload: Variant, event_tag: StringName) -> BattleUnit:
	if not ability.needs_target():
		return null
	var other: BattleUnit = null
	if event_payload is Dictionary and event_payload.get("primary") is BattleUnit and event_payload.get("source") == unit:
		# Spec second-pack: what the unit's own action was aimed at (Event.Ability.Used.*), e.g. the Werewolf's Claw.
		var aimed: BattleUnit = event_payload["primary"]
		if target_candidates(unit, ability).has(aimed) and aimed.is_up():
			return aimed
	if event_payload is Dictionary:
		other = event_payload.get("target") if event_payload.get("source") == unit else event_payload.get("source")
		if not ability.targets_enemies() and String(event_tag).begins_with(ALLY_EVENT_PREFIX):
			other = event_payload.get("target")
	elif event_payload is GameplayEffectSpec and event_payload.context != null:
		other = event_payload.context.instigator as BattleUnit
	if other != null and _is_counter(event_tag) and _side_candidates(unit, ability).has(other):
		return other
	var candidates := target_candidates(unit, ability)
	if other != null and candidates.has(other):
		return other
	for candidate in candidates:
		if candidate.is_up():  # never one that is at 0 HP and not settled yet while another stands
			return candidate
	return candidates[0] if not candidates.is_empty() else null


static func _is_counter(event_tag: StringName) -> bool:
	for counted in [EVENT_DAMAGE_TAKEN, EVENT_ALLY_DAMAGE_TAKEN]:
		if event_tag == counted or String(event_tag).begins_with(String(counted) + "."):
			return true
	return false


## Step 8: all enemies dead → Victory (checked first); all party dead → Defeat.
func _check_end() -> void:
	if outcome != ONGOING:
		return
	var enemies_left := false
	var party_left := false
	for unit in _units:
		if unit.alive:
			if unit.is_party():
				party_left = true
			else:
				enemies_left = true
	if not enemies_left:
		outcome = VICTORY
	elif not party_left:
		outcome = DEFEAT


func _on_attribute_changed(attribute_name: String, old_value: float, new_value: float, spec: GameplayEffectSpec,
		unit: BattleUnit) -> void:
	if attribute_name == BattleUnit.SPD:
		turn_manager.on_spd_changed(unit, old_value, new_value)
	elif attribute_name == BattleUnit.HP and new_value < old_value and spec != null and spec.context != null:
		# The unit itself counts too (a dev kill, an HP cost), so an earlier attacker isn't credited with that death.
		unit.last_hit_by = spec.context.instigator as BattleUnit
	if attribute_name == BattleUnit.HP and new_value < old_value:
		# Spec overtime-all: the cause follows every HP loss, the Status tags of the effect behind it ([] with no effect).
		unit.last_hit_cause = _status_tags_of(spec)
	# Spec second-pack: heal events and health states only while the battle runs (never while its units are torn down).
	if attribute_name == BattleUnit.HP and new_value > old_value and _started and not field_mode and is_running():
		_send_heal_events(unit, int(new_value - old_value), spec)
	if attribute_name in [BattleUnit.HP, BattleUnit.MAX_HP, HEALTH_LOW_AT] and _started and not field_mode and is_running():
		_update_health_state(unit, true)
	if attribute_name == BattleUnit.HP and not field_mode and new_value != old_value \
			and not (new_value < old_value and _row_targets.has(unit.unit_id)):
		var cause := _status_tags_of(spec)
		if _tick_open.has(unit.unit_id):
			# Inside a periodic tick: the stacks are one event, reported once when the tick ends.
			_tick_open[unit.unit_id]["sum"] += int(new_value - old_value)
			_tick_open[unit.unit_id]["cause"] = cause
		else:
			hp_changed.emit(unit.unit_id, int(new_value - old_value), cause)


## Spec second-pack B2: `amount` HP an effect restored on `unit` (the attribute change, so overheal is already left out):
## Event.Heal.Given to the effect's source, Event.Heal.Received to `unit`, Event.Ally.Heal.Received to its living allies. A heal
## carrying Hit.Meter (a meter ability's, or the lifesteal of its hit) sends none, so it can never fill a meter; a drained hit
## is no heal (Event.Damage.*.Drained covers it).
func _send_heal_events(unit: BattleUnit, amount: int, spec: GameplayEffectSpec) -> void:
	if spec == null or spec.context == null or spec.dynamic_tags.has(HIT_METER) or spec.dynamic_tags.has(HIT_DRAINED):
		return
	var source: BattleUnit = spec.context.instigator as BattleUnit
	if source == null:
		source = unit
	var payload := {"source": source, "target": unit, "amount": amount, "hit_tags": Battle.hit_tags_of(spec)}
	if source.alive:
		source.asc.send_gameplay_event(EVENT_HEAL_GIVEN, payload)
	unit.asc.send_gameplay_event(EVENT_HEAL_RECEIVED, payload)
	_send_to_allies(unit, EVENT_ALLY_HEAL_RECEIVED, payload)


## Spec second-pack B5: sets or clears State.Health.Low / Critical on a tracked unit from its HP share; with `announce`, crossing
## into a state sends its event once (and Event.Ally.Health.Low to its living allies). Untracked units never carry the tags.
func _update_health_state(unit: BattleUnit, announce: bool) -> void:
	var definition := unit.definition
	if rules == null or not ((definition != null and definition.health_states) or unit.asc.has_tag_exact(HEALTH_TRACKED_TAG)):
		return
	var max_hp := unit.stat(BattleUnit.MAX_HP)
	if max_hp <= 0:
		return
	var low_at := unit.stat(HEALTH_LOW_AT)
	if low_at <= 0:
		low_at = rules.health_low_x100
	var hp := unit.stat(BattleUnit.HP)
	var low := hp < Fixed.pct(max_hp, low_at)
	var critical := hp < Fixed.pct(max_hp, rules.health_critical_x100)
	var payload := {"source": unit, "target": unit}
	announce = announce and unit.is_up()  # a killing blow announces no crossing: the unit dies at the death check
	if _set_state(unit, HEALTH_LOW_TAG, low) and announce:
		unit.asc.send_gameplay_event(EVENT_HEALTH_LOW, payload)
		_send_to_allies(unit, EVENT_ALLY_HEALTH_LOW, payload)
	if _set_state(unit, HEALTH_CRITICAL_TAG, critical) and announce:
		unit.asc.send_gameplay_event(EVENT_HEALTH_CRITICAL, payload)


## Spec second-pack B5: a unit that starts being tracked (State.Health.Tracked from an item, usually at battle start) gets its
## states at once, unannounced, so a gated passive works before its HP next changes.
func _on_tag_added(tag: StringName, unit: BattleUnit) -> void:
	if tag == HEALTH_TRACKED_TAG and _started and not field_mode:
		_update_health_state(unit, false)
	# Spec second-pack (Stake of Dawn): an effect granting State.OneMore earns its unit a One More, like a break.
	if tag == ONE_MORE_GRANT_TAG and _started and not field_mode and unit.is_up() and not one_more_queue.has(unit):
		one_more_queue.append(unit)


## Adds or clears a loose state tag; true when it was just added.
## Review fix: the battle adds and removes only its own reference to the tag (GAS counts tags), so an effect that also grants it
## keeps it. True when the battle's own reference was just added (a crossing).
func _set_state(unit: BattleUnit, tag: StringName, on: bool) -> bool:
	var key := "%s|%s" % [unit.unit_id, tag]
	var has := _health_granted.has(key)
	if on and not has:
		_health_granted[key] = true
		unit.asc.add_tag(tag)
		return true
	if not on and has:
		_health_granted.erase(key)
		unit.asc.remove_tag(tag)
	return false


func _status_tags_of(spec: GameplayEffectSpec) -> Array[StringName]:
	var cause: Array[StringName] = []
	if spec != null and spec.effect_def != null:
		for tag in spec.effect_def.granted_tags:
			if String(tag).begins_with("Status."):
				cause.append(tag)
	return cause


func _on_tick_started(effect: GameplayEffect, unit: BattleUnit) -> void:
	_tick_open[unit.unit_id] = {"sum": 0, "cause": _status_tags_of_effect(effect)}


func _on_tick_finished(_effect: GameplayEffect, unit: BattleUnit) -> void:
	var tick: Dictionary = _tick_open.get(unit.unit_id, {})
	_tick_open.erase(unit.unit_id)
	if int(tick.get("sum", 0)) != 0 and not field_mode:
		hp_changed.emit(unit.unit_id, int(tick["sum"]), tick["cause"])


func _status_tags_of_effect(effect: GameplayEffect) -> Array[StringName]:
	var cause: Array[StringName] = []
	if effect != null:
		for tag in effect.granted_tags:
			if String(tag).begins_with("Status."):
				cause.append(tag)
	return cause


func _fail(message: String) -> String:
	if runner_error == "":
		runner_error = message
	return runner_error
