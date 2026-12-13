## Drives one run (spec game-skeleton, section 2). Holds no UI: screens call its methods and listen to its signals.
##
## Every change to run state goes through a method here, is logged in run_log, and draws only from the run's seeded
## streams (RunSeeds), so a seed plus the same choices always gives the same run. Event outcomes and item hooks
## (RunOutcome subclasses) call the public "outcome API" methods below.
class_name RunController
extends Node

signal run_started
signal floor_entered(floor_index: int)
signal room_entered(cell: int)
## A battle is ready: the screen shows the room, then calls fight() with its controller and gate.
signal battle_requested(snapshot: Dictionary)
signal battle_started(battle: Battle)
signal battle_finished(outcome: String)
signal event_page_shown(event_id: StringName, page: int)
## Event results (user, 2026-11-22): a choice ended its event; `result` is {"event", "title", "text", "lines"} (what it
## changed, read from the run's state before and after). Presentation only: never hashed, logged or saved.
signal event_resolved(result: Dictionary)
signal pickups_shown(cell: int)
signal party_changed
signal room_cleared(cell: int)
signal run_ended(status: String)
## The run stopped on a runner error (broken content; not a loss). Its text also goes out as a Notification.
signal stopped(error: String)
## The console's `reveal` (spec dev-tools 3.2): the map view should show every room.
signal map_revealed
## Spec server-authority 2.1 (server mode): the run needs the seed of floor `floor_index` from the server. Emitted once
## per floor, at next_floor; whoever links the run to the server answers with provide_floor_seed().
signal floor_seed_needed(floor_index: int)
## The run now stands waiting for floor `floor_index`'s seed (the rest stop is over, or there is none): the connecting
## pop-up shows from here, not while the seed is only being asked for in the background.
signal floor_waiting(floor_index: int)
## Spec server-authority 2.2 (journal on): the RunActionRequests (wire dictionaries, seq order) one player action
## logged, built after the action so each carries the state hash after it and, on checkpoints, the RunSnapshot.
signal actions_committed(requests: Array)
## Spec main-menu M5: a player action finished (every mode, journal or not): GameMain rewrites the local save.
signal action_committed
## Spec server-authority 2.3, run-completion R2 (verify_ends on): the run ended and waits for the server; `end_request` is a
## win's RunEndRequest {seq, status: "Won", runHash, snapshot}, or {} for a loss (its death went out with actions_committed,
## just before). run_ended follows only through confirm_end().
signal run_verifying(end_request: Dictionary)

var content: ContentIndex
var structure: RunStructure
var state: RunState
var run_log: Array[Dictionary] = []
var warnings := PackedStringArray()
## Set when content is broken mid-run (a runner error). The run stops; it is not a loss.
var runner_error: String = ""
## Local mode: battles accept dev decisions (spec dev-tools 3.6). Slice 2 turns it off when connected.
var allow_dev: bool = true
## The battle waiting for fight(): {"cell", "encounter", "enemies", "label"}.
## Journaled actions since the last one that carried a snapshot (spec run-verify 2.2).
var _since_checkpoint: int = 0
## The battle waiting in the current room. Held by the RunState (spec run-verify: it is part of the run hash).
var pending_battle: Dictionary:
	get:
		return state.pending_battle if state != null else _no_data
	set(value):
		if state != null:
			state.pending_battle = value
## Returned by the properties above before a run has a state.
var _no_data: Dictionary = {}
## The battle fight() is playing, from battle_started until battle_finished (null otherwise): a view made after
## battle_started reads it here (spec ui-fixes B3).
var current_battle: Battle
## The last battle's events (see _record_battle), for the dev report.
var battle_log: Array[Dictionary] = []
## The item whose run hook is running (null otherwise); an empty RemoveItem in a hook removes it.
var hook_item: ItemDefinition
## Spec food-items 3.1: the slot of the member holding hook_item while its hook runs (0 otherwise); ApplyHolderEffect
## targets it. Transient: never logged, hashed or snapshotted.
var hook_slot: int = 0
## True while the rewards of the battle that wins the run are granted: a CHOOSE gift goes FIRST (no pick can follow).
## Transient, like hook_slot.
var _choose_off := false
## Spec playable-demo 3.1: what run_summary() can't read from the log (coins in and out, enemies beaten). Never hashed.
var _tally: Dictionary = {}
## Spec daily-challenges 3.2 (slice 4l): the run stats (a RunStats tag -> count), Lyra's stat tags. Reset at the start and on
## load_snapshot, so a step's replay counts only its own actions. Never hashed, never in a snapshot, never in the log.
var stats: Dictionary = {}

var _directive: String = ""
var _directive_page: int = 0
var _directive_encounter: EncounterDefinition
## Spec keys-and-gear 2.3: while a chest opens, its stream (gifts by query draw from it) and what came out.
var _chest_rng: RandomNumberGenerator
var _chest_gifts := PackedStringArray()
## Spec floor-chests 2.2: the serial of the chest opening now (-1 = none): its items and armor become pickups beside it.
var _opening_chest: int = -1
## Spec boss-drops 2.1: the cell whose won battle's rewards are being granted (-1 = none): their items and armor land on its
## floor as pickups. Transient, like _opening_chest.
var _drop_cell: int = -1
## Spec boss-drops 2.1: the encounter whose rewards land now (for the ItemDropped toast). Transient.
var _drop_encounter: EncounterDefinition
## Spec event-items: RANDOM recipients drawn in the current action (the k in "floor/<n>/recipient/<cell>/<k>").
var _recipient_draws: int = 0
## Event results: the state a choice started from (set in _do_choose, read when it resolves), and the last choice's
## result while its event goes on ({} when none). Presentation only.
var _receipt_before: Dictionary = {}
var last_event_result: Dictionary = {}
## Whether choices build their result (review fix): off headless (the verifier, the bots, the seed tools), so a choose
## costs no field battles there; a test that checks results turns it on.
var event_results: bool = DisplayServer.get_name() != "headless"
## The result lines' formats (GameMain's `event_result_text`; none = the defaults).
var result_text: EventResultText = EventResultText.defaults()
## Spec server-authority 2.1 (server mode): the floor enter_floor() waits on until its seed arrives
## ({"floor": int, "choice": StringName}, else empty), and the floors whose seed was asked for.
var _waiting_floor: Dictionary:
	get:
		return state.waiting_floor if state != null else _no_data
	set(value):
		if state != null:
			state.waiting_floor = value
var _requested_floors: Array[int] = []
## Spec server-authority Part B (server mode, set by ServerLink.link): `journal` builds a RunActionRequest for every
## logged entry (actions_committed); `verify_ends` holds a won or lost run (spec run-completion R2) until confirm_end(). Both
## off in local mode, where nothing below runs and every log, hash and golden is unchanged.
var journal: bool = false
var verify_ends: bool = false
## run_log entries already committed (the next one is seq _committed + 1), and each battle's conditions by battle id
## (they travel in the queued action only, never in run_log).
var _committed: int = 0
var _battle_conditions: Dictionary = {}

## Spec keys-and-gear 3.2: run modifier tags on held items and worn equipment.
const KEYS_DOUBLE_TAG: StringName = &"Run.Keys.Double"
const CHEST_DOUBLE_TAG: StringName = &"Run.Chest.Double"
const CHEST_NO_KEY_TAG: StringName = &"Run.Chest.NoKey"
## Spec floor-chests 2.2: a chest's pickups are numbered from here in their cell (1000+ is the dev spawn).
const CHEST_PLACEMENT: int = 2000
## Spec boss-drops 2.1: what a won battle drops (its enemies' drops, its encounter's reward items and armor) is numbered from
## here in its cell.
const DROP_PLACEMENT: int = 3000


# --- Run and floors -------------------------------------------------------------------------------------------------

## Starts a run with 1-4 characters (ids of CharacterDefinitions) and a seed typed as a decimal string or seed code.
## `run_id` names the RunStructure; empty picks it as pick_run() does (spec playable-demo 2.2).
func start_run(content_index: ContentIndex, character_ids: Array, seed_text: String, run_id: StringName = &"",
		card_pool: Variant = null) -> String:
	var error := _begin_run(content_index, character_ids, seed_text, run_id, false, card_pool)
	if error != "":
		return error
	return _commit_after(_open_run())


## Spec server-authority 2.1 (server mode): starts the run the server opened as `server_run_id`, with floor 0's issued
## seed. Every stream then comes from issued floor seeds (SeedSource); each later floor waits for its own.
func start_server_run(content_index: ContentIndex, character_ids: Array, server_run_id: String, floor_seed: int,
		run_id: StringName = &"", card_pool: Variant = null) -> String:
	var error := _begin_run(content_index, character_ids, "0", run_id, false, card_pool)
	if error != "":
		return error
	state.run_id = server_run_id
	state.floor_seeds[0] = floor_seed
	allow_dev = false  # battles take no dev decisions while connected
	run_log[0].erase("seed")
	run_log[0]["runId"] = server_run_id
	run_log[0]["floorSeed"] = str(floor_seed)
	_requested_floors.assign([0])
	return _commit_after(_open_run())


## Server mode: the issued seed of floor `floor_index` arrived. Ignored when it is already known; resumes a floor
## waiting for it.
func provide_floor_seed(floor_index: int, floor_seed: int) -> String:
	if state == null or state.floor_seeds.is_empty() or state.floor_seeds.has(floor_index):
		return ""
	state.floor_seeds[floor_index] = floor_seed
	if _waiting_floor.get("floor", -1) != floor_index:
		return ""
	var waiting := _waiting_floor
	_waiting_floor = {}
	return enter_floor(floor_index, waiting["choice"])


## The floor waiting for its seed from the server (server mode), or -1.
func waiting_for_floor() -> int:
	return int(_waiting_floor.get("floor", -1))


## Spec server-authority 3.7: the server refused something the run can't go on without (not a loss). The run stops
## like on a runner error: stopped(error) and a Notification.
func stop_on_server_error(error: String) -> void:
	_stop("server: " + error)


func _open_run() -> String:
	run_started.emit()
	_send(GameplayMessageRouter.RUN_STARTED, &"Verb.Start", &"", structure.id)
	return enter_floor(0)


## Plays one room or one hand-made floor (spec dev-tools 2.2) with a fresh party. Unsaved or in-memory content in the
## request is played as it is (through a ContentIndex overlay); the run is marked dev and sandbox.
func start_sandbox(content_index: ContentIndex, request: SandboxRequest) -> String:
	var extra: Array = []
	for resource in [request.room, request.encounter, request.event, request.layout]:
		if resource != null and resource.get("id") != &"":
			extra.append(resource)
	if request.room == null and request.layout == null:
		return _stop("a sandbox needs a room or a layout")
	if request.room != null and request.room.id == &"":
		return _stop("the room needs an id before it can be played")
	var error := _begin_run(content_index.overlay(extra), request.party, str(request.seed), &"", true)
	if error != "":
		return error
	state.sandbox = true
	state.dev = true
	run_log.append({"type": "sandbox", "room": String(request.room.id) if request.room != null else "",
		"layout": String(request.layout.id) if request.layout != null else "", "depth": request.depth,
		"chapter": String(request.chapter_id), "seed": str(request.seed)})
	run_started.emit()
	_send(GameplayMessageRouter.RUN_STARTED, &"Verb.Start", &"", structure.id, 0, [], {"sandbox": true})
	return enter_sandbox_floor(request)


## Replaces the current floor with a sandbox floor (the console's `room` / `layout` inside a running game, or a new
## sandbox run). Party and inventory are kept.
func enter_sandbox_floor(request: SandboxRequest) -> String:
	var chapter := _sandbox_chapter(request)
	if chapter == null:
		return _stop("the content has no chapter for the sandbox")
	_reset_floor(request.depth, chapter)
	var pools := _pools()
	var generator := FloorGenerator.new(content, structure, state.run_seed, request.depth)
	var result: Dictionary
	if request.layout != null:
		result = generator.from_layout(request.layout, chapter, pools)
	else:
		result = generator.single_room(request.room, chapter, pools, request.encounter, request.event)
	if result["error"] != "":
		return _stop("sandbox: %s" % result["error"])
	_install_floor(result["map"], pools, request.layout != null, generator)
	if request.room != null and runner_error == "":
		_enter_cell(state.map.start)
	return runner_error


func _sandbox_chapter(request: SandboxRequest) -> ChapterDefinition:
	if request.chapter_id != &"":
		return content.chapters.get(request.chapter_id)
	var ids := content.chapters.keys()
	ids.sort_custom(func(a, b) -> bool: return String(a) < String(b))
	if request.room != null:
		for id in ids:
			if TagMatch.matches(content.chapters[id].room_query, request.room.tags):
				return content.chapters[id]
	return content.chapters[ids[0]] if not ids.is_empty() else null


## The RunStructure to start (spec playable-demo 2.2): `run_id` when given; else the only run; else the one flagged
## default_run. `lenient` (sandboxes, which only need a run's slots and fallback item) falls back to the first id.
## {"run": RunStructure or null, "error": String}.
static func pick_run(content_index: ContentIndex, run_id: StringName = &"", lenient: bool = false) -> Dictionary:
	var ids := content_index.runs.keys()
	ids.sort_custom(func(a, b) -> bool: return String(a) < String(b))
	if run_id != &"":
		if not content_index.runs.has(run_id):
			return {"run": null, "error": "unknown run '%s'" % run_id}
		return {"run": content_index.runs[run_id], "error": ""}
	if ids.is_empty():
		return {"run": null, "error": "the content root has no RunStructure"}
	if ids.size() == 1:
		return {"run": content_index.runs[ids[0]], "error": ""}
	for id in ids:
		if content_index.runs[id].default_run:
			return {"run": content_index.runs[id], "error": ""}
	if lenient:
		return {"run": content_index.runs[ids[0]], "error": ""}
	return {"run": null, "error": "several runs and none is default: %s" % ", ".join(ids)}


## Everything start_run does before the first floor: checks, run state, party from default loadouts, the start_run entry.
func _begin_run(content_index: ContentIndex, character_ids: Array, seed_text: String, run_id: StringName = &"",
		lenient: bool = false, card_pool: Variant = null) -> String:
	content = content_index
	if not content.problems.is_empty():
		return _stop("content problems: " + "; ".join(content.problems))
	var picked := pick_run(content, run_id, lenient)
	if picked["error"] != "":
		return _stop(picked["error"])
	structure = picked["run"]
	if structure.floors.is_empty():
		return _stop("run structure %s has no floors" % structure.id)
	var seed_value := RunSeeds.parse(seed_text)
	if seed_value < 0:
		return _stop("the seed must be a whole number from 0 to 9223372036854775807 or a seed code, got '%s'" % seed_text)
	if character_ids.is_empty() or character_ids.size() > 4:
		return _stop("pick 1 to 4 characters")
	state = RunState.new()
	if card_pool != null:
		state.set_card_pool(card_pool)  # spec card-collection 2.5: before anything is picked
	state.run_seed = seed_value
	state.run_id = "run-%d" % seed_value
	state.run_structure_id = structure.id
	run_log.clear()
	_tally = {"coinsEarned": 0, "coinsSpent": 0, "enemiesDefeated": 0}
	stats = {}
	for index in character_ids.size():
		var character: CharacterDefinition = content.characters.get(StringName(str(character_ids[index])))
		if character == null:
			return _stop("unknown character '%s'" % character_ids[index])
		state.party.append(_new_member(index + 1, character))
	state.keys = clampi(structure.starting_keys, 0, RunStructure.MAX_KEYS)
	_refresh_party(true)
	if runner_error != "":
		return runner_error
	var start_entry := {"type": "start_run", "seed": str(seed_value), "party": character_ids.duplicate()}
	if content.runs.size() > 1:
		start_entry["run"] = String(structure.id)  # only when there is a choice, so one-run logs stay unchanged
	run_log.append(start_entry)
	return ""


## The character's loadout seeds its run state once (spec 3.1): learned skills, items, equipment.
func _new_member(slot: int, character: CharacterDefinition) -> Dictionary:
	var member := {
		"slot": slot, "character": character.id, "level": 1, "xp": 0, "hp": 0, "mp": null, "energy": null, "alive": true,
		"skills": [], "items": [], "use_slots": [], "equipment": {},
	}
	var loadout := character.default_loadout
	if loadout == null:
		return member
	var base_tags: Array[StringName] = []
	for scene in character.abilities:
		base_tags.append(SkillTags.tag_of(scene))
	for scene in loadout.skills:
		var tag := SkillTags.tag_of(scene)
		if base_tags.has(tag):
			continue
		if character.skill_scene(tag) == null:
			_warn("%s's loadout gives %s, which is not in its abilities or learnable_skills; skipped" % [character.id, tag])
		elif not member["skills"].has(tag):
			member["skills"].append(tag)
	for piece in loadout.equipment:
		if piece != null:
			member["equipment"][piece.slot] = piece.id
	for item in loadout.items:
		if item == null:
			continue
		if item.is_usable() and member["use_slots"].size() >= _use_capacity(member):
			_warn("%s's loadout has more usable items than use slots; %s skipped" % [character.id, item.id])
			continue
		_place_item(member, item)
	return member


## `choice`: the chapter picked at the stairs for a CHOICE slot (spec playable-demo 3.8).
func enter_floor(floor_index: int, choice: StringName = &"") -> String:
	if not state.seeds().has_floor(floor_index):
		# Spec server-authority 2.1: the floor can't be built before its seed arrives (provide_floor_seed).
		_waiting_floor = {"floor": floor_index, "choice": choice}
		_request_floor_seed(floor_index)
		floor_waiting.emit(floor_index)   # the connecting pop-up shows the wait (no line: user, 2026-11-19)
		return ""
	var slot: FloorSlot = structure.floors[floor_index]
	var picked := slot.pick_chapter(state.run_seed, floor_index, chapter() if state.chapter_id != &"" else null, choice,
		state.seeds())
	if picked["error"] != "":
		return _stop("%s: %s" % [structure.id, picked["error"]])
	var chapter: ChapterDefinition = picked["chapter"]
	_reset_floor(floor_index, chapter)
	var pools := _pools()
	var generator := FloorGenerator.new(content, structure, state.run_seed, floor_index, state.seeds())
	var result: Dictionary
	if slot.layout != null:
		result = generator.from_layout(slot.layout, chapter, pools)
	else:
		result = generator.generate(chapter, slot.rooms_from_any_chapter, pools)
	if result["error"] != "":
		return _stop("floor %d: %s" % [floor_index, result["error"]])
	_install_floor(result["map"], pools, true, generator)
	return runner_error


func _reset_floor(floor_index: int, chapter: ChapterDefinition) -> void:
	state.floor_index = floor_index
	state.chapter_id = chapter.id
	state.field_actions_on_floor = 0
	state.gifts_on_floor = 0
	state.boss_cleared = false
	state.event = {}
	pending_battle = {}
	state.golden_key = false  # spec keys-and-gear 2.2: a golden key lasts one floor
	state.reveal_events = false


