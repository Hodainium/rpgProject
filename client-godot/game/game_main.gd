## The playable client shell (spec game-skeleton 3.7): owns the content root and the RunController, and hosts the
## UI and the 3D room view. The UI is data (spec ui-framework): a UIPolicy (default
## res://presentation/demo/ui/ui_policy.tres) names the layout, the screens and the panels, and a UIManager shows them
## by UI state; screens get a UIContext instead of this node. The room view, unit view and sound board are your scenes
## with `setup(main: GameMain)` (defaults in res://presentation/demo/).
##
## Holds no game rules: every change goes through RunController. Battles are fought here with an ActionRecorder (the
## battle panel submits the player's picks) and a ViewGate (the room view plays the animations). Spec
## gameplay-messages: lines for the player go out on the GameplayMessages bus (Message.Notification), and each battle
## fought here gets a BattleMessages bridge (Message.Battle.*); the replay and trace runners never make one.
class_name GameMain
extends Node

## "menu", "run" or "end". Screens show or hide themselves.
signal mode_changed(mode: String)
## A new RunController exists (before its run starts): connect to its signals here.
signal run_changed(run: RunController)
## A battle is about to start: the battle panel drives `recorder`, the room view animates through `gate`.
signal battle_prepared(recorder: ActionRecorder, gate: ViewGate)
signal content_changed(content: ContentIndex)
## A sandbox run (spec dev-tools 2.2) was left through the run-end screen.
signal sandbox_closed
## Spec playtest-fixes B10: server mode switched on (a new link) or off (null).
signal server_changed(link: ServerLink)
## Spec player-auth 2.1: the linked server needs the player to sign in (the sign-in screen listens); `reason` as
## ServerLink.sign_in_needed gives it ("", "expired", "signed_out").
signal sign_in_needed(reason: String)
## Spec class-pick 2.5: the server refused a run start (`error` as ServerLink returns it; 1409 = a class the account lacks).
signal run_start_refused(error: Dictionary)

const VIEW_DIR: String = "res://presentation/demo/"
const UI_POLICY: String = "res://presentation/demo/ui/ui_policy.tres"
const FX_REGISTRY: String = "res://presentation/demo/fx/fx_registry.tres"
const SETTINGS_PATH: String = "user://game_main.cfg"
const CONTENT_ROOTS: Array[String] = ["res://content/", "res://tests/fixtures/"]

## Spec ui-framework: every screen and panel, as data. Empty: res://presentation/demo/ui/ui_policy.tres.
@export var ui_policy: UIPolicy
## Spec vfx-content-pass 2.2: "when this happens in a battle, play that effect" as data (damage numbers, per-type hits, heal glows,
## cast rings). Empty: the rule sets of res://presentation/demo/fx/fx_registry.tres. Not attached headless (no effects to play).
@export var fx_rules: Array[FxRuleSet] = []
## Spec playtest-fixes B9: what the connecting pop-up says while a server run starts or resumes.
@export var wait_start_text: String = "Starting the run…"
@export var wait_resume_text: String = "Resuming your run…"
## Spec card-collection 3.6, run-completion R2: shown when the player tries to leave a run that ended (won or lost) before the
## server says it is final. Spec ui-feedback row 23: a one-button dialog.
@export var leaving_blocked_text: String = "Waiting for the server…"
## Spec playtest-fixes B11: the message line once the server answers again after a server problem was shown.
## Spec main-menu M4: the mode line of the main menu and Settings.
@export var local_mode_text: String = "Local mode (offline)"
@export var server_mode_format: String = "Server mode: %s as %s"
## Card-ui playtest (2026-11-18): the connecting pop-up's text while Go online signs in again.
@export var going_online_text: String = "Connecting to the server…"
## Seconds between Go online's sign-in tries (doubled after each, up to the second number).
@export var go_online_retry_seconds: Vector2 = Vector2(1.0, 10.0)
## Event results (user, 2026-11-22): the result dialog's button.
@export var event_result_ok: String = "Continue"
## Event results: the formats of the lines an ending page and the result dialog list; none = EventResultText's defaults.
@export var event_result_text: EventResultText
## The 3D room (a Node3D with setup(main)); not UI.
@export var room_view: PackedScene
@export var unit_view: PackedScene
## UI sounds and stingers (a Node with setup(main)); ability and hit sounds come from animations and GameplayCues.
@export var sound_board: PackedScene

var content_root: String = CONTENT_ROOTS[0]
var content: ContentIndex
var run: RunController
## Spec server-authority 3.7: the link to the server (server mode), or null (local mode: no server url in the Settings,
## or headless). use_server() sets it.
var server: ServerLink
## The save folder (ServerLink.player) of the last server link this session, after Go offline: a signed-in account's
## username, which no setting holds.
var last_server_player: String = ""
var mode: String = "menu"
## The current battle's recorder (the party's input), for the dev console's battle commands.
var recorder: ActionRecorder
## The current battle's presentation gate (a battle panel created after battle_prepared reads it here).
var gate: ViewGate
## Abilities resolve without waiting for their animations (the dev script runner).
var skip_animations: bool = false
## Spec ui-framework: shows the policy's screens; null when the policy failed to load (see the error label).
var ui: UIManager
## Spec gameplay-messages: the current battle's bridge to Message.Battle.* (null between battles).
var battle_messages: BattleMessages
## Spec vfx-content-pass: the registry's tag cues (State.Broken, State.Dead...) watching this battle's units.
var battle_tag_cues: FxTagCues
## Spec auto-battle (A1): Auto plays the party's decisions for the rest of this run (the battle panel's Auto, the
## console's `auto`). Presentation state: never in RunState, a log or a hash. Each new run starts from the Settings
## default `auto_battle` (headless runs always start with Auto off, so a saved setting can't change tests or reports).
var auto_battle: bool = false:
	set(value):
		auto_battle = value
		_apply_auto()
## Spec auto-battle (A2): Auto casts ults worth casting (Settings `auto_ults`).
var auto_ults: bool = true:
	set(value):
		auto_ults = value
		_apply_auto()

