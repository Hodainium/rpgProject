## Spec run-completion (5k), Godot side: every run end, won or lost, waits on "Waiting for the server…" until the server says the
## run is final (RunSummaryResponse.final), the save is kept until then, a run that ended offline is completed from Continue (or New
## run's warning) on a later launch, and Go offline is offered on the stairs' and the end's waits after go_offline_after_seconds.
## Fixtures only, the FakeBridge from test_server_mode (no network).
extends TestCase

const ServerMode := preload("res://tests/game/test_server_mode.gd")
const PARTY: Array = ["fixture.character.knight", "fixture.character.medic"]
const TWO_FLOORS: StringName = &"fixture.run.two_floors"
const RUN_ID: String = "019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a3b"
const FLOOR_SEEDS: Array = [5150, 777]

var _nodes: Array[Node] = []


func after_each() -> void:
	for node in _nodes:
		if is_instance_valid(node):
			node.queue_free()
	_nodes.clear()
	super()


func _add(node: Node) -> Node:
	host.add_child(node)
	_nodes.append(node)
	return node


static func _bridge() -> ServerMode.FakeBridge:
	var bridge := ServerMode.FakeBridge.new()
	bridge.answers = {"GetFloorSeed": [[true, {"runId": RUN_ID, "floor": 1, "floorSeed": str(FLOOR_SEEDS[1])}]]}
	return bridge


func _link(bridge: ServerMode.FakeBridge, saves: String = "") -> ServerLink:
	var link := ServerLink.new(bridge)
	link.retry_base_seconds = 0.01
	link.retry_max_seconds = 0.02
	link.poll_seconds = 0.01
	link.player = "tester"
	link.saves_dir = saves if saves != "" else "user://test_saves/%d/%s" % [OS.get_process_id(), Time.get_ticks_usec()]
	_add(link)
	return link


func _server_run(link: ServerLink, party: Array = PARTY) -> RunController:
	var run: RunController = _add(RunController.new())
	link.link(run, RUN_ID)
	eq(run.start_server_run(fixtures(), party, RUN_ID, FLOOR_SEEDS[0], TWO_FLOORS), "", "the linked run starts")
	return run


## The party falls (as a lost battle ends the run) and the commit goes out.
static func _lose(run: RunController) -> void:
	for member in run.state.party:
		member["alive"] = false
	run._end(RunState.LOST)
	run._commit_after("")


static func _summary(status: String, final: String = "None", epoch: int = 0) -> Array:
	var data := {"runId": RUN_ID, "status": status, "currentFloor": 0, "lastSeq": 0, "rulesetVersion": "x",
		"startedAt": "2026-12-12T12:00:00+00:00", "endedAt": null, "epoch": epoch}
	if final != "None":
		data["final"] = final
	return [true, data]


func _until(condition: Callable, frames: int = 600) -> bool:
	for frame in frames:
		if condition.call():
			return true
		await host.get_tree().process_frame
	return condition.call()


func _frames(count: int) -> void:
	for i in count:
		await host.get_tree().process_frame


# --- The end wait (R1-R5) --------------------------------------------------------------------------------------------

func test_a_loss_waits_until_final() -> void:
	var bridge := _bridge()
	bridge.answers["GetRun"] = [_summary("Lost"), _summary("Lost"), _summary("Lost", "Verified")]
	var link := _link(bridge)
	var run := _server_run(link)
	var ended: Array[String] = []
	run.run_ended.connect(func(status: String) -> void: ended.append(status))
	await RunPlayer.play(run, 3)
	_lose(run)
	eq(run.state.status, RunState.LOST, "the run is lost")
	eq(ended, [], "no end screen before the server says it is final")
	eq(String(link.newest_wait_key()), "end/" + RUN_ID, "the end wait")
	eq(link.waiting_text(), "Waiting for the server…", "R1: the one text")
	check(FileAccess.file_exists(link.save_path()), "R5: the save is kept while it waits")
	check(await _until(func() -> bool: return not ended.is_empty()), "Final arrives")
	eq(ended, [RunState.LOST], "then run_ended(Lost), once")
	eq(bridge.of("GetRun").size(), 3, "polled until final")
	eq(bridge.of("EndRun").size(), 0, "a loss sends no end (its death went out as an action)")
	eq(bridge.of("Resume").size(), 0, "a summary still Lost at the same epoch is no rollback")
	check(not FileAccess.file_exists(link.save_path()), "a final run leaves no save")
	eq(link.waiting_text(), "", "and no wait")


