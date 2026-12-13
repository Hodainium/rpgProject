## Spec daily-challenges 2.1, 3.2 (slice 4l): the run stats. The run counts them as it plays (RunStats tags, only increases),
## they start empty with every run and every loaded snapshot (a verifier step counts only its own actions), they never reach the
## snapshot, the log or the hash, and the step runner reports what each replayed action added (`stats`, by seq then stat as String),
## the same on every replay and absent when a step added nothing.
extends TestCase

const PARTY: Array = ["fixture.character.knight", "fixture.character.medic", "fixture.character.rogue"]
const TWO_FLOORS: StringName = &"fixture.run.two_floors"
const RUN_ID: String = "019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a3b"
const SEEDS: Array = [5150, 777]
const StepTests = preload("res://tests/game/test_step_runner.gd")

var _nodes: Array[Node] = []


func after_each() -> void:
	for node in _nodes:
		if is_instance_valid(node):
			node.queue_free()
	_nodes.clear()
	super()


# --- pure ---------------------------------------------------------------------------------------------------------------

func test_delta_and_facts() -> void:
	eq(RunStats.delta({&"Stat.Keys.Found": 2, &"Stat.Coins.Spent": 5}, {&"Stat.Keys.Found": 3, &"Stat.Coins.Spent": 5,
		&"Stat.Battles.Won": 1}), {"Stat.Keys.Found": 1, "Stat.Battles.Won": 1}, "only what grew, keyed by String")
	eq(RunStats.delta({}, {}), {}, "nothing")
	# Keys made in reverse text order: a StringName sort would follow the pointers (the B24 rule); facts sort by text.
	var by_seq := {12: {&"Stat.Keys.Used": 1, &"Stat.Chests.Opened": 2}, 3: {&"Stat.Battles.Won": 1}}
	eq(RunStats.facts(by_seq), [{"seq": 3, "stat": "Stat.Battles.Won", "count": 1},
		{"seq": 12, "stat": "Stat.Chests.Opened", "count": 2}, {"seq": 12, "stat": "Stat.Keys.Used", "count": 1}],
		"by seq, then stat as String")
	eq(RunStats.ALL.size(), 21, "the 21 stats of spec table 3.3")
	for stat in RunStats.ALL:
		check(String(stat).begins_with("Stat."), "%s is a Stat tag" % stat)


func test_add_stat_ignores_nothing_and_less() -> void:
	var run := RunController.new()
	host.add_child(run)
	_nodes.append(run)
	run.add_stat(RunStats.KEYS_FOUND)
	run.add_stat(RunStats.KEYS_FOUND, 2)
	run.add_stat(RunStats.COINS_SPENT, 0)
	run.add_stat(RunStats.COINS_GAINED, -4)
	eq(run.stats, {RunStats.KEYS_FOUND: 3}, "only positive amounts count")


# --- the run counts -------------------------------------------------------------------------------------------------------

func _play_server_run(content: ContentIndex) -> Dictionary:
	var requests: Array = []
	var ends: Array = []
	var run := RunController.new()
	host.add_child(run)
	_nodes.append(run)
	run.journal = true
	run.actions_committed.connect(func(sent: Array) -> void: requests.append_array(JSON.parse_string(WireJson.stringify(sent))))
	run.run_verifying.connect(func(end_request: Dictionary) -> void: ends.append(JSON.parse_string(WireJson.stringify(end_request))))
	run.floor_seed_needed.connect(func(floor_index: int) -> void: run.provide_floor_seed(floor_index, SEEDS[floor_index]))
	eq(run.start_server_run(content, PARTY, RUN_ID, SEEDS[0], TWO_FLOORS), "", "the run starts")
	await RunPlayer.play(run, 400)
	return {"run": run, "requests": requests, "stopped": "", "end": ends[0] if not ends.is_empty() else {}, "pool": null}


