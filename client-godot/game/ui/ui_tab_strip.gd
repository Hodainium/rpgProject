## Spec challenges 3.10 (slice 4j Part B, a shared component; CommonUI's tab list): one toggle button per tab, each bound to a
## page (a Control shown while its tab is selected, the others hidden). Previous / next with `prev_key` / `next_key` (Q / E)
## and the gamepad's shoulder buttons (LB / RB), wrapping, while the screen it sits in is active and no modal covers it.
## `set_tabs` keeps the selected tab when it is still there (the selection is remembered across refreshes); a tab's text
## carries its count when it has one ("Kills (2)", styled as the main menu's "Open packs (n)").
class_name UITabStrip
extends HBoxContainer

signal tab_selected(id: String)

@export var prev_key: Key = KEY_Q
@export var next_key: Key = KEY_E
@export var prev_button: JoyButton = JOY_BUTTON_LEFT_SHOULDER
@export var next_button: JoyButton = JOY_BUTTON_RIGHT_SHOULDER
@export var tab_variation: StringName = &"Toggle"
@export var count_text: String = "%s (%d)"
## Small key hints at both ends ("Q", "E"); empty: none.
@export var prev_hint: String = "Q"
@export var next_hint: String = "E"
@export var hint_variation: StringName = &"Caption"

var selected: String = ""
var _tabs: Array[Dictionary] = []   # {id, text, page, count}
var _buttons: Dictionary = {}       # id → Button
var _group := ButtonGroup.new()


## `tabs`: [{id, text, page (a Control or null), count (optional)}], in order. Keeps the selection when its id is still there,
## else selects the first tab.
func set_tabs(tabs: Array) -> void:
	for child in get_children():
		remove_child(child)
		child.queue_free()
	_tabs.clear()
	_buttons.clear()
	if prev_hint != "":
		add_child(_hint(prev_hint))
	for tab in tabs:
		var item := {"id": str(tab["id"]), "text": str(tab.get("text", tab["id"])), "page": tab.get("page"),
			"count": int(tab.get("count", 0))}
		_tabs.append(item)
		var button := Button.new()
		button.name = "Tab_" + item["id"]
		button.toggle_mode = true
		button.button_group = _group
		button.theme_type_variation = tab_variation
		button.focus_mode = Control.FOCUS_ALL
		var id: String = item["id"]
		# toggled, not pressed: a click emits both, and a toggle set in code (the console's `ui press`) only toggled.
		button.toggled.connect(func(on: bool) -> void:
			if on:
				select(id))
		add_child(button)
		_buttons[item["id"]] = button
	if next_hint != "":
		add_child(_hint(next_hint))
	_redraw_texts()
	var keep: String = selected if _buttons.has(selected) else (str(_tabs[0]["id"]) if not _tabs.is_empty() else "")
	if keep == selected and keep != "":
		selected = ""
		select(keep, false)   # the same tab: its new button and page, no tab_selected
	elif keep != "":
		select(keep)


## Selects `id`: its button pressed, its page shown, the others hidden. Emits tab_selected when it changed (and `notify`).
func select(id: String, notify: bool = true) -> void:
	if not _buttons.has(id):
		return
	var changed := id != selected and notify
	selected = id
	# Focus inside a page about to hide (a gamepad on a row) would be dropped: hand it to the selected tab's button.
	var focused := get_viewport().gui_get_focus_owner() if is_inside_tree() else null
	for tab in _tabs:
		var on: bool = tab["id"] == id
		(_buttons[tab["id"]] as Button).set_pressed_no_signal(on)
		var page: Variant = tab["page"]
		if page is Control and is_instance_valid(page):
			if not on and focused != null and (page == focused or page.is_ancestor_of(focused)):
				(_buttons[id] as Button).grab_focus()
			page.visible = on
	if changed:
		tab_selected.emit(id)


## The previous (-1) or next (+1) tab, wrapping.
func step(delta: int) -> void:
	if _tabs.is_empty():
		return
	var index := 0
	for i in _tabs.size():
		if _tabs[i]["id"] == selected:
			index = i
	select(_tabs[posmod(index + delta, _tabs.size())]["id"])


## A tab's count (0: no count shown).
func set_count(id: String, count: int) -> void:
	for tab in _tabs:
		if tab["id"] == id:
			tab["count"] = count
	_redraw_texts()


func button(id: String) -> Button:
	return _buttons.get(id)


func _unhandled_input(event: InputEvent) -> void:
	if not is_visible_in_tree() or _tabs.size() < 2 or not _listening():
		return
	var delta := 0
	# keycode (the key's label, which the Q/E hints print), and never with a modifier held (Ctrl+E is someone else's).
	if event is InputEventKey and event.pressed and not event.echo \
			and not (event.ctrl_pressed or event.alt_pressed or event.meta_pressed or event.shift_pressed):
		delta = -1 if event.keycode == prev_key else 1 if event.keycode == next_key else 0
	elif event is InputEventJoypadButton and event.pressed:
		delta = -1 if event.button_index == prev_button else 1 if event.button_index == next_button else 0
	if delta != 0:
		step(delta)
		get_viewport().set_input_as_handled()


## Only while the screen it sits in is active and nothing covers it on the Modal layer.
func _listening() -> bool:
	var node: Node = get_parent()
	while node != null and not node is UIScreen:
		node = node.get_parent()
	if node == null:
		return true
	var screen := node as UIScreen
	if not screen.active:
		return false
	return screen.ctx == null or screen.ctx.ui == null or screen.ctx.ui.top(&"UI.Layer.Modal") == null \
		or screen.ctx.ui.top(&"UI.Layer.Modal") == screen


func _redraw_texts() -> void:
	for tab in _tabs:
		var button_node: Button = _buttons[tab["id"]]
		button_node.text = count_text % [tab["text"], tab["count"]] if int(tab["count"]) > 0 else tab["text"]
		button_node.set_meta("ui_text", tab["text"])   # the console's `ui press <text>` finds a tab by its name, count or not


func _hint(text: String) -> Label:
	var label := Label.new()
	label.text = text
	label.theme_type_variation = hint_variation
	label.size_flags_vertical = Control.SIZE_SHRINK_CENTER
	return label


## {tabs: [{id, text, pressed}], selected}: for the tests and the console.
func shown() -> Dictionary:
	return {"selected": selected, "tabs": _tabs.map(func(tab: Dictionary) -> Dictionary:
		return {"id": tab["id"], "text": (_buttons[tab["id"]] as Button).text, "pressed": (_buttons[tab["id"]] as Button).button_pressed})}
