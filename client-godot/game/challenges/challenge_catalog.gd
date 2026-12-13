## Spec challenges 3.3 (slice 4j): the challenge catalog the Challenges service counts against. Written in content as single
## entries plus templates; the console's `challenges export` writes it, templates expanded, as the server's
## `ChallengeCatalogRequest` to infra/challenges/challenge_catalog.json (the service's seed; an operator PUTs a new version).
## Never read by the game rules: the server decides progress from verified facts.
@tool
class_name ChallengeCatalog
extends Resource

## The server's id rule (Rpg.Challenges ChallengeValidator.IsId).
const ID_PATTERN := "^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$"
const MAX_TIERS: int = 20   # ChallengeValidator.MaxTiers
const MAX_LIST_ITEMS: int = 100   # ChallengeValidator.MaxListItems
## The service's default Challenges:WeeklyPartySize: a weekly-party entry needs a pool at least this big.
const WEEKLY_PARTY_SIZE: int = 4
## Which filters each criterion type takes (ChallengeValidator.Criterion, J3): any other filter is refused, never ignored.
const TAKES := {"kill": ["subjects"], "milestone": ["subjects"], "run_won": ["party", "chapters", "structure"],
	"floor_reached": ["chapters", "structure"], "run_ended": ["structure"], "clears": [], "stat": ["subjects"]}
const EXPORT_PATH := "../infra/challenges/challenge_catalog.json"

@export var id: StringName
@export var entries: Array[ChallengeCatalogEntry] = []
@export var templates: Array[ChallengeTemplate] = []
## The class ids the week's party is drawn from (empty: every character of the content).
@export var weekly_party_pool: Array[StringName] = []


## Every entry, templates expanded, sorted by id as String.
func all_entries(content: ContentIndex) -> Array[ChallengeCatalogEntry]:
	var all: Array[ChallengeCatalogEntry] = []
	for entry in entries:
		if entry != null:
			all.append(entry)
	for template in templates:
		if template != null:
			all.append_array(template.expand(content))
	all.sort_custom(func(a: ChallengeCatalogEntry, b: ChallengeCatalogEntry) -> bool: return String(a.id) < String(b.id))
	return all


func party_pool(content: ContentIndex) -> Array[String]:
	return ChallengeCatalogEntry.sorted_names(weekly_party_pool if not weekly_party_pool.is_empty() else content.characters.keys())


## The server's `ChallengeCatalogRequest` JSON body.
func to_request(content: ContentIndex) -> Dictionary:
	var wire: Array = []
	for entry in all_entries(content):
		wire.append(entry.to_wire())
	return {"entries": wire, "weeklyPartyPool": party_pool(content)}


## What the server's validator would refuse, plus ids the content does not know. Empty: the catalog exports.
func problems(content: ContentIndex) -> PackedStringArray:
	var found := PackedStringArray()
	var id_rule := RegEx.create_from_string(ID_PATTERN)
	var seen := {}
	var expanded := all_entries(content)
	if expanded.is_empty():
		found.append("catalog %s has no entries" % id)
	for entry in expanded:
		var name := String(entry.id)
		var where := "challenge %s" % name
		if id_rule.search(name) == null or name.begins_with("boss/"):
			found.append("%s: a bad id (letters, digits, '.', '_' and '-', up to 100)" % where)
		if seen.has(name):
			# Loud on purpose (user, 2026-12-09): a template names its entries by an id's last part, so two packs' "grunt"s
			# clash. An error in validate_content and test_content_valid, and export / catalog put refuse the catalog.
			found.append("%s: the id is used twice (from %s and from %s). A template names its entries by the last part of an id: "
				% [where, _source(seen[name]), _source(entry)]
				+ "rename one of the two, or leave one out with the template's exclude_ids")
		seen[name] = entry
		if not entry.tab in ChallengeCatalogEntry.TABS or not entry.cycle in ChallengeCatalogEntry.CYCLES \
				or not entry.criterion in ChallengeCatalogEntry.TYPES:
			found.append("%s: an unknown tab, cycle or criterion" % where)
		if not _ascending(entry.tiers):
			found.append("%s: 1 to %d tiers, each at least 1 and ascending" % [where, MAX_TIERS])
		if (entry.weekly_pool or entry.always) != (entry.cycle == "weekly") or (entry.weekly_pool and entry.always):
			found.append("%s: a weekly entry is either drawn (weekly_pool) or always in the set, and only a weekly entry is" % where)
		# Spec daily-challenges DC5, DC9 (ChallengeValidator): every daily entry is in the daily pool and on the daily tab, and only one is.
		if entry.daily_pool != (entry.cycle == "daily") or (entry.tab == "daily") != (entry.cycle == "daily"):
			found.append("%s: a daily entry is in the daily pool (daily_pool) and on the daily tab, and only a daily entry is" % where)
		found.append_array(_unknown_ids(entry, content, where))
		found.append_array(_filter_problems(entry, where))
	var party := party_pool(content)
	if party.size() > MAX_LIST_ITEMS:
		found.append("catalog %s: weekly_party_pool holds at most %d classes" % [id, MAX_LIST_ITEMS])
	if expanded.any(func(entry: ChallengeCatalogEntry) -> bool: return entry.weekly_party) and party.size() < WEEKLY_PARTY_SIZE:
		found.append("catalog %s: a weekly-party entry needs a weekly_party_pool of at least %d classes" % [id, WEEKLY_PARTY_SIZE])
	for class_id in party:
		if not content.characters.has(StringName(class_id)):
			found.append("catalog %s: weekly_party_pool names unknown class %s" % [id, class_id])
	return found


