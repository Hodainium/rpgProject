## Golden vectors (spec "Golden vectors"): each committed request replays in a FRESH headless process, twice, and must
## produce its committed .result.json byte for byte (engineVersion is checked separately against the pinned build).
## Regenerate with: godot --headless --path client-godot res://tests/run_tests.tscn -- --update-goldens --filter test_golden
## Each golden also has a committed <name>.trace.json (spec atomic-battles): when a result changes, the test prints the
## first point where a fresh trace leaves the committed one.
extends TestCase

const PINNED_ENGINE: String = "4.7.2.stable.mono"
const REPLAY_SCENE: String = "res://combat/headless/replay_main.tscn"
const TRACE_SCENE: String = "res://combat/headless/trace_main.tscn"
const SkillPoints := preload("res://tests/combat/test_skill_points.gd")
const ItemPower := preload("res://tests/combat/test_item_power.gd")
const SecondPack := preload("res://tests/combat/test_second_pack.gd")
const Lifebinder := preload("res://tests/combat/test_lifebinder.gd")


static func _scenarios() -> Dictionary:
	return {
		"duel-seed-1": snapshot("duel", [[1, "sweeper"]], "1"),  # weak hits: several turns, the enemy acts too
		"squad-seed-42": squad_snapshot("42"),
		# Spec game-skeleton 3.5: inventory capture, enemy loadouts, elite, scaling, carry-over, a dead member.
		"run-v2-seed-7": preload("res://tests/combat/test_battle_v2.gd").v2_snapshot("7"),
		# Spec item-pass: weakness hits, breaks, One More actions ("extra": true), a follow-up passive.
		"break-seed-11": preload("res://tests/combat/test_item_pass_combat.gd").break_snapshot("brittle_pair",
			["fixture.item.chaser_charm"], "11"),
		# Spec ult-interrupts: ults in both windows ("interrupt": true), chains, an enemy ult, ult breaks with One More.
		"ult-seed-7": preload("res://tests/combat/test_ult_interrupts.gd").ult_snapshot(),
		# Spec content-pass: statuses, affinities and a frozen party turn (no entry); a boss with phases, a pattern brain,
		# party weakness hits with enemy One Mores (H7) and ults timed on a Downed party member.
		"status-seed-3": status_golden_snapshot(),
		"boss-seed-5": preload("res://tests/combat/test_bosses.gd").boss_snapshot("5"),
		# Spec playable-demo 3.8: a mirror boss copying the party's held items and armor, one stack per piece (H9, H10).
		"mirror-seed-9": preload("res://tests/combat/test_mirror.gd").mirror_snapshot("9"),
		# Spec skill-points: SP gained on basics, scaled costs, rank II replacing rank I, an enemy's secret skill and the
		# read-only level.
		"sp-seed-13": SkillPoints.sp_snapshot("13"),
		# Spec item-power: the kernel hooks K1-K4, K5, K6-K7 and K8.
		"proc-seed-17": ItemPower.proc_golden(),
		"dying-seed-21": ItemPower.dying_golden(),
		"echo-seed-23": ItemPower.echo_golden(),
		"copies-seed-29": ItemPower.copies_golden(),
		# Spec second-pack: HP costs, heal events and a meter (B1-B3); low-HP states, Bleed on hit and lifesteal (B5-B7).
		"meter-seed-31": SecondPack.meter_golden(),
		"bleed-seed-37": SecondPack.bleed_golden(),
		# Spec second-pack 6: an HP-cost party with the binder (RANDOM rows, the most hurt ally, a One More), the low-HP states
		# crossing both lines, and Focus with Silvered (a hit's Dealt before its Dealt.Critical).
		"hpcost-seed-41": SecondPack.hpcost_golden(),
		"health-seed-43": SecondPack.health_golden(),
		"crit-seed-47": SecondPack.crit_golden(),
		# Spec descent-lifebinder 6 and D5: heals fill a meter; the meter fires a self-cast follow-up whose rows aim at a random
		# enemy (RANDOM_ENEMY) and at the party (ALL_ALLIES); a basic hits and heals the most hurt ally (LOWEST_ALLY).
		"lifebinder-seed-53": Lifebinder.lifebinder_golden(),
		# Spec overtime-all: a stalemate nobody can win (no damage on either side) that the battle rules' clock ends in a
		# loss from turn 100 on, instead of the turn cap.
		"overtime-seed-59": snapshot("stalemate", [[1, "pacifist"]], "59", "overtime-seed-59"),
	}


