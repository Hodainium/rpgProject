## Main menu (Menu layer while UI.State.Menu; spec main-menu): Continue (with a Local / Synced tag and the run it
## continues), New run (the class pick, pushed on top; Back returns), Settings and Quit, and the mode line.
## Continue asks the server (server mode) or reads the local save; nothing resumes without a click.
extends UIScreen

@export var checking_text: String = "Checking the server…"
## Why Continue is greyed; "" shows nothing (no run: the greyed Continue says enough, user 2026-11-18).
@export var reason_texts: Dictionary = {
	"none": "",
	"unreachable": "Can't reach the server",
	"verifying": "The run is being verified",
	"unreadable": "The saved run couldn't be read",
}
@export var older_suffix: String = " (older version)"
@export var local_tag: String = "Local"
@export var synced_tag: String = "Synced"
@export var local_confirm: String = "This is a local save, played offline and not synced with the server. Continue it?"
@export var synced_confirm: String = "This run is synced with the server as %s. Continue it?"
## The server can't be reached but the server-mode save can be played (like Steam Cloud offline).
@export var offline_tag: String = "Not synced"
@export var offline_confirm: String = "This run hasn't been synced with the server. You can play it offline, but if the server has a newer copy of it, this save will be discarded once you're back online. Continue it?"
@export var local_tag_color: Color = Color(0.85, 0.7, 0.3)
@export var synced_tag_color: Color = Color(0.25, 1.0, 0.35)
@export var offline_color: Color = Color(1.0, 0.8, 0.25)
## Spec card-ui 1.7: the Open packs button, with the unopened count when the account has some.
@export var open_packs_text: String = "Open packs"
@export var open_packs_count_text: String = "Open packs (%d)"
## Spec player-inbox I10: the Inbox button, with the count of mail unread or unclaimed (styled exactly like Open packs).
@export var inbox_text: String = "Inbox"
@export var inbox_count_text: String = "Inbox (%d)"
## Card-ui playtest (2026-11-18): only in local mode with a server in the Settings; links it again behind the connecting
## pop-up (whose Go offline returns here).
@export var go_online_text: String = "Go online"
## Spec player-auth 2.1: the same button while the linked server waits for the player to sign in; it opens this screen, which
## also opens by itself when the link asks.
@export var sign_in_text: String = "Sign in"
@export var sign_in_scene: PackedScene = preload("res://presentation/demo/ui/sign_in.tscn")

var _server: ServerLink
var _info: Dictionary = {}
var _generation: int = 0
var _unopened_generation: int = 0


func bind(context: UIContext) -> void:
	%Continue.pressed.connect(_continue)
	%Quit.pressed.connect(func(): context.main.get_tree().quit())
	%DeleteSave.pressed.connect(func():
		context.main.delete_local_save()
		refresh())
	%GoOnline.text = go_online_text
	%GoOnline.pressed.connect(_go_online)
	# Spec run-completion R6: a run that ended and is not final is completed first (the warning), never abandoned by a new one.
	%NewRun.before_open = func() -> bool: return not await context.main.offer_pending_completion()
	context.main.server_changed.connect(_watch)
	context.main.mode_changed.connect(_mode_changed)
	%InboxPrompts.summary_changed.connect(_show_inbox)
	_watch(context.main.server)


func _watch(link: ServerLink) -> void:
	if _server != null and is_instance_valid(_server) and _server.connection_changed.is_connected(_connection_changed):
		_server.connection_changed.disconnect(_connection_changed)
	_server = link
	if _server != null:
		_server.connection_changed.connect(_connection_changed)
	if active:
		refresh()
		_show_unopened()
		%InboxPrompts.start(ctx, _server)


func _mode_changed(_mode: String) -> void:
	if active:
		refresh()


func _connection_changed() -> void:
	if active:
		refresh()


func on_activated() -> void:
	%Error.text = ""
	refresh()
	_show_unopened()
	%InboxPrompts.start(ctx, _server)   # spec player-inbox I9: now, then polled while the menu stays active (InboxPrompts sets how often)


func on_deactivated() -> void:
	%InboxPrompts.stop()


## Spec player-inbox I10: "Inbox (n)" while n mail are unread or unclaimed, else "Inbox" (as Open packs; no colour, no badge).
func _show_inbox(summary: Dictionary) -> void:
	var waiting := int(summary.get("mailWaiting", 0))
	%Inbox.text = inbox_count_text % waiting if waiting > 0 else inbox_text