## The generated map becomes the current floor; the start cell is visited (and cleared, except a sandbox room, whose
## content plays when it is entered).
func _install_floor(map: FloorMap, pools: Dictionary, clear_start: bool, generator: FloorGenerator = null) -> void:
	state.seen_items.assign(pools["seen"])
	state.seen_events.assign(pools.get("seen_events", []))  # spec unique-events 2.1
	var fallbacks := 0
	for index in map.cells:
		if map.cells[index].get("fallback", false):
			fallbacks += 1
	if fallbacks > 0:
		_tally["eventFallbacks"] = int(_tally.get("eventFallbacks", 0)) + fallbacks  # spec unique-events 2.2
	_count_drained(generator)
	_tally_left_behind(state.map)  # spec floor-chests 2.4: what the floor being left still held (once the new one exists)
	state.map = map
	state.current_cell = state.map.start
	state.map.cells[state.map.start]["visited"] = true
	state.map.cells[state.map.start]["cleared"] = clear_start
	print("RunController: seed %d, floor %d (%s), %d rooms, %d generation attempt(s)"
		% [state.run_seed, state.floor_index, state.chapter_id, state.map.cells.size(), state.map.attempts])
	_run_hooks("on_floor_start")
	floor_entered.emit(state.floor_index)
	var chapter: ChapterDefinition = content.chapters.get(state.chapter_id)
	_send(GameplayMessageRouter.RUN_FLOOR_ENTERED, &"Verb.Enter", &"", state.chapter_id, state.floor_index + 1, [],
		{"chapterName": chapter.display_name if chapter != null and chapter.display_name != "" else String(state.chapter_id)})


## Spec run-verify 2.7 (the floor read model): what a verified floor looked like when the run entered it. Take it right after
## `floor_entered`, before anything is visited: the floor, its chapter, a hash of the generated map and, per room, its role,
## room, content kind and the pickups on offer. Plain data for the server to keep and serve, never read back by the run.
func floor_digest() -> Dictionary:
	var rooms: Array = []
	for index in state.map.sorted_indices():
		var data: Dictionary = state.map.cells[index]
		var content: Dictionary = data["content"]
		var room := {"cell": index, "role": str(data["role"]), "room": String(data["room"]), "kind": str(content["kind"])}
		if String(content.get("encounter", "")) != "":
			room["encounter"] = String(content["encounter"])
		if String(content.get("event", "")) != "":
			room["event"] = String(content["event"])
		if not data["pickups"].is_empty():
			room["offers"] = RunWire.offers(state, index)
		rooms.append(room)
	return {"floor": state.floor_index, "chapter": String(state.chapter_id),
		"floorHash": StateHasher.sha256_hex("\n".join(state.map.canonical_lines())), "rooms": rooms}


## After the boss: the next floor, or the run is won after the last one (that happens in _clear_room).
## `chapter_id`: the route picked at the stairs when the next floor is a CHOICE (next_floor_choices()).
func next_floor(chapter_id: StringName = &"") -> String:
	return _commit_after(_do_next_floor(chapter_id))


func _do_next_floor(chapter_id: StringName = &"") -> String:
	if _gift_block() != "":
		return _gift_block()
	if not _active() or not state.boss_cleared or state.floor_index + 1 >= structure.floors.size() or state.sandbox \
			or not state.event.is_empty():
		return "the next floor is not open"
	var choices := next_floor_choices()
	var entry := {"type": "next_floor", "floor": state.floor_index}
	if choices.size() > 1:
		if not choices.any(func(chapter: ChapterDefinition) -> bool: return chapter.id == chapter_id):
			return "pick the next floor: %s" % ", ".join(choices.map(func(chapter: ChapterDefinition) -> String:
				return String(chapter.id)))
		entry["chapter"] = String(chapter_id)  # only on a choice, so older logs are unchanged
	run_log.append(entry)
	add_stat(RunStats.FLOORS_DESCENDED)
	if state.seeds().server_mode():
		_request_floor_seed(state.floor_index + 1)  # spec server-authority 2.1: asked now, the rest stop hides the wait
	# Spec playable-demo 3.11 (D29): the rest stop opens first; the next floor starts when it ends.
	if structure.rest_event != null:
		state.event = {"cell": -1, "event": structure.rest_event.id, "page": 0, "rest_to": state.floor_index + 1,
			"chapter": String(chapter_id)}
		event_page_shown.emit(structure.rest_event.id, 0)
		return ""
	return enter_floor(state.floor_index + 1, chapter_id)


## Spec playable-demo 3.8: the chapters the player picks between at the stairs ([] unless the next floor is a CHOICE).
func next_floor_choices() -> Array[ChapterDefinition]:
	var result: Array[ChapterDefinition] = []
	if state == null or state.floor_index + 1 >= structure.floors.size():
		return result
	var slot: FloorSlot = structure.floors[state.floor_index + 1]
	if slot.pick == FloorSlot.Pick.CHOICE:
		result.assign(slot.chapters)
	return result


func chapter() -> ChapterDefinition:
	return content.chapters.get(state.chapter_id)


func is_last_floor() -> bool:
	return state.floor_index + 1 >= structure.floors.size()


## Spec playable-demo 3.1: the run so far for the end screen and the play report. Read-only; counted from run_log,
## plus coins and enemies beaten (tallied as they happen). {} before a run starts.
func run_summary() -> Dictionary:
	if state == null:
		return {}
	var counts := {"battle_won": 0, "battle_lost": 0, "take": 0, "armor": 0, "choose": 0, "field": 0, "next_floor": 0,
		"give_to": 0}
	for entry in run_log:
		match str(entry["type"]):
			"battle":
				counts["battle_won" if entry["outcome"] == Battle.VICTORY else "battle_lost"] += 1
			"take", "buy":
				if entry.get("kind", "") != FloorGenerator.KEYS_KIND:
					counts["armor" if entry.get("kind", "") == FloorGenerator.EQUIPMENT_KIND else "take"] += 1
			"choose", "field", "next_floor", "give_to":
				counts[entry["type"]] += 1
	var room := current_room() if state.map != null and state.current_cell >= 0 else null
	var summary := {
		"status": state.status, "run": String(state.run_structure_id), "seed": RunSeeds.display(state.run_seed),
		"floorReached": state.floor_index + 1, "floors": structure.floors.size() if structure != null else 0,
		"floorsCleared": counts["next_floor"] + (1 if state.boss_cleared else 0),
		"battlesWon": counts["battle_won"], "battlesLost": counts["battle_lost"],
		"enemiesDefeated": _tally.get("enemiesDefeated", 0), "itemsTaken": counts["take"], "armorTaken": counts["armor"],
		"eventChoices": counts["choose"], "fieldActions": counts["field"], "coins": state.coins,
		"coinsEarned": _tally.get("coinsEarned", 0), "coinsSpent": _tally.get("coinsSpent", 0),
		"endedIn": {"floor": state.floor_index + 1, "room": String(room.id) if room != null else "",
			"encounter": _tally.get("lastEncounter", "") if state.status == RunState.LOST else ""},
	}
	# Spec floor-rooms 6 and unique-events 5: only when above 0, so older summaries are unchanged.
	if not state.seen_events.is_empty():
		summary["eventsSeen"] = state.seen_events.size()
	for key in ["challengesEntered", "challengesCleared", "armoriesVisited", "eventFallbacks", "poolsDrained"]:
		if int(_tally.get(key, 0)) > 0:
			summary[key] = int(_tally[key])
	if state.status == RunState.LOST and room != null and not state.map.cells[state.current_cell]["cleared"] \
			and str(state.map.cells[state.current_cell]["content"]["kind"]) == "waves":
		summary["endedIn"]["wave"] = int(state.map.cells[state.current_cell].get("wave", 0)) + 1  # the wave that was lost
	# Spec event-pass 5: events entered and the choices picked ("<page>:<choice>"); only when there are any.
	if not _tally.get("events", {}).is_empty():
		summary["eventsEntered"] = int(_tally.get("eventsEntered", 0))
		summary["events"] = _tally["events"].duplicate(true)
	if int(_tally.get("eventMemberDeaths", 0)) > 0:
		summary["eventMemberDeaths"] = int(_tally["eventMemberDeaths"])
	if counts["give_to"] > 0:
		summary["giftsGiven"] = counts["give_to"]  # spec event-items: only when the player picked, so older summaries match
	# Spec boss-drops 3.3: drops left behind on earlier floors and still untaken on this one; only when above 0.
	var drops_left := int(_tally.get("dropsLeftBehind", 0)) + _left_on(state.map)[2]
	if drops_left > 0:
		summary["dropsLeftBehind"] = drops_left
	if structure != null and structure.uses_keys():
		# Spec keys-and-gear 5: only on runs with keys, so older summaries are unchanged.
		summary["keys"] = state.keys
		summary["keysFound"] = _tally.get("keysFound", 0)
		summary["keysSpent"] = _tally.get("keysSpent", 0)
		summary["chestsOpened"] = _tally.get("chestsOpened", 0)
		var left := _left_on(state.map)  # spec floor-chests 3.3: closed chests left behind and on this floor
		summary["chestsLeft"] = int(_tally.get("chestsLeftBehind", 0)) + left[0]
		var items_left := int(_tally.get("chestItemsLeftBehind", 0)) + left[1]
		if items_left > 0:
			summary["chestItemsLeft"] = items_left
		var skipped := 0
		for index in state.map.cells if state.map != null else {}:
			if room_locked(index):
				skipped += 1
		summary["lockedLeft"] = skipped
	return summary


# --- Map ------------------------------------------------------------------------------------------------------------

## Isaac rules: any room next to a visited one; revisiting is allowed; nothing while a battle or event is open.
func can_enter(index: int) -> bool:
	if not _active() or not pending_battle.is_empty() or not state.event.is_empty() or _gift_block() != "":
		return false
	if not state.map.cells.has(index) or index == state.current_cell:
		return false
	for neighbour in state.map.neighbours(index):
		if state.map.cells[neighbour]["visited"]:
			return true
	return false


## Spec ff7-ui 2.11: whether the map may show what kind of room `index` is. Item rooms, shops and boss rooms show from
## next door (Isaac rule); an event room only once visited, unless the map is revealed (the dev reveal today; a
## room-reveal item in keys-and-gear). Read-only.
func room_type_known(index: int) -> bool:
	if state == null or state.map == null or not state.map.cells.has(index):
		return false
	var data: Dictionary = state.map.cells[index]
	return data["visited"] or state.revealed or state.reveal_events or str(data["content"].get("kind", "")) != "event"


## Spec keys-and-gear 2.2: a special room whose tag is in the chapter's locked_room_tags, from
## RunStructure.unlocked_floors on, until a key opened it; never in a run without keys (RunStructure.uses_keys). Read-only.
func room_locked(index: int) -> bool:
	if state == null or state.map == null or not state.map.cells.has(index):
		return false
	var data: Dictionary = state.map.cells[index]
	if data["role"] != FloorMap.ROLE_SPECIAL or data.get("opened", false) or data["visited"]:
		return false
	if structure == null or not structure.uses_keys() or state.floor_index < structure.unlocked_floors or state.sandbox:
		return false
	var current := chapter()
	var rules: FloorGenRules = current.floor_gen_rules if current != null else null
	return rules != null and rules.locked_room_tags.has(data["special_tag"])


func enter_room(index: int) -> String:
	return _commit_after(_do_enter_room(index))


func _do_enter_room(index: int) -> String:
	if _gift_block() != "":
		return _gift_block()
	if not can_enter(index):
		return "can't enter that room now"
	var entry := {"type": "enter_room", "floor": state.floor_index, "cell": index}
	if room_locked(index):
		if not state.golden_key and state.keys <= 0:
			return "Locked: you need a key"
		entry["unlock"] = "golden" if state.golden_key else "key"  # only when a lock opened, so older logs are unchanged
		if not state.golden_key:
			state.keys -= 1
			_tally["keysSpent"] = int(_tally.get("keysSpent", 0)) + 1
		add_stat(RunStats.KEYS_USED)  # a golden key opening a door is a key used too (user, 2026-12-13)
		state.map.cells[index]["opened"] = true
		party_changed.emit()
		_send(GameplayMessageRouter.RUN_ROOM_UNLOCKED, &"Verb.Enter", &"", &"room", index, [], {"key": entry["unlock"]})
	run_log.append(entry)
	_enter_cell(index)
	return ""


## Moves into a cell and plays what it holds (battle, event, pickups), or clears it.
func _enter_cell(index: int) -> void:
	state.current_cell = index
	var data: Dictionary = state.map.cells[index]
	if not data["visited"] and RunWire.room_kind(data["special_tag"]) == RunWire.ARMORY_KIND:
		_tally["armoriesVisited"] = int(_tally.get("armoriesVisited", 0)) + 1  # spec floor-rooms 6
		add_stat(RunStats.ARMORIES_VISITED)
	data["visited"] = true
	room_entered.emit(index)
	if data["cleared"]:
		if not data["pickups"].is_empty():
			pickups_shown.emit(index)
		return
	var room_content: Dictionary = data["content"]
	match room_content["kind"]:
		"encounter":
			pending_battle = {"cell": index, "encounter": room_content["encounter"], "enemies": room_content["enemies"],
				"label": ""}
			battle_requested.emit(battle_snapshot())
		"waves":
			# Spec floor-rooms 2.2: entering starts the sequence (no confirm); a wave already won resumes at the next one.
			if not data.has("wave"):
				_tally["challengesEntered"] = int(_tally.get("challengesEntered", 0)) + 1
			_start_wave(index)
		"event":
			state.event = {"cell": index, "event": room_content["event"], "page": 0}
			_tally_event(StringName(str(room_content["event"])), "")
			add_stat(RunStats.EVENTS_ENTERED)
			event_page_shown.emit(room_content["event"], 0)
		_:
			_clear_room(index, false)


func current_room() -> RoomDefinition:
	return content.rooms.get(state.map.cells[state.current_cell]["room"]) if state.map != null else null


# --- Battles --------------------------------------------------------------------------------------------------------

## The v2 BattleSnapshot for the pending battle (field order matches the C# records).
func battle_snapshot() -> Dictionary:
	var scaling: ScalingRules = chapter().scaling
	var snapshot := {
		"schemaVersion": 2,
		"battleId": "%s/f%d/c%d%s" % [state.run_id, state.floor_index, pending_battle["cell"], pending_battle["label"]],
		"seed": str(state.seeds().floor_derive(state.floor_index, "combat/%d%s" % [pending_battle["cell"],
			pending_battle["label"]])),
		"encounterId": String(pending_battle["encounter"]),
		"party": _with_sp_floor(party_capture(false)),
		"enemies": pending_battle["enemies"],
	}
	if scaling != null:
		snapshot["scalingId"] = String(scaling.id)
		snapshot["depth"] = state.floor_index
	return snapshot


## Plays the pending battle with a controller (the player's ActionRecorder, or a scripted one in tests) and applies
## the result. The controller must expose `entries` (the recorded ActionLog entries).
func fight(controller: Object, gate: PresentationGate = null) -> String:
	return _commit_after(await _do_fight(controller, gate))


func _do_fight(controller: Object, gate: PresentationGate = null) -> String:
	if pending_battle.is_empty():
		return "no battle is waiting"
	if current_battle != null:
		return "a battle is already being fought"
	var snapshot := battle_snapshot()
	var no_loot := bool(pending_battle.get("no_loot", false))  # see dev_open_event
	if journal:
		_battle_conditions[snapshot["battleId"]] = snapshot
	var battle := Battle.new()
	battle.name = "RunBattle"
	add_child(battle)
	var error := battle.setup(snapshot, content, gate)
	battle.allow_dev = allow_dev
	if error != "":
		battle.queue_free()
		return _stop("battle %s: %s" % [snapshot["battleId"], error])
	current_battle = battle
	var counter := BattleStatCounter.new(battle)  # spec daily-challenges DC3: the party's stats inside the battle
	battle_started.emit(battle)
	_record_battle(battle)
	await battle.run(controller)
	var battle_stats := counter.finish()
	if battle.runner_error != "":
		current_battle = null
		var message_text := battle.runner_error
		battle.queue_free()
		return _stop("battle %s: %s" % [snapshot["battleId"], message_text])
	var won := battle.outcome == Battle.VICTORY
	for stat in battle_stats:
		add_stat(stat, int(battle_stats[stat]))
	_tally["lastEncounter"] = String(pending_battle["encounter"])
	var battle_entry := {
		"type": "battle", "floor": state.floor_index, "cell": pending_battle["cell"], "battleId": snapshot["battleId"],
		"outcome": battle.outcome, "finalHash": battle.final_hash,
		"actionLog": ActionRecorder.build_log(controller.entries, battle.outcome, battle.final_hash),
	}
	run_log.append(battle_entry)
	_warn_all(battle.content_warnings)
	_read_back(battle)
	_apply_used_items(battle.used_items, won)
	var cell: int = pending_battle["cell"]
	# Spec battle-death-fade: the result is final (logged and hashed above); the screens may still be finishing (an enemy
	# fading out). Only the moment the battle is left waits; the headless gate (and no gate) returns at once. The battle stays
	# current and alive until then (review fix): a conflict or rollback rebuild waits for battle_finished while current_battle
	# is set, and the screens that hold the battle drop it on battle_finished.
	if gate != null:
		await gate.hold_end()
	current_battle = null
	battle.queue_free()
	pending_battle = {}
	battle_finished.emit(battle.outcome)
	if not _active():  # stopped during the wait (a server error): nothing more is applied
		return runner_error
	if won:
		_tally["enemiesDefeated"] += snapshot["enemies"].size()
		if is_wave(cell, str(snapshot["battleId"])):
			_wave_won(cell)
			return ""
		var dropped_before := drop_pickups(cell).size()
		_grant_rewards(content.encounters.get(StringName(_tally["lastEncounter"])), cell)
		if not _active():
			return runner_error
		_award_xp(xp_for(snapshot["enemies"], StringName(snapshot["encounterId"])))
		_roll_drops(snapshot["enemies"], cell)
		# Spec boss-drops 3.2: the placements this battle put on the floor, for the battle action's offers (only when any).
		var dropped := drop_pickups(cell).slice(dropped_before).map(
			func(pickup: Dictionary) -> int: return int(pickup["placement"]))
		if not dropped.is_empty():
			battle_entry["drops"] = dropped
		# A fight from an event the `event <id>` cheat opened in an already cleared room clears it without the room's
		# loot rolls again: no coins, keys, chests or on_room_cleared hooks a second time (review fix).
		_clear_room(cell, not no_loot)
	else:
		_end(RunState.LOST)
	return ""


# --- Challenge rooms (spec floor-rooms 2.2) --------------------------------------------------------------------------

