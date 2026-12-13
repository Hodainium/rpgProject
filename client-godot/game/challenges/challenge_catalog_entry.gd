## Spec challenges 3.3 (slice 4j): one challenge of the catalog, the fields of the server's `ChallengeEntry` and its
## `ChallengeCriterion` (ids only, never rules) plus the name the client shows. A template's `entry` is the pattern its
## expansion copies.
@tool
class_name ChallengeCatalogEntry
extends Resource

## Spec daily-challenges DC9: "daily" first, as the screen's tabs.
const TABS: Array[String] = ["daily", "weekly", "kills", "bosses", "completions"]
const CYCLES: Array[String] = ["once", "weekly", "daily"]
const TYPES: Array[String] = ["kill", "run_won", "floor_reached", "milestone", "run_ended", "clears", "stat"]

@export var id: StringName
@export var display_name: String = ""
@export_enum("daily", "weekly", "kills", "bosses", "completions") var tab: String = "completions"
@export_enum("once", "weekly", "daily") var cycle: String = "once"
@export_group("Criterion")
@export_enum("kill", "run_won", "floor_reached", "milestone", "run_ended", "clears", "stat") var criterion: String = "run_won"
## kill: enemy ids; milestone: milestone ids (any of); stat: run stat tags (RunStats.ALL, any of, summed).
@export var subjects: Array[StringName] = []
## run_won: every one of these classes is in the winning party.
@export var party_includes: Array[StringName] = []
## run_won: exactly this many in the party (0: any).
@export_range(0, 4) var party_size: int = 0
## run_won / floor_reached: the route went through all of these chapters.
@export var chapters: Array[StringName] = []
## run_won / floor_reached / run_ended: the run structure (empty: any).
@export var run_structure_id: StringName
## run_won: exactly this week's drawn party.
@export var weekly_party: bool = false
@export_group("Tiers and reward")
## Ascending thresholds; [1] for a one-shot.
@export var tiers: Array[int] = [1]
@export var reward_rule: StringName = &"standard"
@export_group("Screen")
## The section header on the screen.
@export var group: String = ""
@export var icon_key: String = ""
## Weekly: one of the pool the week's set is drawn from.
@export var weekly_pool: bool = false
## Weekly: in every week's set.
@export var always: bool = false
## Spec daily-challenges DC5: daily, one of the pool the day's set is drawn from (every daily entry is).
@export var daily_pool: bool = false


## The server's `ChallengeEntry` JSON (null and default fields left out, as the C# record writes them). Lists sorted as String.
func to_wire() -> Dictionary:
	var crit := {"type": criterion}
	if not subjects.is_empty():
		crit["subjects"] = ChallengeCatalogEntry.sorted_names(subjects)
	if not party_includes.is_empty():
		crit["partyIncludes"] = ChallengeCatalogEntry.sorted_names(party_includes)
	if party_size > 0:
		crit["partySize"] = party_size
	if not chapters.is_empty():
		crit["chapters"] = ChallengeCatalogEntry.sorted_names(chapters)
	if run_structure_id != &"":
		crit["runStructureId"] = String(run_structure_id)
	if weekly_party:
		crit["weeklyParty"] = true
	var wire := {"id": String(id), "tab": tab, "cycle": cycle, "criterion": crit, "tiers": tiers.duplicate(),
		"rewardRule": String(reward_rule)}
	if group != "":
		wire["group"] = group
	if icon_key != "":
		wire["iconKey"] = icon_key
	if weekly_pool:
		wire["weeklyPool"] = true
	if always:
		wire["always"] = true
	if daily_pool:
		wire["dailyPool"] = true
	return wire


## Ids as Strings in String order (never a StringName sort, root CLAUDE.md / client CLAUDE.md 3).
static func sorted_names(names: Array) -> Array[String]:
	var out: Array[String] = []
	for name in names:
		out.append(String(name))
	out.sort()
	return out
