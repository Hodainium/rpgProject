## Spec dev-tools E3: a fault step for the end-to-end harness (tools/e2e.sh). Writes the action to
## <control>/request and waits for the harness to act and write <control>/done ("ok" or why not).
extends DevCommand

const ACTIONS: Array[String] = ["server-stop", "server-start", "redis-flush", "worker-start", "worker-stop", "tamper-battle", "tamper-genesis", "tamper-conditions", "tamper-wave", "tamper-snapshot-ids", "tamper-pool",
	"kafka-stop", "kafka-start", "keycloak-stop", "keycloak-start", "analytics-stop", "analytics-start", "economy-stop", "economy-start", "inbox-stop", "inbox-start",
	"challenges-stop", "challenges-start", "compact", "api-stop", "api-start", "gateway-stop", "gateway-start", "runs-hold"]
const DEFAULT_SECONDS: float = 60.0


func _init() -> void:
	name = "e2e"
	usage = "e2e server-stop | server-start | redis-flush | worker-start | worker-stop | tamper-battle | tamper-genesis | tamper-conditions | tamper-wave | tamper-snapshot-ids | tamper-pool | kafka-stop | kafka-start | keycloak-stop | keycloak-start | analytics-stop | analytics-start | economy-stop | economy-start | inbox-stop | inbox-start | challenges-stop | challenges-start | compact | api-stop | api-start | gateway-stop | gateway-start | runs-hold [seconds]"
	help = "End-to-end harness only (dev_run --control): asks the harness for a fault and waits until it is done. worker-start / worker-stop: the verifier worker (stop kills it mid-job); tamper-conditions: the stored conditions of the run's first battle are altered (a fabricated fight), so the step is rejected as ConditionsMismatch; tamper-wave (spec floor-rooms): the same for the run's first challenge wave 2; tamper-snapshot-ids (spec hash-id-lists): two seen item ids merged into one in a stored checkpoint (a forged claim the run must never continue from); tamper-battle: the stored log of the run's first battle is altered, so the verifier must reject it. tamper-pool: the run's stored card pool is narrowed (spec card-collection), so the server's rebuilt start disagrees with the client's; tamper-genesis: the claimed hash of the run's start (seq 1) is replaced (spec run-verify), so the server's own rebuilt start disagrees and the run is rejected. kafka-stop / kafka-start (spec kafka-jobs F3, acceptance scenario 3): the shared Kafka broker goes down and comes back; start returns once the scenario's outbox (its verification jobs) has drained into it. keycloak-stop / keycloak-start (spec player-auth 6.4): the shared Keycloak goes down while the tokens are valid and comes back; start returns once it is healthy. analytics-stop / analytics-start (spec game-analytics F6, a '#! analytics' scenario): the scenario's Rpg.Analytics stops while the run goes on and starts again. economy-stop / economy-start (spec economy-split F10, F11): the scenario's Economy service stops (run starts are refused 503 1501, runs in play go on) and starts again; start returns once it is ready. inbox-stop / inbox-start (spec player-inbox F9, a '#! inbox' scenario): the scenario's Rpg.Inbox stops (the inbox paths answer 503 1501, runs, the economy and claims go on) and starts again; start returns once it is ready. challenges-stop / challenges-start (spec challenges F10, a '#! challenges' scenario): the scenario's Rpg.Challenges stops (the challenge paths answer 503 1501, runs go on and their facts wait on run.verified) and starts again; start returns once it is ready. compact (spec data-retention 6.5): the scenario's final runs are aged past Retention:RunCompactAfter and the step returns once retention has compacted them. server-stop / server-start stop and start the gateway and Runs together (the game reaches nothing); api-stop / api-start (spec api-gateway F1): Runs alone, behind a running gateway (its paths answer 503 1501, the others are served); gateway-stop / gateway-start (F4): the gateway alone; runs-hold (F3): Runs' run writes are held up 10 s, so a start meets the gateway's runs timeout (504) and commits later."
	cheat = false
	arg_kinds.assign(["text", "int"])


func run(ctx: DevContext, args: PackedStringArray) -> String:
	if args.is_empty() or not ACTIONS.has(args[0]):
		return ctx.fail("usage: " + usage)
	var folder := ctx.console.control_dir
	if folder == "":
		return ctx.fail("no control folder: run the script with dev_run --control <folder> (tools/e2e.sh does)")
	var seconds := float(args[1]) if args.size() > 1 and args[1].is_valid_float() else DEFAULT_SECONDS
	var request := folder.path_join("request")
	var done := folder.path_join("done")
	DirAccess.make_dir_recursive_absolute(folder)
	if FileAccess.file_exists(done):
		DirAccess.remove_absolute(done)
	var file := FileAccess.open(request, FileAccess.WRITE)
	if file == null:
		return ctx.fail("can't write %s" % request)
	file.store_string(args[0])
	file.close()
	var deadline := Time.get_ticks_msec() + int(seconds * 1000.0)
	while not FileAccess.file_exists(done):
		if Time.get_ticks_msec() > deadline:
			DirAccess.remove_absolute(request)
			return ctx.fail("the harness didn't do %s within %s s" % [args[0], seconds])
		Watchdog.beat("e2e " + args[0])
		await ctx.console.tree.create_timer(0.1).timeout
	var answer := FileAccess.get_file_as_string(done).strip_edges()
	DirAccess.remove_absolute(done)
	if FileAccess.file_exists(request):
		DirAccess.remove_absolute(request)
	return "%s: done" % args[0] if answer == "ok" else ctx.fail("%s: %s" % [args[0], answer])