## The cell's next wave becomes the pending battle: wave k (1-based) is labelled "/w<k>", so its battle id and seed are its
## own. The wave index lives on the cell (absent until wave 1 is won), so a snapshot between waves restores it.
func _start_wave(cell: int) -> void:
	var data: Dictionary = state.map.cells[cell]
	var number := int(data.get("wave", 0))
	var wave: Dictionary = data["content"]["waves"][number]
	pending_battle = {"cell": cell, "encounter": wave["encounter"], "enemies": wave["enemies"], "label": "/w%d" % (number + 1)}
	battle_requested.emit(battle_snapshot())


## D10: a won wave gives nothing; the next one starts inside the same action (a replay of the log sets it up again). After
## the last: XP for every wave's enemies, then the room clears once (coins, key and chest rolls on the room's own streams,
## exactly as one cleared battle room; the pedestal). No enemy drop and no encounter reward, in any wave.
func _wave_won(cell: int) -> void:
	var data: Dictionary = state.map.cells[cell]
	var waves: Array = data["content"]["waves"]
	var next := int(data.get("wave", 0)) + 1
	if next < waves.size():
		data["wave"] = next
		_send(GameplayMessageRouter.RUN_WAVE_STARTED, &"Verb.Start", &"", &"room", next + 1, [],
			{"of": waves.size(), "cell": cell})
		_start_wave(cell)
		return
	var xp := 0
	for wave in waves:
		xp += xp_for(wave["enemies"], StringName(str(wave["encounter"])))
	_award_xp(xp)
	_tally["challengesCleared"] = int(_tally.get("challengesCleared", 0)) + 1
	add_stat(RunStats.CHALLENGE_ROOMS_CLEARED)
	_clear_room(cell, true, room_enemies(data))


## True when the battle `battle_id` is a wave of `cell`'s challenge (its label "/w<k>"; a dev spawn there is not).
func is_wave(cell: int, battle_id: String) -> bool:
	var data: Dictionary = state.map.cells[cell]
	return str(data["content"]["kind"]) == "waves" and not data["cleared"] \
		and battle_id.ends_with("/w%d" % (int(data.get("wave", 0)) + 1))


## Every enemy a cell's battles hold: all its waves in a challenge room, else its one encounter's.
static func room_enemies(data: Dictionary) -> Array:
	var room_content: Dictionary = data["content"]
	if not room_content.has("waves"):
		return room_content["enemies"]
	var enemies: Array = []
	for wave in room_content["waves"]:
		enemies.append_array(wave["enemies"])
	return enemies


# --- Experience, levels and drops (spec playable-demo 3.11) -----------------------------------------------------------

## Spec level-cap 5: XP won in battles so far in this process, for the play report (free levels raise a member's XP too). Never
## hashed, saved or sent.
var battle_xp: int = 0


## XP for a won battle (or a challenge room's waves, in one gain), to every living member.
func _award_xp(total: int) -> void:
	if structure == null or structure.xp_to_level.is_empty():
		return
	battle_xp += total
	gain_xp(total, null)


## What beating `enemies` of `encounter_id` gives: xp_per_enemy per enemy (xp_per_boss for an Enemy.Boss), plus
## xp_per_enemy_level per level of each (spec level-cap 2.1; the level the battle gives it).
func xp_for(enemies: Array, encounter_id: StringName) -> int:
	if structure == null:
		return 0
	var encounter: EncounterDefinition = content.encounters.get(encounter_id)
	var rules: ScalingRules = chapter().scaling
	var depth_level := rules.level_for_depth(state.floor_index) if rules != null else 1
	var total := 0
	for enemy in enemies:
		var definition: UnitDefinition = content.units.get(StringName(str(enemy.get("unitDefId", ""))))
		var boss := definition != null and definition.tags.has(&"Enemy.Boss")
		total += structure.xp_per_boss if boss else structure.xp_per_enemy
		if structure.xp_per_enemy_level > 0:
			var variant: EnemyVariant = null
			if enemy.get("variantId") != null:
				variant = content.variants.get(StringName(str(enemy["variantId"])))
			var number := int(enemy.get("slot", 0))
			var slot: EncounterSlot = null
			if encounter != null and number >= 1 and number <= encounter.slots.size():
				slot = encounter.slots[number - 1]
			total += structure.xp_per_enemy_level * Battle.enemy_level(depth_level, variant, slot)
	return total


## Outcome API (GainXp): XP for every living member, or only `character`; level-ups follow at once.
func gain_xp(amount: int, character: CharacterDefinition) -> void:
	if structure == null or structure.xp_to_level.is_empty() or amount <= 0:
		return
	for member in state.party:
		if member["alive"] and (character == null or member["character"] == character.id):
			member["xp"] = int(member.get("xp", 0)) + amount
	_check_levels()


## Outcome API (GainLevel): free levels for every living member, or only `character`; XP rises to the new level's start.
func gain_levels(count: int, character: CharacterDefinition) -> void:
	if structure == null or structure.xp_to_level.is_empty() or count <= 0:
		return
	for member in state.party:
		if member["alive"] and (character == null or member["character"] == character.id):
			var target := mini(int(member["level"]) + count, structure.xp_to_level.size() + 1)
			member["xp"] = maxi(int(member.get("xp", 0)), structure.xp_to_level[target - 2] if target >= 2 else 0)
	_check_levels()


## Raises each member's level to what its XP has reached (levels never fall); several at once is fine.
func _check_levels() -> void:
	var curve: Array[int] = structure.xp_to_level
	var gained := 0
	for member in state.party:
		var level := 1
		for threshold in curve:
			if int(member.get("xp", 0)) >= threshold:
				level += 1
		if level > int(member["level"]):
			var character: UnitDefinition = content.units.get(member["character"])
			var shown := character.display_name if character != null else String(member["character"])
			var before := int(member["level"])
			gained += level - before
			member["level"] = level
			_notify("%s reaches level %d" % [shown, level])
			_send(GameplayMessageRouter.RUN_LEVEL_UP, &"Verb.LevelUp", &"", StringName("slot:%d" % member["slot"]), level,
				[], {"targetName": shown})
			if character != null:
				_announce_skills(member, character, shown, before, level)
	if gained > 0:
		add_stat(RunStats.LEVELS_GAINED, gained)
		_send(GameplayMessageRouter.RUN_LEVELS_GAINED, &"Verb.LevelUp", &"", &"party", gained)
	party_changed.emit()


## Spec skill-points D18: one message per level skill reached by a level-up (from `before` + 1 to `level`). Nothing is
## logged: the skills follow from the level, which the run state and its hash already hold.
func _announce_skills(member: Dictionary, character: UnitDefinition, shown: String, before: int, level: int) -> void:
	for row in character.level_skills:
		if row == null or row.ability == null or row.level <= before or row.level > level:
			continue
		add_stat(RunStats.SKILLS_LEARNED)
		var ability := row.ability.instantiate() as BattleAbility
		if ability == null:
			continue
		var skill_name := AbilityName.of(ability)
		var tag := ability.ability_tag
		ability.free()
		_notify("%s learned %s" % [shown, skill_name])
		_send(GameplayMessageRouter.RUN_SKILL_LEARNED, &"Verb.Learn", &"", StringName("slot:%d" % member["slot"]), row.level,
			[], {"targetName": shown, "skillName": skill_name, "skillTag": String(tag), "replacesTag": String(row.replaces)})


## Castlevania-style drops: one roll per beaten enemy that has a drop_item, on the stream floor/<n>/item_drop/<cell>
## (its own stream, so the coin roll never moves). Spec boss-drops: each drop lands on the cell's floor as a free pickup.
func _roll_drops(enemies: Array, cell: int) -> void:
	# Spec food-items (user, 2026-11-13): the battle that wins the run drops nothing; a won run has nothing left to play.
	if _wins_run(cell):
		return
	var stream := state.seeds().floor_rng(state.floor_index, "item_drop/%d" % cell)
	for order in enemies.size():
		var enemy: Dictionary = enemies[order]
		var definition := content.units.get(StringName(str(enemy.get("unitDefId", "")))) as EnemyDefinition
		if definition == null or definition.drop_item == null or definition.drop_chance_x100 <= 0:
			continue
		if RunSeeds.roll(stream, definition.drop_chance_x100):
			var item := _pooled_drop(definition.drop_item, stream)
			if item == null:
				continue
			_notify("%s dropped %s" % [definition.display_name, item.display_name])
			# Spec boss-drops D1: it lands on the floor; the player picks its taker at take() (food is eaten then, D7).
			var placement := _drop_pickup(item, cell, int(enemy.get("slot", order + 1)))
			_send(GameplayMessageRouter.RUN_ITEM_DROPPED, &"Verb.Drop", definition.id, item.id, 0,
				item.tags, {"instigatorName": definition.display_name, "targetName": item.display_name, "cell": cell,
					"placement": placement})


## True when clearing `cell` wins the run: the last floor's boss room (or any room once its boss is beaten), outside the
## sandbox. The one win rule: _clear_room ends the run on it, drops and CHOOSE rewards read it.
func _wins_run(cell: int) -> bool:
	return (state.boss_cleared or state.map.cells[cell]["role"] == FloorMap.ROLE_BOSS) and is_last_floor() \
		and not state.sandbox


const DROP_FALLBACK_POOL: StringName = &"Pool.Treasure"
const DROP_FOOD_POOL: StringName = &"Pool.Food"


## Spec route-enemies 3.6: a drop obeys the run's card pool (spec card-collection 2.5). An item outside it becomes an
## item-room item (Pool.Treasure) from the pool, not held and not seen; when none is left, a food item from the pool
## (held or seen ones too). Either way only items some member can hold; null when there is none. The substitute is
## marked seen, like every generated offer. Only that case draws more from the drop stream, so a run without a card pool
## (local mode, every golden) and a drop inside the pool roll exactly as before.
func _pooled_drop(item: ItemDefinition, stream: RandomNumberGenerator) -> ItemDefinition:
	if not state.card_pool_set or state.card_pool.has(item.id):
		return item
	var treasure := _pool_query(DROP_FALLBACK_POOL)
	var food := _pool_query(DROP_FOOD_POOL)
	# Only the possible picks are checked: pool items with one of the two tags (pick_item skips every other item anyway,
	# so the pick is the same as checking the whole content).
	var unholdable: Array = []
	for id in state.card_pool:
		var candidate: ItemDefinition = content.items.get(id)
		if candidate == null or not (TagMatch.matches(treasure, candidate.tags) or TagMatch.matches(food, candidate.tags)):
			continue
		if not state.party.any(func(member) -> bool: return can_hold(member["slot"], candidate) == ""):
			unholdable.append(id)
	var generator := FloorGenerator.new(content, structure, state.run_seed, state.floor_index, state.seeds())
	var pools := _pools()
	pools["held"] = pools["held"] + unholdable
	var picked := generator.pick_item(null, treasure, stream, pools, false)
	if picked == null:
		_tally["poolsDrained"] = int(_tally.get("poolsDrained", 0)) + 1  # spec unique-events 2.4: a drained drop gives food
		picked = generator.pick_item(null, food, stream, {"card_pool": state.card_pool, "held": unholdable}, false)
	if picked != null and not state.seen_items.has(picked.id):
		state.seen_items.append(picked.id)
	return picked


static func _pool_query(tag: StringName) -> GameplayTagQuery:
	var query := GameplayTagQuery.new()
	query.require_all_tags.assign([tag])
	return query


## Spec playable-demo 3.7: the encounter's rewards after a won battle, in order. Event directives (go to page, start
## an encounter) mean nothing here and are dropped.
## Spec boss-drops D1: every item and armor piece they give lands on the cell's floor as a free pickup (whatever the
## GiveItem's recipient or character says); in the battle that wins the run nothing is left to play, so there an item goes
## to the first member who can hold it and armor to the armor inventory, as before.
func _grant_rewards(encounter: EncounterDefinition, cell: int) -> void:
	if encounter == null:
		return
	_choose_off = _wins_run(cell)
	_drop_cell = -1 if _choose_off else cell
	_drop_encounter = encounter
	for outcome in encounter.rewards:
		if outcome != null:
			outcome.apply(self)
		if not _active():
			break
	_choose_off = false
	_drop_cell = -1
	_drop_encounter = null
	_directive = ""


## What happened in the last battle, for the dev report (spec item-pass 3.1): hits with their hit tags, triggered
## passives, breaks, recoveries, One More actions and deaths, in order. Presentation-free; never part of the run hash.
func _record_battle(battle: Battle) -> void:
	battle_log.clear()
	battle.damage_dealt.connect(func(source, target, amount, hit_tags):
		battle_log.append({"event": "hit", "source": String(source), "target": String(target), "amount": amount,
			"hitTags": _strings(hit_tags)}))
	battle.trigger_activated.connect(func(unit, ability, event):
		battle_log.append({"event": "trigger", "unit": String(unit), "ability": String(ability), "on": String(event)}))
	battle.unit_broken.connect(func(unit, breaker):
		battle_log.append({"event": "break", "unit": String(unit), "by": String(breaker)}))
	battle.unit_recovered.connect(func(unit): battle_log.append({"event": "recover", "unit": String(unit)}))
	battle.one_more_started.connect(func(unit): battle_log.append({"event": "oneMore", "unit": String(unit)}))
	battle.unit_died.connect(func(unit): battle_log.append({"event": "death", "unit": String(unit)}))
	# Spec content-pass: skipped turns, missed status rolls, drained hits, boss phases, action delays, and every
	# unit's statuses when the battle ends.
	battle.turn_skipped.connect(func(unit): battle_log.append({"event": "skip", "unit": String(unit)}))
	battle.status_resisted.connect(func(source, target, effect):
		battle_log.append({"event": "statusResisted", "source": String(source), "target": String(target), "effect": effect}))
	battle.damage_drained.connect(func(source, target, amount, _tags):
		battle_log.append({"event": "drain", "source": String(source), "target": String(target), "amount": amount}))
	battle.phase_changed.connect(func(unit, phase): battle_log.append({"event": "phase", "unit": String(unit), "phase": phase}))
	battle.action_delayed.connect(func(unit, percent):
		battle_log.append({"event": "delay", "unit": String(unit), "percent": percent}))
	battle.battle_ended.connect(func(_outcome, _hash):
		var statuses := {}
		for unit in battle.units():
			statuses[String(unit.unit_id)] = unit.statuses()
		battle_log.append({"event": "end", "statuses": statuses}))


## Spec skill-points D2: with RunStructure.sp_start_min set, a carried SP below that share of max SP starts the battle
## at it (whole SP; max SP from the members' current stats). Off: the captures as they are.
@warning_ignore("integer_division")
func _with_sp_floor(captures: Array) -> Array:
	if structure == null or structure.sp_start_min_x100 <= 0:
		return captures
	var stats := party_stats()
	for capture in captures:
		if capture.get("mp") == null:
			continue  # null = full already
		var most := int(stats.get(capture["slot"], {}).get(BattleUnit.MAX_MP, 0))
		var floor_value := Fixed.pct(most, structure.sp_start_min_x100) / 100 * 100
		if int(capture["mp"]) < floor_value:
			capture["mp"] = floor_value
	return captures


## The party's run state as BattleSnapshot party members (spec 3.5). `full` leaves HP/MP null (= full).
func party_capture(full: bool) -> Array:
	var members: Array = []
	for member in state.party:
		var gear: Array = member["equipment"].keys()
		gear.sort_custom(func(a, b) -> bool: return String(a) < String(b))  # by name: StringNames sort by pointer, which differs between processes (2002 ConditionsMismatch)
		var equipment_ids: Array = []
		for tag in gear:
			equipment_ids.append(String(member["equipment"][tag]))
		var use_slots: Array = []
		for use_slot in member["use_slots"]:
			use_slots.append({"itemId": String(use_slot["item"]), "ready": use_slot["cooldown"] == 0})
		var capture := {"slot": member["slot"], "unitDefId": String(member["character"]), "level": member["level"]}
		if not full:
			capture["hp"] = member["hp"]
			if member["mp"] != null:
				capture["mp"] = member["mp"]
		if member["energy"] != null:
			capture["energy"] = member["energy"]
		capture["skills"] = _strings(member["skills"])
		capture["equipmentIds"] = equipment_ids
		capture["items"] = _strings(member["items"])
		capture["useSlots"] = use_slots
		members.append(capture)
	return members


func _read_back(battle: Battle) -> void:
	for member in state.party:
		var unit := battle.unit_by_id(StringName("P%d" % member["slot"]))
		if unit == null:
			continue
		member["hp"] = unit.stat(BattleUnit.HP)
		member["mp"] = unit.stat(BattleUnit.MP) if unit.asc.has_attribute(BattleUnit.MP) else null
		member["energy"] = unit.stat(BattleUnit.ENERGY) if unit.asc.has_attribute(BattleUnit.ENERGY) else null
		member["alive"] = unit.alive
	party_changed.emit()


## Consumables are removed; cooldown items restart. After a won battle the other cooldowns count down by one.
func _apply_used_items(used: Array[Dictionary], won: bool) -> void:
	var used_keys := {}
	for entry in used:
		used_keys["%s/%s" % [entry["unit"], entry["item"]]] = true
	for member in state.party:
		for index in range(member["use_slots"].size() - 1, -1, -1):
			var use_slot: Dictionary = member["use_slots"][index]
			if used_keys.has("P%d/%s" % [member["slot"], use_slot["item"]]):
				var item: ItemDefinition = content.items[use_slot["item"]]
				if item.use_mode == ItemDefinition.UseMode.CONSUMABLE:
					member["use_slots"].remove_at(index)
				else:
					use_slot["cooldown"] = maxi(item.cooldown_battles, 0)
			elif won:
				use_slot["cooldown"] = maxi(use_slot["cooldown"] - 1, 0)


## `enemies`: the beaten enemies whose variants add to the coin roll (a challenge passes every wave's); null = the cell's.
func _clear_room(index: int, after_battle: bool, enemies: Variant = null) -> void:
	var data: Dictionary = state.map.cells[index]
	data["cleared"] = true
	if after_battle:
		_drop_coins(index, data, enemies if enemies != null else data["content"]["enemies"])
		if data["role"] != FloorMap.ROLE_BOSS:
			_drop_keys_and_chests(index)
		_run_hooks("on_room_cleared")
	if data["role"] == FloorMap.ROLE_BOSS:
		state.boss_cleared = true
	room_cleared.emit(index)
	party_changed.emit()
	if not data["pickups"].is_empty():
		pickups_shown.emit(index)
	if _wins_run(index) and _active():
		_end(RunState.WON)


func _drop_coins(index: int, _data: Dictionary, enemies: Array) -> void:
	var scaling: ScalingRules = chapter().scaling
	var amount := 0
	if scaling != null:
		var drop_rng := state.seeds().floor_rng(state.floor_index, "drop/%d" % index)
		if RunSeeds.roll(drop_rng, scaling.coin_drop_chance_x100):
			amount = drop_rng.randi_range(mini(scaling.coin_drop_min, scaling.coin_drop_max), scaling.coin_drop_max)
	for enemy in enemies:
		if enemy["variantId"] != null:
			var variant: EnemyVariant = content.variants.get(StringName(str(enemy["variantId"])))
			if variant != null:
				amount += variant.coin_bonus
	if amount > 0:
		add_coins(amount)


