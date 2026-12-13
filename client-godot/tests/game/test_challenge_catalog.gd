## Spec challenges 3.3 / 3.10 (slice 4j): the challenge catalog types against the fixtures. Templates expand over enemies,
## classes and chapters (sorted as String, ids from the short names, the full id in the criterion); the export is the server's
## ChallengeCatalogRequest (the C# golden's field names, defaults left out); the checks mirror the server's validator and name
## unknown ids; the content validator reports them as bad_challenge_catalog.
extends TestCase


func _entry(id: String, criterion: String, tiers: Array[int] = [1]) -> ChallengeCatalogEntry:
	var entry := ChallengeCatalogEntry.new()
	entry.id = StringName(id)
	entry.criterion = criterion
	entry.tiers = tiers
	return entry


## A daily entry: drawn from the daily pool, on the daily tab.
func _daily(entry: ChallengeCatalogEntry) -> ChallengeCatalogEntry:
	entry.cycle = "daily"
	entry.tab = "daily"
	entry.daily_pool = true
	return entry


func _template(source: ChallengeTemplate.Source, pattern: String, criterion: String) -> ChallengeTemplate:
	var template := ChallengeTemplate.new()
	template.source = source
	template.id_pattern = pattern
	template.name_pattern = pattern
	template.entry = _entry("", criterion)
	return template


func test_an_enemy_template_expands_by_tag_query_and_exclusions() -> void:
	var content := fixtures()
	var bosses := _template(ChallengeTemplate.Source.ENEMIES, "bosses.{enemy}", "kill")
	bosses.query = GameplayTagQuery.new()
	bosses.query.require_all_tags.assign([&"Enemy.Boss"])
	var made := bosses.expand(content)
	check(not made.is_empty(), "the fixtures have bosses")
	var ids: Array[String] = []
	for entry in made:
		ids.append(String(entry.id))
		var enemy: UnitDefinition = content.units[entry.subjects[0]]
		check(enemy.tags.has(&"Enemy.Boss"), "%s: only bosses" % entry.id)
		check(not content.characters.has(enemy.id), "never a character")
		eq(String(entry.id), "bosses." + String(enemy.id).get_slice(".", String(enemy.id).get_slice_count(".") - 1), "the short name")
	var sorted_ids := ids.duplicate()
	sorted_ids.sort()
	eq(ids, sorted_ids, "sorted as String")
	bosses.exclude_ids.assign([made[0].subjects[0]])
	eq(bosses.expand(content).size(), made.size() - 1, "an excluded id is left out")
	var normal := _template(ChallengeTemplate.Source.ENEMIES, "kills.{enemy}", "kill")
	normal.query = GameplayTagQuery.new()
	normal.query.ignore_tags.assign([&"Enemy.Boss"])
	for entry in normal.expand(content):
		check(not (content.units[entry.subjects[0]] as UnitDefinition).tags.has(&"Enemy.Boss"), "%s: no boss" % entry.id)


func test_class_and_chapter_templates_fill_the_criterion() -> void:
	var content := fixtures()
	var weekly := _template(ChallengeTemplate.Source.CLASSES_X_CHAPTERS, "weekly.{class}.{chapter}", "run_won")
	var made := weekly.expand(content)
	eq(made.size(), content.characters.size() * content.chapters.size(), "every class with every chapter")
	for entry in made:
		eq(entry.party_includes.size(), 1, "%s: one class" % entry.id)
		eq(entry.chapters.size(), 1, "%s: one chapter" % entry.id)
		check(content.characters.has(entry.party_includes[0]) and content.chapters.has(entry.chapters[0]), "full ids")
	check(weekly.entry.party_includes.is_empty(), "the pattern entry is never changed")


