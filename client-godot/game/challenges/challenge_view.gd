## Spec challenges 2.4, 3.10, 11.6 (slice 4j Part B): what the Challenges screen shows, pure and testable headless. The server's
## `ChallengesResponse` holds ids, counters and amounts only; the names come from the client's content (the catalog, templates
## expanded, player-inbox I6). One lookup names a challenge for the screen's rows and for the inbox's prompts (InboxWords).
## Presentation only: never read by combat/, the run or the verifier, and out of the ruleset version (RulesetVersion
## LIVE_OPS_PATTERNS) as the catalog it reads.
class_name ChallengeView
extends RefCounted

## Spec daily-challenges DC9: Daily first (the screen opens on it).
const TABS: Array[String] = ["daily", "weekly", "kills", "bosses", "completions"]
const ROMAN: Array[String] = ["", "I", "II", "III", "IV", "V", "VI", "VII", "VIII", "IX", "X"]
## The default words; the screen passes its exports in `words` (client-godot/CLAUDE.md 6: screen texts are exports).
const WORDS: Dictionary = {
	"tier": "Tier %s of %s",
	"count": "%s / %s",
	"kill": "Defeated in verified runs",
	"win": "Win a run",
	"through": " through %s",
	"with": " with %s",
	"party_size": " with a party of %d",
	"week_party": "Win a run with exactly %s",
	"missing": "Not in your collection: %s",
	"floor": "Reach floor %s for the first time",
	"milestone": "Do it in a verified run",
	"clears": "Win verified runs",
	"run_ended": "Finish verified runs",
	"and": " and ",
	"week": "Week %s · resets in %s",
	"day": "Today · resets in %s",
	"stat": "In verified runs today",
	"floor_today": "Reach floor %s today",
	"days": "%dd %dh",
	"hours": "%dh %dm",
	"minutes": "%dm",
}
const NAMES_META: StringName = &"challenge_view_names"


## Every catalog entry of `content`, templates expanded: id (String) → ChallengeCatalogEntry. Cached on the index, and
## built again when a table the templates expand from changes size (the console's `create`, a sandbox).
static func entries(content: ContentIndex) -> Dictionary:
	if content == null:
		return {}
	var stamp := [content.challenge_catalogs.size(), content.units.size(), content.characters.size(),
		content.chapters.size(), content.runs.size(), content.milestones.size()]
	if content.has_meta(NAMES_META) and content.get_meta(NAMES_META)["stamp"] == stamp:
		return content.get_meta(NAMES_META)["entries"]
	var found := {}
	var keys: Array[String] = []
	for key in content.challenge_catalogs:
		keys.append(String(key))
	keys.sort()
	for key in keys:
		var catalog: ChallengeCatalog = content.challenge_catalogs[StringName(key)]
		for entry in catalog.all_entries(content):
			if not found.has(String(entry.id)):
				found[String(entry.id)] = entry
	content.set_meta(NAMES_META, {"stamp": stamp, "entries": found})
	return found


## A challenge's name: the catalog's display name, or the id when this build does not know it (a newer server, player-inbox I6).
static func name_of(content: ContentIndex, id: String) -> String:
	var entry: ChallengeCatalogEntry = entries(content).get(id)
	return entry.display_name if entry != null and entry.display_name != "" else id


## The order of the section headers: as the catalog lists them (entries, then templates), so a designer orders the screen.
static func group_order(content: ContentIndex) -> Array[String]:
	var order: Array[String] = []
	if content == null:
		return order
	var keys: Array[String] = []
	for key in content.challenge_catalogs:
		keys.append(String(key))
	keys.sort()
	for key in keys:
		var catalog: ChallengeCatalog = content.challenge_catalogs[StringName(key)]
		var authored: Array = catalog.entries.duplicate()
		for template in catalog.templates:
			if template != null:
				authored.append(template.entry)
		for entry in authored:
			if entry != null and entry.group != "" and not order.has(entry.group):
				order.append(entry.group)
	return order


## The rows of one tab: `response` is a ChallengesResponse; the weekly tab is this week's set (`weekly`, in the server's order),
## the others the entries of `challenges` on that tab (in id order). `owned` is ClassPickModel.ownership() (empty: unknown).
static func rows(response: Dictionary, tab: String, content: ContentIndex, owned: Dictionary = {},
		words: Dictionary = {}) -> Array[Dictionary]:
	var found: Array[Dictionary] = []
	for shown in _shown(response):
		if shown["tab"] == tab:
			found.append(row(shown["progress"], content, response.get("weekParty", []), owned, words))
	return found


