## Spec server-authority 3.7: shows or sets the server link (server mode vs local mode), saved in the Settings.
extends DevCommand


func _init() -> void:
	name = "server"
	usage = "server [<url> [player [admin]] | off | ruleset | check | compression [on|off] | verdict [seq] | wallet | session [steal] | go-offline | go-offline-after [seconds] | completion | go-online | reward [...] | reward-reset ... | pack-type [...] | card-rate [...] | gems <n> [player=me|<id>] | mail <player|me> \"<title>\" \"<body>\" [sender] | gift <player|me> <gems> \"<title>\" \"<body>\" [sender] | resume | forget | conflict | challenges catalog put [path] | challenges reward <rule id> <amount> | challenges week pin <week key> <ids...> | challenges day pin <day key> <ids...> | challenges day unpin <day key>]"
	help = "No argument: the mode, server, floor seeds and upload queue. session: start a new account session (a login; spec account-session) and print it; session steal: start one as another device would, without telling this game, so its next account call is refused with 1412. go-offline: the connecting pop-up's Go offline (local mode for this session, the Settings keep the url, back to the main menu; in a run, while it waits at the stairs or its end, the run is saved first, spec run-completion R9). go-offline-after [seconds]: the delay before any wait offers Go offline (ServerLink.go_offline_after_seconds, R10; this session). completion: whether the save holds a run that ended and is not final yet (its run id, how long the end wait has lasted; R5-R7). go-online: the main menu's Go online (links the Settings' server again, retrying until it answers). <url> [player [admin]]: server mode as the test realm's account <player> (debug builds; created if missing; admin gives it the economy-admin and ops-admin roles; spec player-auth A6). With no player, the player's own account (the sign-in screen). off: local mode. ruleset: the version. compression [on|off]: whether uploads of 1 KB and up go as Brotli (on by default; off sends them plain, as an old client; spec upload-compression; a new link starts with it on). check: the server agrees with the run. steps: the run's verification steps and their state (a Development server; spec run-verify). verdict [seq]: the verifier's verdict on the run's battles (spec battle-verify). wallet: the player's gems and last ledger rows (spec settlement-outbox). reward: list the server's reward ladders; reward <challenge id> <amount> [cycle=once|weekly] [ends=<UTC ISO>]: set a challenge's reward (a new version; 0 retires it); reward boss <boss id> <amount>: the same for the challenge boss/<boss id> (needs the economy-admin realm role: link with `server <url> <player> admin`, spec player-auth A8). reward-reset [boss] <id> [player=me|<player id>] [reason]: the next clear pays the ladder again, for everyone or one player. pack-type: list the server's pack types; pack-type <id> [price=<gems>] [cards=5 (every pack holds 5)] [odds=common:7210,rare:2200,...] [sets=descent,...] [pity=epic:10,legendary:20,...] [first=epic:5,...] [min=rare|none] [retired=true|false] [refund=true (with retired=true: every unopened pack is paid back in gems, and the version may break the openability rules; spec pack-shop 2.5)]: a new version (fields you leave out keep the latest version's value; a new pack needs price, cards, odds and sets). card-rate: list the dust value and craft cost per rarity; card-rate <rarity> <dust value> <craft cost>: a new version (spec card-collection 2.7; both need the economy-admin role). gems <amount> [player=me|<player id>]: the admin gem grant (economy-admin; a Development Economy only, spec economy-split PR 4b). resume: continue the server's current run (local save or the server's log), checking the state hash. forget: delete the local save. conflict: resend an acknowledged action with another hash (a 1103). mail <player|me> \"<title>\" \"<body>\" [sender]: text mail through the Inbox (ops-admin; spec player-inbox 2.2). gift <player|me> <gems> \"<title>\" \"<body>\" [sender]: a gift Economy holds until the player claims it (economy-admin). challenges catalog put [path]: PUTs the challenge catalog (the content's, exported, or the file at path) as a new version (economy-admin; spec challenges). challenges reward <rule id> <amount>: a new version of a challenge reward rule (gems per tier). challenges week pin <week key> <ids...>: pins that week's set. challenges day pin <day key> <ids...>: pins that day's set (a UTC date, 2026-12-13, or today; spec daily-challenges); challenges day unpin <day key>: the day is drawn again."
	cheat = false


## The link `server go-offline` dropped ({url, player, roles}), for `server go-online` when the Settings have no url.
static var _dropped_link: Dictionary = {}


