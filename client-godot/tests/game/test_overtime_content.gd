## Spec overtime-all (content): the demo battle rules carry the one overtime clock, and no enemy file names one of its own.
extends TestCase

const DEMO: String = "res://content/demo/"


func test_demo_battle_rules_have_the_clock() -> void:
	var rules: BattleRules = load(DEMO + "rules/battle_rules.tres")
	check(rules.overtime_turn > 0, "the clock is on (turn %d)" % rules.overtime_turn)
	for field in ["overtime_effect", "overtime_party_effect"]:
		var effect: GameplayEffect = rules.get(field)
		check(effect != null and effect.max_stacks != 1, "%s is set and adds up" % field)
		check(CombatASC.is_unremovable(effect), "%s grants Effect.Unremovable (no cleanse, dispel or death resets it)" % field)
		check(effect.ongoing_suppression_query != null and effect.ongoing_suppression_query.require_any_tags.has(BattleUnit.DEAD_TAG),
			"%s is suppressed while its unit is dead" % field)


func test_no_enemy_carries_overtime() -> void:
	if skip_in_export():
		return
	for name in ResourceLoader.list_directory(DEMO + "enemies"):
		if not name.ends_with(".tres"):
			continue
		var text := FileAccess.get_file_as_string(DEMO + "enemies/" + name)
		check(not text.contains("overtime_"), "%s names no overtime field (the battle rules hold the clock)" % name)
