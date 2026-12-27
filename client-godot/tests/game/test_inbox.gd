## Spec player-inbox 3.8, 6 (Godot): the prompt words, the shared components (UINoticeQueue, RewardTile, MailRow, MessageView),
## the main menu's prompts and Inbox button (the poll, OK, OK to all, the ack at the version shown, never in local mode), the
## mailbox screen (list, open marks read, Claim and Claim all through CardAccount, Claims paused, Delete only read and claimed,
## Delete read, Older mail, unavailable) and the console. A fake bridge, fixtures; nothing touches a run, a hash or a golden.
extends TestCase

const FakeBridge = preload("res://tests/game/test_server_mode.gd").FakeBridge
const MENU: StringName = &"UI.Layer.Menu"
const MODAL: StringName = &"UI.Layer.Modal"
const NOTICE: String = "res://presentation/demo/ui/inbox/notice_window.tscn"
const PROMPT: String = "res://presentation/demo/ui/inbox/challenge_notice.tscn"
const TILE: String = "res://presentation/demo/ui/inbox/reward_tile.tscn"
const ROW: String = "res://presentation/demo/ui/inbox/mail_row.tscn"
const VIEW: String = "res://presentation/demo/ui/inbox/message_view.tscn"
const SCREEN: String = "res://presentation/demo/ui/inbox/inbox_screen.tscn"
const GIFT_A: String = "019a2b3c-4d5e-7f60-8a7b-000000000001"
const GIFT_B: String = "019a2b3c-4d5e-7f60-8a7b-000000000002"

var _nodes: Array[Node] = []
var _games: Array[GameMain] = []


func after_each() -> void:
	for node in _nodes:
		if is_instance_valid(node):
			node.queue_free()
	_nodes.clear()
	for game in _games:
		if is_instance_valid(game):
			game.queue_free()
	_games.clear()
	super()


# --- helpers -----------------------------------------------------------------------------------------------------------------

static func _prompt(id: int, gems: int, challenge: String = "boss/fixture.enemy.lich", version: int = 1, weekly: bool = false) -> Dictionary:
	return {"id": id, "challengeId": challenge, "weekly": weekly, "gems": gems, "createdAt": "2026-12-09T10:00:00+00:00",
		"version": version}


## The Inbox answers with these prompts waiting, at this version of the player's inbox (spec read-optimization RS17).
static func _inbox(bridge: FakeBridge, prompts: Array, waiting: int = 0, version: int = 1) -> void:
	bridge.answers["GetInboxSummary"] = [[true, {"mailWaiting": waiting, "promptsWaiting": prompts.size(), "version": version}]]
	bridge.answers["GetInboxPrompts"] = [[true, {"prompts": prompts}]]


static func _mail(id: int, gems: int = 0, read: bool = false, claimed: bool = false, gift: String = "") -> Dictionary:
	var mail := {"id": id, "sender": "developers", "title": "Mail %d" % id, "body": "Text of mail %d.\n[b]not bold[/b]" % id,
		"gems": gems, "createdAt": "2026-12-09T10:00:00+00:00"}
	if gift != "":
		mail["giftId"] = gift
	if read:
		mail["readAt"] = "2026-12-09T11:00:00+00:00"
	if claimed:
		mail["claimedAt"] = "2026-12-09T11:00:00+00:00"
	return mail


static func _page(mail: Array, total: int = -1, next_before: Variant = null) -> Array:
	var data := {"mail": mail, "waiting": mail.filter(func(m: Dictionary) -> bool: return MailRowScript.waiting(m)).size(),
		"total": total if total >= 0 else mail.size(), "max": 100}
	if next_before != null:
		data["nextBefore"] = next_before
	return [true, data]


const MailRowScript := preload("res://presentation/demo/ui/inbox/mail_row.gd")


func _bridge() -> FakeBridge:
	var bridge := FakeBridge.new()
	bridge.answers["GetWallet"] = [[true, {"gems": 120, "accountVersion": 5}]]
	bridge.answers["StartAccountSession"] = [[true, {"session": 1, "collection": {"owned": [], "gems": 120, "dust": 0,
		"accountVersion": 5, "activeRunId": null, "activeRunStatus": null, "pity": [], "ownedPacks": []}}]]
	return bridge


func _link(bridge: FakeBridge) -> ServerLink:
	var link := ServerLink.new(bridge)
	link.retry_base_seconds = 0.01
	link.retry_max_seconds = 0.02
	link.player = "tester"
	link.url = "http://fake:5000"
	link.saves_dir = "user://test_inbox/%d_%d" % [OS.get_process_id(), Time.get_ticks_usec()]
	return link


func _game(bridge: FakeBridge = null) -> GameMain:
	var game: GameMain = load("res://game/game_main.tscn").instantiate()
	game.skip_animations = true
	game.server_save_path = "user://test_inbox/%d_%d/none.json" % [OS.get_process_id(), Time.get_ticks_usec()]
	host.add_child(game)
	_games.append(game)
	game.content_root = FIXTURES
	game.load_content()
	game.local_saves = false
	if bridge != null:
		game.use_server(_link(bridge))
	return game


func _frames(count: int) -> void:
	for i in count:
		await host.get_tree().process_frame


func _until(condition: Callable, frames: int = 600) -> bool:
	for frame in frames:
		if condition.call():
			return true
		await host.get_tree().process_frame
	return condition.call()