func run(ctx: DevContext, args: PackedStringArray) -> String:
	if args.size() > 0 and args[0] == "ruleset":
		return RulesetVersion.current()
	if args.size() > 0 and args[0] == "check":
		return await _check(ctx)
	if args.size() > 0 and args[0] == "steps":
		return await _steps(ctx)
	if args.size() > 0 and args[0] == "verdict":
		return await _verdict(ctx, args)
	if args.size() > 0 and args[0] == "wallet":
		return await _wallet(ctx)
	if args.size() > 0 and args[0] == "session":
		return await _session(ctx, args)
	if args.size() > 0 and args[0] == "reward":
		return await _reward(ctx, args)
	if args.size() > 0 and args[0] == "reward-reset":
		return await _reward_reset(ctx, args)
	if args.size() > 0 and args[0] == "pack-type":
		return await _pack_type(ctx, args)
	if args.size() > 0 and args[0] == "card-rate":
		return await _card_rate(ctx, args)
	if args.size() > 0 and args[0] == "gems":
		return await _gems(ctx, args)
	if args.size() > 0 and args[0] in ["mail", "gift"]:
		return await _send_mail(ctx, args)
	if args.size() > 0 and args[0] == "challenges":
		return await _challenges(ctx, args)
	if args.size() > 0 and args[0] in ["resume", "forget", "conflict"]:
		return await _part_b(ctx, args[0])
	if args.size() > 0 and args[0] == "compression":
		return _compression(ctx, args)
	if args.size() > 0 and args[0] == "go-offline":
		# The connecting pop-up's Go offline (card-ui playtest 2026-11-18): local mode for this session, the url kept.
		if ctx.game == null or ctx.game.server == null:
			return ctx.fail("already in local mode")
		var from_run: bool = ctx.game.mode == "run"
		var dropped: ServerLink = ctx.game.server
		var earlier := {"url": dropped.url, "player": dropped.player if dropped.test_account else "", "roles": dropped.test_roles}
		if not ctx.game.go_offline():
			return ctx.fail("Go offline works from the main menu, or in a run at the stairs' or the end's wait (mode is %s)" % ctx.game.mode)
		_dropped_link = earlier
		return "local mode (the Settings keep the url: server go-online)%s" % (", the run saved" if from_run else "")
	if args.size() > 0 and args[0] == "go-offline-after":
		if args.size() > 1:
			if not args[1].is_valid_float() or float(args[1]) < 0.0:
				return ctx.fail("usage: server go-offline-after [seconds]")
			ServerLink.go_offline_after_seconds = float(args[1])
		return "Go offline after %s s" % ServerLink.go_offline_after_seconds
	if args.size() > 0 and args[0] == "completion":
		return await _completion(ctx)
	if args.size() > 0 and args[0] == "go-online":
		# The main menu's Go online: links the Settings' server again, retrying until it answers (server go-offline stops it).
		if ctx.game == null or ctx.game.is_online():
			return ctx.fail("already online")
		if ctx.game.server == null and not ctx.game.can_go_online():
			if _dropped_link.is_empty():
				return ctx.fail("Go online needs a server url in the Settings")
			# A link made without the Settings (dev_run --server, the e2e harness: spec run-completion e2e completion_relaunch):
			# the one `server go-offline` dropped is made again the same way, still writing no Settings.
			var again := ServerLink.create(_dropped_link["url"], _dropped_link["player"])
			if again == null:
				return ctx.fail("can't link to %s" % _dropped_link["url"])
			again.test_roles = _dropped_link["roles"]
			ctx.game.use_server(again)
			_dropped_link = {}
			return "online again: %s as %s (the link `server go-offline` dropped; the Settings have no url)" % [again.url,
				again.player if again.player != "" else "your own account"]
		var error: String = await ctx.game.go_online()
		return ctx.fail(error) if error != "" else "online: %s as %s" % [ctx.game.server.url, ctx.game.server.player]
	if ctx.game == null:
		return ctx.fail("no game")
	if args.is_empty():
		var lines := PackedStringArray()
		var url := str(GameMain.load_setting(ServerLink.SETTINGS_SECTION, "url", ""))
		lines.append("server mode: %s, player %s" % [url, ctx.game.server.player]
			if ctx.game.server != null else "local mode" + (" (saved url %s not linked)" % url if url != "" else ""))
		if ctx.run != null and ctx.run.state != null and ctx.run.state.seeds().server_mode():
			var floors := ctx.run.state.floor_seeds.keys()
			floors.sort()
			lines.append("run %s, floor seeds %s%s" % [ctx.run.state.run_id,
				", ".join(floors.map(func(floor_index) -> String: return "%d=%d" % [floor_index, ctx.run.state.floor_seeds[floor_index]])),
				", waiting for floor %d" % ctx.run.waiting_for_floor() if ctx.run.waiting_for_floor() >= 0 else ""])
			var link: ServerLink = ctx.game.server
			if link != null:
				lines.append("queue: %d action(s) waiting, last acknowledged seq %d%s, %d resume(s)" % [
					link.queued().size(), link.last_acked_seq(), ", uploading" if link.uploading() else "", link.resumes])
		return "\n".join(lines)
	if args[0] == "off":
		ctx.game.disconnect_server()
		return "local mode (new runs only; the current run keeps its seeds)"
	# Saved only once the link exists: a saved url is linked again at every windowed start (spec main-menu M7).
	var player_name: String = args[1] if args.size() > 1 else ""
	if args.size() > 2 and args[2] != "admin":
		return ctx.fail("usage: server <url> [player [admin]]")   # checked before anything is linked or saved
	var error: String = ctx.game.connect_server(args[0], player_name)
	if error != "":
		return ctx.fail(error)
	# Review fix 2026-12-05: the roles are saved with the player name, so a restart or Go online signs in with them again (a
	# test sign-in sets the account's admin roles to exactly the ones asked for).
	var roles: Array = [ServerLink.ECONOMY_ADMIN_ROLE, ServerLink.OPS_ADMIN_ROLE] if args.size() > 2 else []
	GameMain.save_setting(ServerLink.SETTINGS_SECTION, "roles", ",".join(PackedStringArray(roles)))
	if ctx.game.server != null:
		ctx.game.server.test_roles = roles
	return "server mode: %s as %s%s (new runs only)" % [args[0], player_name if player_name != "" else "your own account (sign in)",
		" (admin)" if args.size() > 2 and args[2] == "admin" else ""]


