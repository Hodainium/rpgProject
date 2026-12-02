## Spec kafka-jobs 5.3: the load workload's bot, loaded with `dev_run --commands tools/load_commands` (it is copied to
## user://dev_commands/ and leaves nothing in the game). A server run stops at every stairs until the next floor's seed
## arrives (the verification gate), and `autorun` returns there; this plays the whole run: `autorun policy=smart`, wait
## for the next floor, again, until the run is over (won, lost or abandoned) or the time is up.
extends DevCommand


func _init() -> void:
	name = "loadplay"
	usage = "loadplay [seconds]"
	help = "Plays the run to its end on the smart policy, across the stairs waits of a server run (the load workload's bot)."
	cheat = false


func run(ctx: DevContext, args: PackedStringArray) -> String:
	var seconds := float(args[0]) if not args.is_empty() and args[0].is_valid_float() else 3000.0
	var deadline := Time.get_ticks_msec() + int(seconds * 1000.0)
	var autorun: DevCommand = load("res://game/dev/commands/autorun.gd").new()
	var rounds := 0
	var stuck_since := -1
	while true:
		var current := ctx.run
		if current == null or current.state == null:
			return ctx.fail("loadplay: no run")
		if current.state.status != RunState.ACTIVE:
			return "loadplay: %s, floor %d, after %d autorun(s)" % [current.state.status, current.state.floor_index, rounds]
		if current.runner_error != "":
			return ctx.fail("loadplay: the run stopped: %s" % current.runner_error)
		if Time.get_ticks_msec() > deadline:
			return ctx.fail("loadplay: still playing after %s s (floor %d)" % [seconds, current.state.floor_index])
		if current.waiting_for_floor() < 0 and not current.pending_battle.is_empty():
			stuck_since = Time.get_ticks_msec() if stuck_since < 0 else stuck_since
			if Time.get_ticks_msec() - stuck_since > 30000:
				return ctx.fail("loadplay: a battle is pending outside a floor wait for 30 s (floor %d)" % current.state.floor_index)
		else:
			stuck_since = -1
		if current.waiting_for_floor() < 0 and current.pending_battle.is_empty():
			rounds += 1
			if rounds > 200:
				return ctx.fail("loadplay: 200 autoruns and the run is still active (floor %d)" % current.state.floor_index)
			await autorun.run(ctx, PackedStringArray(["policy=smart"]))
			await ctx.console.tree.process_frame   # never spin: an autorun that returns at once still yields a frame
		else:
			Watchdog.beat("loadplay")
			await ctx.console.tree.process_frame
	return ""