func _open_screen(game: GameMain) -> UIScreen:
	await _frames(2)
	var screen := game.ui.push(MENU, load(SCREEN))
	if screen != null and screen.loading:
		await screen.loaded
	return screen


func _scene(path: String) -> Node:
	var node: Node = load(path).instantiate()
	host.add_child(node)
	_nodes.append(node)
	return node


# --- words (I6) -----------------------------------------------------------------------------------------------------------------

func test_words_name_only_the_challenge_whether_weekly_and_the_reward() -> void:
	var content := ContentIndex.new(FIXTURES)
	eq(InboxWords.headline(_prompt(1, 25)), "CHALLENGE COMPLETED!", "a one-off challenge")
	eq(InboxWords.headline(_prompt(1, 25, "boss/x", 1, true)), "WEEKLY COMPLETED!", "a weekly one")
	eq(InboxWords.title(_prompt(1, 25), content), "Defeat Lich", "a boss's mark names the boss")
	eq(InboxWords.title(_prompt(1, 25, "fixture.challenge.boss_trial"), content), "Boss trial", "a catalog challenge, its name")
	var tier := _prompt(1, 25, "fixture.challenge.boss_trial")
	tier["tier"] = 3
	tier["tierCount"] = 5
	eq(InboxWords.title(tier, content), "Boss trial · Tier III", "a tier when there are several")
	tier["tierCount"] = 1
	eq(InboxWords.title(tier, content), "Boss trial", "no tier for a single-tier challenge")
	eq(InboxWords.title(_prompt(1, 25, "boss/unknown.boss"), content), "boss/unknown.boss", "an unknown boss: the id")
	eq(InboxWords.title(_prompt(1, 25, "from.a.newer.server"), null), "from.a.newer.server", "no content: the id")
	eq(InboxWords.notice(_prompt(7, 75, "boss/fixture.enemy.lich", 2), content),
		{"id": 7, "version": 2, "headline": "CHALLENGE COMPLETED!", "title": "Defeat Lich", "gems": 75}, "the notice item")


## Spec read-optimization RS24: a reward is one character's, so the prompt names it.
func test_words_name_the_character_a_reward_is_for() -> void:
	var content := ContentIndex.new(FIXTURES)
	var prompt := _prompt(1, 25)
	prompt["characterId"] = "fixture.character.binder"
	eq(InboxWords.title(prompt, content), "Defeat Lich with Binder", "the boss and the character")
	eq(InboxWords.notice(prompt, content)["title"], "Defeat Lich with Binder", "in the notice too")
	eq(InboxWords.title(prompt, content, {"with": "%s (%s)"}), "Defeat Lich (Binder)", "the screen's own text")
	prompt["challengeId"] = "fixture.challenge.boss_trial"
	eq(InboxWords.title(prompt, content), "Boss trial with Binder", "any challenge paid per character")
	prompt["characterId"] = "fixture.character.from_a_newer_server"
	eq(InboxWords.title(prompt, content), "Boss trial with fixture.character.from_a_newer_server", "an unknown character: the id")
	prompt["characterId"] = null
	eq(InboxWords.title(prompt, content), "Boss trial", "none named (an old prompt that adds up a party)")


# --- components -----------------------------------------------------------------------------------------------------------------

func test_reward_tile_shows_the_amount_and_dims_when_claimed() -> void:
	var tile := _scene(TILE)
	tile.set_item({"currency": "gems", "amount": 50, "claimed": false})
	eq(tile.shown(), {"amount": "50", "claimed": false}, "held")
	check(tile.get_node("%Icon").texture != null, "the gem icon")
	tile.set_item({"currency": "gems", "amount": 50, "claimed": true})
	eq(tile.shown(), {"amount": "50", "claimed": true}, "claimed: the check")
	check(tile.get_node("%Amount").modulate.a < 1.0, "claimed: dimmed")


func test_mail_row_states() -> void:
	var row := _scene(ROW)
	var pressed := []
	row.set_item({"mail": _mail(3, 50, false, false, GIFT_A), "age": "today", "selected": true,
		"action": func() -> void: pressed.append(3)}, null)
	eq(row.shown(), {"title": "Mail 3", "meta": "developers · today", "dot": true, "selected": true,
		"reward": {"amount": "50", "claimed": false}}, "unread, a gift to claim, selected")
	row.pressed.emit()
	eq(pressed, [3], "click selects (the screen's action)")
	row.set_item({"mail": _mail(3, 50, true, false, GIFT_A), "age": "today"}, null)
	check(row.shown()["dot"], "read but unclaimed still waits")
	row.set_item({"mail": _mail(3, 50, true, true, GIFT_A), "age": "1 day ago"}, null)
	eq([row.shown()["dot"], row.shown()["reward"]["claimed"], row.shown()["selected"]], [false, true, false], "read and claimed")
	row.set_item({"mail": _mail(4, 0, true), "age": "today"}, null)
	eq([row.shown()["dot"], row.shown()["reward"]], [false, {}], "a read text mail: no dot, no tile")


