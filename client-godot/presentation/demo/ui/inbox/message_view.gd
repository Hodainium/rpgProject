## Spec player-inbox 3.8 (a shared component): a read pane: the title, a sender and date bar, the text (plain: a Label never
## reads BBCode, so a message cannot style itself), an attachment row of RewardTiles and an action row (shared action buttons).
## `set_item({title, meta, body, rewards: [{currency, amount, claimed}], actions: [action-button items]})`; {} shows `empty_text`.
## Used by the mailbox; later any long text with rewards (patch notes, an event's results).
extends VBoxContainer

@export var empty_text: String = "No message selected."

var item: Dictionary = {}


func set_item(value: Variant, _context: UIContext = null) -> void:
	item = value
	var empty := item.is_empty()
	%Title.text = str(item.get("title", ""))
	%Meta.text = str(item.get("meta", ""))
	%Body.text = empty_text if empty else str(item.get("body", ""))
	%Title.visible = not empty
	%Meta.visible = not empty
	var rewards: Array = item.get("rewards", [])
	%Rewards.set_items(rewards)
	%Attachments.visible = not rewards.is_empty()
	var actions: Array = item.get("actions", [])
	%Actions.set_items(actions)
	%Actions.visible = not actions.is_empty()
	%Scroll.scroll_vertical = 0


## {title, meta, body, rewards, actions}: for the tests and the console.
func shown() -> Dictionary:
	var rewards: Array = %Rewards.get_children().map(func(tile: Node) -> Dictionary: return tile.shown())
	var actions: Array = %Actions.get_children().filter(func(button: Node) -> bool: return button.visible) \
		.map(func(button: Button) -> Dictionary: return {"text": button.text, "disabled": button.disabled})
	return {"title": %Title.text, "meta": %Meta.text, "body": %Body.text, "rewards": rewards, "actions": actions}
