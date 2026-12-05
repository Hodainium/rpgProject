## Spec player-auth 6.3: how ServerLink reacts to each answer of the bridge's sign-in calls (the token store, its lock and
## Keycloak itself are C#, tested in Rpg.Client.Tests). A FakeBridge, no network, no browser.
extends TestCase

const FakeBridge = preload("res://tests/game/test_server_mode.gd").FakeBridge
const RUN_ID: String = "019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a3b"

const MENU: StringName = &"UI.Layer.Menu"

var _nodes: Array[Node] = []


func after_each() -> void:
	for node in _nodes:
		if is_instance_valid(node):
			node.queue_free()
	_nodes.clear()
	super()


static func _auth_error(reason: String, status: int) -> Array:
	return [false, {"status": status, "errorCode": null, "title": "AuthFailure", "detail": "", "reason": reason}]


func _bridge() -> FakeBridge:
	var bridge := FakeBridge.new()
	bridge.answers["GetRun"] = [[true, {"runId": RUN_ID}]]
	return bridge


func _link(bridge: FakeBridge) -> ServerLink:
	var link := ServerLink.new(bridge)
	link.retry_base_seconds = 0.01
	link.retry_max_seconds = 0.02
	link.url = "http://fake:5000"
	link.saves_dir = "user://test_auth/%d_%d" % [OS.get_process_id(), Time.get_ticks_usec()]
	link.open_url = func(_address: String) -> void: pass
	host.add_child(link)
	_nodes.append(link)
	return link


func _reasons(link: ServerLink) -> Array:
	var heard := []
	link.sign_in_needed.connect(func(reason: String) -> void: heard.append(reason))
	return heard


# --- 2.2: starting when already signed in ------------------------------------------------------------------------------------

func test_a_stored_sign_in_is_refreshed_then_the_session_starts() -> void:
	var bridge := _bridge()
	var link := _link(bridge)
	var result := await link.get_run(RUN_ID)
	eq(bridge.of("OpenTokenStore").size(), 1, "the token store opened once")
	eq(JSON.parse_string(bridge.of("OpenTokenStore")[0][1])["directory"], ProjectSettings.globalize_path("user://"), "in user://")
	eq(bridge.count("Refresh"), 1, "the stored sign-in refreshed")
	check(result["error"].get("signInRequired") != true, "no sign-in screen")
	eq([link.player_id, link.username, link.player], ["p", "tester", "tester"], "the token's sub and username")
	check(await _until(func() -> bool: return bridge.count("StartAccountSession") == 1), "then the account session")


func test_no_stored_sign_in_asks_for_the_sign_in_screen_without_an_error() -> void:
	var bridge := _bridge()
	bridge.answers["LoadStoredAccount"] = [[true, null]]
	var link := _link(bridge)
	var heard := _reasons(link)
	var result := await link.get_run(RUN_ID)
	check(ServerLink.needs_sign_in_error(result["error"]), "the call waits for a sign-in")
	eq(heard, [""], "the sign-in screen, no error line")
	eq(bridge.count("Refresh"), 0, "nothing to refresh")
	eq(bridge.count("GetRun"), 0, "no call without a token")
	check(not ServerLink.retryable(result["error"]) or not ServerLink.answered(result["error"]), "not a server refusal")


func test_a_refused_refresh_asks_to_sign_in_again() -> void:
	var bridge := _bridge()
	bridge.answers["Refresh"] = [_auth_error("SignInExpired", 401)]
	var link := _link(bridge)
	var heard := _reasons(link)
	var result := await link.get_run(RUN_ID)
	check(ServerLink.needs_sign_in_error(result["error"]), "the call waits for a sign-in")
	eq(heard, ["expired"], "\"Please sign in again\"")
	check(link.needs_sign_in, "and stays so")
	await link.get_run(RUN_ID)
	eq(bridge.count("Refresh"), 1, "no refresh again until the player signs in")


func test_keycloak_unreachable_or_a_busy_store_keeps_the_account() -> void:
	for reason in ["IdentityUnreachable", "StoreBusy"]:
		var bridge := _bridge()
		bridge.answers["Refresh"] = [_auth_error(reason, 0), "default"]
		var link := _link(bridge)
		var heard := _reasons(link)
		var result := await link.get_run(RUN_ID)
		check(ServerLink.retryable(result["error"]), "%s: retried like no answer" % reason)
		eq(heard, [], "%s: no sign-in screen" % reason)
		var again := await link.get_run(RUN_ID)
		check(again["ok"], "%s: the next server action signs in" % reason)
		eq(bridge.count("Refresh"), 2, "%s: with the kept sign-in" % reason)