func test_the_export_is_the_server_request() -> void:
	var content := fixtures()
	var catalog := ChallengeCatalog.new()
	catalog.id = &"fixture.catalog"
	var slimes := _entry("z.last", "kill", [10, 50])
	slimes.tab = "kills"
	slimes.subjects.assign([&"b.enemy", &"a.enemy"])
	slimes.group = "Enemies"
	var party := _entry("a.first", "run_won")
	party.tab = "weekly"
	party.cycle = "weekly"
	party.weekly_party = true
	party.party_size = 4
	party.always = true
	catalog.entries.assign([slimes, party])
	var request := catalog.to_request(content)
	eq(request.keys(), ["entries", "weeklyPartyPool"], "a ChallengeCatalogRequest")
	eq(request["entries"].map(func(e: Dictionary) -> String: return e["id"]), ["a.first", "z.last"], "sorted by id")
	eq(WireJson.stringify(request["entries"][1]),
		"{\"id\":\"z.last\",\"tab\":\"kills\",\"cycle\":\"once\",\"criterion\":{\"type\":\"kill\",\"subjects\":[\"a.enemy\",\"b.enemy\"]},\"tiers\":[10,50],\"rewardRule\":\"standard\",\"group\":\"Enemies\"}",
		"defaults left out, lists sorted as String")
	eq((request["entries"][0]["criterion"] as Dictionary).keys(), ["type", "partySize", "weeklyParty"], "the C# criterion's names")
	eq(request["weeklyPartyPool"].size(), content.characters.size(), "an empty pool means every class")
	var daily := _daily(_with(_entry("daily.keys", "stat", [10]), "subjects", [RunStats.KEYS_FOUND]))
	eq(WireJson.stringify(daily.to_wire()),
		"{\"id\":\"daily.keys\",\"tab\":\"daily\",\"cycle\":\"daily\",\"criterion\":{\"type\":\"stat\",\"subjects\":[\"Stat.Keys.Found\"]},\"tiers\":[10],\"rewardRule\":\"standard\",\"dailyPool\":true}",
		"a daily entry: the stat criterion and dailyPool (spec daily-challenges; the C# golden challenge-entry-daily)")
	if skip_in_export():
		return
	var golden: Dictionary = JSON.parse_string(FileAccess.get_file_as_string(
		ProjectSettings.globalize_path("res://").path_join("../tests/Rpg.Contracts.Tests/golden/challenge-catalog-request.json")))
	for key in request["entries"][1]:
		check((golden["entries"][0] as Dictionary).has(key), "%s is a field of the C# golden" % key)


func test_the_checks_name_what_the_server_would_refuse() -> void:
	var content := fixtures()
	var enemy: StringName = &""
	for id in content.units:
		if not content.characters.has(id):
			enemy = id
			break
	var good := _entry("kills.one", "kill", [1, 5])
	good.subjects.assign([enemy])
	var catalog := ChallengeCatalog.new()
	catalog.id = &"fixture.catalog"
	catalog.entries.assign([good])
	eq(catalog.problems(content), PackedStringArray(), "a valid catalog")
	var cases := {
		"twice": [good, good],
		"descending tiers": [_entry("t", "clears", [5, 1])],
		"unknown enemy": [_with(_entry("k", "kill"), "subjects", [&"no.such.enemy"])],
		"no subjects": [_entry("k", "kill")],
		"weekly without a pool flag": [_with(_entry("w", "run_won"), "cycle", "weekly")],
		"a bad id": [_entry("bad id!", "clears")],
		"party filter off run_won": [_with(_entry("p", "clears"), "party_size", 2)],
		"unknown chapter": [_with(_entry("c", "run_won"), "chapters", [&"no.chapter"])],
		# ChallengeValidator.Criterion's per-type filters, MaxTiers and the weekly-party cycle (review round 2).
		"a route on a kill": [_with(_with(_entry("k", "kill"), "subjects", [enemy]), "run_structure_id", &"fixture.run.two_floors")],
		"chapters on clears": [_with(_entry("c", "clears"), "chapters", [content.chapters.keys()[0]])],
		"a structure on clears": [_with(_entry("c", "clears"), "run_structure_id", &"fixture.run.two_floors")],
		"a weekly party on a once entry": [_with(_entry("w", "run_won"), "weekly_party", true)],
		"21 tiers": [_entry("t", "clears", Array(range(1, 22), TYPE_INT, &"", null))],
		# Spec daily-challenges DC5, DC9, 3.10: the daily flags agree, and a stat is one the game counts.
		"a daily cycle off the pool": [_with(_with(_entry("d", "clears"), "cycle", "daily"), "tab", "daily")],
		"the daily pool on a once entry": [_with(_with(_entry("d", "clears"), "daily_pool", true), "tab", "daily")],
		"a daily off the daily tab": [_with(_with(_with(_entry("d", "clears"), "cycle", "daily"), "daily_pool", true), "tab", "completions")],
		"the daily tab on a once entry": [_with(_entry("d", "clears"), "tab", "daily")],
		"an unknown stat": [_daily(_with(_entry("d", "stat"), "subjects", [&"Stat.No.Such"]))],
		"a stat without subjects": [_daily(_entry("d", "stat"))],
		"a party filter on a stat": [_daily(_with(_with(_entry("d", "stat"), "subjects", [RunStats.KEYS_FOUND]), "party_size", 2))],
	}
	for name in cases:
		catalog.entries.assign(cases[name])
		check(not catalog.problems(content).is_empty(), "%s is refused" % name)
	catalog.entries.assign([_entry("t", "clears", Array(range(1, 21), TYPE_INT, &"", null))])
	eq(catalog.problems(content), PackedStringArray(), "20 tiers, as the server's MaxTiers")
	catalog.entries.assign([_daily(_with(_entry("daily.keys", "stat", [10]), "subjects", [RunStats.KEYS_FOUND])),
		_daily(_entry("daily.win", "clears")), _daily(_with(_entry("daily.duo", "run_won"), "party_size", 2))])
	eq(catalog.problems(content), PackedStringArray(), "daily entries: a stat, a win, a party size")
	var weekly := _with(_with(_with(_entry("w", "run_won"), "cycle", "weekly"), "always", true), "weekly_party", true)
	catalog.entries.assign([weekly])
	catalog.weekly_party_pool.assign([content.characters.keys()[0]])
	check(Array(catalog.problems(content)).any(func(text: String) -> bool: return text.contains("at least 4 classes")),
		"a weekly-party entry needs a pool of WeeklyPartySize: %s" % [catalog.problems(content)])
	catalog.weekly_party_pool.clear()
	catalog.entries.assign([_entry("t", "clears", [5, 1])])
	var issues := ContentValidator.validate(content.overlay([catalog]), {"tags": false})
	check(issues.any(func(issue: ValidationIssue) -> bool: return issue.code == "bad_challenge_catalog"), "the validator names it")


