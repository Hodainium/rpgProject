## Spec challenges 3.10 (slice 4j, dev-tools parity): the challenges headless. The player's progress (server mode), the
## catalog's export for the Challenges service, and the catalog check. The admin calls are `server challenges ...`.
extends DevCommand

const TABS: Array[String] = ["daily", "weekly", "kills", "bosses", "completions"]


func _init() -> void:
	name = "challenges"
	usage = "challenges [daily|weekly|kills|bosses|completions] | export [path] | check"
	help = "No argument: today (its key and the drawn set), this week (key, party, the drawn set) and the counts per tab (server mode). daily: today's three rows (spec daily-challenges). <tab>: that tab's rows (id, value / next, tiers done, reward per tier). export [path]: writes the content's challenge catalog, templates expanded, as the server's ChallengeCatalogRequest (default ../infra/challenges/challenge_catalog.json, the service's seed; PUT it with server challenges catalog put). check: the catalog's problems, as the server's validator and the content would see them."
	cheat = false


func run(ctx: DevContext, args: PackedStringArray) -> String:
	var sub := args[0] if args.size() > 0 else ""
	match sub:
		"export":
			return export_catalog(ctx, args[1] if args.size() > 1 else "")
		"check":
			var content := content_of(ctx)
			var catalog := catalog_of(ctx, content)
			if catalog == null:
				return ctx.fail(ctx.error)
			var problems := catalog.problems(content)
			return "catalog %s: %d entries, no problems" % [catalog.id, catalog.all_entries(content).size()] \
				if problems.is_empty() else ctx.fail("\n".join(problems))
		"", "daily", "weekly", "kills", "bosses", "completions":
			return await _read(ctx, sub)
	return ctx.fail("usage: " + usage)


## The context's content, or the demo content loaded once (pass it on: one index per command).
static func content_of(ctx: DevContext) -> ContentIndex:
	return ctx.content if ctx.content != null else ContentIndex.new("res://content/")


## The content's one challenge catalog, or null (ctx.error says why).
static func catalog_of(ctx: DevContext, content: ContentIndex) -> ChallengeCatalog:
	var catalogs: Dictionary = content.challenge_catalogs
	if catalogs.size() != 1:
		ctx.error = "the content holds %d challenge catalogs (one is expected)" % catalogs.size()
		return null
	return catalogs.values()[0]


## Writes the export; refuses a catalog with problems (the server would refuse it too).
static func export_catalog(ctx: DevContext, path: String) -> String:
	var content := content_of(ctx)
	var catalog := catalog_of(ctx, content)
	if catalog == null:
		return ctx.fail(ctx.error)
	var problems := catalog.problems(content)
	if not problems.is_empty():
		return ctx.fail("not exported, the catalog has problems:\n" + "\n".join(problems))
	var target := path if path != "" else ProjectSettings.globalize_path("res://").path_join(ChallengeCatalog.EXPORT_PATH)
	var request := catalog.to_request(content)
	var file := FileAccess.open(target, FileAccess.WRITE)
	if file == null:
		return ctx.fail("cannot write %s (%s)" % [target, error_string(FileAccess.get_open_error())])
	file.store_string(WireJson.stringify(request) + "\n")
	file.close()
	return "exported %d entries and a party pool of %d to %s" % [request["entries"].size(), request["weeklyPartyPool"].size(),
		target.simplify_path()]


func _read(ctx: DevContext, tab: String) -> String:
	if ctx.game == null or ctx.game.server == null:
		return ctx.fail("not in server mode (challenges live on the server)")
	var answer: Dictionary = await ctx.game.server.get_challenges()
	if not answer["ok"]:
		return ctx.fail("GET challenges: " + ServerLink.describe(answer["error"]))
	var data: Dictionary = answer["data"]
	# This week's set comes apart from every other entry (ChallengesResponse.Weekly / Challenges).
	var rows: Array = data.get("weekly", []) + data.get("challenges", []) \
		+ (data["daily"] if data.get("daily") is Array else [])   # spec daily-challenges: the day's set
	if tab == "":
		var counts := PackedStringArray()
		for name in TABS:
			var done := 0
			var total := 0
			for row: Dictionary in rows:
				if str(row["entry"]["tab"]) == name:
					total += 1
					done += 1 if int(row.get("tiersDone", 0)) > 0 else 0
			counts.append("%s %d/%d" % [name, done, total])
		return "today %s (ends %s): %s\nweek %s (ends %s), party %s, this week %s\n%s" % [data.get("dayKey", "?"),
			data.get("dayEndsAt", "?"), ", ".join(_ids(data["daily"] if data.get("daily") is Array else [])),
			data.get("weekKey", "?"), data.get("weekEndsAt", "?"), ", ".join(PackedStringArray(data.get("weekParty", []))),
			", ".join(_ids(data.get("weekly", []))), "  ".join(counts)]
	var lines := PackedStringArray()
	for row: Dictionary in rows:
		if str(row["entry"]["tab"]) == tab:
			lines.append(describe_row(row))
	return "no %s challenges" % tab if lines.is_empty() else "\n".join(lines)


## One row as the console prints it: id, value / next, tiers done of all, reward per tier.
static func describe_row(row: Dictionary) -> String:
	var entry: Dictionary = row["entry"]
	var next: Variant = row.get("nextThreshold")
	return "%s  %d / %s  tier %d of %d  %d gems/tier" % [entry["id"], int(row.get("value", 0)),
		"done" if next == null else str(int(next)), int(row.get("tiersDone", 0)), (entry["tiers"] as Array).size(),
		int(row.get("rewardPerTier", 0))]


static func _ids(entries: Array) -> PackedStringArray:
	var ids := PackedStringArray()
	for entry in entries:
		ids.append(str(entry["entry"]["id"]) if entry is Dictionary and entry.has("entry") else str(entry))
	return ids
