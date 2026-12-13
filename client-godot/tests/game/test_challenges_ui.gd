## Spec challenges 2.4, 3.10, 11.6, 6 (slice 4j Part B, Godot): the Challenges screen and its parts against the fixtures and a
## catalog built here: ChallengeView (names from content, rows, sections, the NEW mark, the week line), the inbox prompt's name
## for a 4j id, UITierPips, UITabStrip, ChallengeRow, the screen (tabs, sections, the week's party's missing classes, NEW cleared
## on leaving), the main menu's "n new", Challenges down (503) and local mode. A fake bridge; nothing touches a run or a hash.
extends TestCase

const FakeBridge = preload("res://tests/game/test_server_mode.gd").FakeBridge
const MENU: StringName = &"UI.Layer.Menu"
const SCREEN: String = "res://presentation/demo/ui/challenges/challenges_screen.tscn"
const ROW: String = "res://presentation/demo/ui/challenges/challenge_row.tscn"
const PARTY: Array = ["fixture.character.titan", "fixture.character.rogue", "fixture.character.knight", "fixture.character.medic"]

var _nodes: Array[Node] = []
var _games: Array[GameMain] = []


func after_each() -> void:
	for node in _nodes:
		if is_instance_valid(node):
			node.queue_free()
	_nodes.clear()
	for game in _games:
		if is_instance_valid(game):
			game.queue_free()
	_games.clear()
	super()


# --- helpers -----------------------------------------------------------------------------------------------------------------

static func _entry(id: String, name: String, tab: String, criterion: String, tiers: Array[int], group: String) -> ChallengeCatalogEntry:
	var entry := ChallengeCatalogEntry.new()
	entry.id = StringName(id)
	entry.display_name = name
	entry.tab = tab
	entry.cycle = tab if tab in ["weekly", "daily"] else "once"
	entry.daily_pool = tab == "daily"
	entry.criterion = criterion
	entry.tiers = tiers
	entry.group = group
	return entry


## The test catalog: the week's party and a class × chapter weekly, the floors and a party-size win (entries, in this order),
## and a kill ladder per enemy (a template, group "Enemies").
static func _catalog() -> ChallengeCatalog:
	var catalog := ChallengeCatalog.new()
	catalog.id = &"test.catalog"
	var party := _entry("weekly.party", "The Week's Party", "weekly", "run_won", [1], "This week")
	party.weekly_party = true
	party.always = true
	var floors := _entry("floors", "Reach floor 5, 8 and 10", "completions", "floor_reached", [5, 8, 10], "The Descent")
	var duo := _entry("party.2", "Win with a party of two", "completions", "run_won", [1], "Party")
	duo.party_size = 2
	var keys := _entry("daily.keys", "Collect 10 keys", "daily", "stat", [10], "Today")
	keys.subjects.assign([RunStats.KEYS_FOUND])
	catalog.entries.assign([party, floors, duo, keys])
	var kills := ChallengeTemplate.new()
	kills.source = ChallengeTemplate.Source.ENEMIES
	kills.id_pattern = "kills.{enemy}"
	kills.name_pattern = "Defeat {enemy}"
	kills.entry = _entry("", "", "kills", "kill", [10, 50, 100], "Enemies")
	catalog.templates.assign([kills])
	return catalog


static func _with_catalog() -> ContentIndex:
	return ContentIndex.new(FIXTURES).overlay([_catalog()])


static func _progress(id: String, tab: String, criterion: Dictionary, tiers: Array, value: int, last: Variant = null,
		reward: int = 100) -> Dictionary:
	var done := tiers.filter(func(t: int) -> bool: return t <= value).size()
	return {"entry": {"id": id, "tab": tab, "cycle": tab if tab in ["weekly", "daily"] else "once", "criterion": criterion,
			"tiers": tiers, "rewardRule": "standard"},
		"value": value, "tiersDone": done, "nextThreshold": tiers[done] if done < tiers.size() else null,
		"rewardPerTier": reward, "currency": "gems", "lastCompletedAt": last}