# --- 2.3: every call -------------------------------------------------------------------------------------------------------

func test_a_valid_token_is_kept_and_refreshed_before_it_expires() -> void:
	var bridge := _bridge()
	var link := _link(bridge)
	await link.get_run(RUN_ID)
	await link.get_run(RUN_ID)
	eq(bridge.count("Refresh"), 1, "five minutes left: kept")
	bridge.answers["Refresh"] = [[true, {"expiresInSeconds": 59, "subject": "p", "username": "tester"}]]
	link._has_token = false
	await link.get_run(RUN_ID)
	await link.get_run(RUN_ID)
	eq(bridge.count("Refresh"), 3, "under 60 s left: every call refreshes first")


func test_concurrent_401s_refresh_once() -> void:
	var bridge := _bridge()
	var link := _link(bridge)
	await link.get_run(RUN_ID)
	var unauthorized := [false, {"status": 401, "errorCode": null, "title": "Unauthorized", "detail": ""}]
	bridge.answers["GetRun"] = [unauthorized, unauthorized, [true, {"runId": RUN_ID}]]
	var results := []
	var call := func() -> void: results.append(await link.get_run(RUN_ID))
	call.call()
	call.call()
	check(await _until(func() -> bool: return results.size() == 2), "both calls finish")
	check(results.all(func(result: Dictionary) -> bool: return result["ok"]), "both answered after the refresh")
	eq(bridge.count("Refresh"), 2, "one refresh at start, one for both 401s")


# --- 2.1 and 2.4: the sign-in screen and Sign out --------------------------------------------------------------------------

func test_sign_in_opens_the_browser_and_signs_the_player_in() -> void:
	var bridge := _bridge()
	bridge.answers["LoadStoredAccount"] = [[true, null]]
	bridge.answers["CompleteSignIn"] = [[true, {"expiresInSeconds": 300, "subject": "s-1", "username": "new-player"}]]
	var link := _link(bridge)
	var opened := []
	link.open_url = func(address: String) -> void: opened.append(address)
	await link.get_run(RUN_ID)
	check(link.needs_sign_in, "the sign-in screen")
	var result := await link.begin_sign_in()
	check(result["ok"], "signed in")
	eq(opened, ["http://127.0.0.1:1/realms/rpg-test/auth"], "the browser opened at the bridge's URL")
	eq([link.username, link.player, link.player_id], ["new-player", "new-player", "s-1"], "who signed in")
	check(not link.needs_sign_in, "no sign-in needed any more")
	check(await _until(func() -> bool: return bridge.count("StartAccountSession") == 1), "the account session starts")
	check((await link.get_run(RUN_ID))["ok"], "calls go out")


func test_cancel_ends_the_wait() -> void:
	var bridge := _bridge()
	bridge.answers["CompleteSignIn"] = [_auth_error("Cancelled", 400)]
	var link := _link(bridge)
	link.cancel_sign_in()
	var result := await link.begin_sign_in()
	check(not result["ok"], "not signed in")
	eq(str(result["error"].get("reason")), "Cancelled", "cancelled")
	eq(bridge.count("CancelSignIn"), 1, "the bridge stopped listening")


func test_sign_out_revokes_and_asks_for_the_sign_in_screen() -> void:
	var bridge := _bridge()
	var link := _link(bridge)
	await link.get_run(RUN_ID)
	var heard := _reasons(link)
	await link.sign_out()
	eq(bridge.count("SignOut"), 1, "the bridge revoked and deleted the stored sign-in")
	eq(heard, ["signed_out"], "the sign-in screen")
	eq([link.username, link.player_id, link.connected()], ["", "", false], "nobody signed in")
	var result := await link.get_run(RUN_ID)
	check(ServerLink.needs_sign_in_error(result["error"]), "calls wait for a new sign-in")
	eq(bridge.count("Refresh"), 1, "no refresh of the signed-out account")


## Review fix 2026-12-05 (spec 2.2.4): an early refresh that can't reach Keycloak keeps the still-valid token.
func test_a_failed_early_refresh_keeps_the_valid_token() -> void:
	var bridge := _bridge()
	bridge.answers["Refresh"] = [[true, {"expiresInSeconds": 50, "subject": "p", "username": "tester"}],
		_auth_error("IdentityUnreachable", 0)]
	var link := _link(bridge)
	await link.get_run(RUN_ID)
	var result := await link.get_run(RUN_ID)
	check(result["ok"], "the call went out with the token that still works")
	check(link.connected(), "still online")
	eq(bridge.count("Refresh"), 2, "the early refresh was tried")
	await link.get_run(RUN_ID)
	eq(bridge.count("Refresh"), 2, "and not again for a few seconds")