func test_message_view_shows_plain_text_rewards_and_actions() -> void:
	var view := _scene(VIEW)
	view.set_item({})
	eq(view.shown()["body"], "No message selected.", "empty")
	view.set_item({"title": "Sorry", "meta": "From support · today", "body": "[b]bold?[/b] Thanks.",
		"rewards": [{"currency": "gems", "amount": 50, "claimed": false}],
		"actions": [{"text": "Claim"}, {"text": "Delete", "disabled": true}]})
	var shown: Dictionary = view.shown()
	eq(shown["body"], "[b]bold?[/b] Thanks.", "the text as written: a Label never reads BBCode")
	check(view.get_node("%Body") is Label, "the body is a plain Label")
	eq(shown["rewards"], [{"amount": "50", "claimed": false}], "the attachment row")
	eq(shown["actions"], [{"text": "Claim", "disabled": false}, {"text": "Delete", "disabled": true}], "the action row")


func test_notice_queue_one_at_a_time_ok_and_ok_to_all() -> void:
	var game := _game()
	await _frames(2)
	var items := []
	for id in range(1, 6):
		items.append({"id": id, "headline": "CHALLENGE COMPLETED!", "title": "T%d" % id, "gems": id * 10})
	var queue := game.ui.push(MODAL, load(NOTICE), {"items": items, "content": load(PROMPT)}) as UINoticeQueue
	var heard := []
	queue.acknowledged.connect(func(acked: Array) -> void: heard.append(acked.map(func(i: Dictionary) -> int: return int(i["id"]))))
	eq(queue.get_node("%Count").text, "1 of 5", "1 of N top right")
	eq(queue.get_node("%Body").get_child(0).shown(), {"headline": "CHALLENGE COMPLETED!", "title": "T1", "gems": "10"}, "the oldest first")
	check(queue.get_node("%OkAll").visible, "OK to all past three")
	eq(queue.get_node("%OkAll").text, "OK to all (5)", "with the count")
	queue.get_node("%Ok").pressed.emit()
	eq([queue.get_node("%Count").text, queue.get_node("%Body").get_child(0).shown()["title"]], ["2 of 5", "T2"], "OK: the next")
	check(queue.handles_back(), "Back never dismisses a notice")
	queue.get_node("%Ok").pressed.emit()
	check(not queue.get_node("%OkAll").visible, "three left: no OK to all")
	queue.add([{"id": 9, "headline": "WEEKLY COMPLETED!", "title": "T9", "gems": 5}])
	eq(queue.get_node("%Count").text, "3 of 6", "a later poll adds to the queue")
	queue.get_node("%OkAll").pressed.emit()
	await _frames(2)
	eq(heard, [[1], [2], [3, 4, 5, 9]], "acknowledged: one, one, then all")
	check(game.ui.top(MODAL) == null, "the queue closed itself")


# --- the main menu (I9, I10, 2.4) -------------------------------------------------------------------------------------------------

func test_menu_shows_prompts_acks_at_the_version_and_counts_mail() -> void:
	var bridge := _bridge()
	_inbox(bridge, [_prompt(41, 75, "boss/fixture.enemy.lich", 2)], 3)
	var game := _game(bridge)
	check(await _until(func() -> bool: return game.ui.top(MODAL) is UINoticeQueue), "a prompt shows on the main menu")
	var menu := game.ui.top(MENU)
	eq(menu.get_node("%Inbox").text, "Inbox (3)", "the Inbox button counts unread or unclaimed mail")
	eq(menu.get_node("%Inbox").theme_type_variation, menu.get_node("%OpenPacks").theme_type_variation, "styled like Open packs")
	var queue := game.ui.top(MODAL) as UINoticeQueue
	eq(queue.get_node("%Body").get_child(0).shown(), {"headline": "CHALLENGE COMPLETED!", "title": "Defeat Lich", "gems": "75"},
		"the challenge, the reward, nothing else")
	check(not queue.get_node("%Count").visible, "one prompt: no 1 of 1")
	queue.get_node("%Ok").pressed.emit()
	check(await _until(func() -> bool: return bridge.count("AckInboxPrompts") == 1), "OK acknowledges")
	eq(JSON.parse_string(bridge.of("AckInboxPrompts")[0][1]), {"prompts": [{"id": 41.0, "version": 2.0}]}, "at the version shown")
	# The next poll still lists it (the ack may not have landed): it is not shown twice in this session.
	await menu.get_node("%InboxPrompts").poll()
	await _frames(2)
	check(game.ui.top(MODAL) == null, "an acknowledged prompt is not shown again")
	# A prompt changed since (a higher version) shows again.
	_inbox(bridge, [_prompt(41, 100, "boss/fixture.enemy.lich", 3)], 0, 2)
	await menu.get_node("%InboxPrompts").poll()
	check(await _until(func() -> bool: return game.ui.top(MODAL) is UINoticeQueue), "a changed prompt shows again")
	eq(menu.get_node("%Inbox").text, "Inbox", "no mail waiting: plain")