func test_a_summary_still_active_at_the_same_epoch_keeps_waiting() -> void:
	var bridge := _bridge()
	bridge.answers["GetRun"] = [_summary("Active"), _summary("Lost", "Verified")]   # read before the death was stored
	var link := _link(bridge)
	var run := _server_run(link)
	var ended: Array[String] = []
	run.run_ended.connect(func(status: String) -> void: ended.append(status))
	await RunPlayer.play(run, 2)
	_lose(run)
	check(await _until(func() -> bool: return not ended.is_empty()), "the run completes")
	eq(ended, [RunState.LOST], "as lost")
	eq(bridge.of("Resume").size(), 0, "only a new epoch rebuilds the run")


func test_a_rejected_run_stops() -> void:
	var bridge := _bridge()
	bridge.answers["GetRun"] = [_summary("Rejected", "Rejected")]
	var link := _link(bridge)
	var run := _server_run(link)
	var ended: Array[String] = []
	run.run_ended.connect(func(status: String) -> void: ended.append(status))
	await RunPlayer.play(run, 2)
	_lose(run)
	check(await _until(func() -> bool: return run.runner_error != ""), "R4: the run stops")
	check(run.runner_error.contains(link.rejected_text), "saying the server did not accept it: %s" % run.runner_error)
	eq(ended, [], "no end screen")
	check(not FileAccess.file_exists(link.save_path()), "the save is dropped (final)")


func test_a_win_ends_on_final_verified() -> void:
	var bridge := _bridge()
	bridge.answers["EndRun"] = [[true, {"runId": RUN_ID, "status": "Verifying"}]]
	bridge.answers["GetRun"] = [_summary("Verifying"), _summary("Won", "Verified")]
	var link := _link(bridge)
	var run := _server_run(link)
	var ended: Array[String] = []
	run.run_ended.connect(func(status: String) -> void: ended.append(status))
	await RunPlayer.play(run, 3)
	run.dev_win()
	run._commit_after("")
	eq(ended, [], "held")
	eq(link.waiting_text(), "Waiting for the server…", "the same wait as a loss")
	check(await _until(func() -> bool: return not ended.is_empty()), "Final arrives")
	eq(ended, [RunState.WON], "the run-end screen")
	eq(bridge.of("EndRun").size(), 1, "the end went out once")


func test_no_answer_keeps_the_wait_and_the_save() -> void:
	var bridge := _bridge()
	var link := _link(bridge)
	var run := _server_run(link)
	var ended: Array[String] = []
	run.run_ended.connect(func(status: String) -> void: ended.append(status))
	await RunPlayer.play(run, 3)
	bridge.offline = true
	_lose(run)
	await _frames(30)
	eq(ended, [], "no end screen without the server")
	eq(run.runner_error, "", "and no stop")
	eq(link.waiting_text(), "Waiting for the server…", "the wait stays")
	var saved := link.load_save()
	check(ServerLink.save_finished(saved), "the save holds the finished run: %s" % [saved.get("snapshot", {}).get("run", {}).get("status")])
	check(not saved.get("queue", []).is_empty(), "with its death still queued")