## The server's per-type filter rule, list sizes, field lengths and the weekly-party cycle (ChallengeValidator.Entry/Criterion).
static func _filter_problems(entry: ChallengeCatalogEntry, where: String) -> PackedStringArray:
	var found := PackedStringArray()
	if not TAKES.has(entry.criterion):
		return found   # reported above as an unknown criterion
	var given: Array[String] = []
	if not entry.subjects.is_empty():
		given.append("subjects")
	if not entry.party_includes.is_empty() or entry.party_size > 0 or entry.weekly_party:
		given.append("party")
	if not entry.chapters.is_empty():
		given.append("chapters")
	if entry.run_structure_id != &"":
		given.append("structure")
	var takes: Array = TAKES[entry.criterion]
	for filter in given:
		if not filter in takes:
			found.append("%s: %s does not take a %s filter" % [where, entry.criterion, filter])
	if "subjects" in takes and entry.subjects.is_empty():
		found.append("%s: %s needs subjects" % [where, entry.criterion])
	if entry.party_size > 8:
		found.append("%s: party_size is 1 to 8" % where)
	if entry.weekly_party and entry.cycle != "weekly":
		found.append("%s: a weekly-party criterion is a weekly entry" % where)
	for list: Array in [entry.subjects, entry.party_includes, entry.chapters]:
		if list.size() > MAX_LIST_ITEMS:
			found.append("%s: a filter list holds at most %d ids" % [where, MAX_LIST_ITEMS])
	if entry.group.length() > 100 or String(entry.icon_key).length() > 200:
		found.append("%s: group takes at most 100 characters, icon_key 200" % where)
	return found


## Which content an entry was made for (a template's full ids), to name both sides of a clash.
static func _source(entry: ChallengeCatalogEntry) -> String:
	var ids := PackedStringArray()
	for list: Array in [entry.subjects, entry.party_includes, entry.chapters]:
		for id in list:
			ids.append(String(id))
	return ", ".join(ids) if not ids.is_empty() else "an entry of the catalog"


static func _ascending(tiers: Array[int]) -> bool:
	if tiers.is_empty() or tiers.size() > MAX_TIERS or tiers[0] < 1:
		return false
	for index in range(1, tiers.size()):
		if tiers[index] <= tiers[index - 1]:
			return false
	return true


static func _unknown_ids(entry: ChallengeCatalogEntry, content: ContentIndex, where: String) -> PackedStringArray:
	var found := PackedStringArray()
	for subject in entry.subjects:
		if entry.criterion == "stat":
			# Spec daily-challenges 3.10: a run stat the game counts (RunStats.ALL), never a free-form tag.
			if not RunStats.ALL.has(StringName(subject)):
				found.append("%s: unknown stat %s (RunStats.ALL)" % [where, subject])
			continue
		var known: bool = content.milestones.has(subject) if entry.criterion == "milestone" else \
			(content.units.has(subject) and not content.characters.has(subject))
		if not known:
			found.append("%s: unknown %s %s" % [where, "milestone" if entry.criterion == "milestone" else "enemy", subject])
	for class_id in entry.party_includes:
		if not content.characters.has(class_id):
			found.append("%s: unknown class %s" % [where, class_id])
	for chapter in entry.chapters:
		if not content.chapters.has(chapter):
			found.append("%s: unknown chapter %s" % [where, chapter])
	if entry.run_structure_id != &"" and not content.runs.has(entry.run_structure_id):
		found.append("%s: unknown run structure %s" % [where, entry.run_structure_id])
	return found
