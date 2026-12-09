## Spec player-inbox 3.8 (a shared component): a currency icon with its amount, `set_item({currency, amount, claimed})`. Claimed
## dims it and shows a check. Used by the challenge notice, the mail rows and the message view (later 4j's challenge rows and
## the Shop's prices). Its look is the theme's (Gold, Muted); the icon size is the scene's.
extends HBoxContainer

@export var gem_icon: Texture2D
@export var amount_text: String = "%d"
## How faded a claimed reward is (the check stays fully visible).
@export var claimed_alpha: float = 0.45

var item: Dictionary = {}


func set_item(value: Variant, _context: UIContext = null) -> void:
	item = value
	%Icon.texture = gem_icon   # gems are the one currency an inbox reward carries (spec I4)
	%Amount.text = amount_text % int(item.get("amount", 0))
	var claimed := bool(item.get("claimed", false))
	%Check.visible = claimed
	%Amount.theme_type_variation = &"Muted" if claimed else &"Gold"
	%Icon.modulate.a = claimed_alpha if claimed else 1.0
	%Amount.modulate.a = claimed_alpha if claimed else 1.0


## {amount, claimed}: for the tests and the console.
func shown() -> Dictionary:
	return {"amount": %Amount.text, "claimed": %Check.visible}