## Spec read-optimization RS24: a party of four gives four notices, each with its character; OK to all acknowledges every one.
func test_menu_shows_one_prompt_per_character() -> void:
	var bridge := _bridge()
	var names := ["Binder", "Bleeder", "Breaker", "Cantor"]
	var prompts: Array = range(4).map(func(i: int) -> Dictionary:
		var prompt := _prompt(41 + i, 25)
		prompt["characterId"] = "fixture.character." + str(names[i]).to_lower()
		return prompt)
	_inbox(bridge, prompts)
	var game := _game(bridge)
	check(await _until(func() -> bool: return game.ui.top(MODAL) is UINoticeQueue), "the prompts show on the main menu")
	var queue := game.ui.top(MODAL) as UINoticeQueue
	eq(queue.waiting().map(func(item: Dictionary) -> String: return item["title"]),
		names.map(func(who: String) -> String: return "Defeat Lich with " + who), "one per character, in order")
	eq(queue.get_node("%Body").get_child(0).shown(),
		{"headline": "CHALLENGE COMPLETED!", "title": "Defeat Lich with Binder", "gems": "25"}, "with that character's gems")
	eq(queue.get_node("%Count").text, "1 of 4", "counted")
	check(queue.get_node("%OkAll").visible, "OK to all for a full party")
	queue.get_node("%OkAll").pressed.emit()
	check(await _until(func() -> bool: return bridge.count("AckInboxPrompts") == 1), "one ack for all")
	eq(JSON.parse_string(bridge.of("AckInboxPrompts")[0][1])["prompts"].size(), 4, "with every prompt")


func test_menu_never_reads_the_inbox_in_local_mode_or_over_another_modal() -> void:
	var game := _game()
	await _frames(4)
	var menu := game.ui.top(MENU)
	eq(menu.get_node("%Inbox").text, "Inbox", "local mode: plain")
	check(menu.get_node("%Inbox").needs_online, "the Inbox needs the server")
	eq(menu.get_node("%Inbox").offline_text, "You must be online to read your inbox.", "its offline line")
	var bridge := _bridge()
	_inbox(bridge, [_prompt(1, 25)])
	game.ui.notify("Something else")   # another modal is up
	game.use_server(_link(bridge))
	check(await _until(func() -> bool: return bridge.count("GetInboxSummary") >= 1), "server mode reads the summary")
	await _frames(4)
	check(not (game.ui.top(MODAL) is UINoticeQueue), "never over another modal (the next poll tries again)")


func test_a_failed_summary_shows_nothing_and_a_failed_ack_is_retried() -> void:
	var bridge := _bridge()
	bridge.answers["GetInboxSummary"] = [[false, {"status": 503, "errorCode": 1501, "title": "Service unavailable", "detail": ""}]]
	var game := _game(bridge)
	check(await _until(func() -> bool: return bridge.count("GetInboxSummary") >= 1), "read")
	await _frames(4)
	eq([game.ui.top(MODAL), game.ui.top(MENU).get_node("%Inbox").text], [null, "Inbox"], "down: no prompts, a plain Inbox")
	var link: ServerLink = game.server
	bridge.answers["AckInboxPrompts"] = [[false, {"status": 0, "errorCode": null, "title": "offline", "detail": ""}], [true, null]]
	var answer: Dictionary = await link.ack_inbox_prompts([{"id": 5, "version": 1}])
	check(answer["ok"], "the ack went through on a retry")
	eq(bridge.count("AckInboxPrompts"), 2, "retried once")


## Spec read-optimization RS17: the prompts are loaded once per version, again after a failed load, and never while none wait.
func test_prompts_load_once_per_version() -> void:
	var bridge := _bridge()
	_inbox(bridge, [], 2, 7)
	var game := _game(bridge)
	check(await _until(func() -> bool: return bridge.count("GetInboxSummary") >= 1), "read")
	await _frames(4)
	var poller: InboxPrompts = game.ui.top(MENU).get_node("%InboxPrompts")
	await poller.poll()
	eq(bridge.count("GetInboxPrompts"), 0, "none wait: never loaded")
	_inbox(bridge, [_prompt(1, 25)], 2, 8)
	bridge.answers["GetInboxPrompts"].push_front([false, {"status": 503, "errorCode": 1501, "title": "down", "detail": ""}])
	await poller.poll()
	eq([bridge.count("GetInboxPrompts"), game.ui.top(MODAL)], [1, null], "a failed load shows nothing")
	await poller.poll()
	eq(bridge.count("GetInboxPrompts"), 2, "the next poll loads again, though the version is the same")
	check(game.ui.top(MODAL) is UINoticeQueue, "and shows it")
	await poller.poll()
	eq(bridge.count("GetInboxPrompts"), 2, "left on screen: not loaded again")
	_inbox(bridge, [_prompt(1, 25), _prompt(2, 30)], 2, 9)
	await poller.poll()
	eq([bridge.count("GetInboxPrompts"), (game.ui.top(MODAL) as UINoticeQueue).waiting().size()], [3, 2], "a new version: loaded, and added")


## 2.8: a prompt loaded under another modal waits in the client; the poll after the modal closed shows it without a second load.
func test_a_covered_prompt_shows_later_without_a_second_load() -> void:
	var bridge := _bridge()
	var game := _game()
	await _frames(4)
	_inbox(bridge, [_prompt(1, 25)])
	game.ui.notify("Something else")
	var other := game.ui.top(MODAL)
	game.use_server(_link(bridge))
	check(await _until(func() -> bool: return bridge.count("GetInboxPrompts") >= 1), "loaded")
	await _frames(4)
	eq(game.ui.top(MODAL), other, "covered")
	game.ui.remove(other)
	await _frames(2)
	var before := bridge.count("GetInboxPrompts")
	await game.ui.top(MENU).get_node("%InboxPrompts").poll()
	check(game.ui.top(MODAL) is UINoticeQueue, "shown at the next poll")
	eq(bridge.count("GetInboxPrompts"), before, "from what was loaded")