func test_a_played_run_counts_its_stats() -> void:
	var played := await _play_server_run(fixtures())
	var run: RunController = played["run"]
	var stats: Dictionary = run.stats
	for stat in stats:
		check(RunStats.ALL.has(stat), "%s is a known stat" % stat)
		check(int(stats[stat]) > 0, "%s is positive" % stat)
	check(int(stats.get(RunStats.BATTLES_WON, 0)) > 0, "the run won battles: %s" % [stats])
	check(int(stats.get(RunStats.ENEMIES_DEFEATED, 0)) >= int(stats.get(RunStats.BATTLES_WON, 0)),
		"every battle won defeated at least one enemy")
	eq(int(stats.get(RunStats.FLOORS_DESCENDED, 0)), run.state.floor_index, "one per stairs taken")
	check(int(stats.get(RunStats.BOSSES_DEFEATED, 0)) <= int(stats.get(RunStats.BATTLES_WON, 0)), "a boss win is a win")
	check(int(stats.get(RunStats.BATTLES_FLAWLESS, 0)) <= int(stats.get(RunStats.BATTLES_WON, 0)), "a flawless win is a win")
	# Never in what is hashed, saved or sent.
	check(not WireJson.stringify(run.snapshot()).contains("Stat."), "the snapshot holds no run stat")
	check(not WireJson.stringify(played["requests"]).contains("Stat."), "the action log holds no run stat")


func test_keys_and_chests_are_counted() -> void:
	var run := KeysWorld.start(host, "7")
	_nodes.append(run)
	await RunPlayer.play(run, 400)
	var stats: Dictionary = run.stats
	check(int(stats.get(RunStats.KEYS_FOUND, 0)) > 0, "the keyed run drops a key per room cleared: %s" % [stats])
	check(int(stats.get(RunStats.KEYS_USED, 0)) <= int(stats.get(RunStats.KEYS_FOUND, 0)) + 1,
		"keys used never far past keys found (one start key at most)")


func test_stats_start_empty_with_each_run_and_each_loaded_snapshot() -> void:
	var played := await _play_server_run(fixtures())
	var run: RunController = played["run"]
	check(not run.stats.is_empty(), "the played run counted")
	var saved: Dictionary = JSON.parse_string(WireJson.stringify(run.snapshot()))
	var other := RunController.new()
	host.add_child(other)
	_nodes.append(other)
	other.add_stat(RunStats.KEYS_FOUND, 9)
	eq(other.load_snapshot(fixtures(), saved), "", "a snapshot loads")
	eq(other.stats, {}, "a loaded snapshot starts with no stats (a step counts only its own actions)")
	other.add_stat(RunStats.KEYS_FOUND, 9)
	eq(other.start_run(fixtures(), PARTY, "11", TWO_FLOORS), "", "a new run")
	eq(other.stats, {}, "a new run starts with none")


# --- the verifier reports them --------------------------------------------------------------------------------------------

func _verify(content: ContentIndex, step: Dictionary) -> Dictionary:
	var runner := StepRunner.new()
	return await runner.run_on(step.duplicate(true), content, host)


func test_stats_come_from_the_replay_and_are_deterministic() -> void:
	var content := fixtures()
	var played := await _play_server_run(content)
	var steps: Array[Dictionary] = StepTests.new()._steps(content, TWO_FLOORS, played)
	var totals := {}
	var some_without := false
	var reported := 0
	for step in steps:
		var verdict := await _verify(content, step)
		eq(verdict.get("status"), "Verified", "step %s..%s verifies" % [step["fromSeq"], step["toSeq"]])
		if not verdict.has("stats"):
			some_without = true
			continue
		var facts: Array = verdict["stats"]
		check(not facts.is_empty(), "stats is absent, never empty")
		for fact: Dictionary in facts:
			check(int(fact["seq"]) > int(step["fromSeq"]) and int(fact["seq"]) <= int(step["toSeq"]),
				"a stat's seq is one of the step's own actions: %s" % [fact])
			check(int(fact["count"]) > 0, "a positive count")
			totals[fact["stat"]] = int(totals.get(fact["stat"], 0)) + int(fact["count"])
		eq(facts, RunStats.facts(_by_seq(facts)), "sorted by seq, then stat as String")
		reported += 1
		var again := await _verify(content, step)
		eq(WireJson.stringify(again.get("stats")), WireJson.stringify(verdict["stats"]), "the same stats on every replay")
	check(reported > 0, "some steps report stats")
	check(some_without, "a step that added nothing reports no stats (the genesis step)")
	var run: RunController = played["run"]
	# Every stat the client counted after the start is in some step's verdict, and the same: the replay counts what the player did.
	var client := {}
	for stat in run.stats:
		client[String(stat)] = int(run.stats[stat])
	eq(totals, client, "the verifier's stats over all steps are the client's")