var _error_label: Label
## Spec playtest-fixes B11: a server problem stays on the message line until something replaces it; once the link
## answers again (the same link, or a new one from the console's `server <url>`), the line says so.
var _server_problem_shown: bool = false
## Local mode is a debug feature (user, 2026-11-18): a player never has a local-only save and starts no run offline (New run
## needs the server, UIPushButton.debug_skips_online). True in the editor and the dev and full builds (debug), false in the
## player build; tests set it.
var debug_local_mode: bool = OS.is_debug_build()
## Spec class-pick 2.6: the dev run setup, set only by the dev console's `runsetup` (never in the player build), for this session
## only: {"content_root", "run_id", "seed"}; missing = the defaults (the first content root, the content's default run, a random
## or server-issued seed). The class pick's Lock in reads the run and the seed; `runsetup content` switches the root at once (as
## the old picker did) and `runsetup clear` switches it back.
var dev_run_setup: Dictionary = {}
## Spec main-menu M5 (D2): local-mode runs are saved after every action. Off headless (tests turn it on with their own
## `local_save_path`) and in the player build (debug_local_mode).
var local_saves: bool = DisplayServer.get_name() != "headless" and OS.is_debug_build()
## Set before the scene enters the tree: play locally even in a window, ignoring the Settings' server url (dev_run --local).
var force_local: bool = false
var local_save_path: String = LocalSave.DEFAULT_PATH
## Card-ui playtest (user, 2026-11-18): where local mode looks for the Settings player's server-mode save; "" = the default
## user://saves/<player>/run.json (tests set their own).
var server_save_path: String = ""
## While a save loads: a run that stops then keeps its file (the menu offers "Delete save").
var _loading_save: bool = false


func _ready() -> void:
	add_to_group("game_main")
	# Playtest-fixes B25: the saved graphics settings (anti-aliasing, MSAA 4× unless the player picked another; fullscreen when
	# saved on, and only when this is the game's own window, not a tool scene holding a GameMain). Headless draws nothing.
	GraphicsSettings.apply_saved(get_viewport(), get_tree().current_scene == self)
	AudioSettings.apply_saved()  # spec audio-pass 3.3: the player's bus volumes (Master, Effects, Interface)
	var settings := ConfigFile.new()
	if settings.load(SETTINGS_PATH) == OK:
		content_root = settings.get_value("game", "content_root", content_root)
	if not content_roots().has(content_root):
		content_root = CONTENT_ROOTS[0]  # e.g. the fixtures, saved in the editor, are not in an export
	var world := Node3D.new()
	world.name = "World"
	add_child(world)
	var canvas := CanvasLayer.new()
	canvas.name = "UI"
	add_child(canvas)
	var missing := PackedStringArray()
	unit_view = _view(unit_view, "unit_view", missing)
	var room := _view(room_view, "room_view_3d", missing)
	if room != null:
		_add_view(room.instantiate(), world)
	_attach_fx_rules()
	var sounds := _view(sound_board, "sound_board", missing)
	if sounds != null:
		_add_view(sounds.instantiate(), canvas)
	var problem := _build_ui(canvas)
	if not missing.is_empty():
		problem += ("\n" if problem != "" else "") + "Missing views: %s (res://presentation/demo/)." % ", ".join(missing)
	if problem != "":
		_error_label = Label.new()
		_error_label.name = "UIError"
		_error_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
		_error_label.text = problem
		canvas.add_child(_error_label)
		_error_label.set_anchors_preset(Control.PRESET_TOP_WIDE)
		push_warning("GameMain: " + problem)
	load_content()
	if DisplayServer.get_name() != "headless" and not force_local:
		use_server(ServerLink.from_settings())  # headless runs (tests, tools, the verifier) stay local
	set_mode("menu")  # spec main-menu D1: nothing resumes on its own; the main menu's Continue does


## Spec server-authority: plays in server mode through `link`, or in local mode when null.
func use_server(link: ServerLink) -> void:
	var old := server
	var changed := server != link
	server = link
	if old != null and old != link:
		last_server_player = old.player   # review fix 2026-12-05: whose server-mode save local mode's Continue offers
		old.retire()  # review fix: after the switch, so whatever its give-up wakes sees the new link; kept, never freed early
	if server != null and server.get_parent() == null:
		add_child(server)
	if changed and server != null:
		server.connection_changed.connect(_on_server_connection.bind(server))
		server.notice.connect(_on_server_notice.bind(server))
		server.sign_in_needed.connect(_on_sign_in_needed.bind(server))
	if changed:
		server_changed.emit(server)



## Spec main-menu M7: links the server `url` as `player_name` and remembers both (only once linked). "" or why not.
func connect_server(url: String, player_name: String = "") -> String:
	url = url.strip_edges()
	if url == "":
		return "Enter the server url"
	# Spec player-auth: a name (debug builds only) is a test-realm account; none is the player's own account (the sign-in screen).
	player_name = player_name.strip_edges()
	var link := ServerLink.create(url, player_name)
	if link == null:
		return "can't link (is the C# assembly built? nothing was saved)"
	save_setting(ServerLink.SETTINGS_SECTION, "url", url)
	save_setting(ServerLink.SETTINGS_SECTION, ServerLink.TEST_ACCOUNT_KEY, player_name)
	save_setting(ServerLink.SETTINGS_SECTION, "roles", "")   # review fix 2026-12-05: admin roles only by the console's `admin`
	use_server(link)
	return ""


## Spec main-menu M7: back to local mode (new runs only; the url is forgotten).
func disconnect_server() -> void:
	save_setting(ServerLink.SETTINGS_SECTION, "url", "")
	use_server(null)


## The connecting pop-up's wait while Go online signs in (it offers Go offline under it).
const GO_ONLINE_WAIT: StringName = &"server.go_online"
## Spec run-completion R10 (Q3): the menu's waits that offer Go offline (besides an account action that reconnects): Go online,
## the run start, Continue's resume and the screens' first loads.
const MENU_GO_OFFLINE_WAITS: Array[StringName] = [GO_ONLINE_WAIT, ServerLink.START_WAIT_KEY, &"resume", &"cards.collection",
	&"cards.packs", &"cards.shop", &"inbox.screen", &"challenges.screen"]