# --- Keys and chests (spec keys-and-gear 2.1-2.3) --------------------------------------------------------------------

## Isaac's room-clear rolls, each on its own per-cell stream: a key (golden with golden_key_chance), then a chest.
func _drop_keys_and_chests(index: int) -> void:
	if structure == null:
		return
	if structure.key_drop_chance_x100 > 0:
		var key_rng := state.seeds().floor_rng(state.floor_index, "key/%d" % index)
		if RunSeeds.roll(key_rng, structure.key_drop_chance_x100):
			if RunSeeds.roll(key_rng, structure.golden_key_chance_x100):
				give_golden_key()
			else:
				var amount := 2 if _has_modifier(KEYS_DOUBLE_TAG) else 1
				add_keys(amount)
				_send_key_found(amount, false)
	if structure.chest_drop_chance_x100 > 0 and not structure.chest_drops.is_empty():
		var chest_rng := state.seeds().floor_rng(state.floor_index, "chest/%d" % index)
		if RunSeeds.roll(chest_rng, structure.chest_drop_chance_x100):
			var drop: ChestDrop = RunSeeds.pick_weighted(chest_rng, structure.chest_drops)
			if drop != null and drop.chest != null:
				give_chest(drop.chest, index)  # spec floor-chests: in the room just cleared


## Adds (or, negative, takes) keys, kept within 0-99.
func add_keys(amount: int) -> void:
	var before := state.keys
	state.keys = clampi(state.keys + amount, 0, RunStructure.MAX_KEYS)
	if amount > 0:
		_tally["keysFound"] = int(_tally.get("keysFound", 0)) + state.keys - before
		add_stat(RunStats.KEYS_FOUND, state.keys - before)
		if _chest_rng != null:
			_chest_gifts.append("%d key%s" % [amount, "" if amount == 1 else "s"])
	party_changed.emit()


func give_golden_key() -> void:
	if state.golden_key:
		return
	state.golden_key = true
	add_stat(RunStats.KEYS_FOUND)  # a golden key counts 1 (user, 2026-12-13)
	_send_key_found(0, true)
	if _chest_rng != null:
		_chest_gifts.append("a golden key")
	party_changed.emit()


## Spec floor-chests 2.1: a chest lands closed in room `at` (default the current room: GiveChest, the `chest` cheat; a room-clear
## drop names the room cleared); the cell
## gets a "chests" list on its first chest only, so rooms that never hold one hash as before. Outside a room (the rest stop
## between floors, which the validator forbids: give_chest_outside_room) it is lost with an error.
func give_chest(chest: ChestDefinition, at: int = -1) -> void:
	if chest == null:
		return
	if at < 0:
		at = state.current_cell
	if state.map == null or not state.map.cells.has(at) or state.event.has("rest_to"):
		push_error("RunController: %s has no room to land in (give_chest_outside_room)" % chest.id)
		_warn("%s has no room to land in; it is lost" % chest.id)
		return
	var cell: Dictionary = state.map.cells[at]
	if not cell.has("chests"):
		cell["chests"] = []
	cell["chests"].append({"chest": chest.id, "serial": state.chest_serial, "opened": false})
	state.chest_serial += 1
	if _chest_rng != null:
		_chest_gifts.append(chest.display_name)
	_send(GameplayMessageRouter.RUN_CHEST_FOUND, &"Verb.Drop", &"", chest.id, 0, [],
		{"targetName": chest.display_name, "description": chest.description, "cell": at, "serial": state.chest_serial - 1})
	party_changed.emit()
	pickups_shown.emit(at)


## For screens and bots (read-only, spec floor-chests 3.3): the current room's chests in serial order: [{"serial", "chest",
## "name", "description", "opened", "filled" (an untaken pickup of it is left), "inside" (how many), "needs_key", "free",
## "can_open", "why"}]. "why" is the refusal open_chest() would give ("" when it can open).
func room_chests() -> Array[Dictionary]:
	var result: Array[Dictionary] = []
	if state == null or state.map == null or not state.map.cells.has(state.current_cell):
		return result
	var data: Dictionary = state.map.cells[state.current_cell]
	for held in data.get("chests", []):
		var chest: ChestDefinition = content.chests.get(held["chest"])
		var why := _chest_problem(int(held["serial"]))
		var inside := chest_pickups(state.current_cell, int(held["serial"])).filter(
			func(pickup: Dictionary) -> bool: return not pickup["taken"]).size()
		result.append({"serial": int(held["serial"]), "chest": held["chest"],
			"name": chest.display_name if chest != null else String(held["chest"]),
			"description": chest.description if chest != null else "", "opened": held["opened"], "filled": inside > 0,
			"inside": inside, "needs_key": chest != null and chest.needs_key,
			"free": chest == null or not chest.needs_key or state.golden_key or _has_modifier(CHEST_NO_KEY_TAG),
			"can_open": why == "", "why": why})
	return result


## The pickups chest `serial` put out in `cell` (taken ones too), in placement order.
func chest_pickups(cell: int, serial: int) -> Array[Dictionary]:
	var result: Array[Dictionary] = []
	if state == null or state.map == null or not state.map.cells.has(cell):
		return result
	for pickup in state.map.cells[cell]["pickups"]:
		if pickup.has("chest") and int(pickup["chest"]) == serial:
			result.append(pickup)
	return result


func _room_chest(serial: int) -> Dictionary:
	if state.map == null or not state.map.cells.has(state.current_cell):
		return {}
	for held in state.map.cells[state.current_cell].get("chests", []):
		if int(held["serial"]) == serial:
			return held
	return {}


func _chest_problem(serial: int) -> String:
	if not _active() or not pending_battle.is_empty() or not state.event.is_empty():
		return "not now"
	if _gift_block() != "":
		return _gift_block()
	var held := _room_chest(serial)
	if held.is_empty():
		return "no chest %d here" % serial
	if held["opened"]:
		return "already open"
	if not state.map.cells[state.current_cell]["cleared"]:
		return "clear the room first"
	var chest: ChestDefinition = content.chests.get(held["chest"])
	if chest == null:
		return "unknown chest %s" % held["chest"]
	if chest.needs_key and not state.golden_key and not _has_modifier(CHEST_NO_KEY_TAG) and state.keys <= 0:
		return "Locked: you need a key"
	return ""


## Spec floor-chests 2.2: opens the current room's chest `serial` like a shop: pays its key, picks its rewards from the chest's
## own stream "chest/<serial>" (twice with Run.Chest.Double) and runs their outcomes; an item or armor piece becomes a free
## pickup on the floor beside the chest (taken with take()), anything else is given now. Logged. "" or why not (nothing
## changes then).
func open_chest(serial: int) -> String:
	return _commit_after(_do_open_chest(serial))


func _do_open_chest(serial: int) -> String:
	var problem := _chest_problem(serial)
	if problem != "":
		return problem
	var held := _room_chest(serial)
	var chest: ChestDefinition = content.chests[held["chest"]]
	var cell := state.current_cell
	run_log.append({"type": "open_chest", "floor": state.floor_index, "cell": cell, "chest": String(chest.id),
		"serial": serial})
	held["opened"] = true
	if chest.needs_key and not state.golden_key and not _has_modifier(CHEST_NO_KEY_TAG):
		state.keys -= 1
		_tally["keysSpent"] = int(_tally.get("keysSpent", 0)) + 1
		add_stat(RunStats.KEYS_USED)
	_tally["chestsOpened"] = int(_tally.get("chestsOpened", 0)) + 1
	add_stat(RunStats.CHESTS_OPENED)
	var outer_rng := _chest_rng
	var outer_gifts := _chest_gifts
	var outer_opening := _opening_chest
	_chest_rng = state.seeds().run_rng("chest/%d" % serial)
	_chest_gifts = PackedStringArray()
	_opening_chest = serial
	_recipient_draws = 0
	for roll in 2 if _has_modifier(CHEST_DOUBLE_TAG) else 1:
		var reward: ChestReward = RunSeeds.pick_weighted(_chest_rng, chest.rewards)
		if reward == null:
			continue
		var times := _chest_rng.randi_range(mini(reward.rolls_min, reward.rolls_max), maxi(reward.rolls_max, 1))
		for time in times:
			for outcome in reward.outcomes:
				if outcome != null and _active():
					outcome.apply(self)
	var gifts := _chest_gifts
	_chest_rng = outer_rng
	_chest_gifts = outer_gifts
	_opening_chest = outer_opening
	_directive = ""  # event directives mean nothing in a chest
	var inside := chest_pickups(cell, serial).size()
	if inside > 0:
		gifts.append("%d inside" % inside)
	_send(GameplayMessageRouter.RUN_CHEST_OPENED, &"Verb.Use", &"", chest.id, 0, [],
		{"targetName": chest.display_name, "description": ", ".join(gifts) if not gifts.is_empty() else "Empty!",
			"cell": cell, "serial": serial, "inside": inside})
	party_changed.emit()
	pickups_shown.emit(cell)
	return runner_error


## Spec floor-chests 2.2: while chest `_opening_chest` opens, an item or armor piece it gives becomes a free pickup on the floor
## of its room, numbered from CHEST_PLACEMENT (unique in the cell), carrying the chest's serial.
func _chest_pickup(thing: Resource) -> void:
	var data: Dictionary = state.map.cells[state.current_cell]
	var number: int = CHEST_PLACEMENT + data["pickups"].filter(func(pickup: Dictionary) -> bool: return pickup.has("chest")).size()
	var entry := FloorGenerator.pickup_entry(number, thing, 0)
	entry["chest"] = _opening_chest
	data["pickups"].append(entry)
	if not state.seen_items.has(thing.id):
		state.seen_items.append(thing.id)  # as a gift was: later pool picks never offer it again


## Spec boss-drops 2.1: `thing` (an item or armor piece) lands on `cell`'s floor as a free pickup numbered from DROP_PLACEMENT
## (unique in the cell), carrying "drop": the dropping enemy's encounter slot, 0 for an encounter reward. Returns its placement.
func _drop_pickup(thing: Resource, cell: int, from: int) -> int:
	var data: Dictionary = state.map.cells[cell]
	var number: int = DROP_PLACEMENT + drop_pickups(cell).size()
	var entry := FloorGenerator.pickup_entry(number, thing, 0)
	entry["drop"] = from
	data["pickups"].append(entry)
	if not state.seen_items.has(thing.id):
		state.seen_items.append(thing.id)  # as a gift was: later pool picks never offer it again
	return number


## An encounter reward's item or armor piece on the floor of _drop_cell, announced like a drop (Message.Run.ItemDropped), by
## the name its pickup row shows (the room's boss, else its first enemy).
func _reward_pickup(thing: Resource) -> void:
	var placement := _drop_pickup(thing, _drop_cell, 0)
	var source := drop_source_name(_drop_cell, drop_pickups(_drop_cell)[-1])
	if source == "" and _drop_encounter != null:
		source = _drop_encounter.display_name
	_notify("%s dropped %s" % [source, thing.display_name])
	var tags: Array = thing.tags if thing is ItemDefinition or thing is EquipmentDefinition else []
	_send(GameplayMessageRouter.RUN_ITEM_DROPPED, &"Verb.Drop", _drop_encounter.id if _drop_encounter != null else &"",
		thing.id, 0, tags, {"instigatorName": source, "targetName": thing.display_name, "cell": _drop_cell,
			"placement": placement})


## Spec boss-drops: the pickups won battles dropped in `cell` (taken ones too), in placement order.
func drop_pickups(cell: int) -> Array[Dictionary]:
	var result: Array[Dictionary] = []
	if state == null or state.map == null or not state.map.cells.has(cell):
		return result
	for pickup in state.map.cells[cell]["pickups"]:
		if pickup.has("drop"):
			result.append(pickup)
	return result


## For screens (spec boss-drops 3.5): who dropped `pickup` in `cell`: the enemy in its encounter slot, or for a reward
## (drop 0) the room's boss (else its first enemy). "" when it is not a drop or the enemy is unknown.
func drop_source_name(cell: int, pickup: Dictionary) -> String:
	if not pickup.has("drop") or state == null or state.map == null or not state.map.cells.has(cell):
		return ""
	if pickup.has("found"):  # spec event-pass 2.1: an event's FLOOR gift; "found" is that event's id
		var event: EventDefinition = content.events.get(StringName(str(pickup["found"])))
		return event.display_name if event != null else ""
	var enemies: Array = state.map.cells[cell]["content"].get("enemies", [])
	var from := int(pickup["drop"])
	var picked: UnitDefinition = null
	for order in enemies.size():
		var definition: UnitDefinition = content.units.get(StringName(str(enemies[order].get("unitDefId", ""))))
		if definition == null:
			continue
		if from > 0 and int(enemies[order].get("slot", order + 1)) == from:
			return definition.display_name
		if from == 0 and (picked == null or (definition.tags.has(&"Enemy.Boss") and not picked.tags.has(&"Enemy.Boss"))):
			picked = definition
	return picked.display_name if picked != null and from == 0 else ""


## Spec floor-chests 3.3: closed chests and untaken chest pickups on `map`, counted into the tally when its floor is left.
func _tally_left_behind(map: FloorMap) -> void:
	var counts := _left_on(map)
	if counts[0] > 0:
		_tally["chestsLeftBehind"] = int(_tally.get("chestsLeftBehind", 0)) + counts[0]
	if counts[1] > 0:
		_tally["chestItemsLeftBehind"] = int(_tally.get("chestItemsLeftBehind", 0)) + counts[1]
	if counts[2] > 0:
		_tally["dropsLeftBehind"] = int(_tally.get("dropsLeftBehind", 0)) + counts[2]  # spec boss-drops 3.3


## Closed chests, untaken chest pickups and untaken drops (spec boss-drops) on `map`: [closed, items, drops].
static func _left_on(map: FloorMap) -> Array[int]:
	var counts: Array[int] = [0, 0, 0]
	if map == null:
		return counts
	for index in map.cells:
		var data: Dictionary = map.cells[index]
		for held in data.get("chests", []):
			if not held["opened"]:
				counts[0] += 1
		for pickup in data["pickups"]:
			if pickup.has("chest") and not pickup["taken"]:
				counts[1] += 1
			elif pickup.has("drop") and not pickup["taken"]:
				counts[2] += 1
	return counts


## True when a held item or worn piece carries the run modifier tag `tag`.
func _has_modifier(tag: StringName) -> bool:
	for member in state.party:
		for item_id in member["items"]:
			if content.items[item_id].tags.has(tag):
				return true
		for use_slot in member["use_slots"]:
			if content.items[use_slot["item"]].tags.has(tag):
				return true
		for slot_tag in member["equipment"]:
			var piece: EquipmentDefinition = content.equipment.get(member["equipment"][slot_tag])
			if piece != null and piece.tags.has(tag):
				return true
	return false


func _send_key_found(amount: int, golden: bool) -> void:
	var text := "a golden key" if golden else ("a key ring" if amount == 2 else ("%d keys" % amount if amount > 2 else "a key"))
	_send(GameplayMessageRouter.RUN_KEY_FOUND, &"Verb.Drop", &"", &"key", amount, [],
		{"targetName": text, "golden": golden})


## Spec keys-and-gear 2.7: RevealRooms. all: the whole floor (the dev reveal's flag); else the event rooms' types.
func reveal_rooms(all: bool) -> void:
	if all:
		state.revealed = true
	else:
		state.reveal_events = true
	map_revealed.emit()


## Spec keys-and-gear D7 (PartyHpAtLeast): every living member has at least percent_x100 of their max HP.
func party_hp_at_least(percent_x100: int) -> bool:
	var stats := party_stats()
	for member in state.party:
		if not member["alive"]:
			continue
		var max_hp := int(stats.get(member["slot"], {}).get(BattleUnit.MAX_HP, 0))
		if max_hp > 0 and int(member["hp"]) * 10000 < max_hp * percent_x100:
			return false
	return true


# --- Events ---------------------------------------------------------------------------------------------------------

func current_event() -> EventDefinition:
	return content.events.get(state.event.get("event", &"")) if not state.event.is_empty() else null


func current_page() -> EventPage:
	var event := current_event()
	if event == null or state.event["page"] >= event.pages.size():
		return null
	return event.pages[state.event["page"]]


func choice_enabled(choice_index: int) -> bool:
	var page := current_page()
	if page == null or choice_index < 0 or choice_index >= page.choices.size():
		return false
	for condition in page.choices[choice_index].conditions:
		if condition != null and not condition.holds(self):
			return false
	return true


## Spec event-pass 2.9: whether the event panel lists choice `choice_index` (a WHEN_MET choice only while its conditions
## hold). Display only: hidden choices keep their index, and choose() and choice_enabled() are unchanged.
func choice_shown(choice_index: int) -> bool:
	var page := current_page()
	if page == null or choice_index < 0 or choice_index >= page.choices.size():
		return false
	return page.choices[choice_index].show == EventChoice.Show.ALWAYS or choice_enabled(choice_index)


## Picks a choice: its outcomes run in order. Ends the event unless an outcome went to a page or started a battle.
func choose(choice_index: int) -> String:
	return _commit_after(_do_choose(choice_index))


func _do_choose(choice_index: int) -> String:
	if _gift_block() != "":
		return _gift_block()
	if not _active() or not choice_enabled(choice_index):
		return "that choice isn't available"
	var cell: int = state.event["cell"]
	var entry := {"type": "choose", "floor": state.floor_index, "cell": cell, "page": state.event["page"],
		"choice": choice_index}
	run_log.append(entry)
	_send(GameplayMessageRouter.RUN_CHOICE, &"Verb.Choose", &"", StringName(str(state.event["event"])), choice_index,
		[], {"page": state.event["page"]})
	_directive = ""
	_receipt_before = _receipt_state() if event_results and not silent else {}  # a replayed tail shows nothing
	# Spec event-pass 2.2 (review fix): RANDOM gifts keep counting across the event's choices, so a page that loops
	# draws a new member; the first choice starts at 0 as before, so existing events draw exactly as they did.
	_recipient_draws = int(state.event.get("recipient_draws", 0))
	if not state.event.has("rest_to"):  # the rest stop is not an event room; only rooms' events are counted
		_tally_event(StringName(str(state.event["event"])), "%d:%d" % [int(state.event["page"]), choice_index])
	for outcome in current_page().choices[choice_index].outcomes:
		if outcome != null:
			outcome.apply(self)
		if not _active():
			return runner_error
	_save_recipient_draws()
	if state.event.has("rest_to") and _directive == "encounter":
		_directive = ""  # a rest stop has no room to fight in (validator: rest_event_encounter)
	var after := {"kind": _directive if _directive != "" else "end", "page": _directive_page,
		"encounter": _directive_encounter.id if _directive == "encounter" else &""}
	if not state.pending_gifts.is_empty():
		state.event["after"] = after  # spec event-items: it happens once every gift has its holder (give_to)
		return ""
	return _after_choice(after)


