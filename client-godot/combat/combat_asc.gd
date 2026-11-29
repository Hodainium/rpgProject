## Project-specific AbilitySystemComponent (Lyra-style extension, client-godot/CLAUDE.md section 2).
##
## Adds two things GodotGAS doesn't have, without editing the addon:
## - Split turn timing: DoTs/HoTs tick at the start of the unit's turn, buffs/debuffs count down at the end of it.
##   GodotGAS's advance_turn() does both in one call and is never used in combat.
## - Whole-number snap: attribute values produced by GodotGAS's float aggregation are snapped to whole numbers,
##   so percentage modifiers stay deterministic (spec "Number format").
##
## - Deterministic triggers (spec game-skeleton 3.4): inside a battle, abilities whose trigger_event_tag matches a
##   gameplay event are queued on the battle's TriggerQueue instead of being activated at once without an await.
##
## Relies on addon internals (_active_effects, _active_abilities, _evaluate_spec, _commit_spec_math,
## _trigger_effect_events, _aggregate_attribute_value, _calculate_base_targets). tests/combat/test_combat_asc.gd and
## tests/combat/test_triggers.gd pin that behaviour.
class_name CombatASC
extends AbilitySystemComponent

## Spec vfx-content-pass 2.5: one periodic effect's tick (all its stacks) begins and ends. The battle groups the HP changes inside
## it into one report, so a 5-stack poison is one number and one cue. Presentation only: nothing in the kernel reads it.
signal tick_started(effect: GameplayEffect)
signal tick_finished(effect: GameplayEffect)
## Spec item-power K2: one stack of a periodic effect ticked and took `amount` HP (×100, above 0) from this unit. The battle
## turns it into Event.Damage.Dealt.Dot / Event.Damage.Taken.Dot.
signal stack_damaged(spec: GameplayEffectSpec, amount: int)

## Effects applied while this unit is taking its own turn skip that turn's countdown (HSR rule), so a 2-turn
## self-buff covers the unit's next two turns.
var _skip_countdown: Dictionary = {}  # ActiveGameplayEffect -> true
var _in_own_turn: bool = false


func _ready() -> void:
	super()
	active_effect_added.connect(_on_active_effect_added)


## GodotGAS hands each of an effect's persistent cue nodes to GameplayCueManager.remove_persistent_cue(cue: GameplayCueNotify),
## whose typed parameter refuses a freed node before its own is_instance_valid guard can run: a script error. A cue node is a
## child of the unit, so when a battle is freed it can go before this component cleans up (the dev `spawn` showed four per
## battle, 2026-11-13). Freed cue nodes are dropped first; the live ones are ended by the addon as before. Presentation only:
## cues are never in a hash.
func remove_active_effect(active_effect: ActiveGameplayEffect, skip_array_erase: bool = false) -> void:
	if active_effect != null:
		drop_freed_cues(active_effect)
	super(active_effect, skip_array_erase)


func _suppress_effect(active_effect: ActiveGameplayEffect) -> void:
	drop_freed_cues(active_effect)
	super(active_effect)


func _unsuppress_effect(active_effect: ActiveGameplayEffect) -> void:
	drop_freed_cues(active_effect)
	super(active_effect)


## Playtest-fixes B22: true once the battle has ended. Freeing the battle removes every unit's effects, and GodotGAS would play
## each one's removal cue (the stat arrows over the party after a win). Presentation only: cues are never in a hash, and the
## headless runners suppress them anyway. Persistent cues are still ended.
var cues_closed: bool = false


func execute_cue(tag: StringName, payload: Dictionary = {}) -> void:
	if cues_closed:
		return
	super(tag, payload)


## Removes the cue nodes that are already freed from `active_effect`'s persistent cues.
static func drop_freed_cues(active_effect: ActiveGameplayEffect) -> void:
	for index in range(active_effect.active_cues.size() - 1, -1, -1):
		if not is_instance_valid(active_effect.active_cues[index]):
			active_effect.active_cues.remove_at(index)


## Spec keys-and-gear 2.6: GodotGAS's gatekeeper plus the Ability.Usage.* rule, so every caller (battle actions, ult
## windows, brains, Auto, field mode) refuses a Field-only ability in battle and a Battle-only one on the map.
func can_activate_ability(ability: GameplayAbility, emit_failure: bool = false) -> bool:
	if ability is BattleAbility and not usage_allows(ability):
		if emit_failure:
			ability_activation_failed.emit(ability, ActivationError.FAILED_QUERY, {"message": "usage"})
		return false
	if ability is BattleAbility and not ult_allows(ability):
		if emit_failure:
			ability_activation_failed.emit(ability, ActivationError.FAILED_QUERY, {"message": "ults"})
		return false
	return super(ability, emit_failure)