## Spec run-completion R9: the run's waits that offer Go offline, by key prefix: the floor seed at the stairs (and the previous
## floor's verification, the same wait) and the run's end. Never the rebuild, never in a battle.
const RUN_GO_OFFLINE_WAITS: Array[String] = ["floor/", "end/"]
## Spec run-completion R9: the dialog on the main menu after Go offline from a run's wait.
@export var saved_offline_text: String = "Your run is saved. Continue it when you are back online."


## Spec run-completion R9, R10: whether the connecting pop-up offers Go offline now: the newest wait is one that offers it (on the
## menu, or R9's in a run) and has lasted ServerLink.go_offline_after_seconds (an account action: since it began reconnecting).
func go_offline_offered() -> bool:
	if server == null or server.retired:
		return false
	var key := server.newest_wait_key()
	var waited := server.newest_wait_seconds()
	if mode == "menu":
		if key == CardAccount.WAIT_KEY:
			waited = server.account_reconnecting_seconds()   # -1 while it has not lost the server
		elif not MENU_GO_OFFLINE_WAITS.has(key):
			return false
	elif mode == "run":
		if not RUN_GO_OFFLINE_WAITS.any(func(prefix: String) -> bool: return String(key).begins_with(prefix)):
			return false
	else:
		return false
	return waited >= 0.0 and waited >= ServerLink.go_offline_after_seconds


## Card-ui playtest (user, 2026-11-18): the connecting pop-up's Go offline. Stops waiting for an account action (the link's
## retire(): nothing is re-sent; the next login shows what the server has), plays in local mode for this session (the Settings
## keep the url: the main menu's Go online or the next start links again) and returns to the main menu. On the main menu, and
## (spec run-completion R9) in a run while it waits at the stairs or at its end: the run is saved first, then the main menu says
## so. False when refused.
func go_offline() -> bool:
	var from_run := mode == "run" and server != null and RUN_GO_OFFLINE_WAITS.any(
		func(prefix: String) -> bool: return String(server.newest_wait_key()).begins_with(prefix))
	if mode != "menu" and not from_run:
		return false
	if from_run:
		server.save()   # the queue, seeds, snapshot and a win's end request, before the run leaves memory (F11)
	use_server(null)
	if ui != null:
		ui.close_opened(&"UI.Layer.Modal")
		ui.close_opened(&"UI.Layer.Menu")
	if from_run:
		set_mode("menu")
		show_problem(saved_offline_text)
	return true


## Spec economy-split E18: the active server run's card pool (its owned cards cannot be dusted while it runs), or null.
func active_run_card_pool() -> Variant:
	return server.active_run_card_pool() if server != null else null


## Signed in to a server that answers (the Shop and Open packs need it; card-ui playtest 2026-11-18).
func is_online() -> bool:
	return server != null and server.connected()


## The main menu offers Go online: local mode now, with a server url in the Settings (after Go offline, or an unbuilt link).
func can_go_online() -> bool:
	return server == null and str(load_setting(ServerLink.SETTINGS_SECTION, "url", "")) != ""


## Go online could not build a link.
@export var no_server_text: String = "No server is set in the Settings."
## Go online works from the main menu only (a run keeps its link).
@export var go_online_menu_text: String = "Go online from the main menu."

## go_online()'s result when the player went offline meanwhile, or another Go online is already on its way (nothing to show).
const GO_ONLINE_STOPPED: String = "stopped"
var _going_online: bool = false


## Card-ui playtest (2026-11-18): the main menu's Go online. Links the Settings' server (or signs the current link in again) and
## waits behind the connecting pop-up, retrying with the link's backoff (jitter, Retry-After) while the server gives no answer,
## a 5xx or a 429, until it answers or the player presses Go offline. "" once online, GO_ONLINE_STOPPED, or why not (a refusal
## the server means: back to local mode). `link`: tests pass a link over a fake bridge.
func go_online(link: ServerLink = null) -> String:
	if is_online():
		return ""
	if mode != "menu":
		return go_online_menu_text   # review fix: a refused sign-in must never drop a run's link
	if _going_online:
		return GO_ONLINE_STOPPED   # review fix: one Go online at a time (a double click, a key press under the pop-up)
	if server != null:
		link = server  # linked, not answering (down at start, or a call went unanswered): bring this link back
	elif link == null:
		link = ServerLink.from_settings()
		if link == null:
			return no_server_text
	if server != link:
		use_server(link)
	_going_online = true
	link.begin_wait(GO_ONLINE_WAIT, going_online_text)
	var delay := go_online_retry_seconds.x
	var result := GO_ONLINE_STOPPED
	while true:
		if server != link or link.retired:
			break  # Go offline (review fix: checked before every try, so this loop always ends)
		var signed: Dictionary = await link.reconnect()
		if server != link or link.retired:
			break
		if signed["ok"] or (ServerLink.answered(signed["error"]) and link.connected()):
			link.end_wait(GO_ONLINE_WAIT)
			result = ""
			break
		if ServerLink.needs_sign_in_error(signed["error"]):
			# Spec player-auth: no stored sign-in, or a refused one: the sign-in screen takes over (the link stays).
			link.end_wait(GO_ONLINE_WAIT)
			result = signed["error"]["title"]
			break
		if not ServerLink.retryable(signed["error"]):
			# The server refused the sign-in itself: trying again won't help. Back to local mode, the button stays.
			use_server(null)
			result = ServerLink.describe(signed["error"])
			break
		# Its own timer, not the link's (a dropped link parks its waits for good): Retry-After or the delay ±25%, capped.
		var after: Variant = signed["error"].get("retryAfterSeconds")
		var wait: float = float(after) if after != null else delay * randf_range(0.75, 1.25)
		await get_tree().create_timer(minf(wait, go_online_retry_seconds.y), true, false, true).timeout
		delay = minf(delay * 2.0, go_online_retry_seconds.y)
	_going_online = false
	return result