## Spec content-pass: the status trial with the guard taunting (so enemies aim at it) while it holds the Fire-drain
## implant, and the hexer holding Frostguard: DoT stacks, statuses rolled and resisted, drained and resisted hits, a
## frozen party turn skipped, a cleansing ult.
static func status_golden_snapshot(seed_text: String = "3") -> Dictionary:
	return preload("res://tests/combat/test_statuses.gd").status_snapshot(["hexer", "guard"], "status_trial", seed_text,
		{1: ["frostguard"], 2: ["implant"]})


## Spec atomic-battles: a close ult trial (both ultists on half HP) whose outcome hangs on one interrupt. Not a golden
## itself; its tampered copy is.
static func _close_ult_snapshot() -> Dictionary:
	var snap: Dictionary = preload("res://tests/combat/test_ult_interrupts.gd").ult_snapshot(["ultist", "ultist"], "ult_trial", "2")
	snap["battleId"] = "ult-close-seed-2"
	var party: Array = []
	for member in snap["party"]:  # hp right after level: the PartyMemberSnapshot field order
		party.append({"slot": member["slot"], "unitDefId": member["unitDefId"], "level": member["level"], "hp": 60000,
			"skills": member["skills"], "equipmentIds": member["equipmentIds"], "items": member["items"],
			"useSlots": member["useSlots"]})
	snap["party"] = party
	return snap


func test_golden_replays() -> void:
	if update_goldens:
		await _write_goldens()
	var requests := PackedStringArray()
	for name in ResourceLoader.list_directory(GOLDEN):
		if name.ends_with(".json") and not name.ends_with(".result.json") and not name.ends_with(".trace.json"):
			requests.append(name.trim_suffix(".json"))
	requests.sort()
	eq(Array(requests), ["auto-seed-4", "auto-seed-4-tampered-drop", "bleed-seed-37", "bleed-seed-37-tampered-target",
		"boss-seed-5", "break-seed-11", "copies-seed-29",
		"copies-seed-29-tampered-target", "crit-seed-47", "crit-seed-47-tampered-target", "duel-seed-1", "dying-seed-21",
		"dying-seed-21-tampered-target", "echo-seed-23", "echo-seed-23-tampered-target", "health-seed-43",
		"health-seed-43-tampered-target", "hpcost-seed-41", "hpcost-seed-41-tampered-target", "lifebinder-seed-53",
		"lifebinder-seed-53-tampered-target", "meter-seed-31", "meter-seed-31-tampered-target", "mirror-seed-9", "overtime-seed-59", "overtime-seed-59-tampered-outcome", "proc-seed-17",
		"proc-seed-17-tampered-target", "run-v2-seed-7",
		"sp-seed-13", "sp-seed-13-tampered-cost", "sp-seed-13-tampered-unlearned", "squad-seed-42",
		"squad-seed-42-tampered-final", "squad-seed-42-tampered-target", "status-seed-3", "status-seed-3-tampered-skip",
		"ult-close-seed-2-tampered-outcome", "ult-seed-7", "ult-seed-7-tampered-turn"], "golden set")
	for name in requests:
		check(FileAccess.file_exists(GOLDEN + name + ".trace.json"), "%s has a committed trace" % name)
		var expected := FileAccess.get_file_as_string(GOLDEN + name + ".result.json")
		for run in 2:
			var replayed := _replay_fresh_process(GOLDEN + name + ".json")
			eq(_without_engine(replayed["text"]), _without_engine(expected), "%s run %d matches its golden result" % [name, run + 1])
			if _without_engine(replayed["text"]) != _without_engine(expected):
				_explain(name)
			var parsed: Variant = JSON.parse_string(replayed["text"])
			if parsed is Dictionary:
				var engine := str(parsed.get("engineVersion", ""))
				check(engine.begins_with(PINNED_ENGINE), "%s ran on the pinned Godot build, got %s" % [name, engine])
				eq(replayed["exit"], 0 if parsed.get("verdict") == "Verified" else 2, "%s exit code" % name)


