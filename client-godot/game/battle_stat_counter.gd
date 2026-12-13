## Spec daily-challenges DC3, 3.2 (slice 4l): the run stats that happen inside a battle. RunController.fight makes one per battle,
## connected to the battle's own signals (the run layer reading combat signals, as BattleMessages does; nothing in the kernel
## changes), and reads it once when the battle has ended. Party side only. It runs the same in the client and the verifier, so
## the replay counts what the player did; its numbers are never hashed.
class_name BattleStatCounter
extends RefCounted

const BOSS_TAG: StringName = &"Enemy.Boss"

var _battle: Battle
var _breaks: int = 0
var _one_mores: int = 0
var _ultimates: int = 0
var _party_hurt: bool = false
var _alive_at_start: Array[StringName] = []   # a member already dead when the battle began never spoils it (review fix)


func _init(battle: Battle) -> void:
	_battle = battle
	for unit in battle.units():
		if unit.is_party() and unit.alive:
			_alive_at_start.append(unit.unit_id)
	battle.unit_broken.connect(_on_broken)
	battle.one_more_started.connect(_on_one_more)
	battle.ability_activated.connect(_on_ability)
	battle.unit_died.connect(_on_died)


func _party(unit_id: StringName) -> bool:
	var unit := _battle.unit_by_id(unit_id)
	return unit != null and unit.is_party()


func _on_broken(unit_id: StringName, breaker_id: StringName) -> void:
	var target := _battle.unit_by_id(unit_id)
	if target != null and not target.is_party() and _party(breaker_id):
		_breaks += 1


func _on_one_more(unit_id: StringName) -> void:
	if _party(unit_id):
		_one_mores += 1


func _on_ability(unit_id: StringName, ability_tag: StringName, _target_id: StringName) -> void:
	var unit := _battle.unit_by_id(unit_id)
	if unit == null or not unit.is_party():
		return
	var ability := unit.ability_by_tag(ability_tag)
	if ability != null and ability.is_ultimate():
		_ultimates += 1


## Flawless means no party member died in the battle (the KO; a member revived later still counts). Not unit_downed: that is
## an enemy hitting a party weakness (content-pass H7), not a fall (user, 2026-12-13).
func _on_died(unit_id: StringName) -> void:
	if _party(unit_id):
		_party_hurt = true


## The battle's stats (stat -> count, only those above 0), read once after it ended. Disconnects from the battle.
func finish() -> Dictionary:
	var won := _battle.outcome == Battle.VICTORY
	var stats := {RunStats.BREAKS: _breaks, RunStats.ONE_MORES: _one_mores, RunStats.ULTIMATES: _ultimates}
	var dead := 0
	var boss := false
	for unit in _battle.units():
		if unit.is_party():
			_party_hurt = _party_hurt or (not unit.alive and _alive_at_start.has(unit.unit_id))
		elif not unit.alive:
			dead += 1   # every dead enemy, won or lost: the battle's Kills summed (ReplayRunner.kill_counts)
		if not unit.is_party() and unit.definition.tags.has(BOSS_TAG):
			boss = true
	stats[RunStats.ENEMIES_DEFEATED] = dead
	if won:
		stats[RunStats.BATTLES_WON] = 1
		stats[RunStats.BOSSES_DEFEATED] = 1 if boss else 0
		stats[RunStats.BATTLES_FLAWLESS] = 0 if _party_hurt else 1
	for signal_name in ["unit_broken", "one_more_started", "ability_activated", "unit_died"]:
		for connection in _battle.get_signal_connection_list(signal_name):
			if connection["callable"].get_object() == self:
				_battle.disconnect(signal_name, connection["callable"])
	var result := {}
	for stat in stats:
		if int(stats[stat]) > 0:
			result[stat] = int(stats[stat])
	return result