## The rows grouped under their headers: [{header, rows}], headers in group_order, unknown groups after them as they come.
static func sections(tab_rows: Array[Dictionary], content: ContentIndex) -> Array[Dictionary]:
	var order := group_order(content)
	var by_group := {}
	var seen_order: Array[String] = []
	for item in tab_rows:
		var group := str(item.get("group", ""))
		if not by_group.has(group):
			by_group[group] = []
			seen_order.append(group)
		by_group[group].append(item)
	var headers: Array[String] = []
	for group in order:
		if by_group.has(group):
			headers.append(group)
	for group in seen_order:
		if group != "" and not headers.has(group):
			headers.append(group)
	if by_group.has("") and not headers.has(""):
		headers.append("")   # rows with no group (an id this build does not know, sent without one) come last
	var result: Array[Dictionary] = []
	for group in headers:
		result.append({"header": group, "rows": by_group[group]})
	return result


## One row as ChallengeRow draws it: {id, tab, group, title, subtitle, note, icon, tier, tiers, tiers_done, value, target,
## count, ratio, reward, currency, complete}. `note` names the week's party classes the account does not own (J9).
static func row(progress: Dictionary, content: ContentIndex, week_party: Array = [], owned: Dictionary = {},
		words: Dictionary = {}) -> Dictionary:
	var entry: Dictionary = progress.get("entry", {})
	var id := str(entry.get("id", ""))
	var tiers: Array = entry.get("tiers", [])
	var count := maxi(1, tiers.size())
	var done := clampi(int(progress.get("tiersDone", 0)), 0, count)
	var value := int(progress.get("value", 0))
	var next: Variant = progress.get("nextThreshold")
	var complete := next == null
	var target := int(next) if not complete else (int(tiers[tiers.size() - 1]) if not tiers.is_empty() else value)
	var criterion: Dictionary = entry.get("criterion", {}) if entry.get("criterion") is Dictionary else {}
	var known: ChallengeCatalogEntry = entries(content).get(id)
	var group := str(entry["group"]) if entry.get("group") != null else ""
	if known != null and known.group != "":
		group = known.group
	return {
		"id": id,
		"tab": str(entry.get("tab", "")),
		"group": group,
		"title": name_of(content, id),
		"subtitle": _daily_subtitle(criterion, tiers, words) if str(entry.get("cycle", "")) == "daily" \
			else subtitle(criterion, tiers, content, week_party, words),
		"note": missing_note(criterion, week_party, content, owned, words),
		"icon": str(entry.get("tab", "")),
		"tier": _word(words, "tier") % [roman(mini(done + (0 if complete else 1), count)), roman(count)] if count > 1 else "",
		"tiers": count,
		"tiers_done": done,
		"value": value,
		"target": target,
		"count": _word(words, "count") % [_grouped(target if complete else value), _grouped(target)],
		"ratio": 1.0 if complete else clampf(float(value) / float(maxi(1, target)), 0.0, 1.0),
		"reward": int(progress.get("rewardPerTier", 0)),
		"currency": str(progress.get("currency", "gems")),
		"complete": complete,
	}


## The criterion in words (from the ids it names; display names from content).
static func subtitle(criterion: Dictionary, tiers: Array, content: ContentIndex, week_party: Array = [],
		words: Dictionary = {}) -> String:
	match str(criterion.get("type", "")):
		"kill":
			return _word(words, "kill")
		"run_won":
			if bool(criterion.get("weeklyParty", false)):
				return _word(words, "week_party") % _joined(_names(week_party, content, "characters"), words)
			var text := _word(words, "win")
			var chapters: Array = criterion.get("chapters", [])
			if not chapters.is_empty():
				text += _word(words, "through") % _joined(_names(chapters, content, "chapters"), words)
			var party: Array = criterion.get("partyIncludes", [])
			if not party.is_empty():
				text += _word(words, "with") % _joined(_names(party, content, "characters"), words)
			if criterion.get("partySize") != null:
				text += _word(words, "party_size") % int(criterion["partySize"])
			return text
		"floor_reached":
			var floors := PackedStringArray()
			for tier in tiers:
				floors.append(str(int(tier)))
			return _word(words, "floor") % " · ".join(floors)
		"milestone":
			return _word(words, "milestone")
		"clears":
			return _word(words, "clears")
		"run_ended":
			return _word(words, "run_ended")
	return ""


## Spec daily-challenges 3.10: a daily's line counts today only; a run criterion keeps its words (a win, a party size).
static func _daily_subtitle(criterion: Dictionary, tiers: Array, words: Dictionary) -> String:
	match str(criterion.get("type", "")):
		"stat":
			return _word(words, "stat")
		"floor_reached":
			return _word(words, "floor_today") % (str(int(tiers[-1])) if not tiers.is_empty() else "")
	return subtitle(criterion, tiers, null, [], words)