## A ChallengesResponse: three rows completed (two NEW against an older mark), one from a newer server (unknown id).
static func _response() -> Dictionary:
	return {"weekKey": "2026-W50", "weekEndsAt": "2026-12-14T00:00:00+00:00", "weekParty": PARTY,
		"dayKey": "2026-12-13", "dayEndsAt": "2026-12-14T00:00:00+00:00",
		"daily": [
			_progress("daily.keys", "daily", {"type": "stat", "subjects": ["Stat.Keys.Found"]}, [10], 4),
			_progress("daily.floor5", "daily", {"type": "floor_reached"}, [5], 5, "2026-12-13T09:00:00+00:00"),
			_progress("daily.win", "daily", {"type": "clears"}, [1], 0),
		],
		"weekly": [
			_progress("weekly.party", "weekly", {"type": "run_won", "weeklyParty": true}, [1], 0),
			_progress("weekly.titan.a", "weekly", {"type": "run_won", "partyIncludes": ["fixture.character.titan"],
				"chapters": ["fixture.chapter.a"]}, [1], 1, "2026-12-09T18:00:00+00:00"),
		],
		"challenges": [
			_progress("floors", "completions", {"type": "floor_reached"}, [5, 8, 10], 8, "2026-12-08T10:00:00Z"),
			_progress("from.newer.server", "completions", {"type": "clears"}, [1], 0),
			_progress("kills.grunt", "kills", {"type": "kill", "subjects": ["fixture.enemy.grunt"]}, [10, 50, 100], 57,
				"2026-12-09T17:00:00.5+00:00"),
			_progress("kills.lich", "kills", {"type": "kill", "subjects": ["fixture.enemy.lich"]}, [10, 50, 100], 1234, null, 0),
			_progress("party.2", "completions", {"type": "run_won", "partySize": 2}, [1], 0),
		]}


func _bridge(challenges: Array) -> FakeBridge:
	var bridge := FakeBridge.new()
	bridge.answers["GetWallet"] = [[true, {"gems": 1240, "accountVersion": 5, "recent": []}]]
	bridge.answers["GetChallenges"] = [challenges]
	return bridge


func _game(bridge: FakeBridge = null) -> GameMain:
	var game: GameMain = load("res://game/game_main.tscn").instantiate()
	game.skip_animations = true
	game.server_save_path = "user://test_challenges_ui/%d_%d/none.json" % [OS.get_process_id(), Time.get_ticks_usec()]
	host.add_child(game)
	_games.append(game)
	game.content_root = FIXTURES
	game.load_content()
	game.content = game.content.overlay([_catalog()])
	game.local_saves = false
	if bridge != null:
		var link := ServerLink.new(bridge)
		link.retry_base_seconds = 0.01
		link.retry_max_seconds = 0.02
		link.player = "tester"
		link.url = "http://fake:5000"
		link.saves_dir = "user://test_challenges_ui/%d_%d" % [OS.get_process_id(), Time.get_ticks_usec()]
		game.use_server(link)
	return game


func _frames(count: int) -> void:
	for i in count:
		await host.get_tree().process_frame


func _until(condition: Callable, frames: int = 600) -> bool:
	for frame in frames:
		if condition.call():
			return true
		await host.get_tree().process_frame
	return condition.call()


func _open_screen(game: GameMain) -> UIScreen:
	await _frames(2)
	var screen := game.ui.push(MENU, load(SCREEN))
	if screen != null and screen.loading:
		await screen.loaded
	return screen


# --- ChallengeView (pure) ----------------------------------------------------------------------------------------------------

func test_names_come_from_the_expanded_catalog_and_the_prompt_uses_them() -> void:
	var content := _with_catalog()
	eq(ChallengeView.name_of(content, "kills.grunt"), "Defeat Grunt", "a template's entry, by its expanded id")
	eq(ChallengeView.name_of(content, "floors"), "Reach floor 5, 8 and 10", "a single entry")
	eq(ChallengeView.name_of(content, "from.newer.server"), "from.newer.server", "unknown: the id")
	eq(ChallengeView.name_of(null, "kills.grunt"), "kills.grunt", "no content: the id")
	eq(InboxWords.title({"challengeId": "kills.grunt", "tier": 3, "tierCount": 3}, content), "Defeat Grunt · Tier III",
		"the inbox's prompt names a 4j challenge (spec 11.6)")
	eq(InboxWords.title({"challengeId": "fixture.challenge.boss_trial"}, content), "Boss trial", "4d's challenges still first")


