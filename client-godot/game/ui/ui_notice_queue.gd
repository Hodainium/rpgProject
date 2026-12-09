## Spec player-inbox 3.8 (a shared component; Isaac's unlock pop-ups): a queue of modal notices on the Modal layer, shown one at
## a time, oldest first. "1 of N" top right, OK, and "OK to all (n)" while more than `ok_all_after` wait. Each notice is a small
## content scene (`content` in the payload, filled with `set_item(item, ctx)`); the queue knows nothing of inboxes or
## challenges: it emits the items the player acknowledged and closes itself when none are left.
## Your look scene uses this script and names its nodes %Count, %Body, %Ok and %OkAll (%OkAll and %Count may be missing).
## Payload: {items: Array, content: PackedScene, ok?, ok_all?, count?}. More can arrive while it is open: add().
class_name UINoticeQueue
extends UIScreen

## The player acknowledged these items (one with OK, every waiting one with OK to all).
signal acknowledged(items: Array)
## The queue is empty and closing.
signal finished

@export var ok_text: String = "OK"
@export var ok_all_text: String = "OK to all (%d)"
@export var count_text: String = "%d of %d"
## "OK to all" shows while more notices than this wait.
@export var ok_all_after: int = 3

var _items: Array = []
var _shown_index: int = 0  # how many were acknowledged before the one on screen (for "k of N")
var _content: PackedScene
var _body: Node


func on_pushed(payload: Dictionary) -> void:
	_content = payload.get("content")
	ok_text = str(payload.get("ok", ok_text))
	ok_all_text = str(payload.get("ok_all", ok_all_text))
	count_text = str(payload.get("count", count_text))
	%Ok.pressed.connect(acknowledge_one)
	var all := get_node_or_null("%OkAll") as Button
	if all != null:
		all.pressed.connect(acknowledge_all)
	add(payload.get("items", []))


## Queues more notices (shown after the ones already waiting).
func add(items: Array) -> void:
	_items.append_array(items)
	_show()


## The notices still waiting, the one on screen first.
func waiting() -> Array:
	return _items.duplicate()


## OK: the notice on screen is acknowledged; the next one shows, or the queue closes.
func acknowledge_one() -> void:
	if _items.is_empty():
		return
	var item: Variant = _items.pop_front()
	_shown_index += 1
	acknowledged.emit([item])
	_show()


## OK to all: every waiting notice is acknowledged at once.
func acknowledge_all() -> void:
	if _items.is_empty():
		return
	var items := _items.duplicate()
	_items.clear()
	_shown_index += items.size()
	acknowledged.emit(items)
	_show()


## Back does not dismiss a notice: it must be acknowledged.
func handles_back() -> bool:
	return true


func _show() -> void:
	if _items.is_empty():
		finished.emit()
		if ctx != null and ctx.ui != null:
			ctx.ui.remove(self)
		else:
			queue_free()
		return
	var total := _shown_index + _items.size()
	var count := get_node_or_null("%Count") as Label
	if count != null:
		count.text = count_text % [_shown_index + 1, total]
		count.visible = total > 1
	%Ok.text = ok_text
	var all := get_node_or_null("%OkAll") as Button
	if all != null:
		all.text = ok_all_text % _items.size()
		all.visible = _items.size() > ok_all_after
	if _body == null and _content != null:
		_body = _content.instantiate()
		%Body.add_child(_body)
	if _body != null and _body.has_method("set_item"):
		_body.set_item(_items[0], ctx)
	UIScreen._focus_later.call_deferred(%Ok)