## F1, R7: the game closed at the end wait; a later launch continues the save into the same wait and completes it.
func test_completion_after_restart() -> void:
	var bridge := _bridge()
	var link := _link(bridge)
	var run := _server_run(link)
	await RunPlayer.play(run, 3)
	bridge.offline = true
	_lose(run)
	await _frames(5)
	var queued: int = link.load_save().get("queue", []).size()
	link.retire()   # the game closes
	var restarted := _bridge()
	restarted.answers["GetRun"] = [_summary("Lost"), _summary("Lost", "Verified")]
	var again := _link(restarted, link.saves_dir)
	var resumed: RunController = _add(RunController.new())
	var ended: Array[String] = []
	resumed.run_ended.connect(func(status: String) -> void: ended.append(status))
	eq(again.resume_completion(resumed, fixtures()), "", "Continue loads the finished run")
	eq(resumed.state.status, RunState.LOST, "at its end")
	eq(again.waiting_text(), "Waiting for the server…", "and waits")
	check(await _until(func() -> bool: return not ended.is_empty()), "until final")
	eq(ended, [RunState.LOST], "then the run-end screen")
	check(restarted.of("SendActions").size() > 0 and again.last_acked_seq() >= queued, "the queued death was uploaded first")
	check(not FileAccess.file_exists(again.save_path()), "and the save is gone")


func test_resume_completion_refuses_an_active_save() -> void:
	var bridge := _bridge()
	bridge.offline = true
	var link := _link(bridge)
	var run := _server_run(link)
	await RunPlayer.play(run, 3)
	await _frames(3)
	link.retire()
	var again := _link(_bridge(), link.saves_dir)
	eq(again.resume_completion(_add(RunController.new()), fixtures()), "no run to continue", "an active run is Continue's usual path")


# --- Wait timing (R10) ------------------------------------------------------------------------------------------------

func test_a_wait_keeps_its_start_when_its_text_changes() -> void:
	var link := _link(_bridge())
	eq(link.newest_wait_seconds(), -1.0, "no wait")
	link.begin_wait(&"floor/x/1", "a")
	OS.delay_msec(100)   # the wall clock: the suite runs at a fixed frame rate, faster than real time
	link.begin_wait(&"floor/x/1", "b")   # the stairs wait turns into the previous floor's verification
	check(link.newest_wait_seconds() >= 0.09, "measured from the first begin: %s" % link.newest_wait_seconds())
	link.end_wait(&"floor/x/1")
	link.begin_wait(&"floor/x/1", "c")
	check(link.newest_wait_seconds() < 0.05, "a new wait starts again")


# --- GameMain: leaving, Go offline, Continue and New run (R2, R6, R7, R9, R10) -------------------------------------------

func _game() -> GameMain:
	var game: GameMain = load("res://game/game_main.tscn").instantiate()
	game.skip_animations = true
	_add(game)
	game.content_root = FIXTURES
	game.load_content()
	await _frames(3)
	return game


func _modal_texts(game: GameMain) -> Array:
	var found: Array = []
	for screen in game.ui._stacks[&"UI.Layer.Modal"].screens():
		if screen is UIConfirm:
			found.append(screen.get_node("%Text").text)
	return found


func _write_finished_save(link: ServerLink, status: String = RunState.LOST) -> void:
	DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path(link.save_path().get_base_dir()))
	var file := FileAccess.open(link.save_path(), FileAccess.WRITE)
	file.store_string(JSON.stringify({"schemaVersion": 1, "runId": RUN_ID, "player": link.player, "floorSeeds": {},
		"snapshot": {"run": {"status": status, "structure": String(TWO_FLOORS), "floor": 0}}, "queue": [], "lastAckedSeq": 6,
		"end": {}, "epoch": 0}))
	file.close()


func test_leaving_is_blocked_during_a_loss_wait() -> void:
	var game := await _game()
	game.start_run(PARTY, "7")
	game.use_server(_link(_bridge()))
	game.set_mode("run")
	game.run.state.status = RunState.LOST
	check(game.leaving_blocked(), "R2: a lost run waiting for the server cannot be left")
	game.back_to_menu()
	eq(game.mode, "run", "Menu stays")
	game.run.state.status = RunState.ACTIVE
	game.use_server(null)