static func _by_seq(facts: Array) -> Dictionary:
	var by_seq := {}
	for fact: Dictionary in facts:
		if not by_seq.has(int(fact["seq"])):
			by_seq[int(fact["seq"])] = {}
		by_seq[int(fact["seq"])][fact["stat"]] = int(fact["count"])
	return by_seq


## Review fix (2026-12-13): a member already dead when the battle begins never spoils Flawless; one who dies in it does.
func test_flawless_ignores_a_member_dead_before_the_battle() -> void:
	var played := await _play_server_run(fixtures())
	var conditions: Dictionary = {}
	for request: Dictionary in played["requests"]:
		if request["action"]["type"] == "battle":
			conditions = request["action"]["battle"]["conditions"]
			break
	check(not conditions.is_empty(), "the run logged a battle")
	var fallen := conditions.duplicate(true)
	fallen["party"][0]["hp"] = 0
	var battle := _battle(fallen)
	var counter := BattleStatCounter.new(battle)
	battle.outcome = Battle.VICTORY
	eq(counter.finish().get(RunStats.BATTLES_FLAWLESS, 0), 1, "a win with a member dead from an earlier battle is flawless")
	var other := _battle(conditions.duplicate(true))
	var second := BattleStatCounter.new(other)
	var member: BattleUnit = other.units().filter(func(u: BattleUnit) -> bool: return u.is_party())[0]
	other.unit_died.emit(member.unit_id)
	other.outcome = Battle.VICTORY
	eq(second.finish().get(RunStats.BATTLES_FLAWLESS, 0), 0, "a member who dies in the battle spoils it")


func _battle(conditions: Dictionary) -> Battle:
	var battle := Battle.new()
	host.add_child(battle)
	_nodes.append(battle)
	eq(battle.setup(conditions, fixtures()), "", "the battle sets up")
	return battle


# --- each stat where spec table 3.3 counts it (review 2026-12-13: one check per stat) ---------------------------------------

const TREASURE: StringName = &"Fixture.Room.Type.Treasure"
const SHOP: StringName = &"Fixture.Room.Type.Shop"


## What `action` added to the run's stats (String keys, as RunStats.delta), checking it returned "" when it returns a String.
func _added(run: RunController, action: Callable, label: String) -> Dictionary:
	var before: Dictionary = run.stats.duplicate()
	var result: Variant = action.call()
	if result is String:
		eq(result, "", "%s is allowed" % label)
	return RunStats.delta(before, run.stats)


## Enters `index` from wherever the party is (a neighbour marked visited, the Isaac adjacency rule).
static func _go(run: RunController, index: int) -> String:
	run.state.map.cells[run.state.map.neighbours(index)[0]]["visited"] = true
	return run.enter_room(index)


func _keyed() -> RunController:
	var run := KeysWorld.start(host, "7")
	_nodes.append(run)
	return run


func test_coins_and_keys() -> void:
	var run := _keyed()
	eq(_added(run, run.add_coins.bind(5), "coins"), {"Stat.Coins.Gained": 5}, "coins gained")
	eq(_added(run, run.add_coins.bind(-2), "a cost"), {"Stat.Coins.Spent": 2}, "coins spent")
	eq(_added(run, run.add_coins.bind(-100), "a cost past the purse"), {"Stat.Coins.Spent": 3}, "only the coins there were")
	eq(_added(run, run.add_keys.bind(2), "keys"), {"Stat.Keys.Found": 2}, "keys found")
	eq(_added(run, run.give_golden_key, "a golden key"), {"Stat.Keys.Found": 1}, "a golden key is one key found")
	eq(_added(run, run.give_golden_key, "a second golden key"), {}, "a golden key already held adds nothing")


func test_locked_rooms_count_a_key_used_golden_too() -> void:
	var run := _keyed()
	run.add_keys(1)
	var vault := KeysWorld.special(run, TREASURE)
	eq(_added(run, _go.bind(run, vault), "a key opens the vault"), {"Stat.Keys.Used": 1}, "a key used")
	eq(_added(run, run.enter_room.bind(run.state.map.start), "back"), {}, "walking adds nothing")
	eq(_added(run, run.enter_room.bind(vault), "re-entering"), {}, "an opened room costs no key")
	var golden := _keyed()
	golden.give_golden_key()
	eq(_added(golden, _go.bind(golden, KeysWorld.special(golden, TREASURE)), "a golden key opens it"), {"Stat.Keys.Used": 1},
		"a golden key opening a door is a key used (user, 2026-12-13)")