## Spec atomic-battles: a changed golden explains itself. Traces it in a fresh process and prints the first point where
## it leaves the committed trace.
func _explain(name: String) -> void:
	var fresh := _trace_fresh_process(GOLDEN + name + ".json")
	var committed: Variant = JSON.parse_string(FileAccess.get_file_as_string(GOLDEN + name + ".trace.json"))
	var parsed: Variant = JSON.parse_string(fresh)
	if committed is Dictionary and parsed is Dictionary:
		print("    %s: committed trace vs now:
      %s" % [name,
			BattleTrace.describe(BattleTrace.diff(committed, parsed)).replace("
", "
      ")])


func test_golden_trace_explains_a_change() -> void:
	var committed: Dictionary = JSON.parse_string(FileAccess.get_file_as_string(GOLDEN + "ult-seed-7.trace.json"))
	eq(committed.get("verdict"), "Verified", "the committed trace carries the replay verdict")
	var altered: Dictionary = committed.duplicate(true)
	var middle: Dictionary = altered["points"][altered["points"].size() / 2]
	middle["hash"] = "0".repeat(64)
	middle["lines"].append("+attr=E1|hp|1|1")
	var found := BattleTrace.diff(committed, altered)
	eq(found.get("i"), middle["i"], "the altered point is the first divergence")
	eq(found.get("only_b"), ["attr=E1|hp|1|1"], "with the line that differs")
	check(BattleTrace.describe(found).contains("first divergence at point"), "printable")


## Spec battle-verify (the jsonb hazard): the server stores a battle's conditions and log as Postgres jsonb, which hands the
## verifier's Godot the same data with every object's keys in another order (by length, then alphabetically); the client
## simulated it in its own order. A replay must not depend on the order of an object's keys, so every golden replays here
## with all keys reversed, and with the keys in jsonb's order, and must reproduce its committed result byte for byte.
func test_golden_replays_with_reversed_keys() -> void:
	_replay_reordered("reversed")


func test_golden_replays_with_jsonb_key_order() -> void:
	_replay_reordered("jsonb")


func _replay_reordered(mode: String) -> void:
	var changed := 0
	var replayed_count := 0
	for name in ResourceLoader.list_directory(GOLDEN):
		if not name.ends_with(".json") or name.ends_with(".result.json") or name.ends_with(".trace.json"):
			continue
		var original: Variant = JSON.parse_string(FileAccess.get_file_as_string(GOLDEN + name))
		if not original is Dictionary:
			continue
		var reordered: String = WireJson.stringify(_reordered(original, mode))
		if reordered != WireJson.stringify(original):
			changed += 1
		var request_path := "user://golden-%s-%d-%s" % [mode, OS.get_process_id(), name]
		var out_path := ProjectSettings.globalize_path("user://golden-%s-%d-result.json" % [mode, OS.get_process_id()])
		var file := FileAccess.open(request_path, FileAccess.WRITE)
		file.store_string(reordered)
		file.close()
		DirAccess.remove_absolute(out_path)
		var args := PackedStringArray(["--headless"]) + scene_args(REPLAY_SCENE, [
			"--in", ProjectSettings.globalize_path(request_path), "--out", out_path, "--content-root", FIXTURES])
		OS.execute(OS.get_executable_path(), args)
		var expected := FileAccess.get_file_as_string(GOLDEN + name.trim_suffix(".json") + ".result.json")
		eq(_without_engine(FileAccess.get_file_as_string(out_path)), _without_engine(expected),
			"%s with %s key order matches its golden result" % [name.trim_suffix(".json"), mode])
		DirAccess.remove_absolute(request_path)
		DirAccess.remove_absolute(out_path)
		replayed_count += 1
	check(replayed_count >= 26, "every golden was replayed (%d)" % replayed_count)
	check(changed >= replayed_count / 2, "the reordering really changed the requests (%d of %d)" % [changed, replayed_count])


## `value` with the keys of every object (at every depth) in another order; arrays keep theirs, as JSON does.
## "reversed": the opposite of the original. "jsonb": Postgres jsonb's order, shorter keys first, then bytewise.
static func _reordered(value: Variant, mode: String) -> Variant:
	if value is Array:
		var items: Array = []
		for item in value:
			items.append(_reordered(item, mode))
		return items
	if value is Dictionary:
		var keys: Array = value.keys()
		if mode == "reversed":
			keys.reverse()
		else:
			keys.sort_custom(func(a: Variant, b: Variant) -> bool:
				var left := str(a)
				var right := str(b)
				return left.length() < right.length() or (left.length() == right.length() and left < right))
		var result := {}
		for key in keys:
			result[key] = _reordered(value[key], mode)
		return result
	return value


## Runs trace_main (with lines) in a new Godot process and returns the trace text.
func _trace_fresh_process(request_path: String) -> String:
	var out_path := ProjectSettings.globalize_path("user://golden-trace.json")
	DirAccess.remove_absolute(out_path)
	var args := PackedStringArray(["--headless", "--quit-after", "200000"]) + scene_args(TRACE_SCENE, [
		"--in", ProjectSettings.globalize_path(request_path), "--out", out_path, "--lines", "--content-root", FIXTURES])
	OS.execute(OS.get_executable_path(), args)
	return FileAccess.get_file_as_string(out_path)


## Runs replay_main in a new Godot process and returns {"exit": int, "text": String}.
func _replay_fresh_process(request_path: String) -> Dictionary:
	var out_path := ProjectSettings.globalize_path("user://golden-replay-result.json")
	DirAccess.remove_absolute(out_path)
	var args := PackedStringArray(["--headless"]) + scene_args(REPLAY_SCENE, [
		"--in", ProjectSettings.globalize_path(request_path), "--out", out_path, "--content-root", FIXTURES])
	var exit_code := OS.execute(OS.get_executable_path(), args)
	return {"exit": exit_code, "text": FileAccess.get_file_as_string(out_path)}


static func _without_engine(text: String) -> String:
	return RegEx.create_from_string("\"engineVersion\":\"[^\"]*\"").sub(text, "\"engineVersion\":\"\"")


func _write_goldens() -> void:
	var requests := {}
	for name in _scenarios():
		requests[name] = await record(_scenarios()[name])
	var tampered := copy(requests["squad-seed-42"])
	for entry in tampered["actionLog"]["actions"]:
		if entry["ability"] == "Fixture.Ability.Strike":
			entry["target"] = "E3" if entry["target"] != "E3" else "E1"
			break
	requests["squad-seed-42-tampered-target"] = tampered
	var moved := copy(requests["ult-seed-7"])
	for entry in moved["actionLog"]["actions"]:
		if entry.get("interrupt", false):
			entry["turn"] = int(entry["turn"]) + 1
			break
	requests["ult-seed-7-tampered-turn"] = moved
	# Spec atomic-battles: legal tampers that reach the end of the battle (found by searching one-entry changes).
	var final := copy(requests["squad-seed-42"])
	final["actionLog"]["actions"][3]["target"] = "E2"  # another living enemy: same Victory, different final state
	requests["squad-seed-42-tampered-final"] = final
	var outcome := copy(await record(_close_ult_snapshot()))
	outcome["actionLog"]["actions"].remove_at(11)  # one party entry fewer: the rest still fits, the party now loses
	requests["ult-close-seed-2-tampered-outcome"] = outcome
	# Spec content-pass H1: an entry claimed for a turn the simulation skips (the party unit is frozen) → TurnMismatch.
	var skip := await _first_party_skip(status_golden_snapshot())
	var skipped := copy(requests["status-seed-3"])
	var actions: Array = skipped["actionLog"]["actions"]
	var at := 0
	while at < actions.size() and int(actions[at]["turn"]) < int(skip["turn"]):
		at += 1
	actions.insert(at, {"turn": skip["turn"], "actor": str(skip["unit"]), "ability": "Fixture.Ability.Strike", "target": "E1"})
	requests["status-seed-3-tampered-skip"] = skipped
	# Spec auto-battle: a battle the player's Auto played (through ActionRecorder, like the battle panel), and a copy
	# without Auto's heal that must be rejected (2002). (A changed target isn't enough here: both grunts die either way.)
	requests["auto-seed-4"] = await record_auto(auto_snapshot())
	var unhealed := copy(requests["auto-seed-4"])
	var auto_actions: Array = unhealed["actionLog"]["actions"]
	auto_actions.remove_at(auto_actions.find_custom(func(entry) -> bool: return entry["ability"] == "Fixture.Ability.Flask"))
	requests["auto-seed-4-tampered-drop"] = unhealed
	# Spec skill-points: a rank I cast the chanter couldn't pay for, and a rank I cast after rank II replaced it (2002).
	requests["sp-seed-13-tampered-cost"] = SkillPoints.sp_tampered_cost(requests["sp-seed-13"])
	requests["sp-seed-13-tampered-unlearned"] = SkillPoints.sp_tampered_unlearned(requests["sp-seed-13"])
	# Spec item-power 4: procs are re-simulated, never logged, so a tampered battle is one where another enemy was hit: every
	# later roll and proc differs (2002).
	for name in ["proc-seed-17", "dying-seed-21", "echo-seed-23", "copies-seed-29", "meter-seed-31", "bleed-seed-37",
			"hpcost-seed-41", "health-seed-43", "crit-seed-47", "lifebinder-seed-53"]:
		requests[name + "-tampered-target"] = await _retargeted(requests[name])
	# Spec overtime-all: the stalemate claimed as if the clock never ran (TurnLimit at the cap): rejected 2002, OutcomeMismatch.
	var capped := copy(requests["overtime-seed-59"])
	capped["actionLog"]["claimedOutcome"] = Battle.TURN_LIMIT_OUTCOME
	requests["overtime-seed-59-tampered-outcome"] = capped
	for name in requests:
		_write(GOLDEN + name + ".json", WireJson.stringify(requests[name]))
		var replayed := _replay_fresh_process(GOLDEN + name + ".json")
		_write(GOLDEN + name + ".result.json", replayed["text"])
		_write(GOLDEN + name + ".trace.json", _trace_fresh_process(GOLDEN + name + ".json"))
	print("    goldens rewritten under ", GOLDEN)


## The first copy of a request with one party entry aimed at another enemy that the verifier rejects.
func _retargeted(request: Dictionary) -> Dictionary:
	for index in request["actionLog"]["actions"].size():
		var target := str(request["actionLog"]["actions"][index].get("target", ""))
		for other in ["E1", "E2", "E3"]:
			if not target.begins_with("E") or other == target:
				continue
			var tampered := copy(request)
			tampered["actionLog"]["actions"][index]["target"] = other
			if (await replay(copy(tampered))).get("verdict") == "Rejected":
				return tampered
	check(false, "no tampered copy of %s is rejected" % request["snapshot"]["battleId"])
	return copy(request)


## Spec auto-battle: the v2 party (the knight with the Flask and the Feather, a hurt medic, a dead rogue) against the
## v2 enemies.
static func auto_snapshot() -> Dictionary:
	var snap: Dictionary = preload("res://tests/combat/test_battle_v2.gd").v2_snapshot("4")
	snap["battleId"] = "auto-seed-4"
	return snap


## The first party turn the battle skips because the unit is controlled: {"unit", "turn"}.
func _first_party_skip(snap: Dictionary) -> Dictionary:
	var battle := new_battle(snap)
	var skips := []
	battle.turn_skipped.connect(func(unit_id): if String(unit_id).begins_with("P"): skips.append({"unit": unit_id, "turn": battle.turn}))
	await battle.run(ScriptedController.new())
	return skips[0]


static func _write(path: String, text: String) -> void:
	var file := FileAccess.open(path, FileAccess.WRITE)
	file.store_string(text)
	file.close()