func test_go_offline_is_offered_on_the_run_waits_after_the_delay() -> void:
	var game := await _game()
	game.start_run(PARTY, "7")
	var link := _link(_bridge())
	game.use_server(link)
	game.set_mode("run")
	for key in [&"floor/r/1", &"end/r"]:
		link.begin_wait(key, "x")
		check(game.go_offline_offered(), "R9: offered on %s" % key)
		ServerLink.go_offline_after_seconds = 60.0
		check(not game.go_offline_offered(), "R10: not before go_offline_after_seconds on %s" % key)
		ServerLink.go_offline_after_seconds = 0.0
		link.end_wait(key)
	link.begin_wait(&"rebuild/r", "x")
	check(not game.go_offline_offered(), "never on the rebuild")
	link.end_wait(&"rebuild/r")
	check(not game.go_offline(), "nor without a run wait")
	game.set_mode("menu")
	for key in [&"resume", &"cards.collection", ServerLink.START_WAIT_KEY]:
		link.begin_wait(key, "x")
		check(game.go_offline_offered(), "Q3: offered on the menu's %s" % key)
		ServerLink.go_offline_after_seconds = 60.0
		check(not game.go_offline_offered(), "after the same delay on %s" % key)
		ServerLink.go_offline_after_seconds = 0.0
		link.end_wait(key)
	game.use_server(null)


func test_go_offline_from_a_run_wait_saves() -> void:
	var game := await _game()
	var bridge := _bridge()
	var link := _link(bridge)
	game.use_server(link)
	game._new_run()
	link.link(game.run, RUN_ID)
	eq(game.run.start_server_run(game.content, PARTY, RUN_ID, FLOOR_SEEDS[0], TWO_FLOORS), "", "a linked run")
	await RunPlayer.play(game.run, 2)
	bridge.offline = true
	_lose(game.run)
	eq(String(link.newest_wait_key()), "end/" + RUN_ID, "at the end wait")
	check(game.go_offline(), "F11: Go offline from the end wait")
	eq(game.mode, "menu", "back on the main menu")
	check(game.server == null, "in local mode")
	await _frames(2)
	eq(_modal_texts(game), [game.saved_offline_text], "R9: the dialog says the run is saved")
	check(ServerLink.save_finished(ServerLink.read_save(link.save_path())), "and the save holds it")
	game.server_save_path = link.save_path()   # the Settings player's save, as offline Continue finds it
	check(await game.pending_completion(), "New run sees it (offline)")
	var info: Dictionary = await game.can_continue()
	check(info["enabled"] and info.get("completion", false) and info["subtitle"].ends_with(game.not_completed_text),
		"R7: Continue offers it: %s" % [info])
	link.forget_save()


func test_new_run_warns_on_pending_completion() -> void:
	var game := await _game()
	var bridge := _bridge()
	bridge.answers["GetCurrentRun"] = [_summary("Active")]
	bridge.answers["GetRun"] = [_summary("Lost")]
	var link := _link(bridge)
	game.use_server(link)
	game.set_mode("menu")
	_write_finished_save(link)
	var answer := [null]
	var asking := func() -> void: answer[0] = await game.offer_pending_completion()
	asking.call()
	check(await _until(func() -> bool: return _modal_texts(game).has(game.pending_completion_text)), "R6: the warning")
	for screen in game.ui._stacks[&"UI.Layer.Modal"].screens():
		if screen is UIConfirm:
			screen.decided.emit(false)   # Cancel
	check(await _until(func() -> bool: return answer[0] != null), "answered")
	eq(answer[0], true, "the caller must not start a run")
	eq(game.mode, "menu", "Cancel starts nothing")
	eq(bridge.of("StartRun").size(), 0, "and abandons nothing")
	check(FileAccess.file_exists(link.save_path()), "the save is kept")
	var menu := game.find_child("NewRun", true, false)
	check(menu != null and menu.before_open.is_valid(), "the main menu's New run asks it first")
	link.forget_save()
	game.use_server(null)