func test_shop_buys_and_free_pickups() -> void:
	var run := _keyed()
	var market := KeysWorld.special(run, SHOP)
	var cell: Dictionary = run.state.map.cells[market]
	cell["pickups"].append({"placement": 9, "item": FloorGenerator.KEYS_KIND, "price": 2, "taken": false,
		"kind": FloorGenerator.KEYS_KIND, "keys": 3})
	cell["pickups"].append({"placement": 10, "item": &"fixture.item.whetstone", "price": 4, "taken": false})
	cell["pickups"].append({"placement": 11, "item": FloorGenerator.KEYS_KIND, "price": 0, "taken": false,
		"kind": FloorGenerator.KEYS_KIND, "keys": 1})
	run.add_keys(1)
	_go(run, market)
	run.add_coins(10)
	eq(_added(run, run.take.bind(9, 1), "keys for sale"), {"Stat.Coins.Spent": 2, "Stat.Shop.Bought": 1, "Stat.Keys.Found": 3},
		"a key bought is a shop buy and keys found, never an item (user, 2026-12-13)")
	eq(_added(run, run.take.bind(10, 1), "an item for sale"), {"Stat.Coins.Spent": 4, "Stat.Shop.Bought": 1,
		"Stat.Items.Obtained": 1}, "an item bought")
	eq(_added(run, run.take.bind(11, 1), "a free key"), {"Stat.Keys.Found": 1}, "a free pickup is no shop buy")
	var given := _keyed()
	eq(_added(given, given.give_item.bind(given.content.items[&"fixture.item.whetstone"], null, null), "a gift"),
		{"Stat.Items.Obtained": 1}, "an item given counts as obtained")


func test_the_armory_and_its_gear() -> void:
	var run := FloorRoomsWorld.start(host, "7")
	_nodes.append(run)
	run.add_keys(1)
	var armory := FloorRoomsWorld.special(run, FloorRoomsWorld.ARMORY_TAG)
	eq(_added(run, _go.bind(run, armory), "the armory"), {"Stat.Keys.Used": 1, "Stat.Rooms.ArmoryVisited": 1},
		"a key used and the armory visited")
	var pickup: Dictionary = run.state.map.cells[armory]["pickups"][0]
	run.add_coins(int(pickup["price"]))
	var expected := {"Stat.Gear.Obtained": 1}
	if int(pickup["price"]) > 0:
		expected.merge({"Stat.Coins.Spent": int(pickup["price"]), "Stat.Shop.Bought": 1})
	eq(_added(run, run.take.bind(int(pickup["placement"]), 1), "the armor"), expected, "gear obtained, never an item")


func test_chests() -> void:
	var run := _keyed()
	run.give_chest(run.content.chests[&"fixture.chest.crate"])
	var opened := _added(run, run.open_chest.bind(0), "a crate")
	eq(opened.get("Stat.Chests.Opened"), 1, "a chest opened: %s" % [opened])
	check(not opened.has("Stat.Keys.Used"), "a crate needs no key")
	run.give_chest(run.content.chests[&"fixture.chest.strongbox"])
	run.add_keys(1)
	var locked := _added(run, run.open_chest.bind(run.state.chest_serial - 1), "a strongbox")
	eq([locked.get("Stat.Chests.Opened"), locked.get("Stat.Keys.Used")], [1, 1], "a strongbox spends a key: %s" % [locked])


func test_event_rooms() -> void:
	var run := _keyed()
	var cell := -1
	for index in run.state.map.neighbours(run.state.map.start):
		if run.state.map.cells[index]["special_tag"] == &"":
			cell = index
			break
	check(cell >= 0, "a plain room beside the start")
	run.state.map.cells[cell]["content"] = {"kind": "event", "event": &"fixture.event.coin"}
	run.state.map.cells[cell]["cleared"] = false
	eq(_added(run, run.enter_room.bind(cell), "an event room"), {"Stat.Events.Entered": 1}, "an event room entered")


func test_the_stairs() -> void:
	var run := _keyed()
	run.dev_boss_done()
	var added := _added(run, run.next_floor, "the stairs")
	eq(added.get("Stat.Floors.Descended"), 1, "the stairs taken once: %s" % [added])