## What an event choice does once its outcomes ran (and, spec event-items, its gifts have holders): go to a page,
## start an encounter, or end the event. "" or the error.
func _after_choice(after: Dictionary) -> String:
	var cell: int = state.event["cell"]
	if str(after["kind"]) == "page" and not after.get("entered", false):
		state.event["page"] = int(after["page"])
		_recipient_draws = int(state.event.get("recipient_draws", _recipient_draws))  # a resumed give_to too
		_enter_page()  # the ending page's own outcomes, inside this choose
		_save_recipient_draws()
		if not _active():
			return runner_error
		if not state.pending_gifts.is_empty():
			state.event["after"] = {"kind": "page", "page": int(after["page"]), "encounter": &"", "entered": true}
			return ""
	var result := _event_result()
	match str(after["kind"]):
		"page":
			last_event_result = result  # the page shows what the choice (and the page) changed
			event_page_shown.emit(state.event["event"], int(after["page"]))
		"encounter":
			last_event_result = {}  # the fight is the feedback
			var encounter: EncounterDefinition = content.encounters[StringName(after["encounter"])]
			var room: RoomDefinition = content.rooms[state.map.cells[cell]["room"]]
			var event_rng := state.seeds().floor_rng(state.floor_index, "event/%d" % cell)
			var generator := FloorGenerator.new(content, structure, state.run_seed, state.floor_index, state.seeds())
			var no_loot: bool = state.event.get("dev_in_cleared_room", false)
			state.event = {}
			pending_battle = {"cell": cell, "encounter": encounter.id,
				"enemies": generator.resolve_enemies(encounter, room, false, chapter().scaling, event_rng),
				"label": "/event"}
			if no_loot:
				pending_battle["no_loot"] = true  # a cheat's fight in a cleared room (dev runs only)
			state.map.cells[cell]["content"]["enemies"] = pending_battle["enemies"]
			battle_requested.emit(battle_snapshot())
		_:
			last_event_result = {}
			if not result.is_empty():
				event_resolved.emit(result)
			if state.event.has("rest_to"):
				var rest: Dictionary = state.event
				state.event = {}
				return enter_floor(int(rest["rest_to"]), StringName(str(rest["chapter"])))
			state.event = {}
			_clear_room(cell, false)
	return ""


# --- Pickups and items ----------------------------------------------------------------------------------------------

## Takes a pedestal item or buys a shop item in the current room for the member in `slot`.
func take(placement: int, slot: int) -> String:
	return _commit_after(_do_take(placement, slot))


func _do_take(placement: int, slot: int) -> String:
	if not _active() or not pending_battle.is_empty():
		return "not now"
	if _gift_block() != "":
		return _gift_block()
	var data: Dictionary = state.map.cells[state.current_cell]
	if not data["cleared"]:
		return "clear the room first"
	for pickup in data["pickups"]:
		if pickup["placement"] != placement:
			continue
		if pickup["taken"]:
			return "already taken"
		if pickup["price"] > state.coins:
			return "not enough coins"
		if pickup.get("kind", "") == FloorGenerator.KEYS_KIND:
			# Spec keys-and-gear D12: a slot selling keys (Isaac's shop key).
			if state.keys >= RunStructure.MAX_KEYS:
				return "you can't carry more keys"
			state.coins -= pickup["price"]
			_tally["coinsSpent"] += pickup["price"]
			pickup["taken"] = true
			run_log.append({"type": "buy" if pickup["price"] > 0 else "take", "floor": state.floor_index,
				"cell": state.current_cell, "placement": placement, "kind": FloorGenerator.KEYS_KIND})
			_pickup_stats(run_log[-1], int(pickup["price"]))  # a key bought is a shop buy (user, 2026-12-13)
			add_keys(int(pickup["keys"]))
			_send_key_found(int(pickup["keys"]), false)
			return ""
		if pickup.get("kind", "") == FloorGenerator.EQUIPMENT_KIND:
			# Spec item-pass 3.5: armor always goes into the armor inventory; nobody has to hold it.
			state.coins -= pickup["price"]
			_tally["coinsSpent"] += pickup["price"]
			pickup["taken"] = true
			var entry := {"type": "buy" if pickup["price"] > 0 or pickup.has("priceItem") else "take",
				"floor": state.floor_index, "cell": state.current_cell, "placement": placement,
				"kind": FloorGenerator.EQUIPMENT_KIND}
			var payer := slot if slot > 0 else int(state.party[0]["slot"])
			if pickup.has("priceItem"):
				entry["slot"] = payer  # who pays the curse; only on priced armor, so older logs are unchanged
			run_log.append(entry)
			_pickup_stats(entry, int(pickup["price"]))
			var piece: EquipmentDefinition = content.equipment[pickup["item"]]
			_receive_equipment(piece)
			_send_taken(entry["type"], payer, piece, pickup)
			if pickup.has("priceItem"):
				_pay_with_item(payer, pickup["priceItem"])
			return ""
		var item: ItemDefinition = content.items[pickup["item"]]
		var problem := can_hold(slot, item)
		if problem != "":
			return problem
		state.coins -= pickup["price"]
		_tally["coinsSpent"] += pickup["price"]
		pickup["taken"] = true
		var paid_with_item: bool = pickup.has("priceItem")
		run_log.append({"type": "buy" if pickup["price"] > 0 or paid_with_item else "take", "floor": state.floor_index,
			"cell": state.current_cell, "placement": placement, "slot": slot})
		_pickup_stats(run_log[-1], int(pickup["price"]))
		_receive_item(slot, item)
		_send_taken(run_log[-1]["type"], slot, item, pickup)
		if paid_with_item:
			_pay_with_item(slot, pickup["priceItem"])
		return ""
	return "no such pickup"


## Spec daily-challenges 3.3: a pickup's coins and, when it was bought (coins or an item), the shop buy.
func _pickup_stats(entry: Dictionary, price: int) -> void:
	add_stat(RunStats.COINS_SPENT, price)
	if entry["type"] == "buy":
		add_stat(RunStats.SHOP_BOUGHT)


## Spec daily-challenges 3.2: adds `amount` to a run stat (a RunStats tag); nothing for 0 or less. Never hashed or logged.
func add_stat(stat: StringName, amount: int = 1) -> void:
	if amount > 0:
		stats[stat] = int(stats.get(stat, 0)) + amount


## "" when the member in `slot` can hold the item, else why not.
func can_hold(slot: int, item: ItemDefinition) -> String:
	var member := state.member(slot)
	if member.is_empty():
		return "no member in slot %d" % slot
	if not member["alive"]:
		return "%s is dead" % member["character"]
	if item.is_usable() and member["use_slots"].size() >= _use_capacity(member):
		return "%s has no free use slot" % member["character"]
	return ""


## For screens: each member's current and maximum hp/mp/energy (×100), read through GAS so item and equipment bonuses
## count. slot -> {attribute name -> value}; attributes the set doesn't have are left out.
func party_stats() -> Dictionary:
	var stats := {}
	if not _active():
		return stats
	var battle := _field_battle(0)
	if battle == null:
		return stats
	for member in state.party:
		var unit := battle.unit_by_id(StringName("P%d" % member["slot"]))
		if unit != null:
			stats[member["slot"]] = unit_stats(unit)
	battle.free()
	return stats


## A unit's current and maximum hp/mp/energy (×100), for screens; spec skill-points: also its SP per basic, SP gain
## and SP cost multipliers and its level where its AttributeSet has them (dev_run's JSON carries them).
static func unit_stats(unit: BattleUnit) -> Dictionary:
	var stats := {}
	for attribute_name in [BattleUnit.HP, BattleUnit.MAX_HP, BattleUnit.MP, BattleUnit.MAX_MP, BattleUnit.ENERGY,
			BattleUnit.MAX_ENERGY, "sp_basic", "sp_gain", "sp_cost", BattleUnit.LEVEL]:
		if unit.asc.has_attribute(attribute_name):
			stats[attribute_name] = unit.stat(attribute_name)
	return stats


func use_capacity(slot: int) -> int:
	return _use_capacity(state.member(slot))


func _use_capacity(member: Dictionary) -> int:
	var capacity := 1
	for item_id in member["items"]:
		capacity += content.items[item_id].extra_use_slots
	for use_slot in member["use_slots"]:
		capacity += content.items[use_slot["item"]].extra_use_slots
	return capacity


func _receive_item(slot: int, item: ItemDefinition) -> void:
	_place_item(state.member(slot), item)
	if not state.seen_items.has(item.id):
		state.seen_items.append(item.id)
	var outer := hook_item  # a hook that gives an item (Mystery Box) is still running after this one
	var outer_slot := hook_slot
	hook_item = item
	hook_slot = slot  # spec food-items 3.1: the item is placed first, so its bonus already counts in the hook
	for outcome in item.on_pickup:
		if outcome != null:
			outcome.apply(self)
	hook_item = outer
	hook_slot = outer_slot
	party_changed.emit()


## Spec playable-demo 3.8: a pickup's price item (a curse) goes to the taker, past any capacity; each copy counts.
func _pay_with_item(slot: int, item_id: StringName) -> void:
	var curse: ItemDefinition = content.items.get(item_id)
	if curse == null:
		_stop("unknown price item '%s'" % item_id)
		return
	_receive_item(slot, curse)
	_tally["itemPrices"] = int(_tally.get("itemPrices", 0)) + 1


func _place_item(member: Dictionary, item: ItemDefinition) -> void:
	if item.is_usable():
		member["use_slots"].append({"item": item.id, "cooldown": 0})
	else:
		member["items"].append(item.id)


# --- Armor (spec item-pass 3.5) --------------------------------------------------------------------------------------

## The run's equipment slots in display order: the run structure's list, or (when it lists none) every slot in use.
func equipment_slots() -> Array[StringName]:
	var slots: Array[StringName] = []
	if structure != null and not structure.equipment_slots.is_empty():
		slots.assign(structure.equipment_slots)
		return slots
	if state == null:
		return slots
	for piece_id in state.held_equipment():
		var piece: EquipmentDefinition = content.equipment.get(piece_id)
		if piece != null and not slots.has(piece.slot):
			slots.append(piece.slot)
	slots.sort_custom(func(a: StringName, b: StringName) -> bool: return String(a) < String(b))
	return slots


## Equips a piece from the armor inventory on the member in `slot` (alive or dead; gear applies when revived). The
## piece already in that equipment slot goes back to the inventory. Map only; logged.
func equip(slot: int, piece_id: StringName) -> String:
	return _commit_after(_do_equip(slot, piece_id))


func _do_equip(slot: int, piece_id: StringName) -> String:
	if not _active() or not pending_battle.is_empty():
		return "not now"
	if _gift_block() != "":
		return _gift_block()
	var member := state.member(slot)
	if member.is_empty():
		return "no member in slot %d" % slot
	if not state.armor.has(piece_id):
		return "%s is not in the armor inventory" % piece_id
	var piece: EquipmentDefinition = content.equipment.get(piece_id)
	if piece == null:
		return "unknown equipment %s" % piece_id
	run_log.append({"type": "equip", "floor": state.floor_index, "slot": slot, "equipment": String(piece_id)})
	state.armor.erase(piece_id)
	_wear(member, piece)
	return ""


## Takes the piece off the member's equipment slot `slot_tag` and puts it back in the armor inventory. Map only; logged.
func unequip(slot: int, slot_tag: StringName) -> String:
	return _commit_after(_do_unequip(slot, slot_tag))


func _do_unequip(slot: int, slot_tag: StringName) -> String:
	if not _active() or not pending_battle.is_empty():
		return "not now"
	if _gift_block() != "":
		return _gift_block()
	var member := state.member(slot)
	if member.is_empty():
		return "no member in slot %d" % slot
	if not member["equipment"].has(slot_tag):
		return "%s has nothing in %s" % [member["character"], slot_tag]
	run_log.append({"type": "unequip", "floor": state.floor_index, "slot": slot, "equipment_slot": String(slot_tag)})
	state.armor.append(member["equipment"][slot_tag])
	member["equipment"].erase(slot_tag)
	party_changed.emit()
	return ""


## Spec keys-and-gear 2.4: puts the piece another member wears on the member in `slot`; whatever this member wore in
## that equipment slot goes to the other member (nothing passes through the bag). One logged action, checked first.
func swap_gear(slot: int, piece_id: StringName) -> String:
	return _commit_after(_do_swap_gear(slot, piece_id))


func _do_swap_gear(slot: int, piece_id: StringName) -> String:
	if not _active() or not pending_battle.is_empty():
		return "not now"
	if _gift_block() != "":
		return _gift_block()
	var member := state.member(slot)
	if member.is_empty():
		return "no member in slot %d" % slot
	var piece: EquipmentDefinition = content.equipment.get(piece_id)
	if piece == null:
		return "unknown equipment %s" % piece_id
	if member["equipment"].get(piece.slot, &"") == piece_id:
		return "%s already wears %s" % [member["character"], piece_id]
	var from := 0  # the first other wearer (starting loadouts can give several members the same piece)
	for wearer in state.party:
		if wearer["slot"] != slot and wearer["equipment"].get(piece.slot, &"") == piece_id:
			from = wearer["slot"]
			break
	if from == 0:
		return "nobody wears %s" % piece_id
	var other := state.member(from)
	run_log.append({"type": "swap_gear", "floor": state.floor_index, "slot": slot, "from": from,
		"equipment": String(piece_id)})
	var mine: Variant = member["equipment"].get(piece.slot)
	if mine != null:
		other["equipment"][piece.slot] = mine
	else:
		other["equipment"].erase(piece.slot)
	member["equipment"][piece.slot] = piece_id
	party_changed.emit()
	return ""


## Spec keys-and-gear 2.5: moves the use item `item_id` from the member in `from_slot` to the member in `to_slot`: into a
## free use slot, or (with `swap_item`, an item the receiver holds) in exchange, each taking the other's place. The
## cooldown travels with the item. Checked first (both capacities must still fit), then one logged action.
func move_item(from_slot: int, item_id: StringName, to_slot: int, swap_item: StringName = &"") -> String:
	return _commit_after(_do_move_item(from_slot, item_id, to_slot, swap_item))


func _do_move_item(from_slot: int, item_id: StringName, to_slot: int, swap_item: StringName = &"") -> String:
	if not _active() or not pending_battle.is_empty():
		return "not now"
	if _gift_block() != "":
		return _gift_block()
	var giver := state.member(from_slot)
	var receiver := state.member(to_slot)
	if giver.is_empty() or receiver.is_empty():
		return "no member in slot %d" % (from_slot if giver.is_empty() else to_slot)
	if from_slot == to_slot:
		return "%s already holds %s" % [giver["character"], item_id]
	var given := _use_slot_index(giver, item_id)
	if given == -1:
		return "%s holds no use item %s" % [giver["character"], item_id]
	var taken := -1
	if swap_item != &"":
		taken = _use_slot_index(receiver, swap_item)
		if taken == -1:
			return "%s holds no use item %s" % [receiver["character"], swap_item]
	var giver_slots: Array = giver["use_slots"].duplicate(true)
	var receiver_slots: Array = receiver["use_slots"].duplicate(true)
	var moving: Dictionary = giver_slots[given]
	if taken == -1:
		giver_slots.remove_at(given)
		receiver_slots.append(moving)
	else:
		giver_slots[given] = receiver_slots[taken]
		receiver_slots[taken] = moving
	if receiver_slots.size() > _capacity_with(receiver, receiver_slots):
		return "%s has no free item slot" % receiver["character"]
	if giver_slots.size() > _capacity_with(giver, giver_slots):
		return "%s would hold more items than item slots" % giver["character"]
	run_log.append({"type": "move_item", "floor": state.floor_index, "slot": from_slot, "item": String(item_id),
		"to": to_slot, "swap": String(swap_item) if swap_item != &"" else null})
	giver["use_slots"] = giver_slots
	receiver["use_slots"] = receiver_slots
	party_changed.emit()
	return ""


func _use_slot_index(member: Dictionary, item_id: StringName) -> int:
	for index in member["use_slots"].size():
		if member["use_slots"][index]["item"] == item_id:
			return index
	return -1


## The member's use capacity if they held `use_slots` instead (items that add item slots count).
func _capacity_with(member: Dictionary, use_slots: Array) -> int:
	var capacity := 1
	for item_id in member["items"]:
		capacity += content.items[item_id].extra_use_slots
	for use_slot in use_slots:
		capacity += content.items[use_slot["item"]].extra_use_slots
	return capacity


func _receive_equipment(piece: EquipmentDefinition) -> void:
	add_stat(RunStats.GEAR_OBTAINED)  # taken, bought or given (spec daily-challenges 3.3)
	state.armor.append(piece.id)
	if not state.seen_items.has(piece.id):
		state.seen_items.append(piece.id)
	party_changed.emit()


## Puts the piece in its slot; whatever was there goes back to the armor inventory.
func _wear(member: Dictionary, piece: EquipmentDefinition) -> void:
	var replaced: Variant = member["equipment"].get(piece.slot)
	if replaced != null and replaced != piece.id:
		state.armor.append(replaced)
	member["equipment"][piece.slot] = piece.id
	party_changed.emit()


# --- Out-of-battle actions (field mode) -----------------------------------------------------------------------------

## For each living member, the abilities usable on the map right now: [{"slot", "ability", "item", "targets", "roles"
## (its Ability.Role.* tags), "targeting" (BattleAbility.Targeting)}].
## "targets" lists the slots a SINGLE_* ability may aim at (empty for SELF / ALL_*).
func field_options() -> Array[Dictionary]:
	var options: Array[Dictionary] = []
	if not _active() or not pending_battle.is_empty():
		return options
	var battle := _field_battle(0)
	if battle == null:
		return options
	for member in state.party:
		var unit := battle.unit_by_id(StringName("P%d" % member["slot"]))
		if unit == null or not unit.alive:
			continue
		for ability in unit.action_abilities():
			if ability.targets_enemies() or not unit.asc.can_activate_ability(ability):
				continue
			var targets: Array[int] = []
			if ability.needs_target():
				for candidate in battle.target_candidates(unit, ability):
					targets.append(candidate.slot)
				if targets.is_empty():
					continue
			# Spec bot-play 2.6: the ability's Ability.Role.* tags, so the bots know what a field action does.
			var roles: Array[StringName] = []
			for tag in ability.asset_tags:
				if String(tag).begins_with(AutoPolicy.ROLE_PREFIX):
					roles.append(tag)
			options.append({"slot": member["slot"], "ability": ability.ability_tag, "name": AbilityName.of(ability),
				"item": unit.item_abilities.get(ability.ability_tag, &""), "targets": targets, "roles": roles,
				"targeting": int(ability.targeting)})
	battle.free()
	return options


