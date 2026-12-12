## Spec challenges 3.10 (slice 4j Part B, a shared component): one diamond per tier, filled when that tier is done
## (`set_tiers(done, count)`). Drawn, not text, so no font has to carry the glyph; the look is its exports.
class_name UITierPips
extends Control

@export var pip_size: float = 10.0
@export var gap: float = 5.0
@export var done_color: Color = Color(1, 0.8863, 0.5412, 1)
@export var empty_color: Color = Color(1, 0.8863, 0.5412, 0.35)
@export var outline_width: float = 1.0

var done: int = 0
var count: int = 0


func _init() -> void:
	mouse_filter = Control.MOUSE_FILTER_IGNORE


func set_tiers(tiers_done: int, tier_count: int) -> void:
	count = maxi(0, tier_count)
	done = clampi(tiers_done, 0, count)
	update_minimum_size()
	queue_redraw()


func _get_minimum_size() -> Vector2:
	if count <= 0:
		return Vector2.ZERO
	return Vector2(count * pip_size + (count - 1) * gap, pip_size)


func _draw() -> void:
	var half := pip_size / 2.0
	var top := (size.y - pip_size) / 2.0
	for index in count:
		var center := Vector2(index * (pip_size + gap) + half, top + half)
		var points := PackedVector2Array([center + Vector2(0, -half), center + Vector2(half, 0), center + Vector2(0, half),
			center + Vector2(-half, 0)])
		if index < done:
			draw_colored_polygon(points, done_color)
		var outline := points.duplicate()
		outline.append(points[0])
		draw_polyline(outline, done_color if index < done else empty_color, outline_width, true)


## {done, count}: for the tests and the console.
func shown() -> Dictionary:
	return {"done": done, "count": count}
