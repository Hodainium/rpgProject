## Spec player-inbox 3.8 (dev-tools parity): the inbox headless. The summary, the prompts (as the main menu words them), acks,
## the mail, read, claim (the player's CardAccount, one key until Economy answers), delete, the mailbox screen, and waits for
## facts to land (prompts and claims arrive about a second after the fact; e2e scenarios wait on them).
extends DevCommand

const SCREEN: String = "res://presentation/demo/ui/inbox/inbox_screen.tscn"


func _init() -> void:
	name = "inbox"
	usage = "inbox [prompts | ack <id>|all | mail | read <id>|all | claim <id>|all | delete <id>|read | open | screen | notice | splash [ok] | wait prompts <n> [seconds] | wait mail <n> [seconds] | wait claimed <mail id>|all [seconds]]"
	help = "The player's inbox (server mode). No argument: the waiting prompts and the mail counts. prompts: each prompt as the main menu shows it (headline, title, gems, version). ack <id>|all: acknowledges at the version shown. mail: the mail, newest first (id, sender, title, gems, read, claimed). read <id>|all: marks read. claim <id>|all: claims the gift of that mail (or every unclaimed one) through the account, as Claim and Claim all. delete <id>|read: deletes a read and claimed mail (or all of them). open: opens the mailbox screen over the main menu; screen: what it shows. notice: the prompt notice on screen. splash [ok]: the claim splash on screen (ok presses its OK). wait prompts <n> [s]: until n prompts wait (default 30 s). wait mail <n> [s]: until the player has n mail. wait claimed <mail id>|all [s]: until that mail (or every gift) shows claimed."
	cheat = false


func run(ctx: DevContext, args: PackedStringArray) -> String:
	if ctx.game == null or ctx.game.server == null:
		return ctx.fail("not in server mode (the inbox lives on the server)")
	var link: ServerLink = ctx.game.server
	var sub := args[0] if args.size() > 0 else ""
	match sub:
		"":
			return await _summary(ctx, link)
		"prompts":
			return await _prompts(ctx, link)
		"ack":
			return await _ack(ctx, link, args)
		"mail":
			return await _mail(ctx, link)
		"read":
			return await _read(ctx, link, args)
		"claim":
			return await _claim(ctx, link, args)
		"delete":
			return await _delete(ctx, link, args)
		"open":
			var screen := _open(ctx)
			if screen == null:
				return ctx.fail("could not open the inbox screen")
			if screen.loading:
				await screen.loaded
			return _describe_screen(screen)
		"screen":
			var screen := _top(ctx)
			return _describe_screen(screen) if screen != null else ctx.fail("the inbox screen is not open (inbox open)")
		"notice":
			return _notice(ctx)
		"splash":
			return _splash(ctx, args)
		"wait":
			return await _wait(ctx, link, args)
	return ctx.fail("usage: " + usage)


func _summary(ctx: DevContext, link: ServerLink) -> String:
	var answer: Dictionary = await link.get_inbox_summary()
	if not answer["ok"]:
		return ctx.fail("GET inbox/summary: " + ServerLink.describe(answer["error"]))
	var prompts: Variant = await _load_prompts(ctx, link)
	if prompts == null:
		return ctx.fail(ctx.error)
	var mail: Dictionary = await link.get_inbox_mail(1)
	if not mail["ok"]:
		return ctx.fail("GET inbox/mail: " + ServerLink.describe(mail["error"]))
	return "%d prompt(s) waiting (%d not acknowledged here), mail %d waiting of %d" % [int(answer["data"].get("promptsWaiting", 0)),
		link.unacknowledged(prompts).size(), int(answer["data"].get("mailWaiting", 0)), int(mail["data"].get("total", 0))]


## The waiting prompts (at most 100), or null with the reason in ctx.error.
func _load_prompts(ctx: DevContext, link: ServerLink) -> Variant:
	var answer: Dictionary = await link.get_inbox_prompts()
	if not answer["ok"]:
		ctx.error = "GET inbox/prompts: " + ServerLink.describe(answer["error"])
		return null
	return answer["data"].get("prompts", [])


func _prompts(ctx: DevContext, link: ServerLink) -> String:
	var prompts: Variant = await _load_prompts(ctx, link)
	if prompts == null:
		return ctx.fail(ctx.error)
	var lines := PackedStringArray()
	for prompt: Dictionary in prompts:
		var notice := InboxWords.notice(prompt, ctx.game.content)
		lines.append("%d v%d  %s  %s  %d gems  [%s]" % [notice["id"], notice["version"], notice["headline"], notice["title"],
			notice["gems"], prompt["challengeId"]])
	return "no prompts" if lines.is_empty() else "\n".join(lines)


