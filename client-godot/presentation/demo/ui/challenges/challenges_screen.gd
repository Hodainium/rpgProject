## Spec challenges 2.4, 3.10 (slice 4j Part B): the Challenges screen, as the approved demo, on the shared parts: the menu frame
## (Back top left, the description window on top: hover previews a challenge), a header with the week's countdown and the gems,
## a UITabStrip (Daily · Weekly · Kills · Bosses · Completions, Daily open by default (spec daily-challenges DC9), Q / E and
## LB / RB) bound to one page per tab, each
## page a UIList of sections (the catalog's groups) of ChallengeRows. One read of GET /api/v1/challenges per visit (behind the
## connecting pop-up, as the Inbox); the names come from content (ChallengeView). No NEW mark (user, 2026-12-10: the Inbox's
## prompts announce each tier). Down: "Challenges are unavailable right now."
extends DemoMenuFrame

@export var title_text: String = "Challenges"
@export var loading_text: String = "Opening challenges…"
@export var unavailable_text: String = "Challenges are unavailable right now."
@export var offline_text: String = "You must be online to see challenges."
@export var empty_text: String = "No challenges here yet."
@export var gems_text: String = "%d"
@export var tab_texts: Dictionary = {"daily": "Daily", "weekly": "Weekly", "kills": "Kills", "bosses": "Bosses",
	"completions": "Completions"}
@export var reward_text: String = "%d gems per tier"
@export var done_text: String = "Completed"
## The rows' words (ChallengeView.WORDS keys); a key left out keeps the default.
@export var words: Dictionary = {}
## How often the day's and the week's countdowns are redrawn while the screen is open.
@export var countdown_seconds: float = 30.0

const WAIT_KEY: StringName = &"challenges.screen"

## After each refresh has shown its answer (the console and the tests wait on it).
signal loaded

var loading: bool = false
var response: Dictionary = {}
var _owned: Dictionary = {}
var _generation: int = 0
var _timer: Timer
var _refreshed_for_end: float = 0.0   # the day or week end the countdown already re-read for
var _pages: Dictionary = {}   # tab → the page's sections UIList


func bind(_context: UIContext) -> void:
	%Title.text = title_text
	_pages = {"daily": %DailyList, "weekly": %WeeklyList, "kills": %KillsList, "bosses": %BossesList,
		"completions": %CompletionsList}
	var pages := {"daily": %Daily, "weekly": %Weekly, "kills": %Kills, "bosses": %Bosses, "completions": %Completions}
	var tabs: Array = []
	for tab in ChallengeView.TABS:
		tabs.append({"id": tab, "text": str(tab_texts.get(tab, tab)), "page": pages[tab]})
	%Tabs.set_tabs(tabs)   # Daily first: selected
	%Tabs.tab_selected.connect(func(_id: String) -> void:
		describe({})   # the hovered row was on the page just hidden
		_show_week()   # the Daily tab shows the day's countdown, the others the week's
		_say_empty())
	_timer = Timer.new()
	_timer.timeout.connect(_tick)
	add_child(_timer)


func on_activated() -> void:
	_timer.start(countdown_seconds)
	refresh()


func on_deactivated() -> void:
	_timer.stop()
	_end_wait()


func refresh() -> void:
	if ctx == null:
		return
	_generation += 1
	var generation := _generation
	var link: ServerLink = ctx.main.server
	if link == null:
		_show({}, offline_text)
		_finish_loading()
		return
	loading = true
	link.begin_wait(WAIT_KEY, loading_text)
	var answer: Dictionary = await link.get_challenges()
	if not _current(generation):
		return
	if not answer["ok"] or not answer["data"] is Dictionary:
		_end_wait()
		_show({}, unavailable_text)
		_finish_loading()
		return
	var data: Dictionary = answer["data"]
	_owned = {}
	if _has_week_party(data):
		var collection: Dictionary = await link.get_collection()
		if not _current(generation):
			return
		if collection["ok"] and collection["data"] is Dictionary:
			_owned = ClassPickModel.ownership(data.get("weekParty", []), CardCatalog.core_ids(ctx.main.content),
				collection["data"], true)
	var wallet: Dictionary = await link.get_wallet()
	if not _current(generation):
		return
	_end_wait()
	_set_gems(int(wallet["data"].get("gems", -1)) if wallet["ok"] and wallet["data"] is Dictionary else -1)
	_show(data, "")
	_finish_loading()