## Spec ff7-ui 2.9 (read-only): every action ability and use item of every member, for the Use Item and Use Ability
## screens: [{"slot", "ability", "name", "item" (the item id or &""), "usable" (on the map, now), "targets" (slots a
## SINGLE_* pick may aim at), "hint" (AbilityHint)}]. The usable ones are exactly field_options().
func field_catalog() -> Array[Dictionary]:
	var catalog: Array[Dictionary] = []
	if not _active():
		return catalog
	var options := {}
	for option in field_options():
		options["%d/%s" % [option["slot"], option["ability"]]] = option
	var battle := _field_battle(0)
	if battle == null:
		return catalog
	for member in state.party:
		var unit := battle.unit_by_id(StringName("P%d" % member["slot"]))
		if unit == null:
			continue
		for ability in unit.action_abilities():
			var option: Dictionary = options.get("%d/%s" % [member["slot"], ability.ability_tag], {})
			catalog.append({"slot": member["slot"], "ability": ability.ability_tag, "name": AbilityName.of(ability),
				"item": unit.item_abilities.get(ability.ability_tag, &""), "usable": not option.is_empty(),
				"targets": option.get("targets", []), "hint": AbilityHint.of(unit, ability)})
	battle.free()
	return catalog


## Spec ff7-ui 2.10 (read-only): the member's whole kit for the Status screen, in grant order: [{"name", "kind"
## ("BASIC", "ABILITY", "ULT", "PASSIVE", "ITEM"), "hint" (AbilityHint), "unlock_level"}]. Passives include the helpers
## every class has (ult charge, break passives); the screen decides what to list. Spec skill-points: after them, the
## class's level skills not reached yet, in table order, with "unlock_level" (0 on everything already in the kit).
func member_kit(slot: int) -> Array[Dictionary]:
	var kit: Array[Dictionary] = []
	if not _active() or state.member(slot).is_empty():
		return kit
	var battle := _field_battle(0)
	if battle == null:
		return kit
	var unit := battle.unit_by_id(StringName("P%d" % slot))
	if unit != null:
		for ability in unit.abilities():
			var kind := "ABILITY"
			if unit.item_abilities.has(ability.ability_tag):
				kind = "ITEM"
			elif ability.is_ultimate():
				kind = "ULT"
			elif ability.is_triggered():
				kind = "PASSIVE"
			elif ability.asset_tags.has(&"Ability.Type.Basic"):
				kind = "BASIC"
			kit.append({"name": AbilityName.of(ability), "kind": kind, "hint": AbilityHint.of(unit, ability),
				"unlock_level": 0})
		for row in unit.definition.level_skills:
			if row == null or row.ability == null or row.level <= unit.level:
				continue
			var locked := row.ability.instantiate() as BattleAbility
			if locked == null:
				continue
			var locked_kind := "ULT" if locked.is_ultimate() else ("PASSIVE" if locked.is_triggered() else "ABILITY")
			kit.append({"name": AbilityName.of(locked), "kind": locked_kind, "hint": AbilityHint.of(unit, locked),
				"unlock_level": row.level})
			locked.free()
	battle.free()
	return kit


## Uses a spell or a held item's ability on the map. Returns [] on success, else [reason, detail].
func use_field(slot: int, ability_tag: StringName, target_slot: int = 0) -> Array:
	return _commit_after(await _do_use_field(slot, ability_tag, target_slot))


func _do_use_field(slot: int, ability_tag: StringName, target_slot: int = 0) -> Array:
	if not _active() or not pending_battle.is_empty():
		return ["NotNow", "finish the battle first"]
	if _gift_block() != "":
		return ["NotNow", _gift_block()]
	var seed_value := state.seeds().floor_derive(state.floor_index, "field/%d" % state.field_actions_on_floor)
	var battle := _field_battle(seed_value)
	if battle == null:
		return ["RunnerError", runner_error]
	var target := StringName("P%d" % target_slot) if target_slot > 0 else &""
	var problem: Array = await battle.perform(StringName("P%d" % slot), ability_tag, target)
	if not problem.is_empty():
		battle.free()
		return problem
	state.field_actions_on_floor += 1
	var used: Array[Dictionary] = battle.used_items
	run_log.append({"type": "field", "floor": state.floor_index, "slot": slot, "ability": String(ability_tag),
		"target": target_slot, "item": String(used[0]["item"]) if not used.is_empty() else null,
		"resultHash": battle.state_hash()})
	_warn_all(battle.content_warnings)
	_read_back(battle)
	_apply_used_items(used, false)
	battle.free()
	if not state.anyone_alive():
		_end(RunState.LOST)
	return []


## A field-mode Battle built from the party's run state (party only, State.Infield on every unit).
func _field_battle(seed_value: int, full: bool = false) -> Battle:
	var battle := Battle.new()
	battle.name = "FieldBattle"
	add_child(battle)
	var snapshot := {"schemaVersion": 2, "battleId": "%s/field" % state.run_id, "seed": str(seed_value),
		"encounterId": "", "party": party_capture(full)}
	var error := battle.setup_field(snapshot, content)
	if error != "":
		battle.free()
		_stop("field: " + error)
		return null
	return battle


## Spec ff7-ui 2.10 (F13): the member's stats for the Status screen, read through GAS without changing anything:
## {"current": {stat: x100}, "base": {stat: x100} (the class at this level, without items or gear), "level", "xp"}.
## Empty when there is no such member. Nothing is logged.
func member_stats(slot: int) -> Dictionary:
	if state == null or state.member(slot).is_empty():
		return {}
	var captures := party_capture(false)
	var bare: Array = []
	for capture in captures:
		if int(capture["slot"]) == slot:
			var copy: Dictionary = capture.duplicate(true)
			for key in ["skills", "equipmentIds", "items", "useSlots"]:
				copy[key] = []
			bare.append(copy)
	var member := state.member(slot)
	return {"current": _stats_of(captures, slot), "base": _stats_of(bare, slot), "level": int(member["level"]),
		"xp": int(member.get("xp", 0))}


## The stats shown on the Status screen, in display order.
const MEMBER_STATS: Array[String] = ["max_hp", "max_mp", "atk", "def", "spd", "crit_rate", "crit_dmg",
	"weakness_dmg", "toughness_dmg", "broken_dmg", "heal_mult", "heal_taken", "def_pen", "debuff_turns"]


func _stats_of(captures: Array, slot: int) -> Dictionary:
	var battle := Battle.new()
	battle.name = "StatsBattle"
	add_child(battle)
	var stats := {}
	var snapshot := {"schemaVersion": 2, "battleId": "%s/stats" % state.run_id, "seed": "0", "encounterId": "",
		"party": captures}
	if battle.setup_field(snapshot, content) == "":
		var unit := battle.unit_by_id(StringName("P%d" % slot))
		if unit != null:
			for stat_name in MEMBER_STATS:
				if unit.asc.has_attribute(stat_name):
					stats[stat_name] = unit.stat(stat_name)
	battle.free()
	return stats


## Reads full HP/MP (and ult charge) for every member through GAS (run start).
func _refresh_party(full: bool) -> void:
	var battle := _field_battle(0, full)
	if battle == null:
		return
	_read_back(battle)
	battle.free()


# --- Outcome API (called by RunOutcome subclasses) -------------------------------------------------------------------

func add_coins(amount: int) -> void:
	var before := state.coins
	state.coins = maxi(state.coins + amount, 0)
	if state.coins > before:
		_send(GameplayMessageRouter.RUN_COINS_GAINED, &"Verb.Take", &"", &"coins", state.coins - before)
	if _chest_rng != null and amount > 0:
		_chest_gifts.append("%d coin%s" % [amount, "" if amount == 1 else "s"])
	if not _tally.is_empty():
		_tally["coinsEarned" if amount > 0 else "coinsSpent"] += absi(state.coins - before)
	add_stat(RunStats.COINS_GAINED if amount > 0 else RunStats.COINS_SPENT, absi(state.coins - before))
	party_changed.emit()


## Applies a GameplayEffect to party members through GAS (heals, damage, MP, ult charge; with include_dead, revives).
func apply_party_effect(effect: GameplayEffect, include_dead: bool) -> void:
	apply_member_effect(effect, [], include_dead)


## Spec food-items 3.1 (ApplyHolderEffect): `effect` on the member holding the item whose hook is running, through the
## field context. Outside an item hook (no holder) it does nothing and warns.
func apply_holder_effect(effect: GameplayEffect) -> void:
	if hook_slot == 0 or state == null or state.member(hook_slot).is_empty():
		_warn("ApplyHolderEffect outside an item hook; nothing applied")
		return
	apply_member_effect(effect, [hook_slot], false)


## apply_party_effect for some members only (`slots` empty = everyone), through the same field context.
func apply_member_effect(effect: GameplayEffect, slots: Array, include_dead: bool) -> void:
	if effect == null:
		return
	var battle := _field_battle(0)
	if battle == null:
		return
	var ids: Array[StringName] = []
	for member in state.party:
		if (member["alive"] or include_dead) and (slots.is_empty() or slots.has(member["slot"])):
			ids.append(StringName("P%d" % member["slot"]))
	var alive_before := state.party.filter(func(member: Dictionary) -> bool: return member["alive"]).size()
	battle.apply_to_units(effect, ids)
	_read_back(battle)
	if not state.event.is_empty() and not state.event.has("rest_to"):  # spec event-pass 5: members an event killed
		var died := alive_before - state.party.filter(func(member: Dictionary) -> bool: return member["alive"]).size()
		if died > 0:
			_tally["eventMemberDeaths"] = int(_tally.get("eventMemberDeaths", 0)) + died
	battle.free()
	if not state.anyone_alive():
		_end(RunState.LOST)


## Gives `item` (or one picked from `query`) to `character`, or else to the member `recipient` names (spec event-items:
## FIRST, RANDOM, or CHOOSE, which waits for give_to). A given item toasts. While a chest opens (spec floor-chests) the item
## becomes a pickup beside the chest instead, whatever `recipient` and `character` say.
func give_item(item: ItemDefinition, query: GameplayTagQuery, character: CharacterDefinition,
		recipient: int = GiveItem.Recipient.FIRST, slot_named: int = 1) -> void:
	var picked := item == null
	if item == null:
		var gift_rng := _chest_rng
		if gift_rng == null:  # spec keys-and-gear 2.3: a chest's gifts draw from the chest's own stream
			gift_rng = state.seeds().floor_rng(state.floor_index, "gift/%d" % state.gifts_on_floor)
			state.gifts_on_floor += 1
		var generator := FloorGenerator.new(content, structure, state.run_seed, state.floor_index, state.seeds())
		item = generator.pick_item(null, query, gift_rng, _pools())
		_count_drained(generator)
		if item == null:
			return
	if _opening_chest >= 0:
		_chest_pickup(item)  # spec floor-chests 2.2: it waits on the floor beside the chest; the taker is chosen at take()
		return
	if _drop_cell >= 0:
		_reward_pickup(item)  # spec boss-drops D1: on the battle room's floor; the taker is chosen at take()
		return
	if recipient == GiveItem.Recipient.FLOOR:
		if _event_room() >= 0:
			_found_pickup(item, _event_room())  # spec event-pass 2.1: on the event room's floor, taken with take()
			return
		_warn("%s: FLOOR outside a room; given to the first member who can hold it" % item.id)
		recipient = GiveItem.Recipient.FIRST
	if recipient == GiveItem.Recipient.HOLDER:
		# Spec item-power: the member whose item's run hook this is, dead or alive for a named passive (Philosopher's Coin keeps
		# paying its holder); a usable item, or one picked from a pool (it may be food), needs a holder who can take it.
		if hook_slot > 0 and (not (picked or item.is_usable()) or can_hold(hook_slot, item) == ""):
			_give_to(hook_slot, item)
			return
		_warn("%s: its holder cannot take it; given to the first member who can" % item.id)
		recipient = GiveItem.Recipient.FIRST
	if _choose_off and recipient == GiveItem.Recipient.CHOOSE:
		recipient = GiveItem.Recipient.FIRST  # the battle that wins the run: no pick can follow
	var holders: Array[int] = []
	for member in state.party:
		if can_hold(member["slot"], item) == "":
			holders.append(member["slot"])
	var slot := 0
	if character != null:
		slot = state.member_slot(character.id)
	elif holders.size() > 1 and recipient == GiveItem.Recipient.CHOOSE:
		state.pending_gifts.append(item.id)  # spec event-items: the player picks with give_to
		party_changed.emit()
		return
	elif recipient == GiveItem.Recipient.SLOT and holders.has(slot_named) and state.member(slot_named)["alive"]:
		slot = slot_named  # spec event-pass 2.1
	elif recipient == GiveItem.Recipient.LOWEST_HP and not holders.is_empty():
		slot = _lowest_hp_slot(holders.filter(func(held: int) -> bool: return state.member(held)["alive"]))
		if slot == 0:
			slot = holders[0]
	elif not holders.is_empty() and recipient == GiveItem.Recipient.RANDOM:
		var rng: RandomNumberGenerator
		if state.event.is_empty() and _opening_chest < 0:
			# Review fix (event-pass): outside an event and a chest (an item hook after a take), the in-memory counter was
			# never saved, so a resumed run could pick another member; the floor's gift counter is hashed and saved.
			rng = _event_rng()
		else:
			var cell := int(state.event.get("cell", state.current_cell))
			rng = state.seeds().floor_rng(state.floor_index, "recipient/%d/%d" % [cell, _recipient_draws])
			_recipient_draws += 1
		slot = holders[rng.randi_range(0, holders.size() - 1)]
	elif not holders.is_empty():
		if recipient == GiveItem.Recipient.SLOT:
			_warn("%s: party place %d cannot take it; given to the first member who can" % [item.id, slot_named])
		slot = holders[0]  # FIRST, or CHOOSE with one possible holder (D4), or SLOT's fallback (event-pass 2.1)
	if slot == 0 or can_hold(slot, item) != "":
		_warn("nobody can hold %s; it is lost" % item.id)
		return
	_give_to(slot, item)


## Spec event-items: the player gives the first pending gift to the member in `slot`. Logged. Returns "" or why not.
func give_to(slot: int) -> String:
	return _commit_after(_do_give_to(slot))


func _do_give_to(slot: int) -> String:
	if not _active() or state.pending_gifts.is_empty():
		return "nothing to give"
	var item: ItemDefinition = content.items.get(state.pending_gifts[0])
	if item == null:
		return _stop("unknown pending item '%s'" % state.pending_gifts[0])
	var problem := can_hold(slot, item)
	if problem != "":
		return problem
	state.pending_gifts.remove_at(0)
	run_log.append({"type": "give_to", "floor": state.floor_index,
		"cell": int(state.event.get("cell", state.current_cell)), "item": String(item.id), "slot": slot})
	_recipient_draws = int(state.event.get("recipient_draws", 0))  # review fix: a resumed give_to draws the same
	_give_to(slot, item)
	_save_recipient_draws()
	if state.pending_gifts.is_empty() and state.event.has("after"):
		var after: Dictionary = state.event["after"]
		state.event.erase("after")
		return _after_choice(after)
	return ""


## The first pending gift (spec event-items), or null.
func pending_gift() -> ItemDefinition:
	return content.items.get(state.pending_gifts[0]) if state != null and not state.pending_gifts.is_empty() else null


## Why a run action must wait (spec event-items): a gift is waiting for its holder. "" when nothing waits.
func _gift_block() -> String:
	if state == null or state.pending_gifts.is_empty():
		return ""
	var item: ItemDefinition = content.items.get(state.pending_gifts[0])
	return "choose who gets %s first" % (item.display_name if item != null else String(state.pending_gifts[0]))


## Gives `item` to the member in `slot` and toasts it (Message.Run.ItemTaken).
func _give_to(slot: int, item: ItemDefinition) -> void:
	_receive_item(slot, item)
	_send_taken("gift", slot, item, {"price": 0})


func remove_item(item: ItemDefinition) -> void:
	if item == null:
		return
	for member in state.party:
		member["items"].erase(item.id)
		for index in range(member["use_slots"].size() - 1, -1, -1):
			if member["use_slots"][index]["item"] == item.id:
				member["use_slots"].remove_at(index)
	party_changed.emit()


## Spec playable-demo 3.7 (D9): armor from outcomes goes to the armor inventory; nothing is worn on its own.
func give_equipment(piece: EquipmentDefinition, on_floor: bool = false) -> void:
	if piece == null:
		return
	if _opening_chest >= 0:
		_chest_pickup(piece)  # spec floor-chests 2.2: on the floor beside the chest, like a pedestal's armor
		return
	if _drop_cell >= 0:
		_reward_pickup(piece)  # spec boss-drops D2: armor lands on the battle room's floor too
		return
	if on_floor:
		if _event_room() >= 0:
			_found_pickup(piece, _event_room())  # spec event-pass 2.1
			return
		_warn("%s: on_floor outside a room; it goes to the armor inventory" % piece.id)
	_receive_equipment(piece)


## Spec keys-and-gear 3.2: a pooled piece matching `query` (GiveEquipment with no fixed piece), from the chest's stream
## while a chest opens, else the floor's gift stream. prefer_open_slot: a slot some living member has empty first.
## Nothing left: a food item instead, else the run's fallback item (as item pools do, spec unique-events 2.4).
func give_equipment_from(query: GameplayTagQuery, prefer_open_slot: bool, on_floor: bool = false,
		only_slot: StringName = &"") -> void:
	var gift_rng := _chest_rng
	if gift_rng == null:
		gift_rng = state.seeds().floor_rng(state.floor_index, "gift/%d" % state.gifts_on_floor)
		state.gifts_on_floor += 1
	var open_slots: Array[StringName] = []
	if prefer_open_slot:
		for slot_tag in equipment_slots():
			for member in state.party:
				if member["alive"] and not member["equipment"].has(slot_tag) and not open_slots.has(slot_tag):
					open_slots.append(slot_tag)
	var generator := FloorGenerator.new(content, structure, state.run_seed, state.floor_index, state.seeds())
	var pools := _pools()
	var piece := generator.pick_equipment(query, gift_rng, pools, open_slots, only_slot)
	if piece != null:
		give_equipment(piece, on_floor)
		return
	var food := generator.drained_food(gift_rng, pools)  # the empty pick drew nothing, so this is the stream's next draw
	_count_drained(generator)
	if food != null:
		give_item(food, null, null, GiveItem.Recipient.FLOOR if on_floor else GiveItem.Recipient.FIRST)


func event_go_to_page(page: int) -> void:
	_directive = "page"
	_directive_page = page


func event_end() -> void:
	_directive = "end"


func event_start_encounter(encounter: EncounterDefinition) -> void:
	if encounter != null:
		_directive = "encounter"
		_directive_encounter = encounter


# --- Event building blocks (spec event-pass 2.1-2.3) ----------------------------------------------------------------

## The cell of the open event's room, or -1 (no event, the rest stop, or no map).
func _event_room() -> int:
	if state == null or state.map == null or state.event.is_empty() or state.event.has("rest_to"):
		return -1
	var cell := int(state.event.get("cell", -1))
	return cell if state.map.cells.has(cell) else -1