## Spec run-completion (dev-tools parity): whether a finished, unfinal run is pending, its run id and the end wait's seconds.
func _completion(ctx: DevContext) -> String:
	if ctx.game == null:
		return ctx.fail("no game")
	var pending: bool = await ctx.game.pending_completion()
	var link: ServerLink = ctx.game.server
	var waiting := ""
	if link != null and String(link.newest_wait_key()).begins_with("end/"):
		waiting = ", waiting %.1f s" % link.newest_wait_seconds()
	if not pending:
		return "no run waiting to complete%s" % waiting
	var saved: Dictionary = link.load_save() if link != null else ctx.game._offline_server_save(true)
	return "pending: run %s (%s)%s" % [saved.get("runId", "?"), saved.get("snapshot", {}).get("run", {}).get("status", "?"), waiting]


## Spec upload-compression 3: `server compression [on|off]`, the link's upload compression.
func _compression(ctx: DevContext, args: PackedStringArray) -> String:
	if ctx.game == null or ctx.game.server == null:
		return ctx.fail("not in server mode")
	var link: ServerLink = ctx.game.server
	if args.size() > 1:
		if args[1] not in ["on", "off"]:
			return ctx.fail("usage: server compression [on|off]")
		# The bridge method is debug-only (not in the player build), like the admin calls: named here, in a dev command.
		link.compression = args[1] == "on"
		link.bridge.SetCompression(link.compression)
	return "upload compression %s" % ("on (Brotli for bodies of 1 KB and up)" if link.compression else "off (plain bodies)")


## Spec dev-tools E9 (Part B): resume (the state hash before and after must match), forget, conflict.
func _part_b(ctx: DevContext, action: String) -> String:
	if ctx.game == null or ctx.game.server == null:
		return ctx.fail("not in server mode")
	var link: ServerLink = ctx.game.server
	match action:
		"forget":
			link.forget_save()
			return "local save deleted (%s)" % link.save_path()
		"conflict":
			var problem := link.dev_conflict()
			if problem != "":
				return ctx.fail(problem)
			return "resent the last acknowledged action with another hash"
	# resume: drop the current run as an app restart would, then continue it from the server.
	var before := ""
	var before_lines := PackedStringArray()
	if ctx.run != null and ctx.run.state != null and ctx.run.state.status == RunState.ACTIVE:
		await link.drained()
		if not await _floor_open(ctx, ctx.run):
			return ctx.fail("the run still waits for floor %d's seed" % ctx.run.waiting_for_floor())
		before = ctx.run.state.run_hash()
		before_lines = ctx.run.state.canonical_lines()
	var source := [""]
	var on_resumed := func(from: String) -> void: source[0] = from
	link.resumed.connect(on_resumed)
	var error: String = await ctx.game.resume_server_run()
	link.resumed.disconnect(on_resumed)
	if error != "":
		return ctx.fail("resume: " + error)
	if ctx.game.run == null or ctx.game.run.state == null or source[0] == "":
		return ctx.fail("no run to resume")
	if not await _floor_open(ctx, ctx.game.run):
		return ctx.fail("the resumed run still waits for floor %d's seed" % ctx.game.run.waiting_for_floor())
	var after: String = ctx.game.run.state.run_hash()
	if before != "" and after != before:
		var lines := ctx.game.run.state.canonical_lines()
		var first := 0
		while first < mini(lines.size(), before_lines.size()) and lines[first] == before_lines[first]:
			first += 1
		return ctx.fail("resumed from the %s with another state hash (%s, was %s); first difference: %s → %s" % [
			source[0], after, before, before_lines[first] if first < before_lines.size() else "(none)",
			lines[first] if first < lines.size() else "(none)"])
	return "resumed run %s from the %s at seq %d, state hash %s" % [ctx.game.run.state.run_id, source[0],
		link.last_acked_seq(), after]