## A template names entries by an id's last part: two enemies sharing it clash, and the problem names both full ids (user,
## 2026-12-09: loud, never silent). The content validator reports it as an error.
func test_a_short_name_clash_is_an_error_naming_both_ids() -> void:
	var content := fixtures()
	var grunt: Resource = content.units[&"fixture.enemy.grunt"].duplicate()
	grunt.set("id", &"fixture2.enemy.grunt")
	var catalog := ChallengeCatalog.new()
	catalog.id = &"fixture.catalog"
	var kills := _template(ChallengeTemplate.Source.ENEMIES, "kills.{enemy}", "kill")
	catalog.templates.assign([kills])
	var both := content.overlay([grunt, catalog])
	var clash := Array(catalog.problems(both)).filter(func(text: String) -> bool: return text.contains("used twice"))
	eq(clash.size(), 1, "one clash: %s" % [clash])
	check(clash[0].contains("fixture.enemy.grunt") and clash[0].contains("fixture2.enemy.grunt") and clash[0].contains("exclude_ids"),
		"names both ids and the fix: " + clash[0])
	var issues := ContentValidator.validate(both, {"tags": false})
	var reported := false
	for issue: ValidationIssue in issues:
		if issue.code == "bad_challenge_catalog" and issue.message.contains("used twice"):
			reported = issue.severity == ValidationIssue.ERROR
	check(reported, "the validator reports it as an error")


## The catalog is live-ops data (user, 2026-12-09): out of the ruleset version, and no rule may read it. The milestones stay
## in (the verifier evaluates them).
func test_the_catalog_stays_out_of_the_ruleset() -> void:
	if skip_in_export():
		return
	var files := RulesetVersion.files()
	check(not Array(files).any(func(path: String) -> bool: return path.contains("/challenges/catalog/")), "no catalog file is hashed")
	for script in ["challenge_catalog.gd", "challenge_catalog_entry.gd", "challenge_template.gd"]:
		check(not files.has("res://game/challenges/" + script), "%s is not hashed" % script)
	check(files.has("res://game/challenges/run_milestone.gd"), "the milestone type is hashed")
	check(Array(files).any(func(path: String) -> bool: return path.contains("/challenges/milestones/")), "the milestones are hashed")
	for path in files:
		if path.get_extension() != "gd" or path == "res://combat/content_index.gd":   # it only files the catalog by id
			continue
		var source := FileAccess.get_file_as_string(path)
		check(not source.contains("ChallengeCatalog") and not source.contains("ChallengeTemplate")
			and not source.contains("challenge_catalogs"), "a hashed script never reads the catalog: %s" % path)


static func _with(entry: ChallengeCatalogEntry, field: String, value: Variant) -> ChallengeCatalogEntry:
	if entry.get(field) is Array:
		(entry.get(field) as Array).assign(value)
	else:
		entry.set(field, value)
	return entry


