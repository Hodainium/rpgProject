## Spec challenges 3.10 (slice 4j Part B): one challenge on the Challenges screen (the entry scene of its sections' UIList, the
## list-entry contract of ff7-ui 2.12), as the approved demo: the tab's icon, the title, the tier ("Tier III of VI"), NEW, the
## criterion in words, a missing-classes note (the Week's Party), a progress bar with "value / next", the tier pips, and on
## the right the reward per tier (the inbox's RewardTile) or Done. The item is ChallengeView.row() plus "hover" (a Callable).
## Hover previews (the description window); the row has no click action.
extends Button

## Tab → icon (white game-icons, tinted by `icon_colors`).
@export var icons: Dictionary = {}
@export var icon_colors: Dictionary = {
	"daily": Color(1, 0.8863, 0.5412, 1),   # spec daily-challenges: the sunrise, the header's day icon tint
	"weekly": Color(0.56, 0.83, 1, 1),
	"kills": Color(0.94, 0.63, 0.48, 1),
	"bosses": Color(1, 0.48, 0.85, 1),
	"completions": Color(1, 0.8863, 0.5412, 1),
}
@export var done_text: String = "Done"
@export var min_height: float = 80.0   # the row grows past it when its content needs more (the note line)

var item: Dictionary = {}
var _hover: Callable


func _ready() -> void:
	mouse_entered.connect(_on_hover)
	focus_entered.connect(_on_hover)


func set_item(value: Dictionary, _ctx: UIContext = null) -> void:
	item = value
	_hover = item.get("hover", Callable())
	var tab := str(item.get("icon", item.get("tab", "")))
	%Icon.texture = icons.get(tab)
	%Icon.self_modulate = icon_colors.get(tab, Color.WHITE)
	%Title.text = str(item.get("title", ""))
	%Tier.text = str(item.get("tier", ""))
	%Tier.visible = %Tier.text != ""
	%Subtitle.text = str(item.get("subtitle", ""))
	%Subtitle.visible = %Subtitle.text != ""
	%Note.text = str(item.get("note", ""))
	%Note.visible = %Note.text != ""
	%Bar.value = float(item.get("ratio", 0.0)) * 100.0
	%Count.text = str(item.get("count", ""))
	%Pips.set_tiers(int(item.get("tiers_done", 0)), int(item.get("tiers", 1)))
	%Pips.visible = int(item.get("tiers", 1)) > 1
	var complete := bool(item.get("complete", false))
	var reward := int(item.get("reward", 0))
	%Done.visible = complete
	%DoneText.text = done_text
	%Reward.visible = not complete and reward > 0   # a retired rule (0) pays nothing: no tile
	if %Reward.visible:
		%Reward.set_item({"currency": str(item.get("currency", "gems")), "amount": reward, "claimed": false})
	set_meta("ui_text", %Title.text)   # the console's `ui press <text>` finds the row by its title
	# A Button does not grow to fit its children: take the row's height from its content (the note adds a line).
	custom_minimum_size.y = maxf(min_height, $Row.get_combined_minimum_size().y + $Row.offset_top - $Row.offset_bottom)


func _on_hover() -> void:
	if _hover.is_valid():
		_hover.call()


## {title, tier, subtitle, note, count, pips, reward, done}: for the tests and the console.
func shown() -> Dictionary:
	return {"title": %Title.text, "tier": %Tier.text if %Tier.visible else "",
		"subtitle": %Subtitle.text if %Subtitle.visible else "", "note": %Note.text if %Note.visible else "",
		"count": %Count.text, "ratio": "%.2f" % (%Bar.value / 100.0), "pips": %Pips.shown() if %Pips.visible else {},
		"reward": %Reward.shown() if %Reward.visible else {}, "done": %Done.visible}