## Waits (up to 30 s) until `run` isn't waiting at the stairs for a floor seed, so hashes compare whole floors.
static func _floor_open(ctx: DevContext, run: RunController) -> bool:
	var deadline := Time.get_ticks_msec() + 30000
	while run.waiting_for_floor() >= 0 and Time.get_ticks_msec() < deadline:
		Watchdog.beat("server resume: floor seed")
		await ctx.console.tree.process_frame
	return run.waiting_for_floor() < 0


## Spec run-verify 3.7: the steps the server cut the run's log into and where each stands (the log drains first). A Development
## server only; read-only.
func _steps(ctx: DevContext) -> String:
	if ctx.game == null or ctx.game.server == null:
		return ctx.fail("not in server mode")
	var run := ctx.run
	if run == null or run.state == null or not run.state.seeds().server_mode():
		return ctx.fail("no server run")
	var link: ServerLink = ctx.game.server
	await link.drained()
	var answer: Dictionary = await link.get_steps(run.state.run_id)
	if not answer["ok"]:
		return ctx.fail("GET steps: " + ServerLink.describe(answer["error"]))
	var lines := PackedStringArray(["epoch %d, verified up to seq %d" % [link.epoch, link.verified_seq]])
	for step in answer["data"]:
		lines.append("step %d (epoch %d): seq %d to %d, %s, %s%s" % [int(step["stepNo"]), int(step["epoch"]), int(step["fromSeq"]),
			int(step["toSeq"]), str(step["kind"]).to_lower(), step["status"], " (%s)" % step["reason"] if step.get("reason") != null else ""])
	return "
".join(lines)


## Spec battle-verify 2.2: what the verifier decided about each battle of the run (the log drains first, so every
## battle is on the server). Read-only; a pending or rejected battle is reported, not an error.
func _verdict(ctx: DevContext, args: PackedStringArray) -> String:
	if ctx.game == null or ctx.game.server == null:
		return ctx.fail("not in server mode")
	var run := ctx.run
	if run == null or run.state == null or not run.state.seeds().server_mode():
		return ctx.fail("no server run")
	if args.size() > 1 and not args[1].is_valid_int():
		return ctx.fail("verdict takes a seq number")
	var link: ServerLink = ctx.game.server
	await link.drained()
	var entries := await link.battle_verdicts(run, int(args[1]) if args.size() > 1 else -1)
	if entries.is_empty():
		return ctx.fail("no battle%s in this run" % (" at seq " + args[1] if args.size() > 1 else ""))
	var lines := PackedStringArray()
	for entry in entries:
		lines.append(ServerLink.describe_verdict(entry))
	var unreadable := entries.any(func(entry: Dictionary) -> bool: return entry["error"] != "")
	return ctx.fail("\n".join(lines)) if unreadable else "\n".join(lines)


## Spec settlement-outbox: GET /wallet, and its rows from GET /wallet/ledger. Read-only; the gems are decided by the verifier worker, never by the client.
func _wallet(ctx: DevContext) -> String:
	if ctx.game == null or ctx.game.server == null:
		return ctx.fail("not in server mode")
	var answer: Dictionary = await ctx.game.server.get_wallet()
	if not answer["ok"]:
		return ctx.fail("GET wallet: " + ServerLink.describe(answer["error"]))
	var ledger: Dictionary = await ctx.game.server.request("GetWalletLedger", [])
	if not ledger["ok"]:
		return ctx.fail("GET wallet/ledger: " + ServerLink.describe(ledger["error"]))
	return ServerLink.describe_wallet(answer["data"], ledger["data"]["recent"])


## Spec account-session: `server session` starts a new account session (a login) for this game; `server session steal` starts one
## through the same bridge without the link noticing, as a second device would, so this game's next account call gets 1412.
func _session(ctx: DevContext, args: PackedStringArray) -> String:
	if ctx.game == null or ctx.game.server == null:
		return ctx.fail("not in server mode")
	var link: ServerLink = ctx.game.server
	if args.size() == 1:
		var started: Dictionary = await link.take_account()
		if not started["ok"]:
			return ctx.fail("POST account/session: " + ServerLink.describe(started["error"]))
		return "session %d (account version %d)" % [link.account_session, link.card_account().account_version]
	if args.size() == 2 and args[1] == "steal":
		var stolen: Dictionary = await link.request("StartAccountSession", [])
		if not stolen["ok"]:
			return ctx.fail("POST account/session: " + ServerLink.describe(stolen["error"]))
		return "another device holds session %d; this game still holds %d" % [int(stolen["data"]["session"]), link.account_session]
	return ctx.fail("usage: server session [steal]")