## "Not in your collection: X and Y" for a weekly-party row when the account lacks some of the drawn classes (LOCKED in `owned`;
## a class `owned` does not name is unknown, never reported missing); "" otherwise.
static func missing_note(criterion: Dictionary, week_party: Array, content: ContentIndex, owned: Dictionary,
		words: Dictionary = {}) -> String:
	if not bool(criterion.get("weeklyParty", false)) or owned.is_empty():
		return ""
	var missing: Array = []
	for id in week_party:
		if str(owned.get(str(id), "")) == ClassPickModel.LOCKED:
			missing.append(id)
	return "" if missing.is_empty() else _word(words, "missing") % _joined(_names(missing, content, "characters"), words)


## "Week 50 · resets in 2d 14h" from the response's week key and end, at `now` (unix seconds, UTC).
static func week_line(response: Dictionary, now: float, words: Dictionary = {}) -> String:
	var key := str(response.get("weekKey", ""))
	var number := key.get_slice("-W", 1) if key.contains("-W") else key
	var left := maxf(0.0, instant(str(response.get("weekEndsAt", ""))) - now)
	return _word(words, "week") % [number.lstrip("0"), _span(left, words)]


## "Today · resets in 5h 12m" from the response's day end, at `now` (unix seconds, UTC); "" when the server sent no day.
static func day_line(response: Dictionary, now: float, words: Dictionary = {}) -> String:
	if not response.get("dayEndsAt") is String:
		return ""
	return _word(words, "day") % _span(maxf(0.0, instant(str(response["dayEndsAt"])) - now), words)


## Seconds left as "2d 14h", "5h 12m" or "7m".
static func _span(left: float, words: Dictionary) -> String:
	var minutes := int(left / 60.0)
	var hours := floori(minutes / 60.0)
	if hours >= 24:
		return _word(words, "days") % [floori(hours / 24.0), hours % 24]
	if hours >= 1:
		return _word(words, "hours") % [hours, minutes % 60]
	return _word(words, "minutes") % minutes


## The progress rows the screen shows, with their tab: [{tab, progress}]. The Daily tab reads only `daily` (spec
## daily-challenges), the Weekly tab only `weekly`, the others only `challenges` on their own tab; a row of an unknown tab is
## not shown.
static func _shown(response: Dictionary) -> Array[Dictionary]:
	var found: Array[Dictionary] = []
	for tab in TABS:
		var whole := tab in ["daily", "weekly"]
		var source: Variant = response.get(tab) if whole else response.get("challenges")
		if not source is Array:
			continue   # an older server sends no `daily`
		for progress in source:
			if progress is Dictionary and progress.get("entry") is Dictionary \
					and (whole or str(progress["entry"].get("tab", "")) == tab):
				found.append({"tab": tab, "progress": progress})
	return found


## An ISO 8601 time ("2026-12-09T18:04:05.25+00:00", "...Z", no offset = UTC) as unix seconds with the fraction; 0 when unreadable.
static func instant(iso: String) -> float:
	if iso.length() < 19 or iso == "<null>":
		return 0.0
	var seconds := float(Time.get_unix_time_from_datetime_string(iso.substr(0, 19)))
	var rest := iso.substr(19)
	if rest.begins_with("."):
		var digits := ""
		var index := 1
		while index < rest.length() and rest[index] >= "0" and rest[index] <= "9":
			digits += rest[index]
			index += 1
		seconds += ("0." + digits).to_float() if digits != "" else 0.0
		rest = rest.substr(index)
	if rest.length() >= 6 and (rest[0] == "+" or rest[0] == "-"):
		var offset := int(rest.substr(1, 2)) * 3600 + int(rest.substr(4, 2)) * 60
		seconds -= offset if rest[0] == "+" else -offset
	return seconds


## 1..10 as Roman numerals ("III"); other numbers as digits.
static func roman(value: int) -> String:
	return ROMAN[value] if value >= 1 and value < ROMAN.size() else str(value)


static func _names(ids: Array, content: ContentIndex, table: String) -> Array[String]:
	var names: Array[String] = []
	for id in ids:
		var definition: Variant = content.get(table).get(StringName(str(id))) if content != null else null
		var shown: Variant = definition.get("display_name") if definition != null else null
		names.append(str(shown) if shown is String and shown != "" else str(id))
	return names


## "A", "A and B", "A, B and C".
static func _joined(names: Array[String], words: Dictionary) -> String:
	if names.size() <= 1:
		return "".join(names)
	return ", ".join(names.slice(0, names.size() - 1)) + _word(words, "and") + names[names.size() - 1]


## 1234567 → "1,234,567".
static func _grouped(value: int) -> String:
	var digits := str(absi(value))
	var out := ""
	while digits.length() > 3:
		out = "," + digits.substr(digits.length() - 3) + out
		digits = digits.substr(0, digits.length() - 3)
	return ("-" if value < 0 else "") + digits + out


static func _word(words: Dictionary, key: String) -> String:
	return str(words.get(key, WORDS[key]))