func _on_sign_in_needed(reason: String, link: ServerLink) -> void:
	if link == server:
		sign_in_needed.emit(reason)


func _on_server_connection(link: ServerLink) -> void:
	if link != server:
		return
	if not link.connected():
		_server_problem_shown = true
		return
	if _server_problem_shown:
		_server_problem_shown = false
		show_message("")   # the server error goes; the status line (green) says the link is back (user, 2026-11-19)


## Spec ui-framework 2.1: the UI policy's layout under `canvas`. "" or why it failed (the game still runs headless and
## from the console).
func _build_ui(canvas: CanvasLayer) -> String:
	var policy := ui_policy
	if policy == null and ResourceLoader.exists(UI_POLICY):
		policy = load(UI_POLICY) as UIPolicy
	if policy == null:
		return "No UI policy: set GameMain.ui_policy or create %s." % UI_POLICY
	ui = UIManager.new()
	ui.name = "UIManager"
	add_child(ui)
	var problem: String = ui.setup(self, policy, canvas)
	if problem != "":
		ui.queue_free()
		ui = null
		return "UI policy %s: %s" % [policy.resource_path, problem]
	return ""


## The content roots this build has: an export leaves tests/ out (spec playable-demo D5), so only res://content/.
static func content_roots() -> Array[String]:
	var roots: Array[String] = []
	roots.assign(CONTENT_ROOTS.filter(func(path: String): return DirAccess.dir_exists_absolute(path)))
	return roots


## Switches the content root (res://content/ or the test fixtures) and remembers it.
## Switches the content root and reloads the content; `persist` false keeps the Settings as they are (spec class-pick 2.6: the
## dev run setup's root is for this session only).
func set_content_root(path: String, persist: bool = true) -> void:
	content_root = path
	if persist:
		var settings := ConfigFile.new()
		settings.load(SETTINGS_PATH)
		settings.set_value("game", "content_root", path)
		settings.save(SETTINGS_PATH)
	load_content()


func load_content() -> void:
	content = ContentIndex.new(content_root)
	prepare_effects(BOOT_PREPARE_PER_FRAME, "boot")
	# The console's dev stat items (spec dev-tools 3.3), only while cheats are allowed; never in a pool.
	var dev := get_node_or_null("/root/Dev")
	if dev != null and dev.cheats_allowed() and DirAccess.dir_exists_absolute(RunController.DEV_CONTENT):
		content.add_root(RunController.DEV_CONTENT)
	if not content.problems.is_empty():
		show_message("Content problems in %s: %s" % [content_root, "; ".join(content.problems)])
	content_changed.emit(content)


## Spec card-collection 3.6: the local test collection (the console's `cards local`): the item pool local runs start with, or
## null (everything, today's behaviour). Not ownership and never sent anywhere: a server run takes only the server's pool.
var local_card_pool: Variant = null


## Starts a run with the chosen characters (ids) and a seed typed as a decimal string. "" or the error.
## `run_id` picks the RunStructure (spec playable-demo 2.2); empty = the only or the default one.
## In server mode the seed is ignored: the server opens the run and issues every floor seed; "" returns at once and the
## run starts when the server answers (the connecting pop-up meanwhile; a refusal shows as a Notification).
## Spec vfx-stencil 3.4: compile the effect shader copies every battle of the content can need, before any battle: at boot (the
## main menu, a few copies a frame, `BOOT_PREPARE_PER_FRAME`) and again at run start (whatever boot has not finished). Inert
## headless, with stencil off or before the room view's camera exists.
const BOOT_PREPARE_PER_FRAME := 2


func prepare_effects(per_frame: int, label: String) -> void:
	var camera := get_viewport().get_camera_3d() if is_inside_tree() else null
	if content == null or camera == null:
		return
	var largest := 0
	for encounter in content.encounters.values():
		largest = maxi(largest, (encounter as EncounterDefinition).slots.size())
	FxManager.prepare_stencil(camera, StencilIds.values_for(largest), per_frame, label)


func start_run(character_ids: Array, seed_text: String, run_id: StringName = &"") -> String:
	prepare_effects(8, "run start")
	if server != null:
		_start_server_run(character_ids, run_id)
		return ""
	_new_run()
	var error := run.start_run(content, character_ids, seed_text, run_id, local_card_pool)
	if error != "":
		set_mode("end")
	return error


## Spec server-authority 2.1: POST /runs, then the run plays floor 0 from the issued seed; later floors ask the link.
func _start_server_run(character_ids: Array, run_id: StringName) -> void:
	var picked := RunController.pick_run(content, run_id)
	if picked["error"] != "":
		show_problem(picked["error"])  # row 22: the class pick shows only a 1409 itself
		run_start_refused.emit({"status": -1, "local": true, "title": picked["error"]})
		return
	var structure_id := String(picked["run"].id)
	var link := server
	link.begin_wait(ServerLink.START_WAIT_KEY, wait_start_text)
	# Spec economy-split 3.9: on the main menu a 503 waits under the pop-up's Go offline; elsewhere (Play again on the run-end
	# screen) Go offline is not offered, so the start gives up after a few tries and says why (review).
	var result := await link.start_run(RulesetVersion.current(), structure_id, character_ids, mode == "menu")
	link.end_wait(ServerLink.START_WAIT_KEY)
	if not result["ok"]:
		_server_problem_shown = true
		# Spec ui-feedback row 22: a dialog in plain words; a 1409 the class pick shows itself, a 1412 the connecting
		# pop-up's own dialog (Use it here / Go offline).
		var code: Variant = result["error"].get("errorCode")
		if code != null and int(code) in [1409, 1412]:
			show_message("Server: " + ServerLink.describe(result["error"]))
		else:
			show_problem(ServerLink.describe(result["error"]))
		run_start_refused.emit(result["error"])
		return
	var server_run_id := str(result["data"]["runId"])
	_new_run()
	server.link(run, server_run_id)
	var error := run.start_server_run(content, character_ids, server_run_id, str(result["data"]["floorSeed"]).to_int(),
		StringName(structure_id), result["data"].get("cardPool"))  # spec card-collection 2.5: the server's pool, or none
	if error != "":
		set_mode("end")