func test_rows_in_words_tiers_and_counts() -> void:
	var content := _with_catalog()
	var response := _response()
	var grunt := ChallengeView.row(response["challenges"][2], content)
	eq([grunt["title"], grunt["subtitle"], grunt["tier"], grunt["count"], "%.2f" % grunt["ratio"]],
		["Defeat Grunt", "Defeated in verified runs", "Tier III of III", "57 / 100", "0.57"], "a kill ladder in progress")
	eq([grunt["tiers_done"], grunt["tiers"], grunt["complete"], grunt["reward"]], [2, 3, false, 100], "two tiers done")
	var lich := ChallengeView.row(response["challenges"][3], content)
	eq([lich["tier"], lich["count"], lich["ratio"], lich["complete"], lich["reward"]],
		["Tier III of III", "100 / 100", 1.0, true, 0], "complete: the last threshold; a retired rule pays 0")
	eq(ChallengeView.row(response["challenges"][0], content)["subtitle"], "Reach floor 5 · 8 · 10 for the first time", "floors")
	eq(ChallengeView.row(response["challenges"][4], content)["subtitle"], "Win a run with a party of 2", "party size")
	eq(ChallengeView.row(response["weekly"][1], content)["subtitle"], "Win a run through Chapter A with Titan", "class × chapter")
	var party := ChallengeView.row(response["weekly"][0], content, PARTY, {"fixture.character.titan": ClassPickModel.CORE,
		"fixture.character.rogue": ClassPickModel.OWNED, "fixture.character.knight": ClassPickModel.LOCKED,
		"fixture.character.medic": ClassPickModel.LOCKED})
	eq([party["title"], party["subtitle"], party["note"], party["tier"]], ["The Week's Party",
		"Win a run with exactly Titan, Rogue, Knight and Medic", "Not in your collection: Knight and Medic", ""],
		"the week's party names the classes the account lacks; one tier: no tier text")
	eq(ChallengeView.row(response["weekly"][0], content, PARTY, {})["note"], "", "ownership unknown: no note")
	eq(ChallengeView._grouped(1234567), "1,234,567", "thousands grouped")


func test_sections_follow_the_catalog_order() -> void:
	var content := _with_catalog()
	var response := _response()
	var rows := ChallengeView.rows(response, "completions", content)
	eq(rows.map(func(r: Dictionary) -> String: return r["id"]), ["floors", "from.newer.server", "party.2"], "the tab's rows, by id")
	eq(ChallengeView.sections(rows, content).map(func(s: Dictionary) -> String: return s["header"]), ["The Descent", "Party", ""],
		"headers as the catalog lists them; an unknown group last")
	eq(ChallengeView.rows(response, "weekly", content).map(func(r: Dictionary) -> String: return r["id"]),
		["weekly.party", "weekly.titan.a"], "the weekly tab is this week's set, in the server's order")
	var hidden := _response()
	hidden["challenges"].append(_progress("events.new", "events", {"type": "clears"}, [1], 1, "2026-12-09T19:00:00+00:00"))
	eq(ChallengeView.TABS.map(func(tab: String) -> int: return ChallengeView.rows(hidden, tab, content).size()),
		ChallengeView.TABS.map(func(tab: String) -> int: return ChallengeView.rows(response, tab, content).size()),
		"a row on a tab the client does not know is not shown")