## 2.8: a prompt whose acknowledgement was not stored shows again at the next poll.
func test_a_prompt_whose_ack_failed_shows_again() -> void:
	var bridge := _bridge()
	_inbox(bridge, [_prompt(1, 25)])
	bridge.answers["AckInboxPrompts"] = [[false, {"status": 400, "errorCode": 1701, "title": "refused", "detail": ""}]]
	var game := _game(bridge)
	check(await _until(func() -> bool: return game.ui.top(MODAL) is UINoticeQueue), "shown")
	game.ui.top(MODAL).get_node("%Ok").pressed.emit()
	check(await _until(func() -> bool: return game.server.inbox_acked.is_empty()), "the ack was refused")
	await _frames(2)
	check(game.ui.top(MODAL) == null, "the notice closed")
	await game.ui.top(MENU).get_node("%InboxPrompts").poll()
	check(game.ui.top(MODAL) is UINoticeQueue, "shown again")
	eq(bridge.count("GetInboxPrompts"), 2, "loaded again after the ack ended")


## Review fix: while the summary or the prompts cannot be read, a dismissed prompt whose acknowledgement failed stays closed; it
## shows again once the Inbox answers.
func test_nothing_opens_from_an_old_load_while_the_inbox_is_down() -> void:
	var down: Array = [false, {"status": 503, "errorCode": 1501, "title": "down", "detail": ""}]
	var bridge := _bridge()
	_inbox(bridge, [_prompt(1, 25)])
	bridge.answers["AckInboxPrompts"] = [[false, {"status": 400, "errorCode": 1701, "title": "refused", "detail": ""}]]
	var game := _game(bridge)
	check(await _until(func() -> bool: return game.ui.top(MODAL) is UINoticeQueue), "shown")
	game.ui.top(MODAL).get_node("%Ok").pressed.emit()
	check(await _until(func() -> bool: return game.server.inbox_acked.is_empty()), "the ack failed")
	await _frames(2)
	var poller: InboxPrompts = game.ui.top(MENU).get_node("%InboxPrompts")
	bridge.answers["GetInboxSummary"] = [down]
	await poller.poll()
	eq(game.ui.top(MODAL), null, "no summary: nothing opens")
	_inbox(bridge, [_prompt(1, 25)], 0, 2)
	bridge.answers["GetInboxPrompts"].push_front(down)
	await poller.poll()
	eq(game.ui.top(MODAL), null, "no prompts: nothing opens")
	await poller.poll()
	check(game.ui.top(MODAL) is UINoticeQueue, "the Inbox is back: shown again")


## Review fix: OK to all on a queue grown past 100 (two devices open) goes out in acknowledgements the server takes; one that is
## refused gives back only its own prompts.
func test_an_ack_past_100_goes_out_in_parts() -> void:
	var bridge := _bridge()
	var game := _game(bridge)
	await _frames(4)
	bridge.answers["AckInboxPrompts"] = [[true, null], [false, {"status": 400, "errorCode": 1701, "title": "refused", "detail": ""}]]
	var prompts: Array = range(1, 131).map(func(id: int) -> Dictionary: return _prompt(id, 5))
	var answer: Dictionary = await game.server.ack_inbox_prompts(prompts)
	eq(bridge.of("AckInboxPrompts").map(func(call: Array) -> int: return JSON.parse_string(call[1])["prompts"].size()), [100, 30], "two parts")
	check(not answer["ok"], "a refused part is reported")
	eq(game.server.unacknowledged(prompts).map(func(prompt: Dictionary) -> int: return prompt["id"]), range(101, 131), "only its prompts wait again")


## RS18: every 15 s for the first 2 minutes on the menu, then every 60 s; coming back starts again at 15 s.
func test_the_poll_slows_down_on_an_idle_menu() -> void:
	var bridge := _bridge()
	var game := _game(bridge)
	await _frames(4)
	var poller: InboxPrompts = game.ui.top(MENU).get_node("%InboxPrompts")
	var timer: Timer = poller._timer
	eq([poller.poll_seconds, poller.idle_after_seconds, poller.idle_poll_seconds], [15.0, 120.0, 60.0], "the defaults")
	eq(timer.wait_time, 15.0, "starts at 15 s")
	for i in 7:
		timer.timeout.emit()
	eq(timer.wait_time, 15.0, "105 s: still 15 s")
	timer.timeout.emit()
	eq(timer.wait_time, 60.0, "120 s: 60 s")
	timer.timeout.emit()
	eq([timer.wait_time, timer.is_stopped()], [60.0, false], "and stays there")
	poller.stop()
	check(timer.is_stopped(), "the menu left")
	poller.start(poller.ctx, poller.link)
	eq(timer.wait_time, 15.0, "back on the menu: 15 s again")
	for i in 7:
		timer.timeout.emit()
	eq(timer.wait_time, 15.0, "counted from the return")


# --- the mailbox (2.3, 2.5) -------------------------------------------------------------------------------------------------------