## Spec server-authority 2.4: continues the player's current server run, if there is one: from the local save when
## it is this run's and up to date, else rebuilt from the server's log. "" (resumed, or nothing to resume) or the
## error (also shown as a Notification).
func resume_server_run() -> String:
	if server == null:
		return "not in server mode"
	var link := server
	link.begin_wait(&"resume", wait_resume_text)
	var error := await _resume_server_run(link)
	link.end_wait(&"resume")
	return error


func _resume_server_run(link: ServerLink) -> String:
	var current := await link.get_current_run()
	if not current["ok"]:
		_server_problem_shown = true
		show_message("Server: " + ServerLink.describe(current["error"]))
		return ServerLink.describe(current["error"])
	if current["data"] == null:
		return ""
	_new_run()
	var error := await link.resume_into(run, content, current["data"])
	if error != "":
		show_message("Server: " + error)
		set_mode("menu")
	return error


## Plays one room or hand-made floor (spec dev-tools 2.2). "" or the error.
func start_sandbox(request: SandboxRequest) -> String:
	_new_run()
	var error := run.start_sandbox(content, request)
	if error != "":
		set_mode("end")
	return error


## The content root's runs for a picker, sorted by id: [{"id", "name", "default"}] (default = what an empty id starts).
func runs() -> Array[Dictionary]:
	var result: Array[Dictionary] = []
	if content == null:
		return result
	var default_id: StringName = &""
	var picked := RunController.pick_run(content)
	if picked["error"] == "":
		default_id = picked["run"].id
	var ids := content.runs.keys()
	ids.sort_custom(func(a, b) -> bool: return String(a) < String(b))
	for id in ids:
		var structure: RunStructure = content.runs[id]
		result.append({"id": id, "name": structure.display_name if structure.display_name != "" else String(id),
			"default": id == default_id})
	return result


func _new_run() -> void:
	if run != null:
		run.queue_free()
	run = RunController.new()
	run.name = "Run"
	add_child(run)
	run.stopped.connect(_on_run_stopped)
	run.action_committed.connect(save_local_run)
	run.battle_requested.connect(_on_battle_requested)
	run.event_resolved.connect(_on_event_resolved)
	if event_result_text != null:
		run.result_text = event_result_text
	run.battle_started.connect(_on_battle_started)
	run.battle_finished.connect(func(_outcome):
		battle_messages = null
		if battle_tag_cues != null:  # playtest-fixes B22: the battle's teardown removes tags; no recover/stand-up looks after it
			battle_tag_cues.detach()
			battle_tag_cues = null)
	run.run_ended.connect(func(_status):
		delete_local_save()
		set_mode("end"))
	var windowed := DisplayServer.get_name() != "headless"
	auto_ults = load_setting("settings", "auto_ults", true)
	auto_battle = windowed and load_setting("settings", "auto_battle", false)
	show_message("")
	run_changed.emit(run)
	set_mode("run")


## Spec auto-battle: the player's Auto policy with the current options (the content root tells consumables apart).
func make_autopilot() -> AutoPolicy:
	var options := AutoPolicy.Options.new()
	options.ults = auto_ults
	return AutoPolicy.new(options, content)


## Gives the current battle's recorder an autopilot while Auto is on, or takes it away.
func _apply_auto() -> void:
	if recorder == null:
		return
	if auto_battle:
		recorder.autopilot = make_autopilot()
	elif recorder.autopilot != null:
		recorder.autopilot = null


## A player setting from user://game_main.cfg (the menu's last party, battle speed…); `fallback` when unset.
static func load_setting(section: String, key: String, fallback: Variant) -> Variant:
	var settings := ConfigFile.new()
	settings.load(SETTINGS_PATH)
	return settings.get_value(section, key, fallback)


static func save_setting(section: String, key: String, value: Variant) -> void:
	var settings := ConfigFile.new()
	settings.load(SETTINGS_PATH)
	settings.set_value(section, key, value)
	settings.save(SETTINGS_PATH)


# --- Local saves and Continue (spec main-menu) --------------------------------------------------------------------

## Whether the run in memory is a local-mode run that gets a save (not a sandbox, not a server run, not ended).
func _saves_this_run() -> bool:
	return local_saves and debug_local_mode and run != null and run.state != null and not run.journal and not run.state.sandbox \
		and not run.state.seeds().server_mode() and run.state.status == RunState.ACTIVE and run.runner_error == ""


## Rewrites the local save from the run in memory (after every player action, and on Save and quit).
func save_local_run() -> void:
	if _saves_this_run():
		LocalSave.write(local_save_path, run, content)


func delete_local_save() -> void:
	if local_saves and not _loading_save:
		LocalSave.delete(local_save_path)


## Spec main-menu M4: "Local mode (offline)" or "Server mode: <url> as <player>".
func mode_line() -> String:
	return local_mode_text if server == null else server_mode_format % [server.url, server.player]


static func _no_continue(reason: String) -> Dictionary:
	return {"enabled": false, "reason": reason, "tag": "", "subtitle": "", "older": false}