## Spec event-pass 2.2: the stream of the next seeded draw inside the open event, floor/<n>/event_roll/<cell>/<k>. `k`
## counts the event's draws in state.event["draws"] (hashed and saved with the event; written only once a draw happens,
## so an event without one hashes as before), so a choice taken again (a page that loops) draws anew. Outside an event:
## a chest's own stream, else the floor's gift counter.
func _event_rng() -> RandomNumberGenerator:
	if not state.event.is_empty():
		var draws := int(state.event.get("draws", 0))
		state.event["draws"] = draws + 1
		var cell := int(state.event.get("cell", state.current_cell))
		return state.seeds().floor_rng(state.floor_index, "event_roll/%d/%d" % [cell, draws])
	if _chest_rng != null:
		return _chest_rng
	var rng := state.seeds().floor_rng(state.floor_index, "gift/%d" % state.gifts_on_floor)
	state.gifts_on_floor += 1
	return rng


## The member's HP share x10000 (full, 10000, for an unknown max HP, as party_hp_at_least treats it).
func _hp_share(slot: int, stats: Dictionary) -> int:
	var max_hp := int(stats.get(slot, {}).get(BattleUnit.MAX_HP, 0))
	return int(state.member(slot)["hp"]) * 10000 / max_hp if max_hp > 0 else 10000


## The slot with the lowest HP share among `slots` (ties: the lowest slot), or 0 when empty.
func _lowest_hp_slot(slots: Array) -> int:
	if slots.is_empty():
		return 0
	var stats := party_stats()
	var ordered := slots.duplicate()
	ordered.sort()  # sort-ok: party slots are ints
	var best: int = ordered[0]
	for slot in ordered:
		if _hp_share(slot, stats) < _hp_share(best, stats):
			best = slot
	return best


## Spec event-pass 2.2 (ApplyMemberEffect): `effect` on the member(s) `target` names, through the field context.
func event_member_effect(effect: GameplayEffect, target: int, slot: int, character: CharacterDefinition,
		include_dead: bool) -> void:
	if effect == null or state == null:
		return
	var eligible: Array = []
	for member in state.party:
		if member["alive"] or include_dead:
			eligible.append(int(member["slot"]))
	eligible.sort()  # sort-ok: party slots are ints
	var living := eligible.filter(func(held: int) -> bool: return state.member(held)["alive"])
	var slots: Array = []
	match target:
		ApplyMemberEffect.Target.ALL:
			if not eligible.is_empty():
				apply_member_effect(effect, [], include_dead)
			return
		ApplyMemberEffect.Target.FIRST:
			if not living.is_empty():
				slots = [living[0]]
		ApplyMemberEffect.Target.SLOT:
			if eligible.has(slot):
				slots = [slot]
		ApplyMemberEffect.Target.RANDOM:
			if not eligible.is_empty():
				slots = [eligible[_event_rng().randi_range(0, eligible.size() - 1)]]
		ApplyMemberEffect.Target.LOWEST_HP:
			var lowest := _lowest_hp_slot(living)
			if lowest > 0:
				slots = [lowest]
		ApplyMemberEffect.Target.CHARACTER:
			var found := state.member_slot(character.id, not include_dead) if character != null else 0
			if found > 0:
				slots = [found]
	if slots.is_empty():
		_warn("ApplyMemberEffect: nobody to apply %s to" % effect.resource_path.get_file())
		return
	apply_member_effect(effect, slots, include_dead)


## Spec event-pass 2.3 (MemberAt): party position `slot` holds a member (living with alive_only) with at least
## hp_x100 of their max HP.
func member_at(slot: int, alive_only: bool, hp_x100: int) -> bool:
	var member := state.member(slot) if state != null else {}
	if member.is_empty() or (alive_only and not member["alive"]):
		return false
	return hp_x100 <= 0 or _hp_share(slot, party_stats()) >= hp_x100


## Spec event-pass 2.3 (HoldsItemTag) and 2.2 (RemoveItem by query): the items living members hold matching `query`, as
## [slot, item id] pairs in slot order, then each member's items, then their use slots. `slot` 0: every living member.
func held_items_matching(query: GameplayTagQuery, slot: int = 0) -> Array:
	var result: Array = []
	if state == null or query == null:
		return result
	var slots: Array = state.party.map(func(member: Dictionary) -> int: return int(member["slot"]))
	slots.sort()  # sort-ok: party slots are ints
	for held_by in slots:
		if slot > 0 and held_by != slot:
			continue
		var member := state.member(held_by)
		if not member["alive"]:
			continue  # a dead member's items count for nothing here, as gifts and effects skip the dead
		var ids: Array = member["items"].duplicate()
		for use_slot in member["use_slots"]:
			ids.append(use_slot["item"])
		for item_id in ids:
			var item: ItemDefinition = content.items.get(item_id)
			if item != null and TagMatch.matches(query, item.tags):
				result.append([held_by, item_id])
	return result


## Spec event-pass 2.2: removes one held item matching `query` (RemoveItem.From: ANY the first, SLOT the member at
## `slot`'s first, RANDOM a seeded pick among them all). Nothing matches: nothing happens.
func remove_item_matching(query: GameplayTagQuery, from: int, slot: int) -> void:
	var matches := held_items_matching(query, slot if from == RemoveItem.From.SLOT else 0)
	if matches.is_empty():
		return
	var picked: Array = matches[0]
	if from == RemoveItem.From.RANDOM:
		picked = matches[_event_rng().randi_range(0, matches.size() - 1)]
	var member := state.member(int(picked[0]))
	if member["items"].has(picked[1]):
		member["items"].erase(picked[1])
	else:
		for index in member["use_slots"].size():
			if member["use_slots"][index]["item"] == picked[1]:
				member["use_slots"].remove_at(index)
				break
	party_changed.emit()


## Spec event-pass 2.2 (GoToRandomPage): a weighted pick of the next page on the event's stream. Bad data (no pages, a
## missing or non-positive weight): the event ends, as a choice without a page does (the validator flags it).
func event_random_page(pages: Array[int], weights_x100: Array[int]) -> void:
	if pages.is_empty() or weights_x100.size() != pages.size():
		_warn("GoToRandomPage: pages and weights do not match")
		return
	var total := 0
	for weight in weights_x100:
		if weight <= 0:
			_warn("GoToRandomPage: a weight is not above 0")
			return
		total += weight
	var roll := _event_rng().randi_range(0, total - 1)
	for index in pages.size():
		roll -= weights_x100[index]
		if roll < 0:
			event_go_to_page(pages[index])
			return


## Spec event-pass 2.1: an event's FLOOR gift as a free pickup in `cell`, through the boss-drops path (numbered from
## DROP_PLACEMENT, "drop": 0) carrying "found": the event's id (its source; RunWire uploads it as an Other offer).
func _found_pickup(thing: Resource, cell: int) -> void:
	var placement := _drop_pickup(thing, cell, 0)
	var pickup: Dictionary = drop_pickups(cell)[-1]
	pickup["found"] = String(state.event.get("event", ""))
	# Spec event-pass 2.1 (review fix): it travels with the action that put it out, a choose or a give_to (an ending
	# page's outcomes run inside either), as an Other offer.
	if not run_log.is_empty() and str(run_log[-1].get("type", "")) in ["choose", "give_to"]:
		var entry: Dictionary = run_log[-1]
		var found: Array = entry.get_or_add("found", [])
		found.append(placement)
	var source := drop_source_name(cell, pickup)
	var tags: Array = thing.tags if thing is ItemDefinition or thing is EquipmentDefinition else []
	_send(GameplayMessageRouter.RUN_ITEM_DROPPED, &"Verb.Drop", StringName(str(state.event.get("event", ""))),
		thing.id, 0, tags, {"instigatorName": source, "targetName": thing.display_name, "cell": cell,
			"placement": placement})


# --- Dev tools (spec dev-tools 3.2-3.4) ------------------------------------------------------------------------------
# Every cheat checks first, then logs itself with dev_log() (run marked dev, its own dev/<k> stream), then acts through
# the normal run code: units change through GAS (effects, items), the run through the methods above.

const DEV_CONTENT: String = "res://game/dev/content/"


## Logs a cheat and returns the RNG stream it may draw from ("dev/<k>"); no other stream is ever touched.
func dev_log(command: String, args: Array) -> RandomNumberGenerator:
	run_log.append({"type": "dev", "command": command, "args": args.map(func(arg) -> String: return str(arg))})
	var stream := RunSeeds.rng(state.run_seed, "dev/%d" % state.dev_commands)
	state.dev_commands += 1
	state.dev = true
	return stream


## A dev effect file (dev_kill, dev_heal, dev_revive).
static func dev_effect(name: String) -> GameplayEffect:
	var path := DEV_CONTENT + "effects/%s.tres" % name
	return load(path) if ResourceLoader.exists(path) else null


## The item to `slot` (0 = the first member who can hold it), as if picked up.
func dev_give(item: ItemDefinition, slot: int) -> String:
	if not _active():
		return "no run"
	slot = slot if slot > 0 else _first_holder(item)
	var problem := can_hold(slot, item) if slot > 0 else "nobody can hold %s" % item.id
	if problem != "":
		return problem
	dev_log("give", [item.id, slot])
	_receive_item(slot, item)
	return ""


func dev_remove(item: ItemDefinition) -> String:
	if not _active() or state.holder_of(item.id) == 0:
		return "nobody holds %s" % item.id
	dev_log("remove", [item.id])
	remove_item(item)
	return ""


func dev_equip(piece: EquipmentDefinition, slot: int) -> String:
	if not _active():
		return "no run"
	var member := state.member(slot if slot > 0 else state.party[0]["slot"])
	if member.is_empty():
		return "no member in slot %d" % slot
	dev_log("equip", [piece.id, member["slot"]])
	_wear(member, piece)  # the cheat wears it at once; whatever was in the slot goes to the armor inventory
	return ""


func dev_coins(amount: int) -> String:
	if not _active():
		return "no run"
	dev_log("coins", [amount])
	add_coins(amount)
	return ""


## Spec keys-and-gear 3.2: `keys`, `goldkey` and `chest` cheats.
func dev_keys(amount: int) -> String:
	if not _active():
		return "no run"
	dev_log("keys", [amount])
	add_keys(amount)
	return ""


func dev_golden_key() -> String:
	if not _active():
		return "no run"
	dev_log("goldkey", [])
	give_golden_key()
	return ""


func dev_chest(chest: ChestDefinition) -> String:
	if not _active():
		return "no run"
	if chest == null or not content.chests.has(chest.id):
		return "that chest is not in the content index"
	if state.map == null or state.event.has("rest_to"):
		return "no room here for a chest"  # spec floor-chests 2.1
	dev_log("chest", [chest.id])
	give_chest(chest)
	return ""


## heal / revive / effect out of battle: the effect on living (or dead) members through the field context.
func dev_apply(command: String, effect: GameplayEffect, slots: Array, include_dead: bool) -> String:
	if not _active():
		return "no run"
	if not pending_battle.is_empty():
		return "not during a battle"
	if effect == null:
		return "no effect"
	dev_log(command, [effect.resource_path] + slots)
	apply_member_effect(effect, slots, include_dead)
	return ""


## `count` dev stat items for `attribute` (negative = downs) to `slot` (0 = the first living member).
func dev_stat(attribute_name: String, count: int, slot: int) -> String:
	if not _active():
		return "no run"
	if count == 0:
		return "a count of 0 does nothing"
	var item: ItemDefinition = content.items.get(StringName("dev.%s.%s" % ["up" if count > 0 else "down", attribute_name]))
	if item == null:
		return "no dev stat item for '%s' (is the dev content loaded?)" % attribute_name
	slot = slot if slot > 0 else _first_holder(item)
	var problem := can_hold(slot, item) if slot > 0 else "nobody can hold %s" % item.id
	if problem != "":
		return problem
	dev_log("stat", [attribute_name, count, slot])
	for index in absi(count):
		_place_item(state.member(slot), item)
	party_changed.emit()
	return ""


func dev_win() -> String:
	if not _active():
		return "no run"
	dev_log("win", [])
	pending_battle = {}
	_end(RunState.WON)
	return ""


## Enters floor `floor_index` (0-based) of the run structure; party and inventory are kept.
## `chapter_id` picks a CHOICE floor's chapter, or a ROUTE floor's when the current chapter is on no route of it
## (spec playable-demo 3.8); empty = the slot's first chapter.
func dev_stage(floor_index: int, chapter_id: StringName = &"") -> String:
	if not _active():
		return "no run"
	if floor_index < 0 or floor_index >= structure.floors.size():
		return "floors are 0 to %d" % (structure.floors.size() - 1)
	var slot: FloorSlot = structure.floors[floor_index]
	if chapter_id == &"" and slot.pick != FloorSlot.Pick.RANDOM and not slot.chapters.is_empty():
		chapter_id = slot.chapters[0].id
	dev_log("stage", [floor_index] + ([String(chapter_id)] if chapter_id != &"" else []))
	state.sandbox = false
	return enter_floor(floor_index, chapter_id)


## Replaces the current floor with a sandbox floor (one room or one layout); party and inventory are kept.
func dev_sandbox(request: SandboxRequest) -> String:
	if not _active():
		return "no run"
	var extra: Array = []
	for resource in [request.room, request.layout, request.encounter]:
		if resource != null and not _indexed(resource):
			extra.append(resource)
	if not extra.is_empty():
		content = content.overlay(extra)
	dev_log("room" if request.room != null else "layout",
		[request.room.id if request.room != null else request.layout.id])
	state.sandbox = true
	return enter_sandbox_floor(request)


## Starts a battle with `encounter` in the current room (like an event's StartEncounter).
func dev_spawn(encounter: EncounterDefinition) -> String:
	if not _active() or not pending_battle.is_empty() or not state.event.is_empty():
		return "not now (finish the battle or event first)"
	var stream := dev_log("spawn", [encounter.id])
	if content.encounters.get(encounter.id) != encounter:
		content = content.overlay([encounter])
	var generator := FloorGenerator.new(content, structure, state.run_seed, state.floor_index, state.seeds())
	pending_battle = {"cell": state.current_cell, "encounter": encounter.id,
		"enemies": generator.resolve_enemies(encounter, current_room(), false, chapter().scaling, stream),
		"label": "/dev%d" % (state.dev_commands - 1)}
	state.map.cells[state.current_cell]["content"]["enemies"] = pending_battle["enemies"]
	battle_requested.emit(battle_snapshot())
	return ""


## Adds a pickup to the current room (price 0 = free pedestal); `item` (an item or a piece of equipment) null picks one
## from `pool_tag` on dev/<k>, items and equipment together as pedestals do.
func dev_spawn_item(item: Resource, pool_tag: StringName, price: int) -> String:
	if not _active():
		return "no run"
	var stream := dev_log("spawn item" if item != null else "spawn pool", [item.id if item != null else pool_tag, price])
	if item == null:
		var generator := FloorGenerator.new(content, structure, state.run_seed, state.floor_index, state.seeds())
		item = generator.pick_pickup(null, null, _pool_query(pool_tag), stream, _pools())
		# A cheat asks for an item of that pool: a drained pick's food or fallback item is not one (nor counted in poolsDrained).
		if item == null or generator.pools_drained > 0:
			return "no item in the pool %s" % pool_tag
	var data: Dictionary = state.map.cells[state.current_cell]
	var number: int = 1000 + data["pickups"].filter(func(pickup) -> bool:
		return pickup["placement"] >= 1000 and pickup["placement"] < CHEST_PLACEMENT).size()  # chest pickups have their own range
	data["pickups"].append(FloorGenerator.pickup_entry(number, item, maxi(price, 0)))
	state.seen_items.append(item.id)
	if data["cleared"]:
		pickups_shown.emit(state.current_cell)
	return ""


func dev_reveal() -> String:
	if not _active():
		return "no run"
	dev_log("reveal", [])
	state.revealed = true
	map_revealed.emit()
	return ""


## `goto`: moves into any room of the floor (no need to be next to a visited one); it then plays as if entered.
func dev_goto(index: int) -> String:
	if not _active():
		return "no run"
	if not pending_battle.is_empty() or not state.event.is_empty():
		return "not while a battle or an event is open"
	if not state.map.cells.has(index):
		return "no cell %d on this floor" % index
	if index == state.current_cell:
		return "already in cell %d" % index
	dev_log("goto", [index])
	_enter_cell(index)
	return ""


## Spec keys-and-gear 3.2 (GainKeys) with event results: keys from an outcome, with the key toast and sound (a chest's
## own toast lists them instead).
func gain_keys(amount: int) -> void:
	var before := state.keys
	add_keys(amount)
	if _chest_rng == null and state.keys > before:
		_send_key_found(state.keys - before, false)


# --- Event results (user, 2026-11-22): what a choice changed, for the result dialog -----------------------------------

## What the result compares: coins, keys, the golden key, every member (items, alive, HP, level), the armor inventory,
## the event room's chests and pickups, the reveal flags.
func _receipt_state() -> Dictionary:
	var members := {}
	for member in state.party:
		var held: Array = member["items"].duplicate()
		for use_slot in member["use_slots"]:
			held.append(use_slot["item"])
		members[int(member["slot"])] = {"character": member["character"], "items": held, "alive": member["alive"],
			"hp": int(member["hp"]), "level": int(member.get("level", 1))}
	var cell := _event_room()
	var data: Dictionary = state.map.cells[cell] if cell >= 0 else {}
	return {"coins": state.coins, "keys": state.keys, "golden": state.golden_key, "members": members,
		"armor": state.armor.duplicate(), "chests": data.get("chests", []).size(), "pickups": data.get("pickups", []).duplicate(true),
		"revealed": state.revealed, "reveal_events": state.reveal_events}