func test_screen_lists_opens_the_newest_and_marks_it_read() -> void:
	var bridge := _bridge()
	bridge.answers["GetInboxMail"] = [_page([_mail(7, 50, false, false, GIFT_A), _mail(6, 0, true)])]
	var game := _game(bridge)
	var screen := await _open_screen(game)
	var shown: Dictionary = screen.shown()
	eq(shown["mail"].map(func(m: Dictionary) -> int: return m["id"]), [7, 6], "newest first")
	eq([shown["selected"], shown["counts"], shown["gems"]], [7, "2 / 100 · 1 to claim", 120], "the newest open, the header")
	eq(shown["view"]["title"], "Mail 7", "in the message view")
	eq(shown["view"]["actions"].map(func(a: Dictionary) -> String: return a["text"]), ["Claim", "Delete"], "Claim, Delete")
	eq(shown["view"]["actions"][1]["disabled"], true, "an unclaimed gift cannot be deleted")
	check(await _until(func() -> bool: return bridge.count("MarkMailRead") == 1), "opening it marks it read")
	eq(JSON.parse_string(bridge.of("MarkMailRead")[0][1]), {"ids": [7.0]}, "that mail")
	screen.open(6)
	await _frames(2)
	eq(bridge.count("MarkMailRead"), 1, "an already read mail is not marked again")


func test_claim_pays_once_through_the_account_and_counts_the_gems_up() -> void:
	var bridge := _bridge()
	bridge.answers["GetInboxMail"] = [_page([_mail(7, 50, true, false, GIFT_A), _mail(6, 25, true, false, GIFT_B)])]
	bridge.answers["ClaimGifts"] = [[true, {"claimed": [GIFT_A, GIFT_B], "alreadyClaimed": [], "gems": 75, "balance": 195,
		"accountVersion": 7}]]
	var game := _game(bridge)
	var screen := await _open_screen(game)
	var answer: Dictionary = await screen.claim_all()
	check(answer.get("ok", false), "claimed")
	var body: Dictionary = JSON.parse_string(bridge.of("ClaimGifts")[0][1])
	eq([body["giftIds"], body["session"]], [[GIFT_A, GIFT_B], 1.0], "every unclaimed gift, in the session")
	check(str(body["requestKey"]).length() == 36, "a request key")
	var shown: Dictionary = screen.shown()
	eq(shown["mail"].map(func(m: Dictionary) -> bool: return m["claimed"]), [true, true], "both claimed on screen")
	eq([shown["gems"], shown["message"], shown["counts"]], [195, "", "2 / 100 · 0 to claim"], "the gems; the splash says it, no line")
	check(screen.splash() != null, "the claim splash")
	screen.splash().get_node("%Ok").pressed.emit()
	await _frames(2)
	eq(game.server.card_account().account_version, 7, "the account version kept (5 before + 2 gifts paid)")
	await screen.claim_all()
	eq(bridge.count("ClaimGifts"), 1, "nothing left to claim: no second call")


## Claim splash (user, 2026-12-09): a claim that paid shows "REWARDS RECEIVED" with the gems and how many gifts, in the notice
## window on the Modal layer, until OK; a claim that paid nothing (every gift already claimed elsewhere) shows none.
func test_a_claim_that_paid_shows_the_splash_until_ok() -> void:
	var bridge := _bridge()
	bridge.answers["GetInboxMail"] = [_page([_mail(7, 50, true, false, GIFT_A), _mail(6, 25, true, false, GIFT_B)])]
	bridge.answers["ClaimGifts"] = [[true, {"claimed": [GIFT_A, GIFT_B], "alreadyClaimed": [], "gems": 75, "balance": 195,
		"accountVersion": 7}]]
	var game := _game(bridge)
	var screen := await _open_screen(game)
	await screen.claim_all()
	var splash: UINoticeQueue = screen.splash()
	check(splash != null and game.ui.top(MODAL) == splash, "on the Modal layer")
	var body: Node = splash.get_node("%Body").get_child(0)
	eq(body.shown(), {"headline": "REWARDS RECEIVED", "gems": "75", "from": "from 2 gifts"}, "the rewards received")
	eq(splash.get_node("%Count").visible, false, "one window, no counter")
	check(splash.handles_back(), "Back does not dismiss it")
	splash.get_node("%Ok").pressed.emit()
	check(await _until(func() -> bool: return screen.splash() == null and game.ui.top(MODAL) == null), "OK closes it")
	var console := _console(game)
	var none: Dictionary = await console.execute("inbox splash")
	check(not none["ok"], "the console: none on screen")


func test_a_claim_that_paid_nothing_shows_no_splash() -> void:
	var bridge := _bridge()
	bridge.answers["GetInboxMail"] = [_page([_mail(7, 50, true, false, GIFT_A)])]
	bridge.answers["ClaimGifts"] = [[true, {"claimed": [], "alreadyClaimed": [GIFT_A], "gems": 0, "balance": 120,
		"accountVersion": 6}]]
	var game := _game(bridge)
	var screen := await _open_screen(game)
	await screen.claim_all()
	check(screen.splash() == null, "no splash for nothing paid")


func test_claim_without_an_answer_is_resent_with_the_same_key() -> void:
	var bridge := _bridge()
	bridge.answers["GetInboxMail"] = [_page([_mail(7, 50, true, false, GIFT_A)])]
	bridge.answers["ClaimGifts"] = [[false, {"status": 0, "errorCode": null, "title": "offline", "detail": ""}],
		[true, {"claimed": [GIFT_A], "alreadyClaimed": [], "gems": 50, "balance": 170, "accountVersion": 6}]]
	var game := _game(bridge)
	var screen := await _open_screen(game)
	await screen.claim_open()
	eq(bridge.count("ClaimGifts"), 2, "re-sent once")
	eq(JSON.parse_string(bridge.of("ClaimGifts")[0][1])["requestKey"], JSON.parse_string(bridge.of("ClaimGifts")[1][1])["requestKey"],
		"with the same key, so it pays once")


