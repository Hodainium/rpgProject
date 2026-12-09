## Spec player-inbox 3.8: one mail in the mailbox list (the entry scene of its UIList, the list-entry contract of ff7-ui 2.12):
## the sender tile, the title (ellipsized), the sender and age, the gems as a RewardTile, and a dot while it is unread or
## unclaimed. Item keys: "mail" (an InboxMailDto as a Dictionary), "age" (the text), "selected", "action", "hover" (Callables).
## Hover previews (the description window), click selects (the message view): the screen's callables.
extends Button

@export var meta_text: String = "%s · %s"

var mail: Dictionary = {}
var _action: Callable
var _hover: Callable


func _ready() -> void:
	pressed.connect(func():
		if _action.is_valid():
			_action.call())
	mouse_entered.connect(_on_hover)
	focus_entered.connect(_on_hover)


func set_item(item: Dictionary, _ctx: UIContext) -> void:
	mail = item.get("mail", {})
	_action = item.get("action", Callable())
	_hover = item.get("hover", Callable())
	%Title.text = str(mail.get("title", ""))
	%Meta.text = meta_text % [str(mail.get("sender", "")), str(item.get("age", ""))]
	var gems := int(mail.get("gems", 0))
	%Reward.visible = gems > 0
	if gems > 0:
		%Reward.set_item({"currency": "gems", "amount": gems, "claimed": claimed(mail)})
	%Dot.visible = waiting(mail)
	%Title.theme_type_variation = &"" if waiting(mail) else &"Muted"
	button_pressed = bool(item.get("selected", false))
	set_meta("ui_text", %Title.text)   # the console's `ui press <text>` finds the row by its title


func _on_hover() -> void:
	if _hover.is_valid():
		_hover.call()


static func claimed(value: Dictionary) -> bool:
	return value.get("claimedAt") != null


## Unread, or gems not claimed yet (the Inbox button's count, spec I10).
static func waiting(value: Dictionary) -> bool:
	return value.get("readAt") == null or (int(value.get("gems", 0)) > 0 and not claimed(value))


## {title, meta, dot, selected, reward}: for the tests and the console.
func shown() -> Dictionary:
	return {"title": %Title.text, "meta": %Meta.text, "dot": %Dot.visible, "selected": button_pressed,
		"reward": %Reward.shown() if %Reward.visible else {}}