## Spec economy-challenges: lists the reward ladders, or sets one. The amounts live on the server; this only drives its admin path.
func _reward(ctx: DevContext, args: PackedStringArray) -> String:
	if ctx.game == null or ctx.game.server == null:
		return ctx.fail("not in server mode")
	if args.size() == 1:
		var listed: Dictionary = await ctx.game.server.request("ListRewardRules", [])
		if not listed["ok"]:
			return ctx.fail("GET reward-rules: " + ServerLink.describe(listed["error"]))
		var rules: Array = listed["data"].get("rules", [])
		if rules.is_empty():
			return "no reward rules"
		return "\n".join(PackedStringArray(rules.map(func(rule: Dictionary) -> String: return _describe_rule(rule))))
	var usage := "usage: server reward [boss] <id> <amount> [cycle=once|weekly] [ends=<UTC ISO>]"
	var rest := args.slice(1)
	var is_boss := rest.size() > 0 and rest[0] == "boss"
	if is_boss:
		rest = rest.slice(1)
	if rest.size() < 2:
		return ctx.fail(usage)
	var challenge := _challenge_id(rest[0], is_boss)
	if not rest[1].is_valid_int() or int(rest[1]) < 0:
		return ctx.fail(usage + " (the amount is a whole number; 0 retires)")
	var body := {"challengeId": challenge, "currency": "gems", "amount": int(rest[1])}
	for option in rest.slice(2):
		if option.begins_with("cycle="):
			body["cycle"] = option.trim_prefix("cycle=")
		elif option.begins_with("ends="):
			body["endsAt"] = option.trim_prefix("ends=")
		else:
			return ctx.fail(usage + " (unknown option %s)" % option)
	var answer: Dictionary = await ctx.game.server.request("PutRewardRule", [WireJson.stringify(body)])
	if not answer["ok"]:
		return ctx.fail("PUT reward-rules: " + ServerLink.describe(answer["error"]))
	return _describe_rule(answer["data"])


## The challenge id of a boss is "boss/" + its id, the same rule the server uses (spec economy-challenges 1.1).
static func _challenge_id(id: String, is_boss: bool) -> String:
	return "boss/" + id if is_boss else id


## Spec card-collection 2.7: lists the pack types, or writes a new version of one. Fields left out keep the latest version's.
func _pack_type(ctx: DevContext, args: PackedStringArray) -> String:
	if ctx.game == null or ctx.game.server == null:
		return ctx.fail("not in server mode")
	var listed: Dictionary = await ctx.game.server.request("ListPackTypes", [])
	if not listed["ok"]:
		return ctx.fail("GET pack-types: " + ServerLink.describe(listed["error"]))
	var current := {}
	for pack in listed["data"].get("packTypes", []):
		current[str(pack["packId"])] = pack
	if args.size() == 1:
		if current.is_empty():
			return "no pack types"
		var ids := current.keys()
		ids.sort()
		return "\n".join(PackedStringArray(ids.map(func(id: String) -> String: return _describe_pack(current[id]))))
	var usage := "usage: server pack-type <id> [price=<gems>] [cards=5] [odds=common:7210,...] [sets=a,b] [pity=epic:10,...] [first=epic:5,...] [min=rare|none] [retired=true|false] [refund=true|false]"
	var id := args[1]
	var body: Dictionary = {}
	if current.has(id):
		var latest: Dictionary = current[id]
		body = {"packId": id, "name": latest.get("name", id), "priceGems": latest["priceGems"], "cardCount": latest["cardCount"],
			"oddsPer10000": latest["oddsPer10000"], "setIds": latest["setIds"], "retired": latest.get("retired", false),
			"pityPacks": latest.get("pityPacks", {}), "firstGuarantees": latest.get("firstGuarantees", {})}
		if latest.get("minRarityPerPack") != null:
			body["minRarityPerPack"] = latest["minRarityPerPack"]
	else:
		body = {"packId": id, "name": id, "retired": false, "pityPacks": {}, "firstGuarantees": {}}
	for option in args.slice(2):
		var key := option.get_slice("=", 0)
		var value := option.get_slice("=", 1)
		match key:
			"price":
				body["priceGems"] = int(value)
			"cards":
				body["cardCount"] = int(value)
			"odds":
				body["oddsPer10000"] = _int_map(value)
			"pity":
				body["pityPacks"] = _int_map(value)
			"first":
				body["firstGuarantees"] = _int_map(value)
			"sets":
				body["setIds"] = Array(value.split(",", false))
			"min":
				if value == "none":
					body.erase("minRarityPerPack")
				else:
					body["minRarityPerPack"] = value
			"retired":
				body["retired"] = value == "true"
			"refund":   # spec pack-shop 2.5: with retired=true, every unopened pack is paid back in gems
				if value == "true":
					body["refundUnopened"] = true
				else:
					body.erase("refundUnopened")
			_:
				return ctx.fail(usage + " (unknown option %s)" % option)
	for needed in ["priceGems", "cardCount", "oddsPer10000", "setIds"]:
		if not body.has(needed):
			return ctx.fail(usage + " (a new pack type needs price, cards, odds and sets)")
	var answer: Dictionary = await ctx.game.server.request("PutPackType", [WireJson.stringify(body)])
	if not answer["ok"]:
		return ctx.fail("PUT pack-types: " + ServerLink.describe(answer["error"]))
	return _describe_pack(answer["data"])