## Draws `data` (a ChallengesResponse; {} shows only `message`).
func _show(data: Dictionary, message: String) -> void:
	response = data
	describe({})
	var content: ContentIndex = ctx.main.content if ctx != null and ctx.main != null else null
	for tab in ChallengeView.TABS:
		var rows := ChallengeView.rows(data, tab, content, _owned, _words())
		for row in rows:
			row["hover"] = _preview.bind(row.duplicate())   # a copy: the row never holds a Callable that holds the row
		(_pages[tab] as UIList).set_items(ChallengeView.sections(rows, content))
	_show_week()
	if data.is_empty():
		_set_gems(-1)
	_say(message)
	if message == "":
		_say_empty()


## The countdown's tick: once the day (the first to end) or the week has ended, read the new set; until then, redraw the line.
## Once per ended day or week: a server whose day has not turned yet (or a fast local clock) answers the same day again, and
## the screen then only redraws its line until the next open.
func _tick() -> void:
	var ends := ChallengeView.instant(str(response.get("weekEndsAt", "")))
	var day_ends := ChallengeView.instant(str(response.get("dayEndsAt", ""))) if response.get("dayEndsAt") is String else 0.0
	if day_ends > 0.0 and (ends <= 0.0 or day_ends < ends):
		ends = day_ends
	if not loading and ends > 0.0 and ends != _refreshed_for_end and Time.get_unix_time_from_system() >= ends:
		_refreshed_for_end = ends
		refresh()
	else:
		_show_week()


func _show_week() -> void:
	var daily: bool = %Tabs.selected == "daily"
	%Week.visible = not daily and not response.is_empty() and str(response.get("weekKey", "")) != ""
	if %Week.visible:
		%WeekLine.text = ChallengeView.week_line(response, Time.get_unix_time_from_system(), _words())
	var day_line := ChallengeView.day_line(response, Time.get_unix_time_from_system(), _words()) if daily else ""
	%Day.visible = day_line != ""
	if %Day.visible:
		%DayLine.text = day_line


func _preview(row: Dictionary) -> void:
	var reward := int(row.get("reward", 0))
	describe({"name": str(row.get("title", "")),
		"kind": str(row.get("tier", "")) if str(row.get("tier", "")) != "" else str(tab_texts.get(row.get("tab", ""), "")),
		"text": str(row.get("subtitle", "")),
		"extra": done_text if row.get("complete", false) else reward_text % reward if reward > 0 else ""})


static func _has_week_party(data: Dictionary) -> bool:
	for progress in data.get("weekly", []):
		if progress is Dictionary and progress.get("entry") is Dictionary \
				and progress["entry"].get("criterion") is Dictionary \
				and bool(progress["entry"]["criterion"].get("weeklyParty", false)):
			return true
	return false


func _words() -> Dictionary:
	return words


func _set_gems(gems: int) -> void:
	%Gems.visible = gems >= 0
	if gems >= 0:
		%GemsLabel.text = gems_text % gems


## The empty line under the tabs when the open tab has no rows (and nothing else is said).
func _say_empty() -> void:
	if response.is_empty():
		return
	var tab: String = %Tabs.selected
	_say(empty_text if _pages.has(tab) and (_pages[tab] as UIList).get_child_count() == 0 else "")


func _say(text: String) -> void:
	%Message.text = text
	%Message.visible = text != ""


func _end_wait() -> void:
	if ctx != null and ctx.main.server != null:
		ctx.main.server.end_wait(WAIT_KEY)


func _finish_loading() -> void:
	loading = false
	loaded.emit()


func _current(generation: int) -> bool:
	return generation == _generation and is_instance_valid(self) and is_inside_tree()


## The screen as shown: {tab, tabs, week, day, gems, message, sections: [{header, rows: [ChallengeRow.shown()]}]} of the open tab
## (or of `tab`): the console and the tests.
func shown(tab: String = "") -> Dictionary:
	var which: String = tab if tab != "" else %Tabs.selected
	var sections: Array = []
	if _pages.has(which):
		for section in (_pages[which] as UIList).get_children():
			if section.is_queued_for_deletion():
				continue
			sections.append({"header": section.get_node("%Header").text,
				"rows": section.rows().map(func(row: Node) -> Dictionary: return row.shown())})
	return {"tab": which, "tabs": %Tabs.shown()["tabs"], "week": %WeekLine.text if %Week.visible else "",
		"day": %DayLine.text if %Day.visible else "",
		"gems": %GemsLabel.text if %Gems.visible else "", "message": %Message.text if %Message.visible else "",
		"sections": sections}