## What the main menu's Continue shows (spec main-menu M3, M11): {"enabled", "reason", "tag", "subtitle", "older"}.
## reason: "" (enabled), "none", "unreadable", "unreachable", "verifying". tag: "Local" or "Synced". Server mode asks
## GET /runs/current (so this awaits); local mode reads the save file.
func can_continue() -> Dictionary:
	if server == null:
		# A local-mode save only in a debug build; the player build offers only the online run's copy on this computer.
		var read := LocalSave.read(local_save_path) if debug_local_mode else {"state": "none"}
		if read["state"] == "none":
			# Card-ui playtest (user, 2026-11-18): offline (after Go offline) the server-mode save can be played unsynced, as when
			# the server can't be reached at start; it syncs once the server answers, which drops it if its copy is newer.
			var unsynced := _offline_server_save()
			if not unsynced.is_empty():
				return {"enabled": true, "reason": "", "tag": "Offline", "older": false,
					"subtitle": "%s · not synced" % _server_save_text(unsynced)}
			var finished := _offline_server_save(true)
			if not finished.is_empty():
				return _completion_continue(finished, true)   # spec run-completion R7: finished offline, completed online
		if read["state"] != "ok":
			return _no_continue("none" if read["state"] == "none" else "unreadable")
		var saved: Dictionary = read["data"]
		var summary: Dictionary = saved["summary"]
		return {"enabled": true, "reason": "", "tag": "Local", "older": saved.get("rulesetVersion", "") != RulesetVersion.current(),
			"subtitle": "%s · floor %d · %s · %s" % [summary.get("runName", "?"), int(summary.get("floor", 1)),
				", ".join(PackedStringArray(summary.get("party", []))), ago(str(saved.get("savedAt", "")))]}
	var link := server
	var current := await link.get_current_run()
	if link != server:
		return _no_continue("unreachable")
	var finished := await _pending_completion(link, current)
	if link != server:
		return _no_continue("unreachable")
	if not finished.is_empty():
		return _completion_continue(finished["saved"], finished["offline"])
	if not current["ok"]:
		# No answer: the server-mode save can still be played offline (it syncs once the server answers).
		var offline := _offline_continue(link)
		return offline if not offline.is_empty() and ServerLink.retryable(current["error"]) else _no_continue("unreachable")
	if current["data"] == null:
		return _no_continue("none")
	var data: Dictionary = current["data"]
	var status := str(data.get("status", ""))
	# A won run waiting for its verdict is continued from the save that holds its end (spec run-completion R7, above); without
	# that save there is nothing to show.
	if status != "Active":
		return _no_continue("verifying" if status == "Verifying" else "none")
	var text := "floor %d · started %s" % [int(data.get("currentFloor", 0)) + 1, ago(str(data.get("startedAt", "")))]
	var local := link.load_save()
	if not local.is_empty() and str(local.get("runId", "")) == str(data.get("runId", "")):
		text = _server_save_text(local) + " · started " + ago(str(data.get("startedAt", "")))
	return {"enabled": true, "reason": "", "tag": "Synced", "subtitle": text, "older": false}


## Whose server-mode save local mode offers: the debug test account named in the Settings, else the account of the last
## server link this session (after Go offline); "" when neither.
func offline_player_name() -> String:
	var test_account := str(load_setting(ServerLink.SETTINGS_SECTION, ServerLink.TEST_ACCOUNT_KEY, ""))
	return test_account if test_account != "" and OS.is_debug_build() else last_server_player


## The Settings player's server-mode save while in local mode, when its run is still active (or, with `finished`, when it ended
## and is not final yet: spec run-completion), or {}.
func _offline_server_save(finished: bool = false) -> Dictionary:
	var path := server_save_path
	if path == "":
		var url := str(load_setting(ServerLink.SETTINGS_SECTION, "url", ""))
		var player := offline_player_name()
		if url == "":
			return {}
		if player == "":
			return {}   # spec player-auth: no name is the player's own account; its save is found once linked (username)
		path = "user://saves".path_join(player).path_join("run.json")
	var saved := ServerLink.read_save(path)
	if saved.is_empty():
		return {}
	if finished != ServerLink.save_finished(saved) or (not finished and str(saved.get("snapshot", {}).get("run", {}).get("status", "")) != RunState.ACTIVE):
		return {}
	return saved


# --- Spec run-completion: a run that ended but is not final on the server yet ------------------------------------

## The Continue subtitle's ending for such a run (R7).
@export var not_completed_text: String = "not completed"
## R6: New run's warning, and its buttons.
@export var pending_completion_text: String = "Your last run is not completed."
@export var pending_continue_text: String = "Continue"
@export var pending_cancel_text: String = "Cancel"


## The link's save when it holds a run that ended (won or lost) whose end screen the player has not seen: {"saved", "offline"} or
## {}. `current`: GET /runs/current's answer (the call that also signs in, so the save's folder is known). No answer: still
## pending (offline). Already final on the server (the player was away meanwhile): still offered, and Continue shows the end
## screen after one poll (spec 2.2; review fix). The server's copy gone (404), abandoned, or ahead of the save: dropped.
func _pending_completion(link: ServerLink, current: Dictionary) -> Dictionary:
	var saved := link.load_save()
	if saved.is_empty() or not ServerLink.save_finished(saved):
		return {}
	if not current["ok"] and ServerLink.retryable(current["error"]):
		return {"saved": saved, "offline": true}
	var answer: Dictionary = await link.get_run(str(saved.get("runId", "")))
	if not answer["ok"]:
		if ServerLink.answered(answer["error"]) and int(answer["error"].get("status", 0)) == 404:
			link.forget_save()
			return {}
		return {"saved": saved, "offline": true}
	var data: Dictionary = answer["data"] if answer["data"] is Dictionary else {}
	var status := str(data.get("status", ""))
	if status == "Abandoned" or ServerLink.save_seq(saved) < int(data.get("lastSeq", 0)):
		link.forget_save()   # abandoned, or behind the server's log (it holds everything the save does, and more)
		return {}
	return {"saved": saved, "offline": false}


func _completion_continue(saved: Dictionary, offline: bool) -> Dictionary:
	return {"enabled": true, "reason": "", "tag": "Offline" if offline else "Synced", "older": false, "completion": true,
		"subtitle": "%s · %s" % [_completion_text(saved), not_completed_text]}


## "The Descent · floor 4" (the floor the run ended on).
func _completion_text(saved: Dictionary) -> String:
	var in_save: Dictionary = saved.get("snapshot", {}).get("run", {})
	var structure = content.runs.get(StringName(in_save.get("structure", ""))) if content != null else null
	return "%s · floor %d" % [structure.display_name if structure != null and structure.display_name != ""
		else str(in_save.get("structure", "?")), int(in_save.get("floor", 0)) + 1]