## `common:7210,rare:2200` → {"common": 7210, "rare": 2200}.
static func _int_map(text: String) -> Dictionary:
	var result := {}
	for part in text.split(",", false):
		result[part.get_slice(":", 0)] = int(part.get_slice(":", 1))
	return result


static func _describe_pack(pack: Dictionary) -> String:
	var odds: Dictionary = pack["oddsPer10000"]
	var parts := PackedStringArray()
	for rarity in odds:
		parts.append("%s %d" % [rarity, int(odds[rarity])])
	var pity: Dictionary = pack.get("pityPacks", {})
	var pity_parts := PackedStringArray()
	for rarity in pity:
		pity_parts.append("%s %d" % [rarity, int(pity[rarity])])
	var first: Dictionary = pack.get("firstGuarantees", {})
	var first_parts := PackedStringArray()
	for rarity in first:
		first_parts.append("%s %d" % [rarity, int(first[rarity])])
	return "%s v%d: %d gems, %d cards, odds/10000 [%s], sets %s, pity [%s], first [%s], min %s%s" % [pack["packId"],
		int(pack["version"]), int(pack["priceGems"]), int(pack["cardCount"]), ", ".join(parts), ",".join(PackedStringArray(pack["setIds"])),
		", ".join(pity_parts), ", ".join(first_parts), pack.get("minRarityPerPack", "none"), (" [retired, refunding unopened packs]" if pack.get("refundUnopened", false)
			else " [retired]") if pack.get("retired", false) else ""]


## Spec card-collection 2.7: lists the dust value and craft cost per rarity, or writes a new version of one rarity.
func _card_rate(ctx: DevContext, args: PackedStringArray) -> String:
	if ctx.game == null or ctx.game.server == null:
		return ctx.fail("not in server mode")
	if args.size() == 1:
		var listed: Dictionary = await ctx.game.server.request("ListCardRates", [])
		if not listed["ok"]:
			return ctx.fail("GET card-rates: " + ServerLink.describe(listed["error"]))
		var rates: Array = listed["data"].get("rates", [])
		if rates.is_empty():
			return "no card rates"
		return "\n".join(PackedStringArray(rates.map(func(rate: Dictionary) -> String: return _describe_rate(rate))))
	if args.size() != 4 or not args[2].is_valid_int() or not args[3].is_valid_int():
		return ctx.fail("usage: server card-rate <rarity> <dust value> <craft cost>")
	var body := {"rarity": args[1], "dustValue": int(args[2]), "craftCost": int(args[3])}
	var answer: Dictionary = await ctx.game.server.request("PutCardRate", [WireJson.stringify(body)])
	if not answer["ok"]:
		return ctx.fail("PUT card-rates: " + ServerLink.describe(answer["error"]))
	return _describe_rate(answer["data"])


static func _describe_rate(rate: Dictionary) -> String:
	return "%s: dust %d, craft %d (version %d, by %s)" % [rate["rarity"], int(rate["dustValue"]), int(rate["craftCost"]),
		int(rate["version"]), rate.get("createdBy", "?")]


## Spec economy-split PR 4b: the Development-only admin gem grant (an e2e scenario buys packs without beating a boss first).
## One request key per call; Economy answers a replayed key with nothing added.
func _gems(ctx: DevContext, args: PackedStringArray) -> String:
	if ctx.game == null or ctx.game.server == null:
		return ctx.fail("not in server mode")
	var usage := "usage: server gems <amount> [player=me|<player id>]"
	if args.size() < 2 or not args[1].is_valid_int() or int(args[1]) <= 0:
		return ctx.fail(usage)
	var body := {"requestKey": ServerLink.new_request_key(), "gems": int(args[1])}
	if args.size() > 2:
		if not args[2].begins_with("player=") or args.size() > 3:
			return ctx.fail(usage)
		var who := args[2].trim_prefix("player=")
		if who != "me":
			body["playerId"] = who
	var answer: Dictionary = await ctx.game.server.request("GrantGems", [WireJson.stringify(body)])
	if not answer["ok"]:
		return ctx.fail("POST admin/gems/grant: " + ServerLink.describe(answer["error"]))
	var data: Dictionary = answer["data"]
	return "granted %d gems to %s: %d now%s" % [int(args[1]), str(data.get("playerId", "?")), int(data.get("gems", 0)),
		" (a replay: nothing added)" if data.get("replayed", false) else ""]