## Spec item-power: an HP cost never takes the last HP (GodotGAS refuses only below 0): Void Tether and the Starving Maw stop
## rather than kill their holder.
func can_afford_cost(effect: GameplayEffect, effect_level: float = 1.0) -> bool:
	if not super(effect, effect_level):
		return false
	if effect == null or effect.policy != GameplayEffect.DurationPolicy.INSTANT or not _touches_hp(effect):
		return true
	var spec := GameplayEffectSpec.new(effect, GameplayEffectContext.new(get_parent()), effect_level)
	_evaluate_spec(spec)
	return float(_calculate_base_targets(spec).get(BattleUnit.HP, 1.0)) > 0.0


static func _touches_hp(effect: GameplayEffect) -> bool:
	return effect.modifiers.any(func(modifier) -> bool: return modifier != null and modifier.attribute_name == BattleUnit.HP) \
		or effect.executions.any(func(calc) -> bool: return calc != null and calc.get("attribute") == BattleUnit.HP)


## Spec item-power: at most Battle.ULTS_PER_TURN ults between two turns.
func ult_allows(ability: BattleAbility) -> bool:
	if not ability.is_ultimate():
		return true
	var battle := BattleContext.battle_for(self)
	return battle == null or battle.ult_left(get_parent() as BattleUnit)


## Only tagged abilities are checked: Field-only needs State.Infield, Battle-only needs it absent.
func usage_allows(ability: BattleAbility) -> bool:
	var field := ability.asset_tags.has(BattleAbility.USAGE_FIELD_TAG)
	var battle := ability.asset_tags.has(BattleAbility.USAGE_BATTLE_TAG)
	if field == battle:
		return true
	return has_tag_exact(Battle.IN_FIELD_TAG) == field


## Turn start: tick periodic TURN_BASED effects (DoTs/HoTs), then count down their duration.
## Spec content-pass H3: a stacked periodic effect (REFRESH_DURATION with max_stacks) ticks once per stack, in stack
## order; GodotGAS keeps every stack's spec in stack_specs (the first is the wrapper's own spec) but would tick only
## one. One countdown per effect, since stacking refreshes the wrapper's duration.
func turn_start() -> void:
	_in_own_turn = true
	for i in range(_active_effects.size() - 1, -1, -1):
		var active_effect: ActiveGameplayEffect = _active_effects[i]
		var spec := active_effect.spec
		if spec.effect_def.policy != GameplayEffect.DurationPolicy.TURN_BASED or spec.period <= 0.0:
			continue
		if spec.effect_def.tick_on_turn_start and not active_effect.is_suppressed:
			for cue_tag in spec.effect_def.periodic_cue_tags:
				execute_cue(cue_tag, {"target": get_parent()})
			tick_started.emit(spec.effect_def)
			for stack_spec in active_effect.stack_specs:
				_trigger_effect_events(stack_spec)
				_evaluate_spec(stack_spec)
				var lost := -int(_commit_spec_math(stack_spec).get(BattleUnit.HP, 0.0))
				if lost > 0:
					stack_damaged.emit(stack_spec, lost)
			tick_finished.emit(spec.effect_def)
		spec.remaining_turns -= 1
		if spec.remaining_turns <= 0:
			remove_active_effect(active_effect)


## Turn end: count down non-periodic TURN_BASED effects (buffs/debuffs) and remove the expired ones.
func turn_end() -> void:
	for i in range(_active_effects.size() - 1, -1, -1):
		var active_effect: ActiveGameplayEffect = _active_effects[i]
		var spec := active_effect.spec
		if spec.effect_def.policy != GameplayEffect.DurationPolicy.TURN_BASED or spec.period > 0.0:
			continue
		if _skip_countdown.has(active_effect):
			continue
		spec.remaining_turns -= 1
		if spec.remaining_turns <= 0:
			remove_active_effect(active_effect)
	_skip_countdown.clear()
	_in_own_turn = false


## A One More action (spec item-pass 3.2) counts as the unit's own turn for effects it applies, so a self-buff from it
## also skips one countdown. The skip list is cleared at the unit's next turn_end(), as for a normal turn.
func begin_extra_action() -> void:
	_in_own_turn = true