## Spec challenges 3.10 (dev-tools parity): `challenges` reads the player's progress through the server link; local mode
## refuses it. The fake bridge answers with the shape of the C# golden challenges-response.json.
func test_the_console_reads_the_progress() -> void:
	var bridge := preload("res://tests/game/test_server_mode.gd").FakeBridge.new()
	bridge.answers["GetWallet"] = [[true, {"gems": 0, "accountVersion": 1, "recent": []}]]
	bridge.answers["StartAccountSession"] = [[true, {"session": 1, "collection": {"owned": [], "gems": 0, "dust": 0,
		"accountVersion": 1, "activeRunId": null, "activeRunStatus": null, "pity": [], "ownedPacks": []}}]]
	var response: Dictionary = JSON.parse_string(FileAccess.get_file_as_string(
		"res://../tests/Rpg.Contracts.Tests/golden/challenges-response.json")) if not skip_in_export() else {}
	if response.is_empty():
		return
	bridge.answers["GetChallenges"] = [[true, response], [true, response]]
	var game: GameMain = load("res://game/game_main.tscn").instantiate()
	game.skip_animations = true
	game.server_save_path = "user://test_challenges/%d_%d/none.json" % [OS.get_process_id(), Time.get_ticks_usec()]
	host.add_child(game)
	game.content_root = FIXTURES
	game.load_content()
	game.local_saves = false
	var console := DevConsole.new(host.get_tree())
	console.keep_history = false
	console.load_commands(false)
	console.attach(game)
	var refused: Dictionary = await console.execute("challenges")
	check(not refused["ok"], "local mode: refused")
	var link := ServerLink.new(bridge)
	link.retry_base_seconds = 0.01
	link.retry_max_seconds = 0.02
	link.player = "tester"
	link.url = "http://fake:5000"
	link.saves_dir = "user://test_challenges/%d_%d" % [OS.get_process_id(), Time.get_ticks_usec()]
	game.use_server(link)
	for frame in 4:
		await host.get_tree().process_frame
	var summary: Dictionary = await console.execute("challenges")
	check(summary["ok"] and summary["text"].contains("week 2026-W50") and summary["text"].contains("kills 1/1")
		and summary["text"].contains("weekly 0/1"), "summary: " + str(summary.get("text")))
	var kills: Dictionary = await console.execute("challenges kills")
	eq(kills["text"], "slime_slayer  57 / 200  tier 2 of 3  100 gems/tier", "kills tab")
	# `wait challenge <id> [tier] [seconds]`: holds once the tier is done; names the last state when it times out.
	var reached: Dictionary = await console.execute("wait challenge slime_slayer 2 2")
	check(reached["ok"] and reached["text"].begins_with("slime_slayer"), "wait challenge, tier 2 done: " + str(reached.get("text")))
	var missed: Dictionary = await console.execute("wait challenge slime_slayer 3 0.2")
	check(not missed["ok"] and missed["text"].contains("slime_slayer tier 3: tier 2 (57)"),
		"wait challenge, tier 3 not done: " + missed["text"])
	# `server challenges ...`: the admin PUTs carry the file, the rule and the pinned ids as the C# records.
	bridge.answers["PutChallengeCatalog"] = [[true, {"version": 2, "effectiveFrom": "2026-12-09T00:00:00+00:00", "entries": 4,
		"createdBy": "tester"}]]
	bridge.answers["PutChallengeRewardRule"] = [[true, {"ruleId": "standard", "currency": "gems", "amount": 100, "version": 3,
		"effectiveFrom": "2026-12-09T00:00:00+00:00", "createdBy": "tester"}]]
	bridge.answers["PinChallengeWeek"] = [[true, {"entryIds": ["e2e.clears", "e2e.kills"]}]]
	var put: Dictionary = await console.execute("server challenges catalog put res://tests/fixtures/challenges/catalog.json")
	eq(put["text"], "catalog v2 in force from 2026-12-09T00:00:00+00:00 (4 entries)", "catalog put")
	var sent: Variant = JSON.parse_string(_last_call(bridge, "PutChallengeCatalog")[1])
	eq((sent["entries"] as Array).size(), 4, "the file's entries are sent")
	var rule: Dictionary = await console.execute("server challenges reward standard 100")
	eq(rule["text"], "reward rule standard v3: 100 gems per tier", "reward rule")
	eq(_last_call(bridge, "PutChallengeRewardRule"), ["PutChallengeRewardRule", "standard", "{\"currency\":\"gems\",\"amount\":100}"],
		"the rule request")
	var pin: Dictionary = await console.execute("server challenges week pin 2026-W50 e2e.clears e2e.kills")
	eq(pin["text"], "week 2026-W50 pinned: e2e.clears, e2e.kills", "week pin")
	var bad: Dictionary = await console.execute("server challenges reward standard lots")
	check(not bad["ok"] and bad["text"].contains("usage"), "a bad amount: usage")
	game.queue_free()


static func _last_call(bridge: Object, method: String) -> Array:
	for i in range(bridge.calls.size() - 1, -1, -1):
		if bridge.calls[i][0] == method:
			return bridge.calls[i]
	return []
