## Spec player-inbox I9, 2.4: the main menu's inbox reads. While the menu is active in server mode it reads the summary at once
## and every `poll_seconds`, after `idle_after_seconds` on the menu only every `idle_poll_seconds` (spec read-optimization RS18). It
## reports the mail count (`summary_changed`: the Inbox button). The summary holds counts and a version; the prompts themselves are
## loaded only when some wait and the version is not the one they were loaded for (RS17). It shows those not yet
## acknowledged through a UINoticeQueue on the Modal layer (never over another modal). OK acknowledges at the version shown
## (ServerLink retries the ack in the background). Prompts never block: a failed read shows nothing and is tried at the next poll.
## Hosted by the main menu (a child node: it stops when the menu leaves). Presentation flow only: never in a hash.
class_name InboxPrompts
extends Node

## A summary arrived ({mailWaiting, promptsWaiting, version}), or {} when there is none (local mode, offline, the Inbox down).
signal summary_changed(summary: Dictionary)

@export var poll_seconds: float = 15.0
## After this long on the menu the poll slows down to idle_poll_seconds; coming back to the menu starts again at poll_seconds.
@export var idle_after_seconds: float = 120.0
@export var idle_poll_seconds: float = 60.0
## The queue's look (root UINoticeQueue) and the content scene of one prompt (`set_item`).
@export var notice_scene: PackedScene
@export var prompt_scene: PackedScene
## The prompt's words (spec I6): screen texts are exports (client-godot/CLAUDE.md section 6).
@export var weekly_headline_text: String = InboxWords.WEEKLY_HEADLINE
## Spec daily-challenges DC8: a daily challenge's prompt.
@export var daily_headline_text: String = InboxWords.DAILY_HEADLINE
@export var headline_text: String = InboxWords.HEADLINE
@export var defeat_text: String = InboxWords.DEFEAT
## Spec read-optimization RS24: a reward paid to one character ("Defeat The Lich with Vlad").
@export var with_text: String = InboxWords.WITH
@export var tier_text: String = InboxWords.TIER

var ctx: UIContext
var link: ServerLink
## The last summary read ({} when none).
var last_summary: Dictionary = {}
var _timer: Timer
var _on_menu_seconds: float = 0.0  # counted by the timer's ticks since the menu became active
var _prompts: Array = []  # the prompts last loaded; those that cannot show yet (another modal is open) wait here
var _loaded_version: int = -1  # the summary version _prompts was loaded for; -1: load them at the next poll
var _generation: int = 0
var _queue: UINoticeQueue
var _polling: int = -1  # the generation whose summary read is on its way: a timer tick of that generation waits for it (review fix)


func _ready() -> void:
	_timer = Timer.new()
	_timer.one_shot = false
	_timer.timeout.connect(_tick)
	add_child(_timer)


## The menu became active: read now, then every poll_seconds (every idle_poll_seconds later). `server` null (local mode) shows nothing.
func start(context: UIContext, server: ServerLink) -> void:
	ctx = context
	link = server
	_generation += 1
	_on_menu_seconds = 0.0
	_prompts = []
	_loaded_version = -1
	if link == null:
		_timer.stop()
		_set_summary({})
		return
	_timer.start(poll_seconds)
	poll()


## The menu left: no more reads (an answer still on its way is dropped).
func stop() -> void:
	_generation += 1
	if _timer != null:
		_timer.stop()


func _tick() -> void:
	_on_menu_seconds += _timer.wait_time
	if _on_menu_seconds >= idle_after_seconds and _timer.wait_time != idle_poll_seconds:
		_timer.start(idle_poll_seconds)
	poll()


## One summary read, and the prompts when they changed; shows the new ones. Returns the summary ({} when none).
func poll() -> Dictionary:
	if link == null or not is_instance_valid(link) or link.needs_sign_in:
		_set_summary({})
		return {}
	var generation := _generation
	if _polling == generation:
		return last_summary
	_polling = generation
	var fresh := await _read(generation)
	if _polling == generation:
		_polling = -1
	if generation != _generation or not is_inside_tree():
		return {}   # the menu left (or came back) meanwhile
	if fresh:
		_show_prompts()   # never from an old load: a prompt dismissed while the Inbox is down would open again (review fix)
	return last_summary


## Reads the summary and, when needed, the prompts. True when _prompts is what the server has now; false when a read failed (the
## menu keeps what it shows and the next poll tries again) or the menu left meanwhile (the answer is dropped).
func _read(generation: int) -> bool:
	var answer: Dictionary = await link.get_inbox_summary()
	if generation != _generation or not is_inside_tree():
		return false
	if not answer["ok"] or not answer["data"] is Dictionary:
		return false
	_set_summary(answer["data"])
	if int(last_summary.get("promptsWaiting", 0)) <= 0:
		_prompts = []
		_loaded_version = -1
		return true
	var version := int(last_summary.get("version", 0))
	if version == _loaded_version:
		return true
	var loaded: Dictionary = await link.get_inbox_prompts()
	if generation != _generation or not is_inside_tree():
		return false
	if not loaded["ok"] or not loaded["data"] is Dictionary:
		return false
	_prompts = loaded["data"].get("prompts", [])
	_loaded_version = version   # the summary's: a change since then raised it, so the next poll loads again
	return true


## The queue on screen (in the tree and on top), or null.
func queue() -> UINoticeQueue:
	if _queue == null or not is_instance_valid(_queue) or _queue.is_queued_for_deletion() or not _queue.is_inside_tree():
		return null
	return _queue


## The words a notice uses (the exports above).
func words() -> Dictionary:
	return {"weekly": weekly_headline_text, "daily": daily_headline_text, "headline": headline_text, "defeat": defeat_text,
		"with": with_text, "tier": tier_text}


func _set_summary(summary: Dictionary) -> void:
	last_summary = summary
	summary_changed.emit(summary)


func _show_prompts() -> void:
	if _prompts.is_empty() or ctx == null or ctx.ui == null or notice_scene == null:
		return
	var content: ContentIndex = ctx.main.content if ctx.main != null else null
	var queued := {}
	if queue() != null:
		for item: Dictionary in _queue.waiting():
			queued[int(item["id"])] = true
	var notices: Array = []
	for prompt: Dictionary in link.unacknowledged(_prompts):
		if not queued.has(int(prompt["id"])):
			notices.append(InboxWords.notice(prompt, content, words()))
	if notices.is_empty():
		return
	if queue() != null:
		if ctx.ui.top(&"UI.Layer.Modal") == _queue:
			_queue.add(notices)   # never while another modal covers it: the next poll adds them (review fix)
		return
	if ctx.ui.top(&"UI.Layer.Modal") != null:
		return   # never over another modal: the next poll tries again
	_queue = ctx.ui.push(&"UI.Layer.Modal", notice_scene, {"items": notices, "content": prompt_scene}) as UINoticeQueue
	if _queue != null:
		_queue.acknowledged.connect(_acknowledged)


func _acknowledged(items: Array) -> void:
	if link == null or not is_instance_valid(link):
		return
	await link.ack_inbox_prompts(items)   # remembered at once, retried in the background
	_loaded_version = -1   # stored or not: the next poll loads what still waits
