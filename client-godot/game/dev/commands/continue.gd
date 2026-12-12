## Spec run-completion (dev-tools parity): the main menu's Continue for a run that ended and is not final yet (R7): loads it at its
## end and waits on the server until it is final, then the run-end screen.
extends DevCommand


func _init() -> void:
	name = "continue"
	usage = "continue"
	help = "Completes a run that ended (won or lost) and is not final on the server yet: the main menu's Continue for it (spec run-completion R7)."
	cheat = false
	arg_kinds.assign([])


func run(ctx: DevContext, _args: PackedStringArray) -> String:
	if ctx.game == null:
		return ctx.fail("no game")
	if not await ctx.game.pending_completion():
		return ctx.fail("no run waiting to complete")
	var error: String = ctx.game.continue_completion()
	return ctx.fail(error) if error != "" else "continuing the run to its end (Waiting for the server…)"