## Spec run-completion R6: whether the player's save holds a run that ended and is not final, which New run must not abandon.
func pending_completion() -> bool:
	if server == null:
		return not _offline_server_save(true).is_empty()
	var link := server
	if link.player != "" and not ServerLink.save_finished(link.load_save()):
		return false   # signed in (the save's folder is known) and nothing finished there: no need to ask the server
	var current := await link.get_current_run()
	if link != server:
		return false
	return not (await _pending_completion(link, current)).is_empty()


## Spec run-completion R6: New run and the class pick's Lock in ask this first. With a pending run, the warning "Your last run is
## not completed." (Continue / Cancel); Continue completes it (R7). True when the caller must not start a run.
func offer_pending_completion() -> bool:
	if not await pending_completion():
		return false
	if ui != null and await ui.confirm(pending_completion_text, pending_continue_text, pending_cancel_text):
		await continue_completion()
	return true


## Spec run-completion R7: Continue for a run that ended and is not final: loads it at its end from the save and waits on
## "Waiting for the server…" until the server makes it final, then the run-end screen. In local mode (after Go offline) the
## Settings' server is linked again first (`link`: tests pass one over a fake bridge). "" or the error.
func continue_completion(link: ServerLink = null) -> String:
	if server == null:
		var finished := _offline_server_save(true)
		if finished.is_empty():
			return "No run to continue"
		if link == null:
			link = ServerLink.from_settings()
		if link == null:
			return no_server_text
		if link.player == "":
			link.player = str(finished.get("player", ""))   # review fix: the own account's name comes at sign-in; the save is found now
		use_server(link)
	_new_run()
	var error := server.resume_completion(run, content)
	if error != "":
		show_message("Server: " + error)
		set_mode("menu")
	return error


## The Continue info for the player's server-mode save when the server can't be reached, or {} when there is no
## continuable save (none, ended, or another schema).
func _offline_continue(link: ServerLink) -> Dictionary:
	var saved := link.load_save()
	if saved.is_empty() or str(saved.get("snapshot", {}).get("run", {}).get("status", "")) != RunState.ACTIVE:
		return {}
	return {"enabled": true, "reason": "", "tag": "Offline", "older": false,
		"subtitle": "%s · not synced" % _server_save_text(saved)}


## "The Descent · floor 3 · Warrior, Cleric" from a ServerLink save.
func _server_save_text(saved: Dictionary) -> String:
	var in_save: Dictionary = saved.get("snapshot", {}).get("run", {})
	var names := PackedStringArray()
	for member in in_save.get("party", []):
		var character = content.characters.get(StringName(member["character"])) if content != null else null
		names.append(character.display_name if character != null and character.display_name != "" else str(member["character"]))
	var structure = content.runs.get(StringName(in_save.get("structure", ""))) if content != null else null
	return "%s · floor %d · %s" % [structure.display_name if structure != null and structure.display_name != ""
		else str(in_save.get("structure", "?")), int(in_save.get("floor", 0)) + 1, ", ".join(names)]


## "12 min ago" for an ISO UTC time ("" when unknown).
static func ago(iso: String) -> String:
	if iso == "":
		return ""
	var then := Time.get_unix_time_from_datetime_string(iso.left(19))
	var seconds := maxi(int(Time.get_unix_time_from_system() - then), 0)
	if seconds < 60:
		return "just now"
	if seconds < 3600:
		return "%d min ago" % (seconds / 60)
	if seconds < 86400:
		return "%d h ago" % (seconds / 3600)
	return "%d d ago" % (seconds / 86400)


## Spec main-menu (offline Continue): plays the server-mode save without asking the server. Its actions upload when the
## server answers; a save the server has moved past is refused then (rebuilt from the server, or the run stops).
func continue_server_offline(link: ServerLink = null) -> String:
	if server == null:
		# Local mode with the Settings player's server-mode save: link the Settings' server again (it syncs once it answers;
		# `link`: tests pass one over a fake bridge).
		if _offline_server_save().is_empty():
			return "not in server mode"
		if link == null:
			link = ServerLink.from_settings()
		if link == null:
			return no_server_text
		use_server(link)
	_new_run()
	var error := server.resume_offline(run, content)
	if error != "":
		show_message("Server: " + error)
		set_mode("menu")
	return error


## Continues the local save in a new RunController (like a resume from a server save). "" or the error; on an error
## the save stays and the mode goes back to "menu".
func continue_local_run() -> String:
	if not debug_local_mode:
		return "No saved run"  # local-mode saves are a debug feature
	var read := LocalSave.read(local_save_path)
	if read["state"] != "ok":
		return "The saved run couldn't be read" if read["state"] == "bad" else "No saved run"
	var damaged := RunState.save_pool_problem(read["data"])
	if damaged != "":
		return damaged + "; it can't be continued"  # a local test pool is not recoverable from anywhere else
	_loading_save = true
	_new_run()
	var error := run.load_snapshot(content, read["data"]["snapshot"], read["data"].get("cardPool"))
	_loading_save = false
	if error != "":
		set_mode("menu")
		return error
	run.announce_resumed()
	return ""


## Spec card-collection 3.6, run-completion R2: a server run that ended (won or lost) waits for the server to make it final and the
## player cannot leave to the main menu until it has (Go offline at that wait saves it, R9): the verdict decides what the run is
## worth, and a rolled-back run goes on playing. Closing the game is allowed; Continue brings the same wait back. True from the
## end until the run-end screen.
func leaving_blocked() -> bool:
	return server != null and mode == "run" and run != null and run.state != null \
		and run.state.status in [RunState.WON, RunState.LOST]


func _blocked_message() -> void:
	show_problem(leaving_blocked_text)


## Spec main-menu M9: leaves the run for the main menu with the run saved (local mode: the file is written now).
func save_and_quit() -> void:
	if leaving_blocked():
		_blocked_message()
		return
	save_local_run()
	back_to_menu()


## Spec main-menu M9 (local mode): the run is dropped with its save.
func abandon_local_run() -> void:
	delete_local_save()
	back_to_menu()


func back_to_menu() -> void:
	if leaving_blocked():
		_blocked_message()
		return
	if run != null and run.state != null and run.state.sandbox:
		sandbox_closed.emit()
	set_mode("menu")