func test_claims_paused_says_so_and_claims_nothing() -> void:
	var bridge := _bridge()
	bridge.answers["GetInboxMail"] = [_page([_mail(7, 50, true, false, GIFT_A)])]
	bridge.answers["ClaimGifts"] = [[false, {"status": 409, "errorCode": 1704, "title": "Claims paused", "detail": ""}]]
	var game := _game(bridge)
	var screen := await _open_screen(game)
	await screen.claim_open()
	var shown: Dictionary = screen.shown()
	eq([shown["message"], shown["mail"][0]["claimed"], shown["gems"]], ["Claiming is paused right now.", false, 120], "nothing claimed")


## Spec data-retention DR15: a gift past its 30 days is refused 1705; the mailbox is read again (its mail is gone), no error.
func test_expired_gift_refreshes_the_mailbox() -> void:
	var bridge := _bridge()
	bridge.answers["GetInboxMail"] = [_page([_mail(8, 50, true, false, GIFT_A), _mail(7, 0, true)]), _page([_mail(7, 0, true)])]
	bridge.answers["ClaimGifts"] = [[false, {"status": 409, "errorCode": 1705, "title": "Gift expired", "detail": ""}]]
	var game := _game(bridge)
	var screen := await _open_screen(game)
	var refused: Array = []
	GameplayMessages.listen(&"Message.Ui.Refused", func(_c: StringName, m: Variant) -> void: refused.append(m),
		GameplayMessageRouter.Match.EXACT, null, screen)
	await screen.claim_open()
	await _frames(2)
	var shown: Dictionary = screen.shown()
	eq([bridge.count("GetInboxMail"), shown["mail"].map(func(m: Dictionary) -> int: return m["id"]), shown["message"], shown["gems"]],
		[2, [7], "That gift has expired (gifts last 30 days).", 120], "read again: the expired gift is gone, nothing paid")
	eq(refused.size(), 0, "not refused: no error sound")


func test_delete_only_read_and_claimed_and_delete_read() -> void:
	var bridge := _bridge()
	bridge.answers["GetInboxMail"] = [_page([_mail(9, 0, false), _mail(8, 50, true, false, GIFT_A), _mail(7, 50, true, true, GIFT_B),
		_mail(6, 0, true)])]
	var game := _game(bridge)
	var screen := await _open_screen(game)   # opens 9, which marks it read
	screen.delete(8)
	await _frames(2)
	eq(bridge.count("DeleteMail"), 0, "an unclaimed gift is never deleted")
	screen.delete(7)
	check(await _until(func() -> bool: return bridge.count("DeleteMail") == 1), "a read, claimed mail is")
	eq(JSON.parse_string(bridge.of("DeleteMail")[0][1]), {"ids": [7.0]}, "that one")
	bridge.answers["GetInboxMail"] = [_page([_mail(8, 50, true, false, GIFT_A)])]   # what the server holds after Delete read
	screen.delete_read()
	check(await _until(func() -> bool: return bridge.count("DeleteMail") == 2), "Delete read")
	eq(JSON.parse_string(bridge.of("DeleteMail")[1][1]), {"allReadAndClaimed": true}, "every read and claimed mail")
	check(JSON.parse_string(bridge.of("MarkMailRead")[-1][1])["ids"].has(9.0), "the read only shown so far is sent first")
	check(await _until(func() -> bool: return bridge.count("GetInboxMail") == 2), "then the list is read again")
	await _frames(2)
	eq([screen.shown()["mail"].map(func(m: Dictionary) -> int: return m["id"]), screen.shown()["counts"]],
		[[8], "1 / 100 · 1 to claim"], "left: the unclaimed gift, the server's counts")


## Review fix: a gift claimed a moment ago is not deletable until the Inbox has the claim (a delete now would be ignored and the
## mail would come back); the next read of the list, which has it, enables Delete.
func test_a_just_claimed_gift_turns_deletable_once_the_inbox_has_the_claim() -> void:
	var bridge := _bridge()
	bridge.answers["GetInboxMail"] = [_page([_mail(7, 50, true, false, GIFT_A)]), _page([_mail(7, 50, true, true, GIFT_A)])]
	bridge.answers["ClaimGifts"] = [[true, {"claimed": [GIFT_A], "alreadyClaimed": [], "gems": 50, "balance": 170, "accountVersion": 6}]]
	var game := _game(bridge)
	var screen := await _open_screen(game)
	screen.follow_seconds = 0.05
	await screen.claim_open()
	eq(screen.shown()["view"]["actions"], [{"text": "Delete", "disabled": true}], "claimed on screen, Delete still off")
	screen.delete(7)
	await _frames(2)
	eq(bridge.count("DeleteMail"), 0, "no delete the Inbox would ignore")
	# Playtest fix: the screen follows the claim by itself until the Inbox has it (no leaving and reopening).
	check(await _until(func() -> bool: return screen.shown()["view"]["actions"] == [{"text": "Delete", "disabled": false}]),
		"the Inbox has it: Delete on without a refresh")