func test_times_and_the_week_line() -> void:
	var base := ChallengeView.instant("2026-12-09T18:00:00+00:00")
	eq(ChallengeView.instant("2026-12-09T18:00:00Z"), base, "Z")
	eq(ChallengeView.instant("2026-12-09T18:00:00"), base, "no offset: UTC")
	eq(ChallengeView.instant("2026-12-09T19:30:00+01:30"), base, "an offset")
	eq(ChallengeView.instant("2026-12-09T18:00:00.25+00:00") - base, 0.25, "the fraction")
	eq([ChallengeView.instant(""), ChallengeView.instant("<null>")], [0.0, 0.0], "unreadable: 0")
	var response := {"weekKey": "2026-W05", "weekEndsAt": "2026-12-14T00:00:00+00:00"}
	var end := ChallengeView.instant("2026-12-14T00:00:00+00:00")
	eq(ChallengeView.week_line(response, end - (2 * 86400 + 14 * 3600 + 59)), "Week 5 · resets in 2d 14h", "days")
	eq(ChallengeView.week_line(response, end - (3 * 3600 + 25 * 60)), "Week 5 · resets in 3h 25m", "hours")
	eq(ChallengeView.week_line(response, end + 10), "Week 5 · resets in 0m", "past the end: 0")


func test_the_view_stays_out_of_the_ruleset() -> void:
	if skip_in_export():
		return
	var files := RulesetVersion.files()
	check(not files.has("res://game/challenges/challenge_view.gd"), "ChallengeView reads the catalog: not hashed")
	# Only display code may name it (the inbox's words; the ruleset lists it to leave it out); never a rule, the run or the verifier.
	for path in files:
		if path.get_extension() != "gd" or path in ["res://game/inbox/inbox_words.gd", "res://game/ruleset_version.gd"]:
			continue
		check(not FileAccess.get_file_as_string(path).contains("ChallengeView"), "a hashed rule script never names ChallengeView: %s" % path)


# --- components --------------------------------------------------------------------------------------------------------------

func test_tier_pips() -> void:
	var pips := UITierPips.new()
	host.add_child(pips)
	_nodes.append(pips)
	pips.set_tiers(2, 6)
	eq(pips.shown(), {"done": 2, "count": 6}, "two of six")
	eq(pips.get_combined_minimum_size(), Vector2(6 * 10 + 5 * 5, 10), "one pip per tier")
	pips.set_tiers(9, 3)
	eq(pips.shown(), {"done": 3, "count": 3}, "clamped")


func test_tab_strip_pages_counts_and_q_e() -> void:
	var strip := UITabStrip.new()
	host.add_child(strip)
	_nodes.append(strip)
	var pages: Array[Control] = []
	var tabs: Array = []
	for id in ["a", "b", "c"]:
		var page := Control.new()
		host.add_child(page)
		_nodes.append(page)
		pages.append(page)
		tabs.append({"id": id, "text": id.to_upper(), "page": page})
	var heard: Array = []
	strip.tab_selected.connect(func(id: String) -> void: heard.append(id))
	strip.set_tabs(tabs)
	eq([strip.selected, pages.map(func(p: Control) -> bool: return p.visible)], ["a", [true, false, false]], "the first, its page")
	strip.select("c")
	eq([strip.selected, pages.map(func(p: Control) -> bool: return p.visible)], ["c", [false, false, true]], "select shows its page")
	var key := InputEventKey.new()
	key.keycode = KEY_E
	key.pressed = true
	strip._unhandled_input(key)
	eq(strip.selected, "a", "E: next, wrapping")
	key.keycode = KEY_Q
	strip._unhandled_input(key)
	eq(strip.selected, "c", "Q: previous, wrapping")
	key.ctrl_pressed = true
	strip._unhandled_input(key)
	eq(strip.selected, "c", "Ctrl+Q is not a tab key")
	var shoulder := InputEventJoypadButton.new()
	shoulder.button_index = JOY_BUTTON_RIGHT_SHOULDER
	shoulder.pressed = true
	strip._unhandled_input(shoulder)
	eq(strip.selected, "a", "RB: next")
	var focusable := Button.new()
	pages[0].add_child(focusable)
	focusable.grab_focus()
	strip.step(1)
	check(strip.button("b").has_focus(), "focus on a hidden page moves to the selected tab")
	strip.select("a")
	strip.button("b").button_pressed = true   # a toggle set in code (the console's `ui press`): only `toggled` fires
	eq([strip.selected, pages[1].visible], ["b", true], "a toggle set in code selects its tab and page")
	strip.select("a")
	strip.set_count("b", 2)
	eq(strip.shown()["tabs"].map(func(t: Dictionary) -> String: return t["text"]), ["A", "B (2)", "C"], "a count")
	strip.set_tabs(tabs)
	eq(strip.selected, "a", "the selection is kept across set_tabs")
	eq(heard, ["a", "c", "a", "c", "a", "b", "a", "b", "a"], "tab_selected on each change only")