## Review fixes: a run that became final while the player was away is still offered, and Continue shows its end screen after one
## poll; in local mode an own-account link (no name until it signs in) finds the save by the save's own player name.
func test_a_run_final_while_away_still_shows_its_end_screen() -> void:
	var game := await _game()
	var bridge := _bridge()
	var link := _link(bridge)
	game.use_server(link)
	game._new_run()
	link.link(game.run, RUN_ID)
	eq(game.run.start_server_run(game.content, PARTY, RUN_ID, FLOOR_SEEDS[0], TWO_FLOORS), "", "a linked run")
	await RunPlayer.play(game.run, 2)
	bridge.offline = true
	_lose(game.run)
	check(game.go_offline(), "Go offline at the end wait")
	game.server_save_path = link.save_path()
	await _frames(2)
	var back := _bridge()
	back.answers["GetRun"] = [_summary("Lost", "Verified")]   # verified meanwhile
	var own := _link(back, link.saves_dir)
	own.player = ""   # the own account: its name comes at sign-in
	eq(game.continue_completion(own), "", "Continue finds the save")
	var ended: Array[String] = []
	game.run.run_ended.connect(func(status: String) -> void: ended.append(status))
	check(await _until(func() -> bool: return not ended.is_empty()), "the end screen after one poll")
	eq(ended, [RunState.LOST], "as lost")
	eq(game.mode, "end", "on the end screen")
	check(not FileAccess.file_exists(link.save_path()), "the save is gone")
	game.use_server(null)


func test_a_second_completion_of_the_same_run_starts_nothing() -> void:
	var bridge := _bridge()
	bridge.answers["GetRun"] = [_summary("Lost"), _summary("Lost"), _summary("Lost", "Verified")]
	var link := _link(bridge)
	var run := _server_run(link)
	var ended: Array[String] = []
	run.run_ended.connect(func(status: String) -> void: ended.append(status))
	await RunPlayer.play(run, 2)
	_lose(run)
	link._complete(run)   # as a 1103 rebuild that comes back Lost would
	check(await _until(func() -> bool: return not ended.is_empty()), "the run completes")
	await _frames(20)
	eq(ended, [RunState.LOST], "once")
	eq(link.waiting_text(), "", "and its wait ended")


## Found in e2e reward_stars: a new run replaces (and frees) one that still waits for its end. The old wait lets go without a script
## error, and the new run's own end is waited for and shown as usual.
func test_a_run_replaced_during_its_end_wait_lets_go() -> void:
	var bridge := _bridge()
	bridge.answers["GetRun"] = [_summary("Lost")]
	var link := _link(bridge)
	var first := _server_run(link)
	await RunPlayer.play(first, 2)
	_lose(first)
	eq(String(link.newest_wait_key()), "end/" + RUN_ID, "the first run waits for its end")
	check(await _until(func() -> bool: return bridge.of("GetRun").size() >= 2), "and polls")
	var second := _server_run(link)
	check(link._completing == null, "the link forgot the first run")   # before free(): a freed object also equals null
	first.free()
	eq(link.waiting_text(), "", "and nobody waits on it any more")
	var polls := bridge.of("GetRun").size()
	await _frames(20)
	eq(bridge.of("GetRun").size(), polls, "its polls stop")
	bridge.answers["GetRun"] = [_summary("Lost"), _summary("Lost", "Verified")]
	var ended: Array[String] = []
	second.run_ended.connect(func(status: String) -> void: ended.append(status))
	await RunPlayer.play(second, 2)
	_lose(second)
	eq(String(link.newest_wait_key()), "end/" + RUN_ID, "the second run waits for its own end")
	check(await _until(func() -> bool: return not ended.is_empty()), "which arrives")
	eq(ended, [RunState.LOST], "once")
	eq(link.waiting_text(), "", "and its wait ended")


## Found in e2e completion_tamper: a lost run with a cheated step is rolled back terminally (the server cannot resume a run no
## longer in play); a new epoch seen before `final`, then GET /resume's 1101, stops the run as rejected, not with the raw refusal.
func test_a_terminal_rollback_at_the_end_stops_as_rejected() -> void:
	var bridge := _bridge()
	bridge.answers["GetRun"] = [_summary("Lost", "None", 1)]
	bridge.answers["Resume"] = [[false, {"status": 409, "errorCode": 1101, "title": "Run not active", "detail": ""}]]
	var link := _link(bridge)
	var run := _server_run(link)
	var ended: Array[String] = []
	run.run_ended.connect(func(status: String) -> void: ended.append(status))
	await RunPlayer.play(run, 2)
	_lose(run)
	check(await _until(func() -> bool: return run.runner_error != ""), "the run stops")
	eq(run.runner_error, "server: " + link.rejected_text, "as rejected")
	eq(ended, [], "no end screen")


