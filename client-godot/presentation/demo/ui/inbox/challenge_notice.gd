## Spec player-inbox I6, 3.8: one prompt in the notice queue: the headline ("WEEKLY COMPLETED!" / "CHALLENGE COMPLETED!"), the
## challenge's name, "You were rewarded" and the gems as a RewardTile. Nothing else (user, 2026-12-09). The words come from
## InboxWords (the item is InboxWords.notice()).
extends VBoxContainer

@export var rewarded_text: String = InboxWords.REWARDED

var item: Dictionary = {}


func set_item(value: Variant, _context: UIContext = null) -> void:
	item = value
	%Headline.text = str(item.get("headline", ""))
	%Name.text = str(item.get("title", ""))
	%Rewarded.text = rewarded_text
	%Reward.set_item({"currency": "gems", "amount": int(item.get("gems", 0)), "claimed": false})


## {headline, title, gems}: for the tests and the console.
func shown() -> Dictionary:
	return {"headline": %Headline.text, "title": %Name.text, "gems": %Reward.shown()["amount"]}
