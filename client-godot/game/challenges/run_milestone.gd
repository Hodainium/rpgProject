## Spec challenges 3.3 (slice 4j): a run milestone, a content fact the verifier reports (never a game rule, never hashed): it
## holds once every one of its `conditions` holds (none: never). The step runner checks every milestone after each action of
## a step and reports the first seq each held in the verdict's `milestones`; the server counts it once per run.
## Conditions are the run's existing `RunCondition`s (HasItem, AnyOf, NotCondition, ...), so a new milestone needs no code.
@tool
class_name RunMilestone
extends Resource

@export var id: StringName
@export var display_name: String = ""
## All must hold.
@export var conditions: Array[RunCondition] = []


func holds(run: Object) -> bool:
	if conditions.is_empty():
		return false
	for condition in conditions:
		if condition == null or not condition.holds(run):
			return false
	return true
