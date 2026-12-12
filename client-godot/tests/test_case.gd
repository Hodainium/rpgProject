## Base class for the in-house GDScript tests (spec "Test runner"). Every method named test_* is a test.
## Tests may await; run_tests.gd awaits each one.
class_name TestCase
extends RefCounted

const FIXTURES: String = "res://tests/fixtures/"
const GOLDEN: String = "res://tests/fixtures/golden/"

## Set by the runner: a node inside the scene tree to hang battles on.
var host: Node
## Set by the runner when started with --update-goldens.
static var update_goldens: bool = false

var failures := PackedStringArray()
## Why the test did not run ("" = it ran); set by skip_in_export().
var skipped: String = ""
## Errors this test causes on purpose (expect_error); any other script or engine error fails it (ScriptErrorLog).
var expected_errors: Array[String] = []
var _battles: Array[Battle] = []
static var _content: ContentIndex


## True inside an exported build (spec playable-demo 3.12, the `full` level), where project source, export presets
## and the editor's files are not in the pack: the test returns at once and counts as skipped. Only for tests that
## read source or editor files; game behaviour must be tested in every build.
func skip_in_export() -> bool:
	if OS.has_feature("template"):
		skipped = "reads project source (exported build)"
		return true
	return false


## Arguments for a child Godot process (OS.execute with OS.get_executable_path()) that opens `scene` with `user_args`:
## the project path and scene in the editor binary, build_entry's --scene user arg in an exported dev or full build
## (export templates take no scene on the command line; spec playable-demo 3.12). Engine flags go before these.
static func scene_args(scene: String, user_args: Array) -> PackedStringArray:
	var args := PackedStringArray(["--", "--scene", scene] if OS.has_feature("template")
		else ["--path", ProjectSettings.globalize_path("res://"), scene, "--"])
	for arg in user_args:
		args.append(str(arg))
	return args


func check(condition: bool, message: String) -> void:
	if not condition:
		failures.append(message)


func eq(actual: Variant, expected: Variant, message: String = "") -> void:
	if typeof(actual) != typeof(expected) and not (_is_number(actual) and _is_number(expected)):
		failures.append("%s: expected %s (%s), got %s (%s)" % [message, expected, type_string(typeof(expected)), actual, type_string(typeof(actual))])
	elif actual != expected:
		failures.append("%s: expected %s, got %s" % [message, expected, actual])


## The test causes an error whose text contains `part` on purpose (once per call). The runner fails a test on every
## other script or engine error, and when an expected one never comes.
func expect_error(part: String) -> void:
	expected_errors.append(part)


## Spec hash-id-lists H5: a value the run hash cannot encode (RunCanonical) only logs a push_error, which passes silently, so the
## runner fails any test during which the encoder refused a value, unless the test expects exactly that many refusals.
var expected_hash_refusals: int = 0


func expect_hash_refusals(count: int) -> void:
	expected_hash_refusals += count


## Called by run_tests.gd with how many values RunCanonical refused during the test.
func check_hash_refusals(found: int) -> void:
	if found != expected_hash_refusals:
		failures.append("the run hash refused %d value(s) it cannot encode (RunCanonical; expected %d): something put an Object, a Vector or a fractional number into the run state" % [found, expected_hash_refusals])


## Called by run_tests.gd with the errors caught during the test: expected ones are consumed, the rest are failures.
func check_errors(found: Array[String]) -> void:
	for text in found:
		var at := -1
		for index in expected_errors.size():
			if text.contains(expected_errors[index]):
				at = index
				break
		if at >= 0:
			expected_errors.remove_at(at)
		else:
			failures.append(text)
	for part in expected_errors:
		failures.append("expected an error containing '%s'; none came" % part)
	expected_errors.clear()


func after_each() -> void:
	ServerLink.go_offline_after_seconds = 0.0   # spec run-completion R10: a test that tests the delay never leaks it
	for battle in _battles:
		if is_instance_valid(battle):
			battle.free()
	_battles.clear()
	# A test that switches GodotGAS cues on (or off) for itself never leaks it into the next test of its shard, even when it
	# stops halfway on a failed check: the process default comes back here (FxManager's rule: off headless).
	var cues: Node = (Engine.get_main_loop() as SceneTree).root.get_node_or_null("GameplayCueManager") \
			if Engine.get_main_loop() is SceneTree else null
	if cues != null:
		cues.suppress_cues = DisplayServer.get_name() == "headless"


static func fixtures() -> ContentIndex:
	if _content == null:
		_content = ContentIndex.new(FIXTURES)
	return _content


## A RunController under `host`, started on the fixtures with the given party and seed (for RunPlayer runs).
static func start_run(host_node: Node, seed_text: String, party: Array = ["fixture.character.knight",
		"fixture.character.medic", "fixture.character.rogue"]) -> RunController:
	var run := RunController.new()
	host_node.add_child(run)
	var error := run.start_run(fixtures(), party, seed_text)
	if error != "":
		push_error("TestCase.start_run: " + error)
	return run


## A BattleSnapshot dictionary in the C# field order. party: [[slot, "unit name"], ...].
static func snapshot(encounter: String, party: Array, seed_text: String = "1", battle_id: String = "") -> Dictionary:
	var members: Array = []
	for member in party:
		members.append({"slot": member[0], "unitDefId": "fixture.unit." + member[1], "level": 1})
	return {
		"schemaVersion": 1,
		"battleId": battle_id if battle_id != "" else "%s-seed-%s" % [encounter, seed_text],
		"seed": seed_text,
		"encounterId": "fixture.encounter." + encounter,
		"party": members,
	}


static func squad_snapshot(seed_text: String = "42") -> Dictionary:
	return snapshot("squad", [[1, "striker"], [2, "sweeper"], [3, "support"], [4, "poisoner"]], seed_text)


func new_battle(snap: Dictionary, gate: PresentationGate = null) -> Battle:
	var battle := Battle.new()
	host.add_child(battle)
	_battles.append(battle)
	var error := battle.setup(snap, fixtures(), gate)
	check(error == "", "battle setup failed: " + error)
	return battle


## Plays a battle with the scripted party policy and returns the ReplayRequest it produced.
func record(snap: Dictionary, gate: PresentationGate = null) -> Dictionary:
	var battle := new_battle(snap, gate)
	var controller := ScriptedController.new()
	await battle.run(controller)
	check(battle.runner_error == "", "recording hit a runner error: " + battle.runner_error)
	return {
		"snapshot": snap,
		"actionLog": ActionRecorder.build_log(controller.entries, battle.outcome, battle.final_hash),
	}


## Spec auto-battle: plays a battle with the player's Auto (AutoPolicy, player defaults, through ActionRecorder like
## the battle panel) and returns the ReplayRequest it produced.
func record_auto(snap: Dictionary) -> Dictionary:
	var battle := new_battle(snap)
	var recorder := ActionRecorder.new()
	recorder.autopilot = AutoPolicy.new(AutoPolicy.Options.new(), fixtures())
	await battle.run(recorder)
	check(battle.runner_error == "", "recording hit a runner error: " + battle.runner_error)
	return {"snapshot": snap, "actionLog": recorder.action_log(battle)}


## Replays a request in this process.
func replay(request: Dictionary) -> Dictionary:
	var runner := ReplayRunner.new()
	return await runner.run(request, FIXTURES, host)


## A deep copy that is safe to tamper with (parsed back like a received request: numbers become floats).
static func copy(request: Dictionary) -> Dictionary:
	return JSON.parse_string(WireJson.stringify(request))


static func _is_number(value: Variant) -> bool:
	return typeof(value) in [TYPE_INT, TYPE_FLOAT]
