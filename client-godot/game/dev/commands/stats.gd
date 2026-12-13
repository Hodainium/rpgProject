## Spec daily-challenges 3.10 (dev-tools parity): the current run's run stats (RunStats), what the step runner reports per action
## for the daily challenges. Read-only.
extends DevCommand


func _init() -> void:
	name = "stats"
	usage = "stats"
	help = "The current run's run stats (Stat.* tags and counts, spec daily-challenges), counted since the run started or was resumed: what the verifier reports for the daily challenges."
	cheat = false


func run(ctx: DevContext, _args: PackedStringArray) -> String:
	if ctx.need_run() != "":
		return ctx.fail(ctx.need_run())
	return describe(ctx.run.stats)


## "Stat.Keys.Found 3, Stat.Shop.Bought 1" in RunStats.ALL order; "no run stats yet" when none.
static func describe(stats: Dictionary) -> String:
	var parts := PackedStringArray()
	for stat in RunStats.ALL:
		if int(stats.get(stat, 0)) > 0:
			parts.append("%s %d" % [stat, int(stats[stat])])
	return "no run stats yet" if parts.is_empty() else ", ".join(parts)