func test_a_sign_out_that_could_not_finish_keeps_the_player_signed_in() -> void:
	var bridge := _bridge()
	bridge.answers["SignOut"] = [_auth_error("StoreBusy", 0)]
	var link := _link(bridge)
	await link.get_run(RUN_ID)
	var heard := _reasons(link)
	var result := await link.sign_out()
	check(not result["ok"], "the sign-out reports the failure")
	eq(heard, [], "no sign-in screen")
	eq(link.username, "tester", "still signed in")
	check((await link.get_run(RUN_ID))["ok"], "the next call refreshes from the kept file")


## Review fix 2026-12-05: Keycloak refusing a refresh (a 429, a proxy page) is retried, never a game-server 4xx that stops a run.
func test_an_identity_refusal_is_retried_not_a_server_refusal() -> void:
	var bridge := _bridge()
	bridge.answers["Refresh"] = [_auth_error("Rejected", 400), "default"]
	var link := _link(bridge)
	var result := await link.get_run(RUN_ID)
	check(not result["ok"] and ServerLink.retryable(result["error"]), "retryable")
	check(not ServerLink.answered(result["error"]), "not an answer from the game server")
	check((await link.get_run(RUN_ID))["ok"], "the next call signs in")


func test_sign_out_forgets_the_account() -> void:
	var bridge := _bridge()
	var link := _link(bridge)
	await link.get_run(RUN_ID)
	eq(link.save_path().get_base_dir().get_file(), "tester", "the account's save folder")
	await link.sign_out()
	eq([link.player, link.account_session, link.queued().size()], ["", 0, 0], "no folder, session or queue of the old account")
	bridge.answers["CompleteSignIn"] = [[true, {"expiresInSeconds": 300, "subject": "s-2", "username": "bob"}]]
	check((await link.begin_sign_in())["ok"], "another account signs in")
	eq(link.save_path().get_base_dir().get_file(), "bob", "with its own save folder")


## Review fix 2026-12-05: another window signed another account into the shared token file; this link never switches on its own.
func test_a_refresh_that_returns_another_account_asks_to_sign_in() -> void:
	var bridge := _bridge()
	bridge.answers["Refresh"] = [[true, {"expiresInSeconds": 300, "subject": "p", "username": "tester"}],
		[true, {"expiresInSeconds": 300, "subject": "other", "username": "someone"}]]
	var link := _link(bridge)
	await link.get_run(RUN_ID)
	link._expires_ms = 0   # the token is due: the next call refreshes
	var heard := _reasons(link)
	var result := await link.get_run(RUN_ID)
	check(ServerLink.needs_sign_in_error(result["error"]), "the call waits for a sign-in")
	eq(heard, ["expired"], "\"Please sign in again\"")
	eq([link.player_id, link.username], ["p", "tester"], "still the account it held")


# --- A6: debug test accounts -----------------------------------------------------------------------------------------------

func test_a_debug_name_signs_in_the_test_account_with_its_roles() -> void:
	var bridge := _bridge()
	var link := _link(bridge)
	check(link.use_test_account("e2e-full_run", [ServerLink.ECONOMY_ADMIN_ROLE]), "a debug build takes the name")
	var result := await link.get_run(RUN_ID)
	check(result["ok"], "signed in")
	eq(JSON.parse_string(bridge.of("SignInTestAccount")[0][1]), {"name": "e2e-full_run", "roles": ["economy-admin"]},
		"the test account, with its roles")
	eq(bridge.of("OpenTokenStore").size() + bridge.count("Refresh"), 0, "no token store, no refresh")
	eq(link.player, "e2e-full_run", "its save folder is the name")


# --- the sign-in screen (3.6) ----------------------------------------------------------------------------------------------

func _game(bridge: FakeBridge) -> GameMain:
	var game: GameMain = load("res://game/game_main.tscn").instantiate()
	game.skip_animations = true
	host.add_child(game)
	_nodes.append(game)
	game.content_root = FIXTURES
	game.load_content()
	game.local_saves = false
	var link := ServerLink.new(bridge)
	link.retry_base_seconds = 0.01
	link.retry_max_seconds = 0.02
	link.url = "http://fake:5000"
	link.saves_dir = "user://test_auth/%d_%d" % [OS.get_process_id(), Time.get_ticks_usec()]
	link.open_url = func(_address: String) -> void: pass
	game.use_server(link)
	return game