## Spec challenges 3.10: `server challenges catalog put [path]`, `server challenges reward <rule id> <amount>` and
## `server challenges week pin <week key> <ids...>`, and (spec daily-challenges) `server challenges day pin <day key> <ids...>` and
## `server challenges day unpin <day key>` (economy-admin, through the API's ChallengesProxy).
func _challenges(ctx: DevContext, args: PackedStringArray) -> String:
	if ctx.game == null or ctx.game.server == null:
		return ctx.fail("not in server mode")
	var link: ServerLink = ctx.game.server
	var what := " ".join(args.slice(1, 3))
	var answer: Dictionary
	if what == "catalog put" and args.size() <= 4:
		var body: Dictionary
		if args.size() == 4:
			if not FileAccess.file_exists(args[3]):
				return ctx.fail("no file %s" % args[3])
			var json := JSON.new()   # parse() returns an error instead of printing one (a dev_run fails on engine errors)
			var parsed: Variant = json.data if json.parse(FileAccess.get_file_as_string(args[3])) == OK else null
			if not parsed is Dictionary:
				return ctx.fail("%s is not a catalog JSON" % args[3])
			body = parsed
		else:
			var commands := preload("res://game/dev/commands/challenges.gd")
			var content: ContentIndex = commands.content_of(ctx)
			var catalog: ChallengeCatalog = commands.catalog_of(ctx, content)
			if catalog == null:
				return ctx.fail(ctx.error)
			var problems := catalog.problems(content)   # as `challenges export`: never publish what it would refuse
			if not problems.is_empty():
				return ctx.fail("not sent, the catalog has problems:\n" + "\n".join(problems))
			body = catalog.to_request(content)
		answer = await link.request("PutChallengeCatalog", [WireJson.stringify(body)])
		if not answer["ok"]:
			return ctx.fail("PUT admin/challenges/catalog: " + ServerLink.describe(answer["error"]))
		return "catalog v%d in force from %s (%d entries)" % [int(answer["data"]["version"]), answer["data"]["effectiveFrom"],
			int(answer["data"]["entries"])]
	if args.size() == 4 and args[1] == "reward" and args[3].is_valid_int():
		answer = await link.request("PutChallengeRewardRule", [args[2], WireJson.stringify({"currency": "gems",
			"amount": int(args[3])})])
		if not answer["ok"]:
			return ctx.fail("PUT admin/challenges/rewards: " + ServerLink.describe(answer["error"]))
		return "reward rule %s v%d: %d %s per tier" % [answer["data"]["ruleId"], int(answer["data"]["version"]),
			int(answer["data"]["amount"]), answer["data"]["currency"]]
	if what == "week pin" and args.size() >= 5:
		answer = await link.request("PinChallengeWeek", [args[3], WireJson.stringify({"entryIds": Array(args.slice(4))})])
		if not answer["ok"]:
			return ctx.fail("PUT admin/challenges/weeks: " + ServerLink.describe(answer["error"]))
		return "week %s pinned: %s" % [args[3], ", ".join(PackedStringArray(answer["data"]["entryIds"]))]
	if what in ["day pin", "day unpin"] and args.size() >= 4 and args[3] == "today":
		args[3] = Time.get_date_string_from_unix_time(int(Time.get_unix_time_from_system()))   # the UTC day, as the server keys it
	if what == "day pin" and args.size() >= 5:
		answer = await link.request("PinChallengeDay", [args[3], WireJson.stringify({"entryIds": Array(args.slice(4))})])
		if not answer["ok"]:
			return ctx.fail("PUT admin/challenges/days: " + ServerLink.describe(answer["error"]))
		return "day %s pinned: %s" % [args[3], ", ".join(PackedStringArray(answer["data"]["entryIds"]))]
	if what == "day unpin" and args.size() == 4:
		answer = await link.request("UnpinChallengeDay", [args[3]])
		if not answer["ok"]:
			return ctx.fail("DELETE admin/challenges/days: " + ServerLink.describe(answer["error"]))
		return "day %s unpinned: drawn again" % args[3]
	return ctx.fail("usage: server challenges catalog put [path] | reward <rule id> <amount> | week pin <week key> <ids...> "
		+ "| day pin <day key> <ids...> | day unpin <day key>")


## Spec player-inbox 3.8: `server mail <player|me> "<title>" "<body>" [sender]` (ops-admin: text mail through the Inbox) and
## `server gift <player|me> <gems> "<title>" "<body>" [sender]` (economy-admin: a gift Economy holds until it is claimed). One
## request key per call; a repeated key is alreadySent.
func _send_mail(ctx: DevContext, args: PackedStringArray) -> String:
	if ctx.game == null or ctx.game.server == null:
		return ctx.fail("not in server mode")
	var link: ServerLink = ctx.game.server
	var gift := args[0] == "gift"
	var usage := "usage: server gift <player|me> <gems> \"<title>\" \"<body>\" [sender]" if gift else "usage: server mail <player|me> \"<title>\" \"<body>\" [sender]"
	var first := 3 if gift else 2   # the title's index
	if args.size() < first + 2 or args.size() > first + 3 or (gift and not args[2].is_valid_int()):
		return ctx.fail(usage)
	var player := link.player_id if args[1] == "me" else args[1]
	if player == "":
		return ctx.fail("no player id yet: sign in first (server check)")
	var body := {"requestKey": ServerLink.new_request_key(), "playerIds": [player], "title": args[first], "body": args[first + 1]}
	if args.size() > first + 2:
		body["sender"] = args[first + 2]
	if gift:
		body["gems"] = int(args[2])
	var answer: Dictionary = await link.request("SendGift" if gift else "SendInboxMail", [WireJson.stringify(body)])
	if not answer["ok"]:
		return ctx.fail("POST %s: %s" % ["admin/economy/gifts" if gift else "admin/inbox/mail", ServerLink.describe(answer["error"])])
	var data: Dictionary = answer["data"]
	return "%s to %s: %d sent, %d already sent" % ["gift of %d gems" % int(args[2]) if gift else "mail", player,
		int(data.get("sent", 0)), int(data.get("alreadySent", 0))]