func set_mode(new_mode: String) -> void:
	mode = new_mode
	if new_mode == "menu":
		FxManager.stop_all()  # spec vfx-framework: no looping aura outlives its run
	mode_changed.emit(mode)


## A line for the log (content problems, run warnings, what just happened): broadcast on Message.Notification. Spec
## ui-feedback: nothing on screen listens to it (the message line is gone); the dev console logs it in debug builds and
## the console's `messages` shows it. "" says nothing.
func show_message(text: String) -> void:
	GameplayMessages.broadcast(GameplayMessageRouter.NOTIFICATION, NotificationMessage.make(text))
	_dev_log(text)


## Event results (user, 2026-11-22): a choice ended its event; the result dialog says what it changed.
func _on_event_resolved(result: Dictionary) -> void:
	if ui == null:
		return
	var parts := PackedStringArray([result.get("title", "")])
	if str(result.get("text", "")) != "":
		parts.append(str(result["text"]))
	if not result.get("lines", PackedStringArray()).is_empty():
		parts.append("\n".join(result["lines"]))
	ui.notify("\n\n".join(parts), event_result_ok)


## Spec ui-feedback 2.4 (rows 22-24): a rare, important problem: a one-button dialog (UIManager.notify) with `text`, and
## the same text on Message.Notification for the log.
func show_problem(text: String) -> void:
	show_message(text)
	if ui != null and text != "":
		ui.notify(text)


## The last refusal (for the console's `ui refused`): {"text", "instigator", "data"}; {} before any.
var last_refusal: Dictionary = {}


## A player's action was refused: Message.Ui.Refused (the refused sound; the screen that owns `data.target` flashes it,
## spec ui-feedback 2.2) with Verb.Refuse, `instigator` (who tried) and `data` plus "text". Nothing is written on screen:
## the text goes to the dev console in debug builds. Screens refuse through this, never by playing a sound themselves;
## `data` comes from UIRefusal.
func refuse(text: String, instigator: StringName = &"", data: Dictionary = {}) -> void:
	var extras := data.duplicate()
	extras["text"] = text
	last_refusal = {"text": text, "instigator": instigator, "data": data.duplicate()}
	_dev_log("refused: %s%s" % [text, " [%s]" % data.get(UIRefusal.TARGET) if data.has(UIRefusal.TARGET) else ""])
	GameplayMessages.broadcast(GameplayMessageRouter.UI_REFUSED,
		VerbMessage.make(&"Verb.Refuse", instigator, &"", 0, [], extras))


## Spec ui-feedback rows 26, 27: a line for the developer, in the dev console's log in debug builds; nothing in the player
## build and nothing on screen.
func _dev_log(text: String) -> void:
	if text == "" or not OS.is_debug_build():
		return
	var dev := get_node_or_null("/root/Dev")
	if dev != null and dev.get("console") != null:
		dev.console.log_line(text)


## Spec vfx-content-pass 2.2: the battle effect rules listen on the message bus for as long as the game shell lives.
func _attach_fx_rules() -> void:
	var service := get_node_or_null("/root/FxManager") as FxService
	if service == null or not service.enabled:
		return
	if fx_rules.is_empty() and ResourceLoader.exists(FX_REGISTRY):
		var registry := load(FX_REGISTRY) as FxRegistry
		if registry != null:
			fx_rules.append_array(registry.all_rule_sets())
	for rules in fx_rules:
		rules.attach(self)


## A runner error stopped the run (its text went out as a Notification): show the end screen, under a dialog with the
## error (spec ui-feedback row 24). Outside a run (Save and quit while the queue still drains) the dialog alone says it.
## Deferred: `stopped` can fire deep inside run code or a screen's refresh; the UI's own deferred apply (the end screen)
## runs first, the dialog opens over it.
func _on_run_stopped(error: String) -> void:
	delete_local_save()
	if mode == "run":
		set_mode("end")
	if ui != null and error != "":
		ui.notify.call_deferred(error)


## Spec ui-feedback: the server link's rare notices (a run rebuilt or rolled back) as a one-button dialog (already on
## Message.Notification for the log).
func _on_server_notice(text: String, link: ServerLink) -> void:
	if link == server and ui != null and text != "":
		ui.notify.call_deferred(text)


func _on_battle_started(battle: Battle) -> void:
	battle_messages = BattleMessages.new()
	battle_messages.attach(battle, StringName(str(run.pending_battle.get("encounter", ""))), GameplayMessages)
	var service := get_node_or_null("/root/FxManager") as FxService
	if battle_tag_cues != null:
		battle_tag_cues.detach()  # the last battle's watchers and looks go before this battle's start
		battle_tag_cues = null
	if service != null and service.enabled and ResourceLoader.exists(FX_REGISTRY):
		battle_tag_cues = FxTagCues.new()
		battle_tag_cues.attach(battle, (load(FX_REGISTRY) as FxRegistry).all_tag_cues())


func _on_battle_requested(_snapshot: Dictionary) -> void:
	recorder = ActionRecorder.new()
	gate = ViewGate.new()
	# Playtest-fixes B18: the battle pacing, from the Settings (the console's `pace` changes them).
	ViewGate.apply_settings(gate)
	_apply_auto()
	battle_prepared.emit(recorder, gate)
	if skip_animations:
		gate.skip_all = true
	await get_tree().process_frame
	# Spec floor-rooms: a wave chained inside fight(), or a rebuild that restored a pending battle, may ask again; only one
	# fight runs, on the pending battle as it is now.
	if run == null or run.pending_battle.is_empty() or run.current_battle != null:
		return
	await run.fight(recorder, gate)


func _view(scene: PackedScene, file_name: String, missing: PackedStringArray) -> PackedScene:
	if scene != null:
		return scene
	var path := VIEW_DIR + file_name + ".tscn"
	if ResourceLoader.exists(path):
		return load(path)
	missing.append(file_name)
	return null


func _add_view(view: Node, parent: Node) -> void:
	parent.add_child(view)
	if view.has_method("setup"):
		view.setup(self)