func test_final_is_read_before_the_epoch() -> void:
	var bridge := _bridge()
	bridge.answers["GetRun"] = [_summary("Rejected", "Rejected", 1)]   # the terminal rollback's epoch and its final together
	var link := _link(bridge)
	var run := _server_run(link)
	await RunPlayer.play(run, 2)
	_lose(run)
	check(await _until(func() -> bool: return run.runner_error != ""), "the run stops")
	eq(run.runner_error, "server: " + link.rejected_text, "as rejected")
	eq(bridge.of("Resume").size(), 0, "without trying to rebuild")


## A RunResumeResponse for `log`: its last checkpoint and the tail after it.
static func _resume_answer(log: Array) -> Array:
	var checkpoint := 0
	for index in log.size():
		if log[index].has("snapshot"):
			checkpoint = index
	var tail: Array = log.slice(checkpoint + 1).map(func(request: Dictionary) -> Dictionary:
		var copy := request.duplicate(true)
		copy.erase("snapshot")
		return copy)
	return [true, {"runId": RUN_ID, "status": "Lost", "floorSeeds": [{"runId": RUN_ID, "floor": 0, "floorSeed": str(FLOOR_SEEDS[0])}],
		"checkpointSeq": int(log[checkpoint]["seq"]), "snapshot": log[checkpoint]["snapshot"], "tail": tail}]


## Spec run-completion F8: Continue for a finished save whose queued death the server refuses with 1103 (it already holds the
## death, from an earlier attempt whose answer was lost): the save is dropped, the run is rebuilt from the server's log as today,
## still Lost, and completes once.
func test_completion_conflict() -> void:
	var bridge := _bridge()
	bridge.offline = true   # the whole run is played offline: everything, the death included, stays queued
	var link := _link(bridge)
	var run := _server_run(link, ["fixture.character.medic"])   # a lone medic loses the first floor (a real fight to replay)
	await RunPlayer.play(run)
	eq(run.state.status, RunState.LOST, "the party falls in a real battle")
	await _frames(5)
	var hash := run.state.run_hash()
	var log: Array = link.load_save().get("queue", [])   # the server accepted them all from an attempt whose answer was lost
	check(not log.is_empty() and int(link.load_save().get("lastAckedSeq", -1)) == 0, "everything, the death included, is queued")
	link.retire()
	var restarted := _bridge()
	restarted.answers["SendActions"] = [[false, {"status": 409, "errorCode": 1103, "title": "Sequence conflict", "detail": ""}]]
	restarted.answers["Resume"] = [_resume_answer(log)]
	restarted.answers["GetRun"] = [_summary("Lost"), _summary("Lost", "Verified")]
	var again := _link(restarted, link.saves_dir)
	var resumed: RunController = _add(RunController.new())
	var ended: Array[String] = []
	resumed.run_ended.connect(func(status: String) -> void: ended.append(status))
	var sources: Array[String] = []
	again.resumed.connect(func(source: String) -> void: sources.append(source))
	eq(again.resume_completion(resumed, fixtures()), "", "Continue loads the finished run")
	check(await _until(func() -> bool: return not ended.is_empty() or resumed.runner_error != ""), "the run completes")
	eq(resumed.runner_error, "", "no stop")
	eq(sources, ["save", "server"], "rebuilt from the server's log after the 1103")
	eq(restarted.of("Resume").size(), 1, "through GET /resume, once")
	eq(resumed.state.status, RunState.LOST, "still lost")
	eq(resumed.state.run_hash(), hash, "at the server's state")
	eq(ended, [RunState.LOST], "the end screen, once")
	check(not FileAccess.file_exists(again.save_path()), "and the save is gone")