func test_the_main_menu_opens_the_sign_in_screen_and_signing_in_closes_it() -> void:
	var bridge := _bridge()
	bridge.answers["LoadStoredAccount"] = [[true, null]]
	bridge.answers["GetCurrentRun"] = [[true, null]]
	var game := _game(bridge)
	check(await _until(func() -> bool: return game.ui.top(MENU) != null and String(game.ui.top(MENU).name) == "SignIn"),
		"the sign-in screen opens over the main menu")
	var screen: UIScreen = game.ui.top(MENU)
	check(not screen.get_node("%Status").visible, "no error line when nothing was stored")
	screen.get_node("%SignIn").pressed.emit()   # the fake answers within a frame: check the waiting state at once
	check(screen.get_node("%Cancel").visible and screen.get_node("%Status").text == screen.waiting_text,
		"waiting for the browser, with Cancel")
	check(await _until(func() -> bool: return String(game.ui.top(MENU).name) != "SignIn"), "signed in: back to the main menu")
	check(game.is_online() or await _until(func() -> bool: return game.is_online()), "online")
	eq(game.mode_line(), game.server_mode_format % ["http://fake:5000", "tester"], "the mode line names the account")


func test_a_refused_sign_in_says_please_sign_in_again() -> void:
	var bridge := _bridge()
	bridge.answers["Refresh"] = [_auth_error("SignInExpired", 401)]
	bridge.answers["GetCurrentRun"] = [[true, null]]
	var game := _game(bridge)
	check(await _until(func() -> bool: return game.ui.top(MENU) != null and String(game.ui.top(MENU).name) == "SignIn"),
		"the sign-in screen")
	var screen: UIScreen = game.ui.top(MENU)
	eq(screen.get_node("%Status").text, screen.expired_text, "\"Please sign in again\"")
	screen.get_node("%GoOffline").pressed.emit()
	eq(game.server, null, "Go offline: local mode")


func _popup(game: GameMain) -> Node:
	for node in game.find_children("*", "", true, false):
		if node.scene_file_path == "res://presentation/demo/ui/connecting_popup.tscn":
			return node
	return null


## User 2026-12-05: during a run nothing pops up mid-battle; the pop-up offers Sign in once the run waits on the server.
func test_during_a_run_the_pop_up_offers_sign_in_at_a_wait() -> void:
	var bridge := _bridge()
	bridge.answers["GetCurrentRun"] = [[true, null]]
	var game := _game(bridge)
	await host.get_tree().process_frame
	var popup := _popup(game)
	popup.show_after_seconds = 0.0
	game.mode = "run"   # as a run: only the mode matters to the pop-up
	game.server._need_sign_in("expired")
	await host.get_tree().process_frame
	var top: UIScreen = game.ui.top(MENU)
	check(top == null or String(top.name) != "SignIn", "no sign-in screen over the run")
	game.server.begin_wait(&"floor/test/1", "Waiting for the next floor…")
	check(await _until(func() -> bool: return popup.offers_sign_in()), "the wait offers Sign in")
	eq(popup.get_node("%Text").text, popup.sign_in_wait_text, "\"Sign in to continue\"")
	popup.get_node("%SignIn").pressed.emit()
	check(await _until(func() -> bool: return game.ui.top(MENU) != null and String(game.ui.top(MENU).name) == "SignIn"),
		"Sign in opens the screen")
	await host.get_tree().process_frame
	check(not popup.showing(), "the pop-up waits behind it")
	eq(game.ui.top(MENU).get_node("%Status").text, game.ui.top(MENU).expired_text, "with the reason")


## User 2026-12-05: a sign-in during a run must be the run's own account.
func test_a_sign_in_during_a_run_names_the_run_owner() -> void:
	var bridge := _bridge()
	var link := _link(bridge)
	await link.get_run(RUN_ID)
	link._run = RunController.new()   # a linked run (only its presence matters here)
	await link.begin_sign_in()
	eq(JSON.parse_string(bridge.of("CompleteSignIn")[0][1]), {"expectedSubject": "p"}, "only the run's account")
	link._run.free()
	link._run = null
	await link.begin_sign_in()
	eq(JSON.parse_string(bridge.of("CompleteSignIn")[1][1]), {"expectedSubject": null}, "no run: any account")


func _until(condition: Callable, frames: int = 600) -> bool:
	for frame in frames:
		if condition.call():
			return true
		await host.get_tree().process_frame
	return condition.call()