func test_challenge_row_states() -> void:
	var row: Node = load(ROW).instantiate()
	host.add_child(row)
	_nodes.append(row)
	var content := _with_catalog()
	var response := _response()
	var hovered := []
	var grunt := ChallengeView.row(response["challenges"][2], content)
	grunt["hover"] = func() -> void: hovered.append("grunt")
	row.set_item(grunt, null)
	eq(row.shown(), {"title": "Defeat Grunt", "tier": "Tier III of III", "subtitle": "Defeated in verified runs",
		"note": "", "count": "57 / 100", "ratio": "0.57", "pips": {"done": 2, "count": 3},
		"reward": {"amount": "100", "claimed": false}, "done": false}, "in progress, the reward per tier")
	check(row.get_node("%Icon").texture != null, "the tab's icon")
	row.mouse_entered.emit()
	eq(hovered, ["grunt"], "hover previews")
	row.set_item(ChallengeView.row(response["challenges"][3], content), null)
	eq([row.shown()["done"], row.shown()["reward"]], [true, {}], "complete: Done, no tile")
	row.set_item(ChallengeView.row(response["weekly"][0], content, PARTY, {"fixture.character.medic": ClassPickModel.LOCKED}), null)
	eq([row.shown()["tier"], row.shown()["pips"], row.shown()["note"]], ["", {}, "Not in your collection: Medic"],
		"one tier: no tier text or pips; the missing class")


# --- the screen and the main menu ----------------------------------------------------------------------------------------------

func test_screen_tabs_and_sections() -> void:
	var bridge := _bridge([true, _response()])
	var game := _game(bridge)
	var screen := await _open_screen(game)
	var shown: Dictionary = screen.shown()
	eq(shown["tab"], "daily", "Daily open by default (spec daily-challenges DC9)")
	eq(shown["tabs"].map(func(t: Dictionary) -> String: return t["text"]), ["Daily", "Weekly", "Kills", "Bosses", "Completions"],
		"the tabs, no counts (no NEW mark, user 2026-12-10)")
	eq([shown["gems"], shown["message"]], ["1240", ""], "the gems")
	check(shown["day"].begins_with("Today · resets in "), "the Daily tab shows the day's countdown: " + shown["day"])
	eq(shown["week"], "", "and not the week's")
	eq(shown["sections"].map(func(s: Dictionary) -> Array: return s["rows"].map(func(r: Dictionary) -> String: return r["title"])),
		[["Collect 10 keys"], ["daily.floor5", "daily.win"]], "today's three, as the server sent them")
	screen.get_node("%Tabs").select("weekly")
	shown = screen.shown()
	check(shown["week"].begins_with("Week 50 · resets in "), "the week's countdown: " + shown["week"])
	eq(shown["day"], "", "the day's line only on the Daily tab")
	eq(shown["sections"].map(func(s: Dictionary) -> String: return s["header"]), ["THIS WEEK", ""],
		"the catalog's group; an entry the build does not know has none")
	eq(shown["sections"].map(func(s: Dictionary) -> Array: return s["rows"].map(func(r: Dictionary) -> String: return r["title"])),
		[["The Week's Party"], ["weekly.titan.a"]], "this week's set; an id the build does not know shows as the id")
	var completions: Dictionary = screen.shown("completions")
	eq(completions["sections"].map(func(s: Dictionary) -> String: return s["header"]), ["THE DESCENT", "PARTY", ""],
		"the catalog's groups")
	screen.get_node("%Tabs").select("kills")
	eq(screen.shown()["sections"][0]["rows"].size(), 2, "the Kills page")
	screen.get_node("%Tabs").select("bosses")
	eq(screen.shown()["message"], "No challenges here yet.", "an empty tab says so")
	game.ui.back()
	await _frames(2)
	eq(bridge.count("GetChallenges"), 1, "one read per visit; the main menu reads nothing")