## Spec economy-challenges 2.2: `server reward-reset [boss] <id> [player=me|<player id>] [reason...]`.
func _reward_reset(ctx: DevContext, args: PackedStringArray) -> String:
	if ctx.game == null or ctx.game.server == null:
		return ctx.fail("not in server mode")
	var usage := "usage: server reward-reset [boss] <id> [player=me|<player id>] [reason...]"
	var rest := args.slice(1)
	var is_boss := rest.size() > 0 and rest[0] == "boss"
	if is_boss:
		rest = rest.slice(1)
	if rest.is_empty():
		return ctx.fail(usage)
	var body := {"challengeId": _challenge_id(rest[0], is_boss)}
	var reason := PackedStringArray()
	for word in rest.slice(1):
		if word.begins_with("player=") and not body.has("playerId") and reason.is_empty():
			var who := word.trim_prefix("player=")
			if who == "me":
				who = ctx.game.server.player_id
				if who.is_empty():
					return ctx.fail("not signed in: no player id yet")
			body["playerId"] = who
		else:
			reason.append(word)
	if not reason.is_empty():
		body["reason"] = " ".join(reason)
	var answer: Dictionary = await ctx.game.server.request("ResetRewardCycle", [WireJson.stringify(body)])
	if not answer["ok"]:
		return ctx.fail("POST reward-cycles/reset: " + ServerLink.describe(answer["error"]))
	var data: Dictionary = answer["data"]
	return "reset %s for %s: generation %d (by %s)" % [data.get("challengeId", "?"),
		"everyone" if not data.has("playerId") else str(data["playerId"]), int(data.get("generation", 0)), data.get("resetBy", "?")]


## Spec dev-tools E3: the server agrees with the run: GET /runs/{id} is Active on the client's floor, and asking for
## the current floor again (a free retry) returns the client's seed. Read-only for the run.
func _check(ctx: DevContext) -> String:
	if ctx.game == null or ctx.game.server == null:
		return ctx.fail("not in server mode")
	var run := ctx.run
	if run == null or run.state == null or not run.state.seeds().server_mode():
		return ctx.fail("no server run")
	var link: ServerLink = ctx.game.server
	await link.drained()  # spec Part B: the log is all in first, so lastSeq can be compared
	var run_id := run.state.run_id
	var floor_index := run.state.floor_index
	var summary: Dictionary = await link.get_run(run_id)
	if not summary["ok"]:
		return ctx.fail("GET run: " + ServerLink.describe(summary["error"]))
	var problems := PackedStringArray()
	if str(summary["data"]["status"]) != "Active":
		problems.append("server status %s" % summary["data"]["status"])
	if int(summary["data"]["currentFloor"]) != floor_index:
		problems.append("server floor %d, client floor %d" % [int(summary["data"]["currentFloor"]), floor_index])
	if run.journal and int(summary["data"]["lastSeq"]) != run.run_log.size():
		problems.append("server lastSeq %d, client log %d" % [int(summary["data"]["lastSeq"]), run.run_log.size()])
	var again: Dictionary = await link.floor_seed(run_id, floor_index)
	if not again["ok"]:
		problems.append("floor %d again: %s" % [floor_index, ServerLink.describe(again["error"])])
	elif str(again["data"]["floorSeed"]).to_int() != int(run.state.floor_seeds.get(floor_index, -1)):
		problems.append("floor %d seed: server %s, client %s" % [floor_index, again["data"]["floorSeed"],
			run.state.floor_seeds.get(floor_index, "none")])
	if not problems.is_empty():
		return ctx.fail("server disagrees: " + "; ".join(problems))
	return "server agrees: run %s Active on floor %d, seed %s, %d action(s)" % [run_id, floor_index,
		again["data"]["floorSeed"], int(summary["data"]["lastSeq"])]


static func _describe_rule(rule: Dictionary) -> String:
	var amount := int(rule.get("amount", 0))
	var ends := " ends %s" % rule["endsAt"] if rule.has("endsAt") else ""
	return "%s: %d %s %s%s (version %d, generation %d, by %s)%s" % [rule.get("challengeId", "?"), amount,
		rule.get("currency", "?"), rule.get("cycle", "?"), ends, int(rule.get("version", 0)), int(rule.get("generation", 0)),
		rule.get("createdBy", "?"), " [retired: pays nothing]" if amount == 0 else ""]