func test_older_mail_pages_and_unavailable_and_local_mode() -> void:
	var bridge := _bridge()
	bridge.answers["GetInboxMail"] = [_page([_mail(200, 0, true)], 2, 200), _page([_mail(3, 50, false, false, GIFT_A)], 2)]
	var game := _game(bridge)
	var screen := await _open_screen(game)
	check(screen.shown()["older"], "Older mail while there is more")
	await screen.load_older()
	eq(bridge.of("GetInboxMail")[1].slice(1), [100, 200], "the next page, before the last id")
	eq(screen.shown()["mail"].map(func(m: Dictionary) -> int: return m["id"]), [200, 3], "both pages")
	check(not screen.shown()["older"], "the last page")
	var down := _bridge()
	down.answers["GetInboxMail"] = [[false, {"status": 503, "errorCode": 1501, "title": "Service unavailable", "detail": ""}]]
	game.ui.back()
	game.use_server(_link(down))
	screen = await _open_screen(game)
	eq([screen.shown()["message"], screen.shown()["mail"]], ["The inbox is unavailable right now.", []], "down")
	game.ui.back()
	game.disconnect_server()
	screen = await _open_screen(game)
	eq(screen.shown()["message"], "You must be online to read your inbox.", "local mode")


# --- the console -------------------------------------------------------------------------------------------------------------------

func _console(game: GameMain) -> DevConsole:
	var console := DevConsole.new(host.get_tree())
	console.keep_history = false
	console.load_commands(false)
	console.attach(game)
	return console


func test_console_inbox_commands() -> void:
	var bridge := _bridge()
	_inbox(bridge, [_prompt(41, 75, "boss/fixture.enemy.lich", 2)], 1)
	bridge.answers["GetInboxMail"] = [_page([_mail(7, 50, true, false, GIFT_A)])]
	bridge.answers["ClaimGifts"] = [[true, {"claimed": [GIFT_A], "alreadyClaimed": [], "gems": 50, "balance": 170, "accountVersion": 6}]]
	bridge.answers["SendGift"] = [[true, {"sent": 1, "alreadySent": 0}]]
	var local := _game()
	await _frames(2)
	var console := _console(local)
	var refused: Dictionary = await console.execute("inbox")
	check(not refused["ok"], "local mode: refused")
	local.use_server(_link(bridge))
	await _frames(4)
	var prompts: Dictionary = await console.execute("inbox prompts")
	var counts: Dictionary = await console.execute("inbox")
	eq(counts["text"], "1 prompt(s) waiting (1 not acknowledged here), mail 1 waiting of 1", "inbox: the total is the mail list's")
	check(prompts["ok"] and prompts["text"].contains("CHALLENGE COMPLETED!  Defeat Lich  75 gems"), "inbox prompts: " + prompts["text"])
	var acked: Dictionary = await console.execute("inbox ack all")
	eq(acked["text"], "acknowledged 1 prompt(s)", "inbox ack all")
	var mail: Dictionary = await console.execute("inbox mail")
	check(mail["text"].contains("7  developers: Mail 7  50 gems to claim"), "inbox mail: " + mail["text"])
	var claimed: Dictionary = await console.execute("inbox claim all")
	check(claimed["ok"] and claimed["text"].begins_with("claimed 1 gift(s)"), "inbox claim all: " + claimed["text"])
	local.server.player_id = "019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a3b"
	var gift: Dictionary = await console.execute("server gift me 50 \"Sorry\" \"Thanks for playing.\"")
	eq(gift["text"], "gift of 50 gems to 019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a3b: 1 sent, 0 already sent", "server gift")
	var body: Dictionary = JSON.parse_string(bridge.of("SendGift")[0][1])
	eq([body["gems"], body["title"], body["body"], body["playerIds"]], [50.0, "Sorry", "Thanks for playing.",
		["019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a3b"]], "its body")
	var opened: Dictionary = await console.execute("inbox open")
	check(opened["ok"] and opened["text"].contains("1 / 100"), "inbox open: " + opened["text"])


## Review fix: a failed prompts read says why, in every command that needs it.
func test_console_says_why_the_prompts_failed() -> void:
	var bridge := _bridge()
	bridge.answers["GetInboxPrompts"] = [[false, {"status": 503, "errorCode": 1501, "title": "Service unavailable", "detail": ""}]]
	var game := _game(bridge)
	await _frames(4)
	var console := _console(game)
	for line: String in ["inbox", "inbox prompts", "inbox ack all"]:
		var answer: Dictionary = await console.execute(line)
		check(not answer["ok"] and answer["text"].contains("GET inbox/prompts: ") and answer["text"].contains("1501"), line + ": " + answer["text"])


## Review fix: deleting the open mail opens the next one as a click would (marked read, its Delete on once the read is answered).
func test_deleting_the_open_mail_opens_and_reads_the_next() -> void:
	var bridge := _bridge()
	bridge.answers["GetInboxMail"] = [_page([_mail(9, 0, true), _mail(8, 0, false)])]
	var game := _game(bridge)
	var screen := await _open_screen(game)
	eq(screen.shown()["selected"], 9, "the newest is open")
	screen.delete(9)
	check(await _until(func() -> bool: return bridge.count("DeleteMail") == 1), "deleted")
	eq(screen.shown()["selected"], 8, "the next one opens")
	check(await _until(func() -> bool: return bridge.of("MarkMailRead").any(func(call: Array) -> bool:
		return JSON.parse_string(call[1])["ids"] == [8.0])), "and is marked read")
	eq(screen.shown()["mail"][0]["read"], true, "read on screen")