## {"event", "title", "text", "lines"} for the choice that just resolved, or {} when nothing changed and it has no text.
func _event_result() -> Dictionary:
	if _receipt_before.is_empty() or state == null:
		return {}
	var before := _receipt_before
	var after := _receipt_state()
	_receipt_before = {}
	# Grouped (user, 2026-11-22): HP for every member first (one party line when all changed alike), then deaths and
	# revivals, levels, what members got or lost, armor and floor finds, then coins, keys and the map.
	var hp_lines := PackedStringArray()
	var fate_lines := PackedStringArray()
	var level_lines := PackedStringArray()
	var item_lines := PackedStringArray()
	var find_lines := PackedStringArray()
	var purse_lines := PackedStringArray()
	var shares := {}  # slot -> HP change in whole percent, for members that stayed alive and changed
	var stats := {}  # max HP is read (a field battle) only when some member's HP changed
	for slot in after["members"]:
		if int(after["members"][slot]["hp"]) != int(before["members"].get(slot, after["members"][slot])["hp"]):
			stats = party_stats()
			break
	var slots: Array = after["members"].keys()
	slots.sort()  # sort-ok: party slots are ints
	for slot in slots:
		var now: Dictionary = after["members"][slot]
		var then: Dictionary = before["members"].get(slot, now)
		var who := _member_name(slot)
		if then["alive"] and not now["alive"]:
			fate_lines.append(result_text.slain % who)
		elif now["alive"] and not then["alive"]:
			fate_lines.append(result_text.revived % who)
		elif now["hp"] != then["hp"] and int(stats.get(slot, {}).get(BattleUnit.MAX_HP, 0)) > 0:
			var percent: int = (int(now["hp"]) - int(then["hp"])) * 100 / int(stats[slot][BattleUnit.MAX_HP])
			if percent == 0:
				percent = 1 if int(now["hp"]) > int(then["hp"]) else -1  # under 1% still says which way
			shares[slot] = percent
		if int(now["level"]) > int(then["level"]):
			level_lines.append(result_text.level_reached % [who, int(now["level"])])
		# One line per item id, with how many copies changed (review fix: a second Rations said "got Rations" twice).
		for item_id in _distinct(now["items"]):
			var gained: int = now["items"].count(item_id) - then["items"].count(item_id)
			if gained > 0:
				item_lines.append(result_text.got_item % [who, _thing_name(item_id) + _copies(gained)])
		for item_id in _distinct(then["items"]):
			var lost: int = then["items"].count(item_id) - now["items"].count(item_id)
			if lost > 0:
				item_lines.append(result_text.lost_item % [who, _thing_name(item_id) + _copies(lost)])
	var living: Array = slots.filter(func(slot) -> bool: return after["members"][slot]["alive"])
	var values: Array = shares.values()
	if living.size() > 1 and shares.size() == living.size() and values.all(func(value) -> bool: return value == values[0]):
		hp_lines.append(_hp_line(result_text.party_name, int(values[0])))
	else:
		for slot in slots:
			if shares.has(slot):
				hp_lines.append(_hp_line(_member_name(slot), int(shares[slot])))
	for piece_id in _distinct(after["armor"]):
		var gained: int = after["armor"].count(piece_id) - before["armor"].count(piece_id)
		if gained > 0:
			find_lines.append(result_text.to_armor % (_thing_name(piece_id) + _copies(gained)))
	var placements: Array = before["pickups"].map(func(pickup: Dictionary) -> int: return int(pickup["placement"]))
	for pickup in after["pickups"]:
		if not placements.has(int(pickup["placement"])):
			find_lines.append(result_text.on_floor % _thing_name(pickup["item"]))
	if int(after["chests"]) > int(before["chests"]):
		find_lines.append(result_text.chest_appeared)
	var coins := int(after["coins"]) - int(before["coins"])
	if coins != 0:
		purse_lines.append(result_text.coins % coins)
	var keys := int(after["keys"]) - int(before["keys"])
	if keys != 0:
		purse_lines.append((result_text.key if absi(keys) == 1 else result_text.keys) % keys)
	if after["golden"] and not before["golden"]:
		purse_lines.append(result_text.golden_key)
	if after["revealed"] and not before["revealed"]:
		purse_lines.append(result_text.floor_revealed)
	elif after["reveal_events"] and not before["reveal_events"]:
		purse_lines.append(result_text.event_rooms_revealed)
	var lines := PackedStringArray()
	for group in [hp_lines, fate_lines, level_lines, item_lines, find_lines, purse_lines]:
		lines.append_array(group)
	if lines.is_empty():
		return {}
	var event := current_event()
	return {"event": String(event.id) if event != null else "", "title": event.display_name if event != null else "",
		"text": "", "lines": lines}


## Spec event-pass 2.2: RANDOM gifts' counter goes with the open event (hashed and saved), so a resumed run or a
## verifier step that starts mid-event draws the same member.
func _save_recipient_draws() -> void:
	if _recipient_draws > 0 and not state.event.is_empty():
		state.event["recipient_draws"] = _recipient_draws


## Event endings (user, 2026-11-22): the current page's on_enter outcomes, in order. A page, random-page or fight
## directive among them is ignored (the choice that led here already decided where the event goes).
func _enter_page() -> void:
	var page := current_page()
	if page == null or page.on_enter.is_empty():
		return
	var directive := _directive
	for outcome in page.on_enter:
		if outcome != null and _active():
			outcome.apply(self)
	_directive = directive


## "Warrior lost 25% HP", "The party recovered 30% HP".
func _hp_line(who: String, percent: int) -> String:
	return (result_text.hp_recovered if percent > 0 else result_text.hp_lost) % [who, absi(percent)]


## The ids of `ids` once each, in first-seen order.
static func _distinct(ids: Array) -> Array:
	var result: Array = []
	for id in ids:
		if not result.has(id):
			result.append(id)
	return result


## " x2" for two copies, "" for one.
func _copies(count: int) -> String:
	return result_text.copies_format % count if count > 1 else ""


func _member_name(slot: int) -> String:
	var character: UnitDefinition = content.units.get(state.member(slot)["character"])
	return character.display_name if character != null else "Slot %d" % slot


func _thing_name(id: Variant) -> String:
	var thing: Resource = content.items.get(StringName(str(id)))
	if thing == null:
		thing = content.equipment.get(StringName(str(id)))
	return thing.display_name if thing != null else str(id)


## Spec event-pass 5: counts an event entered (`picked` "") or a choice picked ("<page>:<choice>") for run_summary.
## Analytics only: the tally is never hashed (it travels in snapshots with the rest of the tally).
func _tally_event(event_id: StringName, picked: String) -> void:
	var events: Dictionary = _tally.get_or_add("events", {})
	var entry: Dictionary = events.get_or_add(String(event_id), {"entered": 0, "choices": {}})
	if picked == "":
		entry["entered"] = int(entry["entered"]) + 1
		_tally["eventsEntered"] = int(_tally.get("eventsEntered", 0)) + 1
	else:
		entry["choices"][picked] = int(entry["choices"].get(picked, 0)) + 1


## Spec event-pass 5 (`event <id>`): opens `event` in the current room as if the room had placed it (a cheat; logged).
## The room's own content is untouched; the event's FLOOR gifts land in this room, and its end clears it.
func dev_open_event(event: EventDefinition) -> String:
	if not _active():
		return "no run"
	if event == null or content.events.get(event.id) != event:
		return "no such event in the run's content"
	if not pending_battle.is_empty() or not state.event.is_empty():
		return "not while a battle or an event is open"
	var kind := str(state.map.cells[state.current_cell]["content"].get("kind", "none"))
	if not kind in ["event", "none"]:
		return "only in an event room or a room with nothing in it (a battle room would roll its loot again)"
	if _gift_block() != "":
		return _gift_block()
	dev_log("event", [event.id])
	state.event = {"cell": state.current_cell, "event": event.id, "page": 0}
	if state.map.cells[state.current_cell]["cleared"]:
		state.event["dev_in_cleared_room"] = true  # a fight it starts will not roll the room's loot again
	_tally_event(event.id, "")
	event_page_shown.emit(event.id, 0)
	return ""


## `bossdone`: the floor's boss counts as beaten (its room cleared; no battle, rewards, drops or XP), so the stairs
## open; on the last floor the run is won.
func dev_boss_done() -> String:
	if not _active():
		return "no run"
	if not pending_battle.is_empty() or not state.event.is_empty():
		return "not while a battle or an event is open"
	if state.boss_cleared:
		return "the boss is already beaten"
	var boss := -1
	for index in state.map.sorted_indices():
		if state.map.cells[index]["role"] == FloorMap.ROLE_BOSS:
			boss = index
	if boss < 0:
		return "this floor has no boss room"
	dev_log("bossdone", [])
	state.map.cells[boss]["visited"] = true
	_clear_room(boss, false)
	return ""


## `xp`: XP (the GainXp path) or free levels (GainLevel) for every living member, or only `slot`'s character.
func dev_xp(amount: int, levels: bool, slot: int) -> String:
	if not _active():
		return "no run"
	if structure.xp_to_level.is_empty():
		return "run %s has no XP curve (xp_to_level)" % structure.id
	if amount <= 0:
		return "the amount must be above 0"
	var character: CharacterDefinition = null
	if slot > 0:
		var member := state.member(slot)
		if member.is_empty():
			return "no member in slot %d" % slot
		character = content.characters.get(member["character"])
	dev_log("level" if levels else "xp", [amount, slot])
	if levels:
		gain_levels(amount, character)
	else:
		gain_xp(amount, character)
	return ""


## kill / heal in battle: queued on the recorder, applied by the battle at the next party decision.
func dev_battle(command: String, effect: GameplayEffect, targets: String, recorder: ActionRecorder) -> String:
	if pending_battle.is_empty() or recorder == null:
		return "only in a battle"
	if effect == null:
		return "no effect"
	dev_log(command, [targets])
	recorder.submit_dev(StringName("Dev." + command.capitalize()), effect, targets)
	return ""


func _first_holder(item: ItemDefinition) -> int:
	for member in state.party:
		if can_hold(member["slot"], item) == "":
			return member["slot"]
	return 0


func _indexed(resource: Resource) -> bool:
	for table in [content.rooms, content.layouts, content.encounters]:
		if table.get(resource.get("id")) == resource:
			return true
	return false


# --- Helpers ---------------------------------------------------------------------------------------------------------

func _run_hooks(kind: String) -> void:
	var outer_item := hook_item  # restored after, like _receive_item: a hook may run inside another item's hook
	var outer_slot := hook_slot
	for member in state.party:
		var held: Array = member["items"].duplicate()
		for use_slot in member["use_slots"]:
			held.append(use_slot["item"])
		for item_id in held:
			hook_item = content.items[item_id]
			hook_slot = member["slot"]
			for outcome in hook_item.get(kind):
				if outcome != null and _active():
					outcome.apply(self)
	hook_item = outer_item
	hook_slot = outer_slot


func _pools() -> Dictionary:
	var pools := {"party": state.party_characters(), "held": state.held_items() + state.held_equipment(),
		"seen": state.seen_items.duplicate(), "seen_events": state.seen_events.duplicate()}
	if state.card_pool_set:
		pools["card_pool"] = state.card_pool  # spec card-collection 2.5; absent when the run has no pool
	# Spec unique-events 2.4: the food a drained pool may give is food some living member can hold.
	var unholdable: Array = []
	for item_id in content.items:
		var item: ItemDefinition = content.items[item_id]
		if TagMatch.has(item.tags, FloorGenerator.FOOD_POOL) \
				and not state.party.any(func(member) -> bool: return can_hold(member["slot"], item) == ""):
			unholdable.append(item_id)
	if not unholdable.is_empty():
		pools["unholdable"] = unholdable
	return pools


## Spec unique-events 2.4: counts the generator's drained pool picks (run_summary's poolsDrained) and warns its problems.
func _count_drained(generator: FloorGenerator) -> void:
	if generator == null:
		return
	if generator.pools_drained > 0:
		_tally["poolsDrained"] = int(_tally.get("poolsDrained", 0)) + generator.pools_drained
		generator.pools_drained = 0
	_warn_all(generator.warnings)
	generator.warnings.clear()


func _active() -> bool:
	return state != null and state.status == RunState.ACTIVE and runner_error == "" and _waiting_floor.is_empty()


func _request_floor_seed(floor_index: int) -> void:
	if not _requested_floors.has(floor_index):
		_requested_floors.append(floor_index)
		floor_seed_needed.emit(floor_index)


func _end(status: String) -> void:
	if state.status != RunState.ACTIVE:
		return
	state.status = status
	run_log.append({"type": "end", "status": status})
	if verify_ends and status in [RunState.WON, RunState.LOST]:
		return  # spec run-completion R2: run_verifying goes out with the commit; the pop-up shows the wait
	_announce_end(status)


## Spec server-authority 3.5: the RunSnapshot of the run as it is now (between actions).
func snapshot() -> Dictionary:
	return RunSnapshot.capture(self)


## Spec server-authority 2.4: continues the run from `saved` (a RunSnapshot). Emits nothing; announce_resumed() tells
## the screens once whoever loads it is ready. "" or the error.
func load_snapshot(content_index: ContentIndex, saved: Dictionary, card_pool: Variant = null) -> String:
	var error := RunSnapshot.restore(self, content_index, saved, card_pool)
	stats = {}  # spec daily-challenges 3.2: a step counts only its own actions
	if error != "":
		return _stop("resume: " + error)
	return ""


## True while announce_resumed re-sends signals for things that already happened (a Continue, a resume, a rebuild): presentation
## listeners that react to changes (the sound board's coin, key and page sounds; spec audio-pass) stay quiet meanwhile.
var announcing: bool = false
## A replay of actions that already happened (ServerLink's resume tail) sends no gameplay message, except its errors and its run-end
## (diagnostics), and SfxCue plays nothing for its battles' units: toasts and sounds are for the player's run, not for its rebuild
## (spec audio-pass review). Messages and cues are presentation only, so nothing else changes.
var silent: bool = false


## After load_snapshot: the signals a run that just got here would have sent (the floor, the room and what waits in
## it: a battle, an event page, pickups). A floor waiting for a seed that is already known is entered now.
func announce_resumed() -> void:
	announcing = true
	_announce_resumed()
	announcing = false


func _announce_resumed() -> void:
	run_started.emit()
	if not _waiting_floor.is_empty():
		var waiting := _waiting_floor
		if state.floor_seeds.has(int(waiting["floor"])):
			_waiting_floor = {}
			announcing = false  # entering the waiting floor is a new action, not a re-announcement
			enter_floor(int(waiting["floor"]), waiting["choice"])
		return
	floor_entered.emit(state.floor_index)
	party_changed.emit()
	if state.map == null or state.current_cell < 0:
		return
	room_entered.emit(state.current_cell)
	if not pending_battle.is_empty():
		battle_requested.emit(battle_snapshot())
	elif not state.event.is_empty():
		event_page_shown.emit(state.event["event"], int(state.event["page"]))
	elif not state.map.cells[state.current_cell]["pickups"].is_empty():
		pickups_shown.emit(state.current_cell)


## Spec server-authority 2.3, run-completion R2: the server says the run that waited (verify_ends) is final as `status`.
func confirm_end(status: String) -> void:
	if state != null and state.status == status:
		_announce_end(status)


func _announce_end(status: String) -> void:
	run_ended.emit(status)
	_send(GameplayMessageRouter.RUN_ENDED, &"Verb.Win" if status == RunState.WON else &"Verb.Lose", &"", structure.id,
		0, [], {"status": status})


## Spec server-authority 2.2: hands what the last player action logged to the journal (actions_committed), then
## returns `result` unchanged. Nothing happens unless `journal` is on.
func _commit_after(result: Variant) -> Variant:
	if state != null:
		action_committed.emit()
	if not journal or state == null or _committed >= run_log.size():
		return result
	var requests: Array = []
	var end_request := {}
	var lost := false
	var hash := state.run_hash()
	var snapshot: Dictionary = {}
	for index in range(_committed, run_log.size()):
		var entry: Dictionary = run_log[index]
		var seq := index + 1
		_since_checkpoint += 1
		var is_last := index == run_log.size() - 1
		# Only the last entry of a commit can carry a periodic snapshot: the captured state is the one after it.
		var checkpoint: bool = RunWire.CHECKPOINTS.has(str(entry["type"])) \
			or (is_last and not pending_battle.is_empty()) \
			or (is_last and _since_checkpoint >= RunWire.CHECKPOINT_EVERY)
		if checkpoint:
			_since_checkpoint = 0
		if checkpoint or (entry["type"] == "end" and entry["status"] == RunState.WON):
			if snapshot.is_empty():
				snapshot = RunSnapshot.capture(self)
		if entry["type"] == "end" and entry["status"] == RunState.WON:
			end_request = {"seq": seq, "status": RunState.WON, "runHash": hash, "snapshot": snapshot}
			continue
		lost = lost or (entry["type"] == "end" and entry["status"] == RunState.LOST)
		requests.append(RunWire.request(self, entry, seq, hash, snapshot if checkpoint else {},
			_battle_conditions.get(entry.get("battleId", ""), {})))
	_committed = run_log.size()
	_battle_conditions.clear()
	if not requests.is_empty():
		actions_committed.emit(requests)
	if not end_request.is_empty():
		run_verifying.emit(end_request)
	elif lost and verify_ends:
		run_verifying.emit({})   # spec run-completion R2: a loss waits like a win
	return result


func _stop(error: String) -> String:
	if runner_error == "":
		runner_error = error
		push_error("RunController: " + error)
		_notify(error, [&"Notification.Error"])
		_send(GameplayMessageRouter.RUN_ENDED, &"Verb.Stop", &"", structure.id if structure != null else &"", 0, [],
			{"status": "Stopped", "error": error})
		stopped.emit(error)
	return runner_error


func _warn(text: String) -> void:
	warnings.append(text)
	print("RunController warning: ", text)
	_notify(text, [&"Notification.Warning"])


## Spec gameplay-messages: tells listeners (screens, sounds, the dev log) what happened. Built from state; nothing
## here is read back by the run, so run logs and hashes never depend on who listens.
func _send(channel: StringName, verb: StringName, instigator: StringName, target: StringName, amount: int = 0,
		tags: Array = [], data: Dictionary = {}) -> void:
	if silent and channel != GameplayMessageRouter.RUN_ENDED:
		return
	GameplayMessages.broadcast(channel, VerbMessage.make(verb, instigator, target, amount, tags, data))


func _notify(text: String, tags: Array = []) -> void:
	if silent and not tags.has(&"Notification.Error"):
		return
	GameplayMessages.broadcast(GameplayMessageRouter.NOTIFICATION, NotificationMessage.make(text, tags))


## Message.Run.ItemTaken for a pickup, a purchase or a gift (`kind` "take", "buy" or "gift") by the member in `slot`.
func _send_taken(kind: String, slot: int, item: Resource, pickup: Dictionary) -> void:
	if item is ItemDefinition:
		add_stat(RunStats.ITEMS_OBTAINED)  # an item taken, bought or given, food included (gear: _receive_equipment)
	var data := {"targetName": item.display_name}
	# Spec ff7-ui 2.2: what a pickup toast shows (who got it, its rarity and what it does).
	var member := state.member(slot)
	var character: UnitDefinition = content.units.get(member.get("character", &"")) if not member.is_empty() else null
	if character != null:
		data["instigatorName"] = character.display_name
	data["description"] = item.description
	for tag in item.tags:
		if String(tag).begins_with("Item.Rarity."):
			data["rarity"] = String(tag).trim_prefix("Item.Rarity.")
	if pickup.has("priceItem"):
		data["priceItem"] = String(pickup["priceItem"])
	if pickup.has("chest"):
		data["chest"] = int(pickup["chest"])  # spec floor-chests 2.3: taken from a chest
	if kind == "gift":
		data["source"] = "gift"  # spec event-items: from an event, a reward or a chest
	_send(GameplayMessageRouter.RUN_ITEM_TAKEN, &"Verb.Buy" if kind == "buy" else &"Verb.Take",
		StringName("slot:%d" % slot), item.id, int(pickup["price"]), item.tags, data)


func _warn_all(texts: PackedStringArray) -> void:
	for text in texts:
		_warn(text)


static func _strings(values: Array) -> Array:
	var result: Array = []
	for value in values:
		result.append(String(value))
	return result