func end_extra_action() -> void:
	_in_own_turn = false


## Same announcement as GodotGAS, but triggered abilities go on the battle's queue (grant order) instead of running now.
## Outside a battle (no Battle ancestor) the addon's own behaviour applies.
func send_gameplay_event(event_tag: StringName, payload: Variant = null) -> void:
	if event_tag == &"":
		return
	var battle := BattleContext.battle_for(self)
	if battle == null:
		super(event_tag, payload)
		return
	gameplay_event_received.emit(event_tag, payload)
	for ability in _active_abilities:
		if ability is BattleAbility and ability.trigger_event_tag == event_tag:
			battle.triggers.push(get_parent(), ability, event_tag, payload)


## Spec overtime-all (user 2026-11-29): an effect that grants this tag is removed by nothing but its own end. No cleanse,
## dispel or boss phase clear (remove_effects_with_tag) and no death (Battle._lay_down) takes it, e.g. the overtime clock.
const UNREMOVABLE_TAG: StringName = &"Effect.Unremovable"


static func is_unremovable(effect: GameplayEffect) -> bool:
	return effect != null and effect.granted_tags.has(UNREMOVABLE_TAG)


## Spec content-pass (cleanse and dispel): removes every active effect granting `tag` or one of its children, as UE
## GAS does, so a Cleanse lists Status.Debuff instead of every debuff. GodotGAS alone matches the exact tag only.
## Also used by GameplayEffect.remove_effects_with_tags. Spec overtime-all: an effect granting Effect.Unremovable stays.
func remove_effects_with_tag(tag: StringName) -> void:
	var prefix := String(tag) + "."
	for i in range(_active_effects.size() - 1, -1, -1):
		var active_effect: ActiveGameplayEffect = _active_effects[i]
		if is_unremovable(active_effect.get_effect_def()):
			continue
		for granted in active_effect.get_effect_def().granted_tags:
			if granted == tag or String(granted).begins_with(prefix):
				remove_active_effect(active_effect)
				break


## Spec level-cap 2.2: an effect whose applications become one active effect for the whole battle and do not depend on each other
## (growth bands): plain typed modifiers, nothing that ticks, reads the unit, or is announced per application.
static func stacks_into_one(effect: GameplayEffect) -> bool:
	return effect != null and effect.policy == GameplayEffect.DurationPolicy.INFINITE and effect.max_stacks == 0 \
		and effect.stacking_policy == GameplayEffect.StackingPolicy.REFRESH_DURATION and effect.period <= 0.0 \
		and effect.executions.is_empty() and effect.application_query == null and effect.remove_effects_with_tags.is_empty() \
		and effect.event_tags.is_empty() and effect.application_cue_tags.is_empty() \
		and effect.modifiers.all(func(modifier: GameplayEffectModifier) -> bool: return modifier != null \
			and modifier.magnitude_calculation == GameplayEffectModifier.MagnitudeCalculationType.STATIC)


## Spec level-cap 2.2: the same result as applying `effect` `count` times to this unit itself, with one recalculation instead of
## one per stack (a level-50 unit has 49 levels of growth). Construction only: the added stacks send no events and no cues.
## test_level_cap pins it against one application per level.
func apply_stacks(effect: GameplayEffect, count: int, effect_level: float) -> void:
	var active := apply_gameplay_effect(effect, self, effect_level)
	if count <= 1 or active == null or not stacks_into_one(effect):
		return
	for added in count - 1:
		var spec := GameplayEffectSpec.new(effect, GameplayEffectContext.new(get_parent()), effect_level)
		_evaluate_spec(spec)
		active.stack_specs.append(spec)
	active.stack_count += count - 1
	active.applied_deltas = _recalculate_effect(active, active.spec)


func _on_active_effect_added(active_effect: ActiveGameplayEffect) -> void:
	if _in_own_turn:
		_skip_countdown[active_effect] = true


## Snap aggregated current values (e.g. +20% of 33333) to whole numbers.
func _aggregate_attribute_value(attribute_name: String, base_value: float, extra_spec: GameplayEffectSpec = null) -> float:
	return Fixed.snap(super(attribute_name, base_value, extra_spec))


## Snap new base values from instant/periodic math to whole numbers before they are committed.
func _calculate_base_targets(spec: GameplayEffectSpec) -> Dictionary:
	var targets := super(spec)
	for attribute_name in targets:
		targets[attribute_name] = Fixed.snap(float(targets[attribute_name]))
	return targets