func refresh() -> void:
	if ctx == null:
		return
	_generation += 1
	var generation := _generation
	%ModeLine.text = ctx.main.mode_line()
	%GoOnline.visible = ctx.main.can_go_online() or _needs_sign_in()
	%GoOnline.text = sign_in_text if _needs_sign_in() else go_online_text
	if _server != null and is_instance_valid(_server):
		%ModeLine.add_theme_color_override(&"font_color", synced_tag_color if _server.connected() else offline_color)
	else:
		%ModeLine.remove_theme_color_override(&"font_color")
	%DeleteSave.hide()
	if ctx.main.server != null:
		_show({"enabled": false, "reason": "", "tag": "", "subtitle": checking_text, "older": false})
	var info: Dictionary = await ctx.main.can_continue()
	if generation != _generation or not is_instance_valid(self):
		return  # a newer refresh is on its way
	_show(info)
	if info["reason"] == "unreadable":
		%Error.text = reason_texts["unreadable"]


## Spec card-ui 1.7: the Open packs button carries the account's unopened count (server mode only). Asked once per activation,
## never from a connection change: a failed fetch changes the connection, which would ask again, forever.
func _show_unopened() -> void:
	_unopened_generation += 1
	var generation := _unopened_generation
	%OpenPacks.text = open_packs_text
	if _server == null or not is_instance_valid(_server):
		return
	var answer: Dictionary = await _server.get_unopened_packs()
	if generation != _unopened_generation or not is_instance_valid(self) or not is_inside_tree() or not answer["ok"]:
		return
	var unopened := int(answer["data"]["count"])
	if unopened > 0:
		%OpenPacks.text = open_packs_count_text % unopened


func _needs_sign_in() -> bool:
	return ctx.main.server != null and ctx.main.server.needs_sign_in


## Spec player-auth 2.1: the Sign in button. The screen also opens by itself when the link asks (connecting_popup listens: it
## lives through runs, this menu does not).
func _open_sign_in(reason: String = "") -> void:
	if ctx == null or ctx.ui == null:
		return
	var top: UIScreen = ctx.ui.top(&"UI.Layer.Menu")
	if top != null and top.source_scene == sign_in_scene:
		return
	ctx.ui.push(&"UI.Layer.Menu", sign_in_scene, {"reason": reason})


func _go_online() -> void:
	if _needs_sign_in():
		_open_sign_in()
		return
	%Error.text = ""
	var error: String = await ctx.main.go_online()
	if not is_instance_valid(self) or error == GameMain.GO_ONLINE_STOPPED:
		return
	%Error.text = error
	refresh()


func _show(info: Dictionary) -> void:
	_info = info
	%Continue.disabled = not info["enabled"]
	%Tag.visible = info["enabled"]
	%Tag.text = (synced_tag if info["tag"] == "Synced" else offline_tag if info["tag"] == "Offline" else local_tag).to_upper()
	%Tag.add_theme_color_override(&"font_color", synced_tag_color if info["tag"] == "Synced" else \
		offline_color if info["tag"] == "Offline" else local_tag_color)
	if info["enabled"]:
		%ContinueInfo.text = info["subtitle"] + (older_suffix if info["older"] else "")
	else:
		%ContinueInfo.text = info["subtitle"] if info["subtitle"] != "" else str(reason_texts.get(info["reason"], ""))
	%ContinueInfo.visible = %ContinueInfo.text != ""  # no empty gap under Continue


func _continue() -> void:
	if not _info.get("enabled", false):
		return
	if _info.get("completion", false):
		# Spec run-completion R7: a run that ended and is not final goes straight to its end wait (no question to ask).
		%Error.text = ctx.main.continue_completion()
		return
	var tag: String = _info["tag"]
	var local: bool = tag == "Local"
	var text: String = local_confirm if local else offline_confirm if tag == "Offline" \
		else synced_confirm % (ctx.main.server.player if ctx.main.server != null else "")
	if not await ctx.ui.confirm(text):
		return
	var error: String
	if local:
		error = ctx.main.continue_local_run()
	elif tag == "Offline":
		error = ctx.main.continue_server_offline()
	else:
		error = await ctx.main.resume_server_run()
	if not is_instance_valid(self):
		return
	%Error.text = error
	%DeleteSave.visible = error != "" and local