func _ack(ctx: DevContext, link: ServerLink, args: PackedStringArray) -> String:
	if args.size() != 2:
		return ctx.fail("usage: inbox ack <id>|all")
	var waiting: Variant = await _load_prompts(ctx, link)
	if waiting == null:
		return ctx.fail(ctx.error)
	var prompts: Array = waiting.filter(func(prompt: Dictionary) -> bool:
		return args[1] == "all" or str(int(prompt["id"])) == args[1])
	if prompts.is_empty():
		return ctx.fail("no such prompt waiting")
	var acked: Dictionary = await link.ack_inbox_prompts(prompts)
	if not acked["ok"]:
		return ctx.fail("POST inbox/prompts/ack: " + ServerLink.describe(acked["error"]))
	return "acknowledged %d prompt(s)" % prompts.size()


func _mail(ctx: DevContext, link: ServerLink) -> String:
	var answer: Dictionary = await link.get_inbox_mail()
	if not answer["ok"]:
		return ctx.fail("GET inbox/mail: " + ServerLink.describe(answer["error"]))
	var data: Dictionary = answer["data"]
	var lines := PackedStringArray(["%d / %d, %d waiting%s" % [int(data.get("total", 0)), int(data.get("max", 0)),
		int(data.get("waiting", 0)), ", more past %s" % str(data["nextBefore"]) if data.get("nextBefore") != null else ""]])
	for mail: Dictionary in data.get("mail", []):
		lines.append("%d  %s: %s%s%s%s" % [int(mail["id"]), mail["sender"], mail["title"],
			"  %d gems%s" % [int(mail["gems"]), " claimed" if mail.get("claimedAt") != null else " to claim"] if int(mail["gems"]) > 0 else "",
			"" if mail.get("readAt") != null else "  [unread]", "  gift %s" % mail["giftId"] if mail.get("giftId") != null else ""])
	return "\n".join(lines)


## The mail ids named: one id, or every mail the filter keeps ("all").
func _ids(ctx: DevContext, link: ServerLink, which: String, keep: Callable) -> Array:
	var answer: Dictionary = await link.get_inbox_mail()
	if not answer["ok"]:
		ctx.error = "GET inbox/mail: " + ServerLink.describe(answer["error"])
		return []
	return answer["data"].get("mail", []).filter(func(mail: Dictionary) -> bool:
		return (which == "all" or str(int(mail["id"])) == which) and keep.call(mail))


func _read(ctx: DevContext, link: ServerLink, args: PackedStringArray) -> String:
	if args.size() != 2:
		return ctx.fail("usage: inbox read <id>|all")
	var mail: Array = await _ids(ctx, link, args[1], func(m: Dictionary) -> bool: return m.get("readAt") == null)
	if mail.is_empty():
		return ctx.fail(ctx.error if ctx.error != "" else "nothing unread to mark")
	var answer: Dictionary = await link.mark_mail_read(mail.map(func(m: Dictionary) -> int: return int(m["id"])))
	if not answer["ok"]:
		return ctx.fail("POST inbox/mail/read: " + ServerLink.describe(answer["error"]))
	return "marked %d mail read" % mail.size()


func _claim(ctx: DevContext, link: ServerLink, args: PackedStringArray) -> String:
	if args.size() != 2:
		return ctx.fail("usage: inbox claim <id>|all")
	var mail: Array = await _ids(ctx, link, args[1], func(m: Dictionary) -> bool:
		return m.get("giftId") != null and m.get("claimedAt") == null)
	if mail.is_empty():
		return ctx.fail(ctx.error if ctx.error != "" else "no unclaimed gift to claim")
	var screen := _top(ctx)
	var answer: Dictionary
	if screen != null:
		answer = await screen.claim(mail.map(func(m: Dictionary) -> int: return int(m["id"])))   # the buttons' path
	else:
		answer = await link.card_account().run(CardAccount.CLAIM, ",".join(mail.map(func(m: Dictionary) -> String: return str(m["giftId"]))))
	if answer.is_empty():
		return ctx.fail("the screen is busy, or the mail is not on its loaded pages" if screen != null else "the account is busy")
	if not answer.get("ok", false):
		return ctx.fail("claim refused: " + ServerLink.describe(answer.get("error", {})))
	var data: Dictionary = answer["data"]
	return "claimed %d gift(s), %d already claimed: +%d gems, %d now (account version %d)" % [data.get("claimed", []).size(),
		data.get("alreadyClaimed", []).size(), int(data.get("gems", 0)), int(data.get("balance", 0)), int(data.get("accountVersion", 0))]


func _delete(ctx: DevContext, link: ServerLink, args: PackedStringArray) -> String:
	if args.size() != 2:
		return ctx.fail("usage: inbox delete <id>|read")
	if args[1] == "read":
		var all: Dictionary = await link.delete_mail([], true)
		return "deleted every read and claimed mail" if all["ok"] else ctx.fail("POST inbox/mail/delete: " + ServerLink.describe(all["error"]))
	if not args[1].is_valid_int():
		return ctx.fail("usage: inbox delete <id>|read")
	var answer: Dictionary = await link.delete_mail([int(args[1])])
	if not answer["ok"]:
		return ctx.fail("POST inbox/mail/delete: " + ServerLink.describe(answer["error"]))
	return "asked to delete mail %s (only a read, claimed mail is deleted)" % args[1]