## Spec daily-challenges 3.10: the Daily tab's rows, its day line, and an older server that sends no day.
func test_daily_rows_and_the_day_line() -> void:
	var content := _with_catalog()
	var response := _response()
	eq(ChallengeView.rows(response, "daily", content).map(func(r: Dictionary) -> String: return r["id"]),
		["daily.keys", "daily.floor5", "daily.win"], "the Daily tab is today's set, in the server's order")
	var keys := ChallengeView.row(response["daily"][0], content)
	eq([keys["title"], keys["subtitle"], keys["count"], keys["tier"], keys["icon"]],
		["Collect 10 keys", "In verified runs today", "4 / 10", "", "daily"], "a stat daily: today's count")
	eq(ChallengeView.row(response["daily"][1], content)["subtitle"], "Reach floor 5 today", "a floor daily says today")
	eq(ChallengeView.row(response["daily"][2], content)["subtitle"], "Win verified runs", "a run criterion keeps its words")
	var end := ChallengeView.instant("2026-12-14T00:00:00+00:00")
	eq(ChallengeView.day_line(response, end - (5 * 3600 + 12 * 60 + 30)), "Today · resets in 5h 12m", "hours")
	eq(ChallengeView.day_line(response, end - 7 * 60), "Today · resets in 7m", "minutes")
	var older := _response()
	older.erase("daily")
	older.erase("dayKey")
	older.erase("dayEndsAt")
	eq([ChallengeView.rows(older, "daily", content), ChallengeView.day_line(older, end)], [[], ""],
		"an older server: no daily rows, no day line")
	eq(ChallengeView.rows(older, "weekly", content).size(), 2, "the weekly rows unchanged")


## Spec daily-challenges DC8: a daily tier's prompt says DAILY COMPLETED!; the screen's export words win.
func test_the_daily_prompt_headline() -> void:
	eq(InboxWords.headline({"daily": true}), "DAILY COMPLETED!", "daily")
	eq(InboxWords.headline({"weekly": true}), "WEEKLY COMPLETED!", "weekly unchanged")
	eq(InboxWords.headline({}), "CHALLENGE COMPLETED!", "any other")
	eq(InboxWords.headline({"daily": true}, {"daily": "TODAY!"}), "TODAY!", "the export word")
	var prompts := InboxPrompts.new()
	eq(prompts.words()["daily"], "DAILY COMPLETED!", "InboxPrompts exports the daily headline")
	prompts.free()


func test_challenges_unavailable_and_local_mode() -> void:
	var down := [false, {"status": 503, "errorCode": 1501, "title": "Service unavailable", "detail": ""}]
	var game := _game(_bridge(down))
	var screen := await _open_screen(game)
	var shown: Dictionary = screen.shown()
	eq([shown["message"], shown["sections"], shown["week"], shown["gems"]],
		["Challenges are unavailable right now.", [], "", ""], "503: the line, nothing else")
	eq(game.ui.top(MENU), screen, "Back still works: the screen stays a normal menu screen")
	game.ui.back()
	await _frames(2)
	eq(game.ui.top(MENU).get_node("%Challenges").text, "Challenges", "down: the plain button")
	var local := _game()
	await _frames(2)
	var button: UIPushButton = local.ui.top(MENU).get_node("%Challenges")
	check(button.needs_online, "the Challenges button needs the server")
	eq(button.offline_text, "You must be online to see challenges.", "its offline line (as the Shop)")
	var order: Array = []
	for child in button.get_parent().get_children():
		order.append(child.name)
	eq(order.find("Challenges"), order.find("Collection") + 1, "directly under Collection (spec 11.5)")
	var offline := await _open_screen(local)
	eq(offline.shown()["message"], "You must be online to see challenges.", "opened offline (a debug path): the offline line")