func test_levels_and_skills() -> void:
	var run := start_run(host, "5", ["fixture.character.climber"])
	_nodes.append(run)
	var leveled: RunStructure = run.structure.duplicate()
	var curve: Array[int] = []
	for k in range(1, 50):
		curve.append(15 * k * (k + 3))   # test_level_cap's curve: level 12 at 15 x 11 x 14 = 2310
	leveled.xp_to_level = curve
	run.structure = leveled
	var climber: UnitDefinition = run.content.units[&"fixture.character.climber"]
	var skills := 0
	for row in climber.level_skills:
		if row != null and row.ability != null and row.level > 1 and row.level <= 12:
			skills += 1
	check(skills > 0, "the climber learns a skill by level 12")
	eq(_added(run, run.gain_xp.bind(2310, null), "XP to level 12"), {"Stat.Levels.Gained": 11, "Stat.Skills.Learned": skills},
		"eleven levels and the skills they reach")
	eq(_added(run, run.gain_xp.bind(1, null), "one more XP"), {}, "no level, nothing")


func test_a_challenge_room_cleared() -> void:
	var run := FloorRoomsWorld.start(host, "7")
	_nodes.append(run)
	var cell := FloorRoomsWorld.special(run, FloorRoomsWorld.CHALLENGE_TAG)
	eq(_go(run, cell), "", "entering starts the waves")
	var before: Dictionary = run.stats.duplicate()
	for wave in 3:
		eq(await run.fight(ScriptedController.new()), "", "wave %d plays" % (wave + 1))
		if wave < 2:
			check(not run.stats.has(RunStats.CHALLENGE_ROOMS_CLEARED), "not cleared after wave %d" % (wave + 1))
	var added := RunStats.delta(before, run.stats)
	eq([added.get("Stat.Rooms.ChallengeCleared"), added.get("Stat.Battles.Won")], [1, 3],
		"one challenge room cleared, three battles won: %s" % [added])


## Spec 6: breaks, One More turns and ultimates count for the party only; an ultimate by its ability, a normal move not.
func test_the_battle_counter_counts_the_party_side_only() -> void:
	var played := await _play_server_run(fixtures())
	var conditions: Dictionary = {}
	for request: Dictionary in played["requests"]:
		if request["action"]["type"] == "battle":
			conditions = request["action"]["battle"]["conditions"]
			break
	conditions = conditions.duplicate(true)
	conditions["party"][0]["unitDefId"] = "fixture.character.ultist"   # a fixture class with an ultimate
	conditions["party"][0]["skills"] = []   # the replaced class's chosen skills are not the ultist's
	var battle := _battle(conditions)
	var counter := BattleStatCounter.new(battle)
	var party: BattleUnit = battle.units().filter(func(u: BattleUnit) -> bool: return u.is_party())[0]
	var enemy: BattleUnit = battle.units().filter(func(u: BattleUnit) -> bool: return not u.is_party())[0]
	battle.unit_broken.emit(enemy.unit_id, party.unit_id)
	battle.unit_broken.emit(party.unit_id, enemy.unit_id)   # the party broken: not a break of ours
	battle.unit_broken.emit(enemy.unit_id, enemy.unit_id)   # an enemy's own doing: not ours
	battle.one_more_started.emit(party.unit_id)
	battle.one_more_started.emit(enemy.unit_id)
	var ultimate: BattleAbility = null
	for unit in battle.units():
		for ability in (unit.abilities() if unit.is_party() and ultimate == null else []):
			if ability.is_ultimate():
				ultimate = ability
				party = unit
				break
	check(ultimate != null, "a fixture party member has an ultimate")
	var normal: BattleAbility = null
	for ability in party.abilities():
		if not ability.is_ultimate():
			normal = ability
			break
	battle.ability_activated.emit(party.unit_id, ultimate.ability_tag, enemy.unit_id)
	if normal != null:
		battle.ability_activated.emit(party.unit_id, normal.ability_tag, enemy.unit_id)
	for unit in battle.units():
		if not unit.is_party():
			for ability in unit.abilities():
				battle.ability_activated.emit(unit.unit_id, ability.ability_tag, party.unit_id)   # enemy moves, ults included
	battle.outcome = Battle.DEFEAT
	eq(counter.finish(), {RunStats.BREAKS: 1, RunStats.ONE_MORES: 1, RunStats.ULTIMATES: 1},
		"one break, one One More, one ultimate, the party's; a lost battle wins nothing")
