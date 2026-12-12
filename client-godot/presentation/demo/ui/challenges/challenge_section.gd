## Spec challenges 3.10 (slice 4j Part B): one group of a tab on the Challenges screen (the entry scene of the tab's UIList): its
## header (the catalog's `group`, "Enemies", "The Descent") and a UIList of ChallengeRows. Item: {header, rows} from
## ChallengeView.sections(), each row already carrying its "hover" Callable.
extends VBoxContainer

var item: Dictionary = {}


func set_item(value: Dictionary, _ctx: UIContext = null) -> void:
	item = value
	%Header.text = str(item.get("header", "")).to_upper()
	%Header.visible = %Header.text != ""
	%Rows.set_items(item.get("rows", []))


## The row nodes, in order.
func rows() -> Array:
	return %Rows.get_children().filter(func(child: Node) -> bool: return not child.is_queued_for_deletion())