func _wait(ctx: DevContext, link: ServerLink, args: PackedStringArray) -> String:
	if args.size() < 3 or not (args[2].is_valid_int() or (args[1] == "claimed" and args[2] == "all")):
		return ctx.fail("usage: inbox wait prompts|mail <n> [seconds] | inbox wait claimed <mail id>|all [seconds]")
	var seconds := float(args[3]) if args.size() > 3 and args[3].is_valid_float() else 30.0
	var deadline := Time.get_ticks_msec() + int(seconds * 1000.0)
	while Time.get_ticks_msec() < deadline:
		match args[1]:
			"prompts":
				var page: Dictionary = await link.get_inbox_prompts()
				if page["ok"] and page["data"].get("prompts", []).size() >= int(args[2]):
					return await _prompts(ctx, link)
			"mail":
				var page: Dictionary = await link.get_inbox_mail(1)
				if page["ok"] and int(page["data"].get("total", 0)) >= int(args[2]):
					return await _mail(ctx, link)
			"claimed":
				var page: Dictionary = await link.get_inbox_mail()
				if page["ok"] and args[2] == "all":
					var gifts: Array = page["data"].get("mail", []).filter(func(m: Dictionary) -> bool: return m.get("giftId") != null)
					if not gifts.is_empty() and gifts.all(func(m: Dictionary) -> bool: return m.get("claimedAt") != null):
						return "every gift (%d) is claimed" % gifts.size()
				elif page["ok"] and page["data"].get("mail", []).any(func(m: Dictionary) -> bool:
						return int(m["id"]) == int(args[2]) and m.get("claimedAt") != null):
					return "mail %s is claimed" % args[2]
			_:
				return ctx.fail("usage: inbox wait prompts|mail <n> [seconds] | inbox wait claimed <mail id>|all [seconds]")
		Watchdog.beat("inbox wait")
		await ctx.game.get_tree().create_timer(0.5).timeout
	return ctx.fail("timed out after %.0f s waiting for %s %s" % [seconds, args[1], args[2]])


func _notice(ctx: DevContext) -> String:
	var queue := ctx.game.ui.top(&"UI.Layer.Modal") as UINoticeQueue
	if queue == null:
		return "no notice on screen"
	var lines := PackedStringArray([queue.get_node("%Count").text if queue.has_node("%Count") else ""])
	var body := queue.get_node("%Body").get_child(0) if queue.get_node("%Body").get_child_count() > 0 else null
	if body != null and body.has_method("shown"):
		lines.append(str(body.shown()))
	var all := queue.get_node_or_null("%OkAll") as Button
	lines.append("waiting: %d%s" % [queue.waiting().size(), ", OK to all shown" if all != null and all.visible else ""])
	return "\n".join(lines)


## Spec player-inbox 3.8 (claim splash): what the splash after a claim shows; `ok` dismisses it as the player would.
func _splash(ctx: DevContext, args: PackedStringArray) -> String:
	var screen := _top(ctx)
	var splash: UINoticeQueue = screen.splash() if screen != null else null
	if splash == null:
		return ctx.fail("no claim splash on screen")
	var body: Node = splash.get_node("%Body").get_child(0) if splash.get_node("%Body").get_child_count() > 0 else null
	var shown: Dictionary = body.shown() if body != null and body.has_method("shown") else {}
	var line := "%s  %s gems%s" % [shown.get("headline", "?"), shown.get("gems", "?"),
		("  (" + str(shown["from"]) + ")") if str(shown.get("from", "")) != "" else ""]
	if args.size() > 1 and args[1] == "ok":
		(splash.get_node("%Ok") as Button).pressed.emit()
		line += "; dismissed"
	return line


static func _top(ctx: DevContext) -> Node:
	var top: UIScreen = ctx.game.ui.top(&"UI.Layer.Menu")
	return top if top != null and top.source_scene != null and top.source_scene.resource_path == SCREEN else null


static func _open(ctx: DevContext) -> Node:
	var screen := _top(ctx)
	if screen == null:
		screen = ctx.game.ui.push(&"UI.Layer.Menu", load(SCREEN))
	return screen


static func _describe_screen(screen: Node) -> String:
	var shown: Dictionary = screen.shown()
	var lines := PackedStringArray(["%s · %s gems%s" % [shown["counts"], str(shown["gems"]),
		" · " + str(shown["message"]) if str(shown["message"]) != "" else ""]])
	for mail: Dictionary in shown["mail"]:
		lines.append("%s%d %s%s%s" % ["> " if int(mail["id"]) == int(shown["selected"]) else "  ", int(mail["id"]), mail["title"],
			"  %d gems%s" % [int(mail["gems"]), " claimed" if mail["claimed"] else ""] if int(mail["gems"]) > 0 else "",
			"" if mail["read"] else "  [unread]"])
	lines.append("open: " + str(shown["view"]))
	return "\n".join(lines)
