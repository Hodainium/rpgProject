## Spec player-inbox 3.8, claim splash (user, 2026-12-09): the content of the window a successful claim shows: "REWARDS RECEIVED",
## the gems received as a RewardTile, and "from n gifts" when more than one paid. Shown in the notice window (UINoticeQueue,
## one item {gems, gifts}); the player dismisses it with OK.
extends VBoxContainer

@export var headline_text: String = "REWARDS RECEIVED"
@export var from_gifts_text: String = "from %d gifts"

var item: Dictionary = {}


func set_item(value: Variant, _context: UIContext = null) -> void:
	item = value
	%Headline.text = headline_text
	%Reward.set_item({"currency": "gems", "amount": int(item.get("gems", 0)), "claimed": false})
	var gifts := int(item.get("gifts", 1))
	%From.text = from_gifts_text % gifts
	%From.visible = gifts > 1


## {headline, gems, from}: for the tests and the console.
func shown() -> Dictionary:
	return {"headline": %Headline.text, "gems": %Reward.shown()["amount"], "from": %From.text if %From.visible else ""}
