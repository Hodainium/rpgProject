## The client's link to Rpg.GameServerApi (spec server-authority 3.7): await-able wrappers over the C# ServerBridge
## (the one adapter; whole Rpg.Contracts records as JSON) and everything a linked run needs from the server. Holds no
## game rules: the run plays every floor offline from its issued seed.
## Part A: floor seeds fetched with backoff while offline, server errors that stop a run.
## Part B: the player's sign-in (spec player-auth: a Keycloak account, refreshed before it expires and once on a 401; the
## token itself stays in the C# bridge); the action queue
## (every logged action, uploaded in order in batches of up to 50, one request at a time, backoff with jitter on no
## answer, 5xx and 429); the local save (user://saves/<player>/run.json, rewritten after every action and ack); the
## stairs gate (the floor's log uploaded first, AfterSeq), a run's end (spec run-completion: the queue drained, a win's POST
## /end, then a poll until the server says the run is final, won or lost); resume with or without the save; a 409 1103 discards the save and resumes from the server's log;
## the presence heartbeat.
## Spec run-verify: the run's `epoch` (bumped by every rollback) travels on every upload, stairs and end request; a 409 1108
## means the verifier rolled the run back, and it is rebuilt from the server like a 1103 (with its own message); a 409 1107 at
## the stairs (the floor just played is not verified yet) is retried after its Retry-After while the player waits; a resume
## before the first upload starts the run again from the server's own start snapshot.
##
## Server mode is on when the Settings (user://game_main.cfg, section "server") name a url; the console's `server`
## sets it. Tests give it a fake bridge with the same methods and the Completed signal. Every call resolves to
## {"ok": bool, "data": the response record parsed (null for a 204), "error": {"status" (0 = no response),
## "errorCode", "title", "detail", "retryAfterSeconds", "expectedSeq", "lastSeq"}}.
class_name ServerLink
extends Node

signal _completed
signal _signed_in
## The queue or its acknowledgement changed (an upload finished, a batch was acknowledged, the queue was dropped).
signal queue_changed
## Spec 2.4: the linked run was rebuilt (a resume, or a 1103 conflict); `source` is "save" or "server".
signal resumed(source: String)
## Spec playtest-fixes B9: the player now waits on the server (`text` says for what) or no longer does ("").
signal waiting_changed(text: String)
## Spec ui-feedback: a rare, important notice for the player (the run rebuilt after a 1103, rolled back after a 1108);
## GameMain shows it as a one-button dialog. Also broadcast on Message.Notification for the log.
signal notice(text: String)
## Spec playtest-fixes B10: the server answered or stopped answering, or the player signed in (connected(), player_id).
signal connection_changed
## Spec player-auth 2.1-2.4: the player has to sign in (the sign-in screen): `reason` is "" (no stored sign-in), "expired"
## (refused: "Please sign in again") or "signed_out". Debug test accounts never need it.
signal sign_in_needed(reason: String)

const SETTINGS_SECTION: String = "server"
## The Settings key of a debug build's test-realm account name (spec player-auth A6). Its own key, not the old dev-token
## "player" (user, 2026-12-05): a "player" left by an older build is never read, so every install starts on the player's own
## account and a test account is always a deliberate choice.
const TEST_ACCOUNT_KEY: String = "test_account"
## Spec player-auth A8: the realm roles of the admin endpoints (a debug test account can be given them).
const ECONOMY_ADMIN_ROLE: String = "economy-admin"
const OPS_ADMIN_ROLE: String = "ops-admin"
const BRIDGE_SCRIPT: String = "res://net/ServerBridge.cs"
const TIMEOUT_SECONDS: float = 10.0
const BATCH_SIZE: int = 50
const SEQUENCE_GAP: int = 1102
const SEQUENCE_CONFLICT: int = 1103
const UPLOAD_INCOMPLETE: int = 1106
const PREVIOUS_FLOOR_UNVERIFIED: int = 1107
const RUN_ROLLED_BACK: int = 1108
const RUN_NOT_ACTIVE: int = 1101
## Shown when the server has already ended the run this client is playing (it died, was won or abandoned elsewhere).
const ENDED_ELSEWHERE: String = "This run has already ended on the server (another game window or device played on)"

## Backoff for a floor seed while offline: doubles from base up to max, ±25% jitter; a Retry-After wins.
var retry_base_seconds: float = 1.0
var retry_max_seconds: float = 30.0

var bridge: Object
## Where the local save lives: the test account's name (debug), else the signed-in username ("" before the first sign-in).
var player: String = ""
## Spec player-auth A6: a debug build linked with a name signs in the test realm's account of that name, with these realm
## roles (dev_run --roles, the console's `server <url> <name> admin`); never in the player build (no bridge method there).
var test_account: bool = false
var test_roles: Array = []
## The signed-in player's username (Keycloak's preferred_username), "" until signed in.
var username: String = ""
## Spec player-auth 2.1: the player must sign in before any call can go out (sign_in_needed was emitted).
var needs_sign_in: bool = false
## Opens the sign-in page in the system browser (tests replace it: no browser in a test run).
var open_url: Callable = func(address: String) -> void: OS.shell_open(address)
## Refresh this long before the access token expires (spec 2.3).
var refresh_margin_seconds: float = 60.0
## The error every call returns while the player has to sign in: no answer as far as retries go (a run waits, it does not
## stop), marked so Go online and the screens can tell it apart.
var sign_in_text: String = "Sign in to play online"
## The server url this link was made for (the main menu and Settings show it).
var url: String = ""
var saves_dir: String = "user://saves"
## Spec upload-compression 3: whether the bridge sends bodies of 1 KB and up as Brotli (on by default). Dev only: the
## console's `server compression on|off` sets it and calls the debug-only bridge method; a new link starts with it on.
var compression: bool = true
var heartbeat_seconds: float = 30.0
## Spec playtest-fixes B12: the heartbeat's period while the server isn't answering, so its return is seen soon.
var offline_heartbeat_seconds: float = 5.0
## Spec run-completion R1: what the connecting pop-up says on every wait in a run (the floor seed at the stairs, the previous
## floor's verification, the run's end, the rebuild after a 1103 or a rollback): one line that never says what the server does.
@export var wait_server_text: String = "Waiting for the server…"
## Spec run-completion R10: seconds a wait lasts before the pop-up offers Go offline, the one delay for every wait that offers
## it (on the menu and its screens, and R9's waits in a run). Tests set it to 0; the console's `server go-offline-after`.
static var go_offline_after_seconds: float = 15.0
## Spec run-completion R4: why a run the server rejected stops (the stopped end screen says "server: " and this).
@export var rejected_text: String = "the server did not accept the run"
## Shown when the verifier rolled the run back (spec run-verify 2.4).
var rollback_text: String = "Your run was restored from the server"   # spec run-completion: verification is hidden from the player (user, 2026-12-12)
## After a 1103 rebuild (spec ui-feedback: a dialog, through `notice`).
var conflict_text: String = "The run continues from the server's log"
## How often a resume asks again while the server has no start snapshot yet (its genesis job runs for a few seconds).
var resume_attempts: int = 10
var poll_seconds: float = 2.0
## Rebuilds and conflicts so far (the dev report's server block).
var resumes: int = 0
## The signed-in player's id (the token's sub), "" before signing in.
var player_id: String = ""
var _results: Dictionary = {}
## Whether the bridge holds an access token, and when it expires (Time.get_ticks_msec()).
var _has_token: bool = false
var _expires_ms: int = 0
var _auth_ready: bool = false
var _store_read: bool = false
## Bumped by every new access token (a 401 for an older one needs no refresh).
var _token_generation: int = 0
## After a failed early refresh the still-valid token is used until then (Time.get_ticks_msec()).
var _refresh_retry_ms: int = 0
## Request ids of identity calls (see _await_identity).
var _identity_calls: Dictionary = {}
## Bumped by every Sign in press and every Cancel: a sign-in whose attempt is no longer current stops (review fix 2026-12-05).
var _sign_in_attempt: int = 0
var refresh_retry_seconds: float = 5.0
## Spec playtest-fixes B9: what the player waits on, by key, in the order the waits began (the newest one shows).
var _waits: Dictionary = {}
## When each wait began (Time.get_ticks_msec()), by key.
var _wait_started: Dictionary = {}
## The run whose end is being completed (spec run-completion), or null.
var _completing: RunController = null
## The error code of the last refused GET /resume (0 when none), for a rollback's rebuild.
var _resume_refused_code: int = 0
## Whether the last request got an answer (any HTTP status); null before the first one.
var _answered: Variant = null
var _signing_in: bool = false
var _card_account: CardAccount
var _sign_in_error: Dictionary = {}

## Spec account-session 2.1: the player's account session (0 = none yet), started right after the first sign-in (a token
## refreshed after a 401 keeps it: that is the same login). Every account-changing call carries it.
var account_session: int = 0
## Spec account-session 2.3: a call came back 1412 (a newer login, another device). Account calls are refused here until
## take_account() starts a new session ("Use it here").
var session_replaced: bool = false
## The session started, was replaced or was taken back (the card screens redraw their gate).
signal session_changed
var _starting_session: bool = false
var _session_result: Dictionary = {}
signal _session_started

const ACCOUNT_SESSION_REPLACED: int = 1412
const ACCOUNT_VERSION_STALE: int = 1413
## Spec card-ui / account-session 2.3: the line for a call refused because another login holds the account.
var replaced_text: String = "Your account was opened somewhere else."

# The linked run (Part B).
var _run: RunController
var _run_id: String = ""
## Spec run-verify 2.4: the run's epoch (0 until a rollback) and the server's verified prefix, as the server last said.
var epoch: int = 0
var verified_seq: int = 0
var _rebuilding: bool = false
## RunActionRequests not acknowledged yet, in seq order; the last acknowledged seq; the last acknowledged request.
var _queue: Array = []
var _last_acked: int = 0
var _last_sent: Dictionary = {}
var _uploading: bool = false
## A won run's RunEndRequest while it waits for the server (2.3).
var _end_request: Dictionary = {}
## The RunSnapshot after the latest action, for the local save.
var _snapshot: Dictionary = {}
var _heartbeat: Timer


func _init(bridge_object: Object) -> void:
	name = "ServerLink"
	bridge = bridge_object
	bridge.Completed.connect(_on_completed)
	if bridge is Node:
		add_child(bridge)


## A link to the server the Settings name, or null (local mode: no url set).
static func from_settings() -> ServerLink:
	var url := str(GameMain.load_setting(SETTINGS_SECTION, "url", ""))
	if url == "":
		return null
	var link := create(url, str(GameMain.load_setting(SETTINGS_SECTION, TEST_ACCOUNT_KEY, "")))
	var roles := str(GameMain.load_setting(SETTINGS_SECTION, "roles", ""))
	if link != null and link.test_account and roles != "":
		link.test_roles = Array(roles.split(",", false))   # the console's `server <url> <name> admin`
	return link


## A link to `url` as the dev player `player` through the C# bridge, or null when the bridge isn't built. Writes no
## Settings (spec dev-tools E3: the e2e harness links this way).
static func create(url: String, player_name: String) -> ServerLink:
	if not bridge_available():
		push_error("ServerLink: this build has no C# assemblies (data_* folder); playing in local mode")
		return null
	var script: Script = load(BRIDGE_SCRIPT)
	if script == null or not script.can_instantiate():
		push_error("ServerLink: %s is not built (dotnet build); playing in local mode" % BRIDGE_SCRIPT)
		return null
	var bridge_node: Object = script.new()
	bridge_node.Configure(url, TIMEOUT_SECONDS)
	var link := ServerLink.new(bridge_node)
	link.url = url
	link.use_test_account(player_name)
	return link


## Spec player-auth A6: a debug build with a name signs in the test realm's account `player_name` (created if missing); a
## player build, or no name, uses the player's own account. False when that name can't be used here.
func use_test_account(player_name: String, roles: Array = []) -> bool:
	if player_name == "" or not OS.is_debug_build() or not bridge.has_method("SignInTestAccount"):
		test_account = false
		return player_name == ""
	test_account = true
	player = player_name
	test_roles = roles
	return true


func _ready() -> void:
	_heartbeat = Timer.new()
	_heartbeat.name = "Heartbeat"
	_heartbeat.wait_time = heartbeat_seconds
	_heartbeat.timeout.connect(heartbeat)
	add_child(_heartbeat)
	_heartbeat.start()


## Whether the C# bridge can be loaded. An exported pack carries its assemblies in a data_* folder next to the
## executable; without it, loading a C# script crashes the engine (signal 11) instead of failing, so check first.
## The editor and headless runs from the project build the assembly themselves.
static func bridge_available() -> bool:
	if not ClassDB.class_exists("CSharpScript"):
		return false
	if not OS.has_feature("template"):
		return true
	var folder := OS.get_executable_path().get_base_dir()
	return Array(DirAccess.get_directories_at(folder)).any(func(name: String) -> bool: return name.begins_with("data_"))


## The wait key of a run start (GameMain's "Starting the run…"): the connecting pop-up offers Go offline under it.
const START_WAIT_KEY: StringName = &"start"

## How many times a run start answered 503 is asked before it is given up, when it cannot wait for Go offline (review: Go offline
## works from the main menu only, so a start from the run-end screen or a dev command would wait with no way out).
@export var start_unavailable_attempts: int = 5
## The start's wait text once the server refused it 503 (spec economy-split 3.9): the player sees why it takes long.
@export var wait_start_retry_text: String = "Starting the run… the server is busy, retrying"


## POST /api/v1/runs: data = RunStartResponse {runId, floor, floorSeed, startedAt}. A 503 (the Economy service unreachable, 1501,
## spec economy-split E9 and 3.9, or still loading its card catalog) wrote nothing, so it is asked again after its Retry-After (else
## with backoff) until the server answers otherwise or the player presses Go offline (the link retires and this loop parks);
## with `wait_out` false (no Go offline offered: not on the main menu), only `start_unavailable_attempts` times. Any other
## failure returns at once: a start is not idempotent, so one with no answer is not repeated blindly.
func start_run(ruleset_version: String, run_structure_id: String, character_ids: Array, wait_out: bool = true) -> Dictionary:
	# Spec account-session 2.2: a run start abandons the active run, so it carries the account session.
	var fenced := await _fenced()
	if not fenced.is_empty():
		return fenced
	var request := {"rulesetVersion": ruleset_version, "runStructureId": run_structure_id,
		"characterIds": character_ids.map(func(id) -> String: return str(id)), "session": account_session}
	var delay := retry_base_seconds
	var tries := 0
	while true:
		var result := _watch_fence(await _request("StartRun", [WireJson.stringify(request)]))
		tries += 1
		if result["ok"] or int(result["error"].get("status", 0)) != 503 or (not wait_out and tries >= maxi(start_unavailable_attempts, 1)):
			return result
		if _waits.has(START_WAIT_KEY):
			begin_wait(START_WAIT_KEY, wait_start_retry_text)
		await _backoff(result["error"], delay)
		delay = minf(delay * 2.0, retry_max_seconds)
	return {}


## POST /api/v1/runs/{runId}/floors/{floor}, once: data = FloorSeedResponse {runId, floor, floorSeed}. `after_seq`:
## the last seq of the floor being left (Part B's gate; null asks for the current floor again).
func floor_seed(run_id: String, floor_index: int, after_seq: Variant = null) -> Dictionary:
	return await _request("GetFloorSeed", [run_id, floor_index, WireJson.stringify({"afterSeq": after_seq, "epoch": epoch})])


## The floor seed, retried with backoff while there is no answer, a 5xx or a 429; any other error returns at once.
## For the linked run, the queue is uploaded first and AfterSeq is its last seq (a 1106 drains it and asks again).
func floor_seed_until_issued(run_id: String, floor_index: int, wait_key: StringName = &"") -> Dictionary:
	var delay := retry_base_seconds
	while true:
		var after_seq: Variant = null
		if _linked() and run_id == _run_id:
			await drained()
			after_seq = _last_acked
		var result := await floor_seed(run_id, floor_index, after_seq)
		if result["ok"]:
			return result
		if after_seq != null and int(_code(result["error"])) == UPLOAD_INCOMPLETE:
			await get_tree().create_timer(retry_base_seconds).timeout
			continue  # the log isn't all in yet: drain and ask again
		if int(_code(result["error"])) == PREVIOUS_FLOOR_UNVERIFIED:
			# Spec run-verify 2.6: the floor just played is still being verified. The player waits for it (the rest stop usually
			# hides this); the pop-up says what for.
			if wait_key != &"" and _waits.has(wait_key):
				begin_wait(wait_key, wait_server_text)
			await _backoff(result["error"], retry_base_seconds)
			continue
		if not retryable(result["error"]):
			return result
		await _backoff(result["error"], delay)
		delay = minf(delay * 2.0, retry_max_seconds)
	return {}


## GET /api/v1/runs/{runId}: data = RunSummaryResponse.
func get_run(run_id: String) -> Dictionary:
	return await _request("GetRun", [run_id])


## GET /api/v1/runs/current: data = RunSummaryResponse, or null when the player has no active run.
func get_current_run() -> Dictionary:
	return await _request("GetCurrentRun", [])


## GET /api/v1/runs/{runId}/battles/{seq}: data = BattleSessionResponse.
func get_battle(run_id: String, seq: int) -> Dictionary:
	return await _request("GetBattle", [run_id, seq])


## GET /api/v1/runs/{runId}/steps (Development servers; spec run-verify 3.7): data = [RunStepDto].
func get_steps(run_id: String) -> Dictionary:
	return await _request("GetSteps", [run_id])


## GET /api/v1/wallet (spec settlement-outbox): data = WalletResponse {gems, accountVersion}. The ledger rows are GetWalletLedger,
## for the dev console only (spec read-optimization RS16).
func get_wallet() -> Dictionary:
	return await _request("GetWallet", [])


# --- Cards (spec card-collection): the account lives on the server; the client holds no currency or ownership. ------------

## A fresh request key for an account action (open, dust, craft): a random UUID v4. Keep it until the action got an answer and
## send the same key on a retry, so the server never charges twice.
static func new_request_key() -> String:
	var bytes := Crypto.new().generate_random_bytes(16)
	bytes[6] = (bytes[6] & 0x0f) | 0x40
	bytes[8] = (bytes[8] & 0x3f) | 0x80
	var hex := bytes.hex_encode()
	return "%s-%s-%s-%s-%s" % [hex.substr(0, 8), hex.substr(8, 4), hex.substr(12, 4), hex.substr(16, 4), hex.substr(20, 12)]


## Spec card-ui 2.1: the card catalog the Collection read last (CatalogResponse), kept for this link's session; {} = not read yet.
var card_catalog: Dictionary = {}


## GET /api/v1/cards/catalog: data = CatalogResponse {catalogVersion, catalogHash, cards}.
func get_card_catalog() -> Dictionary:
	return await _request("GetCardCatalog", [])


## GET /api/v1/packs: data = PackListResponse {packs}.
func get_packs() -> Dictionary:
	return await _request("GetPacks", [])


## GET /api/v1/packs/unopened (spec read-optimization RS20): data = UnopenedPacksResponse {count}, the packs the account can
## open (held refunds left out): the main menu's Open packs count.
func get_unopened_packs() -> Dictionary:
	return await _request("GetUnopenedPacks", [])


## GET /api/v1/cards/collection: data = CollectionResponse {owned, gems, dust, accountVersion, activeRunId, activeRunStatus,
## pity, ownedPacks} (ownedPacks: the unopened packs per type, spec pack-shop 2.3). A full read: the account version it carries
## is the one the screen now shows (spec account-session 2.3).
func get_collection() -> Dictionary:
	var result := await _request("GetCollection", [])
	if result["ok"] and result["data"] is Dictionary:
		card_account().account_version = int(result["data"].get("accountVersion", -1))
	return result


## POST /api/v1/packs/{packId}/open: spends one owned pack (409 1411 when none; spec pack-shop 2.2). data = PackOpenResponse
## (gemsSpent 0, packsLeft, accountVersion). Pass the same `key` again to retry.
func open_pack(pack_id: String, key: String, fence: Dictionary = {}) -> Dictionary:
	return await _decision("OpenPack", pack_id, {"requestKey": key}, fence)


## POST /api/v1/packs/refunds (spec pack-shop 2.5): the Open packs page calls it when it opens. Pays back unopened packs of a
## type retired with a refund; data = PackRefundsResponse {refunded: [{packId, count, gemsRefunded}]}, empty when nothing was due.
## Fenced by the session; it carries no account version (spec account-session 2.3), so the page reads the collection after it.
func refund_packs() -> Dictionary:
	var fenced := await _fenced()
	if not fenced.is_empty():
		return fenced
	var result := _watch_fence(await _request("RefundPacks", [WireJson.stringify({"session": account_session})]))
	if result["ok"]:
		card_account().account_version = -1   # a payout moved it; the next decision reads the account first (review fix)
	return result


## POST /api/v1/packs/{packId}/buy (spec pack-shop 2.1): gems for `count` (1..10) unopened packs. data = PackBuyResponse
## {packId, packVersion, count, gemsSpent, gems, owned, accountVersion}. Pass the same `key` (and count) again to retry: it
## buys once.
func buy_pack(pack_id: String, count: int, key: String, fence: Dictionary = {}) -> Dictionary:
	return await _decision("BuyPack", pack_id, {"requestKey": key, "count": count}, fence)


## POST /api/v1/cards/{cardId}/dust: data = DustResponse; a 409 1403 names the run that holds the card (error.runId, error.runStatus).
func dust_card(card_id: String, key: String, fence: Dictionary = {}) -> Dictionary:
	return await _decision("DustCard", card_id, {"requestKey": key}, fence)


## POST /api/v1/cards/{cardId}/craft: data = CraftResponse.
func craft_card(card_id: String, key: String, fence: Dictionary = {}) -> Dictionary:
	return await _decision("CraftCard", card_id, {"requestKey": key}, fence)


## POST /api/v1/runs/{runId}/abandon: cancels the Active run (the dust pop-up's path); data null. Fenced by the session.
func abandon_run(run_id: String) -> Dictionary:
	var fenced := await _fenced()
	if not fenced.is_empty():
		return fenced
	return _watch_fence(await _request("AbandonRun", [run_id, WireJson.stringify({"session": account_session})]))


# --- The inbox (spec player-inbox 2.4, 2.5, 3.8): prompts and mail from the Inbox, the claim at Economy. ----------------------

## How often an ack, read or delete is tried before giving up (each try waits the link's backoff); the next summary shows the truth.
var inbox_retry_attempts: int = 6
## The most prompts one acknowledgement may name (InboxStore.MaxIds; more is refused whole, 400 1701).
const INBOX_ACK_MAX: int = 100
## Spec player-inbox 2.4: the prompts acknowledged in this session (id → the version acknowledged), so a prompt is not shown
## twice while its ack is still being retried. A prompt with a higher version than the one acknowledged is shown.
var inbox_acked: Dictionary = {}


## GET /api/v1/inbox/summary: data = InboxSummaryResponse {mailWaiting, promptsWaiting, version}.
func get_inbox_summary() -> Dictionary:
	return await _request("GetInboxSummary", [])


## GET /api/v1/inbox/prompts: data = InboxPromptsResponse {prompts (oldest first, at most 100)}.
func get_inbox_prompts() -> Dictionary:
	return await _request("GetInboxPrompts", [])


## GET /api/v1/challenges (spec challenges 3.7): data = ChallengesResponse {weekKey, weekEndsAt, weekParty, weekly, challenges}.
func get_challenges() -> Dictionary:
	return await _request("GetChallenges", [])


## GET /api/v1/inbox/mail: data = InboxMailResponse {mail (newest first), waiting, total, max, nextBefore}; `before` 0 = the newest.
func get_inbox_mail(limit: int = 100, before: int = 0) -> Dictionary:
	return await _request("GetInboxMail", [limit, before])


## Those of `prompts` not yet acknowledged in this session (at their version).
func unacknowledged(prompts: Array) -> Array:
	return prompts.filter(func(prompt: Dictionary) -> bool:
		return int(inbox_acked.get(int(prompt["id"]), 0)) < int(prompt["version"]))


## POST /api/v1/inbox/prompts/ack for `prompts` ({id, version} each, the versions shown). Remembered at once (2.4), then sent,
## retried with backoff while there is no answer, INBOX_ACK_MAX at a time. Returns the last answer, or the last failed one; callers
## need not await it.
func ack_inbox_prompts(prompts: Array) -> Dictionary:
	var seen: Array = []
	for prompt: Dictionary in prompts:
		inbox_acked[int(prompt["id"])] = int(prompt["version"])
		seen.append({"id": int(prompt["id"]), "version": int(prompt["version"])})
	var last: Dictionary = {}
	for start in range(0, seen.size(), INBOX_ACK_MAX):
		var chunk := seen.slice(start, start + INBOX_ACK_MAX)
		var result := await _retried("AckInboxPrompts", [WireJson.stringify({"prompts": chunk})])
		if last.is_empty() or last["ok"] or not result["ok"]:
			last = result
		if not result["ok"]:
			# Review fix: never stored, so the next poll shows these again (at least once across sessions, 2.4).
			for prompt: Dictionary in chunk:
				if int(inbox_acked.get(prompt["id"], 0)) == int(prompt["version"]):
					inbox_acked.erase(prompt["id"])
	return last


## POST /api/v1/inbox/mail/read: opening a mail marks it read (retried like the ack).
func mark_mail_read(ids: Array) -> Dictionary:
	return await _retried("MarkMailRead", [WireJson.stringify({"ids": ids.map(func(id: Variant) -> int: return int(id))})])


## POST /api/v1/inbox/mail/delete: these read and claimed mail (`ids`), or every such mail (`all_read`).
func delete_mail(ids: Array, all_read: bool = false) -> Dictionary:
	var body: Dictionary = {"allReadAndClaimed": true} if all_read else {"ids": ids.map(func(id: Variant) -> int: return int(id))}
	return await _retried("DeleteMail", [WireJson.stringify(body)])


## POST /api/v1/economy/gifts/claim (spec player-inbox 2.3): an account action, run through CardAccount (kind `claim`), so the
## same key, session and fence go with every try. data = GiftClaimResponse {claimed, alreadyClaimed, gems, balance,
## accountVersion}. Each paid gift raises the account version by one: the answer's version is kept when it is exactly that.
func claim_gifts(gift_ids: Array, key: String, fence: Dictionary = {}) -> Dictionary:
	var account := card_account()
	var session := int(fence.get("session", 0))
	var before := int(fence.get("accountVersion", -1))
	if fence.is_empty():
		var fenced := await _fenced()
		if not fenced.is_empty():
			return fenced
		session = account_session
		before = account.account_version
	var result := _watch_fence(await _request("ClaimGifts",
		[WireJson.stringify({"requestKey": key, "giftIds": gift_ids, "session": session})]))
	result["fence"] = {"session": session, "accountVersion": before}
	if result["ok"] and result["data"] is Dictionary:
		var now := int(result["data"].get("accountVersion", -1))
		var paid: int = result["data"].get("claimed", []).size()
		account.account_version = now if before >= 0 and now == before + paid else -1
	return result


## A call that changes nothing of the account (an ack, a read, a delete): tried until answered, `inbox_retry_attempts` at most.
func _retried(method: String, args: Array) -> Dictionary:
	var result := await _request(method, args)
	var delay := retry_base_seconds
	var attempts := 1
	while not result["ok"] and retryable(result["error"]) and attempts < inbox_retry_attempts and not retired:
		await retry_wait(result["error"], delay, retry_max_seconds)
		delay = minf(delay * 2.0, retry_max_seconds)
		attempts += 1
		result = await _request(method, args)
	return result


# --- The account session (spec account-session) ----------------------------------------------------------------------

## POST /api/v1/account/session: the account login. data = AccountSessionResponse {session, collection}. Keeps the session, takes
## the collection's account version, and clears a replaced session.
func start_account_session() -> Dictionary:
	if retired:   # review fix: a dropped link never raises the session over the one the game uses now
		return {"ok": false, "data": null, "error": {"status": -1, "local": true, "busy": false, "title": "offline"}}
	if _starting_session:
		await _session_started
		return _session_result   # review fix: the start this caller waited for, not a guess from the state
	_starting_session = true
	var result := await _request("StartAccountSession", [])
	_starting_session = false
	_session_result = result
	if result["ok"] and result["data"] is Dictionary:
		account_session = int(result["data"].get("session", 0))
		session_replaced = false
		var collection: Variant = result["data"].get("collection")
		card_account().account_version = int(collection.get("accountVersion", -1)) if collection is Dictionary else -1
		session_changed.emit()
	_session_started.emit()
	return result


## Spec account-session 2.3: after a give-up, a new session fences anything of the given-up request still on its way. When it
## cannot start (still offline), the link forgets its session, so the next fenced call starts one before it goes out.
func renew_session() -> void:
	var started := await start_account_session()
	if not started["ok"]:
		account_session = 0


## Spec account-session 2.3: "Use it here" after a 1412: this client takes the account back (a new session; other devices are
## fenced from now on).
func take_account() -> Dictionary:
	return await start_account_session()


## Card-ui playtest review fix (2026-11-18): back online with this link. Signs in when it has no token (that also starts the
## account session), else asks the server something cheap; never wipes a session it holds (a fresh one would fence this
## client's own given-up request with a 1412). ok once the server answered.
func reconnect() -> Dictionary:
	if not _has_token:
		var signed := await _sign_in()
		if not signed["ok"]:
			return signed
	return await get_collection()   # a signed-in link proves the game server answers (the sign-in may only have reached Keycloak)


## True once the game dropped this link (Go offline, another server): it starts no session and is freed once its last
## try can have come back.
var retired: bool = false


## Never emitted: a retired link's retry loops park on it for good (review fix, 2026-11-18).
signal _never

## Review fix: the game drops this link (Go offline, another server). It is not freed: coroutines parked in its retry timers
## or bridge calls would resume on a freed object, or hang a caller, at no fixed time. It gives its account action up, stops its
## heartbeat, lets go of its run (no upload, seed or end loop goes on) and every request or retry wait parks for good, so it
## sends nothing new; its last bridge calls end with the bridge timeout. One idle node per drop, freed with the game.
func retire() -> void:
	if retired:
		return
	retired = true
	_run = null
	_run_id = ""
	if _card_account != null:
		_card_account.give_up()
	if _heartbeat != null:
		_heartbeat.stop()
	_waits.clear()
	_wait_started.clear()
	_completing = null


## A fenced call may go out: {} when the link holds a current session (starting one first when it has none), else the refusal
## to return instead (a replaced session, or the session call's failure).
func _fenced() -> Dictionary:
	if session_replaced:
		return {"ok": false, "data": null, "error": {"status": -1, "local": true, "busy": false, "title": replaced_text,
			"errorCode": ACCOUNT_SESSION_REPLACED}}
	if account_session == 0:
		var started := await start_account_session()
		if not started["ok"]:
			return started
	return {}


## An account decision (buy, open, dust, craft): the session and the account version the screen showed go with it (a version
## the client no longer trusts is read first); a success keeps the answer's version only when it is the one sent + 1. The result
## carries `fence` {session, accountVersion}: what it sent. A retry passes it back (review fix: the same key, session and version
## on every try of one action, whatever another call changed meanwhile).
func _decision(method: String, target: String, body: Dictionary, fence: Dictionary = {}) -> Dictionary:
	var account := card_account()
	var session := int(fence.get("session", 0))
	var sent := int(fence.get("accountVersion", -1))
	if fence.is_empty():
		var fenced := await _fenced()
		if not fenced.is_empty():
			return fenced
		if account.account_version < 0:
			var read := await get_collection()
			if not read["ok"]:
				return read
		session = account_session
		sent = account.account_version
	var request := body.duplicate()
	request["session"] = session
	request["expectedAccountVersion"] = sent
	var result := _watch_fence(await _request(method, [target, WireJson.stringify(request)]))
	result["fence"] = {"session": session, "accountVersion": sent}
	if result["ok"] and result["data"] is Dictionary:
		var now := int(result["data"].get("accountVersion", -1))
		account.account_version = now if now == sent + 1 else -1   # else: read again before the next decision
	return result


## Notes what a fenced call's refusal says: 1412 marks the session replaced, 1413 takes the current account version.
func _watch_fence(result: Dictionary) -> Dictionary:
	if result["ok"]:
		return result
	match int(_code(result["error"])):
		ACCOUNT_SESSION_REPLACED:
			if not session_replaced:
				session_replaced = true
				session_changed.emit()
		ACCOUNT_VERSION_STALE:
			var current: Variant = result["error"].get("currentAccountVersion")
			card_account().account_version = int(current) if current != null else -1
	return result


## Spec card-ui 2.5: the player's one account action in flight (buy, open, dust, craft), made on first use for this link.
func card_account() -> CardAccount:
	if _card_account == null:
		_card_account = CardAccount.new(self)
	return _card_account


## The link's retry wait for a caller with its own retry loop (CardAccount): `delay` ±25% jitter, or the server's Retry-After,
## never longer than `cap` seconds.
func retry_wait(error: Dictionary, delay: float, cap: float = INF) -> void:
	var after: Variant = error.get("retryAfterSeconds")
	var wait: float = float(after) if after != null else delay * randf_range(0.75, 1.25)
	await get_tree().create_timer(minf(wait, cap)).timeout
	if retired:
		await _never  # the game dropped this link: its loop ends here


## How long the player's account action has been reconnecting, or -1 (the connecting pop-up; makes no account).
func account_reconnecting_seconds() -> float:
	return _card_account.reconnecting_seconds() if _card_account != null else -1.0


## The key of the wait the pop-up shows now (the newest), or &"".
func newest_wait_key() -> StringName:
	return &"" if _waits.is_empty() else _waits.keys()[-1]


static func describe_collection(collection: Dictionary) -> String:
	var lines := PackedStringArray(["gems %d, dust %d, %d collected card(s)%s" % [int(collection.get("gems", 0)),
		int(collection.get("dust", 0)), collection.get("owned", []).size(),
		" (run %s %s)" % [collection["activeRunId"], collection.get("activeRunStatus", "")] if collection.get("activeRunId") != null else ""]])
	for entry in collection.get("owned", []):
		lines.append("  %s%s" % [entry["cardId"], "  [locked by the run]" if entry.get("lockedByRunId") != null else ""])
	for state in collection.get("pity", []):
		var missed: Dictionary = state["missedPacks"]
		var parts := PackedStringArray()
		for rarity in missed:
			parts.append("%s %d" % [rarity, int(missed[rarity])])
		lines.append("  pity %s: packs since %s" % [state["packId"], ", ".join(parts)])
	for entry in collection.get("ownedPacks", []):
		lines.append("  unopened %s: %d%s" % [entry["packId"], int(entry["count"]),
			"  [refund held: needs a support check]" if entry.get("refundHeld", false) else ""])
	return "\n".join(lines)


## One bridge call with a signed-in token, for callers that name the method themselves. The dev console uses it for
## calls the player build does not have (the admin reward rules, compiled only into debug builds).
func request(method: String, args: Array) -> Dictionary:
	return await _request(method, args)


## Spec battle-verify 2.2: the verifier's verdict on the battles of `run` (all of them, or the one at wire seq
## `only_seq`). A run_log entry is one wire action, so a battle's seq is its index + 1. Each entry:
## {"seq", "battleId", "status" ("Submitted", "Verified", "Rejected" or "" when the read failed), "verdict" (the
## BattleVerdict as a Dictionary, {} while Submitted), "error" (why the read failed, else "")}.
func battle_verdicts(run: RunController, only_seq: int = -1) -> Array[Dictionary]:
	var found: Array[Dictionary] = []
	for index in run.run_log.size():
		var entry: Dictionary = run.run_log[index]
		if str(entry.get("type", "")) != "battle" or (only_seq >= 0 and index + 1 != only_seq):
			continue
		var answer: Dictionary = await get_battle(run.state.run_id, index + 1)
		if answer["ok"]:
			var verdict: Variant = answer["data"].get("verdict")
			found.append({"seq": index + 1, "battleId": str(entry.get("battleId", "")),
				"status": str(answer["data"]["status"]), "verdict": verdict if verdict is Dictionary else {}, "error": ""})
		else:
			found.append({"seq": index + 1, "battleId": str(entry.get("battleId", "")), "status": "", "verdict": {},
				"error": describe(answer["error"])})
	return found


## The wallet (WalletResponse) with the ledger rows under it (WalletLedgerResponse's `recent`).
static func describe_wallet(wallet: Dictionary, recent: Array) -> String:
	var lines := PackedStringArray(["gems %d (account version %d)" % [int(wallet.get("gems", 0)), int(wallet.get("accountVersion", 0))]])
	for entry in recent:
		lines.append("  %+d %s %s%s" % [int(entry.get("delta", 0)), entry.get("currency", "?"), entry.get("reason", "?"),
			" (battle %s)" % entry["refBattleId"] if entry.get("refBattleId") != null else ""])
	return "\n".join(lines)


## One line for a battle_verdicts entry, e.g. "seq 4 (run/f0/c5): Rejected 2002 ReplayMismatch FinalHashMismatch at turn 3".
static func describe_verdict(entry: Dictionary) -> String:
	var head := "seq %d (%s): " % [entry["seq"], entry["battleId"]]
	if entry["error"] != "":
		return head + "unreadable: " + str(entry["error"])
	var verdict: Dictionary = entry["verdict"]
	if verdict.is_empty():
		return head + str(entry["status"])
	if str(verdict.get("status", "")) == "Rejected":
		var mismatch: Dictionary = verdict["mismatch"] if verdict.get("mismatch") is Dictionary else {}
		return head + "Rejected %d %s %s at turn %d" % [int(verdict.get("errorCode", 0)), verdict.get("error", ""),
			mismatch.get("reason", "?"), int(mismatch.get("turn", 0))]
	return head + "%s (%d turns, outcome %s)" % [verdict.get("status", entry["status"]), int(verdict.get("turns", 0)),
		verdict.get("outcome", "?")]


## Links `run` (the server's run `run_id`) to the server: floor seeds at the stairs, every logged action queued and
## uploaded, a won or lost run held until the server says it is final (spec run-completion), the local save, the heartbeat.
func link(run: RunController, run_id: String) -> void:
	_run = run
	_run_id = run_id
	_queue.clear()
	_last_acked = 0
	_last_sent = {}
	_end_request = {}
	_snapshot = {}
	epoch = 0
	verified_seq = 0
	_completing = null
	_end_run_waits()
	run.journal = true
	run.verify_ends = true
	run.floor_seed_needed.connect(func(floor_index: int) -> void: _fetch_floor(run, run_id, floor_index))
	run.actions_committed.connect(func(requests: Array) -> void: _on_committed(run, requests))
	run.run_verifying.connect(func(end_request: Dictionary) -> void: _on_verifying(run, end_request))
	run.battle_started.connect(func(_battle) -> void: heartbeat())
	run.battle_finished.connect(func(_outcome) -> void: heartbeat())
	run.run_ended.connect(func(_status) -> void: heartbeat())
	heartbeat()


## Requests not acknowledged yet (copies), the last acknowledged seq, and whether an upload is in flight.
func queued() -> Array:
	return _queue.duplicate(true)


func last_acked_seq() -> int:
	return _last_acked


func uploading() -> bool:
	return _uploading


## Waits until every queued action is acknowledged (the queue drains while online; offline this waits).
func drained() -> void:
	while _linked() and (not _queue.is_empty() or _uploading):
		await queue_changed


# --- The action queue (spec 2.2) ----------------------------------------------------------------------------------

func _on_committed(run: RunController, requests: Array) -> void:
	if run != _run:
		return
	_queue.append_array(requests)
	_snapshot = run.snapshot()
	save()
	_pump()


## Uploads the queue in order, one request at a time; retried with backoff on no answer, 5xx and 429. A 1103 means the
## server accepted other actions (another device, an old save): the save is discarded and the run rebuilt from the
## server's log. Any other refusal stops the run (not a loss).
func _pump() -> void:
	if _uploading or not _linked():
		return
	_uploading = true
	var run := _run
	var delay := retry_base_seconds
	while not _queue.is_empty() and _linked() and _run == run:
		var batch: Array = _queue.slice(0, BATCH_SIZE)
		var result := await _request("SendActions", [_run_id, WireJson.stringify({"actions": batch, "epoch": epoch})])
		if _run != run or not _linked():
			break
		if result["ok"]:
			_acknowledge(int(result["data"]["lastSeq"]))
			epoch = int(result["data"].get("epoch", epoch))
			verified_seq = int(result["data"].get("verifiedSeq", verified_seq))
			delay = retry_base_seconds
			continue
		var error: Dictionary = result["error"]
		if retryable(error):
			await _backoff(error, delay)
			delay = minf(delay * 2.0, retry_max_seconds)
			continue
		_uploading = false
		if int(_code(error)) == SEQUENCE_CONFLICT:
			await _rebuild_after_conflict(run)
		elif int(_code(error)) == RUN_ROLLED_BACK:
			await _rebuild_after_rollback(run)
		else:
			_refused(run, error)
		queue_changed.emit()
		return
	_uploading = false
	queue_changed.emit()


func _acknowledge(last_seq: int) -> void:
	while not _queue.is_empty() and int(_queue[0]["seq"]) <= last_seq:
		_last_sent = _queue.pop_front()
	_last_acked = maxi(_last_acked, last_seq)
	save()  # spec run-completion R5: a lost run's save is kept until the server says it is final, not only until its death is in
	queue_changed.emit()


# --- The end of a run (spec 2.3; spec run-completion: won or lost) ----------------------------------------------

## The run ended (run_verifying): a win's RunEndRequest, or {} for a loss (its death went out as an ordinary action).
func _on_verifying(run: RunController, end_request: Dictionary) -> void:
	if run != _run:
		return
	_end_request = end_request
	if not end_request.is_empty():
		_snapshot = end_request["snapshot"]
	save()
	await _complete(run)


## Spec run-completion 2.1: "Waiting for the server…" until the server says the run is final (R2), whatever it ended as.
## One completion per run at a time (review fix: a 1103 rebuild that comes back finished must not start a second one).
func _complete(run: RunController) -> void:
	if _completing == run:
		return
	_completing = run
	begin_wait(StringName("end/" + _run_id), wait_server_text)
	await _complete_waiting(run)
	if is_instance_valid(run):   # else a new run replaced it meanwhile (the game frees the old one): link() let go of it
		_release_completion(run)


## Ends `run`'s completion and its wait (before a rollback's rebuild, which may start a new one).
func _release_completion(run: RunController) -> void:
	if _completing != run:
		return
	_completing = null
	end_wait(StringName("end/" + _run_id))


## Drains the queue, sends a win's end, then polls GET /runs/{id} every poll_seconds until its `final` is set (R3): Verified shows
## the run-end screen (confirm_end), Rejected stops the run (R4). A new epoch means the verifier rolled the run back: it is
## rebuilt and plays on. Only the epoch says so (a run still Active at the same epoch is one whose death has not been stored
## yet, or a summary read just before). A server without `final` (F10): a Won status is final (the server sets both at once).
func _complete_waiting(run: RunController) -> void:
	var delay := retry_base_seconds
	while _run == run and _linked():
		await drained()
		if _run != run or not _linked() or run.state.status == RunState.ACTIVE:
			return  # rebuilt meanwhile (a 1103 or a rollback): the run plays on
		if _end_request.is_empty():
			break  # a loss: its death is uploaded
		var request := _end_request.duplicate()
		request["epoch"] = epoch
		var result := await _request("EndRun", [_run_id, WireJson.stringify(request)])
		if result["ok"]:
			break
		if int(_code(result["error"])) == UPLOAD_INCOMPLETE:
			await get_tree().create_timer(retry_base_seconds).timeout
			continue
		if int(_code(result["error"])) == RUN_ROLLED_BACK:
			_release_completion(run)
			await _rebuild_after_rollback(run)
			return
		if not retryable(result["error"]):
			_refused(run, result["error"])
			return
		await _backoff(result["error"], delay)
		delay = minf(delay * 2.0, retry_max_seconds)
	var ended_epoch := epoch
	while _run == run and _linked():
		await get_tree().create_timer(poll_seconds).timeout
		if retired:
			await _never
		if _run != run or not _linked():
			return
		var summary := await get_run(_run_id)
		if _run != run or not summary["ok"] or not summary["data"] is Dictionary:
			continue  # no answer: the wait stays (R5)
		var data: Dictionary = summary["data"]
		var status := str(data.get("status", ""))
		var final := str(data.get("final", "None"))
		if final == "None" and status in ["Won", "Rejected"]:
			final = "Verified" if status == "Won" else "Rejected"   # F10: a server without the field
		if final == "None" and int(data.get("epoch", ended_epoch)) != ended_epoch:
			# Spec run-verify 2.4: the verifier rolled the run back while it waited (a terminal rollback is final: above).
			_end_request = {}
			_release_completion(run)
			await _rebuild_after_rollback(run)
			return
		if final == "None":
			continue
		forget_save()
		if final == "Rejected" or status == "Rejected":
			run.stop_on_server_error(rejected_text)
		elif status == run.state.status:
			run.confirm_end(status)
		else:
			run.stop_on_server_error(ENDED_ELSEWHERE)   # final as something else (abandoned elsewhere)
		return


## Spec run-completion R5: whether a save holds a run that ended (won or lost) but may not be final on the server yet.
static func save_finished(saved: Dictionary) -> bool:
	return str(saved.get("snapshot", {}).get("run", {}).get("status", "")) in [RunState.WON, RunState.LOST]


# --- The local save and resume (spec 2.4) -------------------------------------------------------------------------

func save_path() -> String:
	return saves_dir.path_join(player).path_join("run.json")


## Rewrites the local save: {schemaVersion, runId, player, floorSeeds (every seed issued so far), snapshot (after the
## latest action), queue, lastAckedSeq, end}. A convenience copy; the server's accepted log always wins.
func save() -> void:
	if not _linked() or _snapshot.is_empty():
		return
	DirAccess.make_dir_recursive_absolute(save_path().get_base_dir())
	var file := FileAccess.open(save_path(), FileAccess.WRITE)
	if file == null:
		push_error("ServerLink: can't write %s" % save_path())
		return
	var floor_seeds := {}
	for floor_index in _run.state.floor_seeds:
		floor_seeds[str(floor_index)] = str(_run.state.floor_seeds[floor_index])
	var save_data := {"schemaVersion": 1, "runId": _run_id, "player": player,
		"floorSeeds": floor_seeds, "snapshot": _snapshot, "queue": _queue, "lastAckedSeq": _last_acked,
		"end": _end_request, "epoch": epoch, "cardPoolSet": _run.state.card_pool_set}
	if _run.state.card_pool_set:
		save_data["cardPool"] = _run.state.card_pool.map(func(id: StringName) -> String: return String(id))  # spec card-collection 2.5
		save_data["cardPoolDigest"] = _run.state.card_pool_digest()  # a save that loses or changes it is noticed on load
	file.store_string(WireJson.stringify(save_data))
	file.close()


## The local save, or {} when there is none (or it can't be read).
func load_save() -> Dictionary:
	return read_save(save_path())


## A server-mode save at `path` (schema 1), or {} (none, unreadable, another schema). Also read with no link: local mode's
## Continue offers the Settings player's save (card-ui playtest, user 2026-11-18).
static func read_save(path: String) -> Dictionary:
	if not FileAccess.file_exists(path):
		return {}
	var parsed: Variant = JSON.parse_string(FileAccess.get_file_as_string(path))
	return parsed if parsed is Dictionary and int(parsed.get("schemaVersion", 0)) == 1 else {}


func forget_save() -> void:
	if FileAccess.file_exists(save_path()):
		DirAccess.remove_absolute(save_path())


## The last seq a save holds (its snapshot is after it).
static func save_seq(saved: Dictionary) -> int:
	var seq := int(saved.get("lastAckedSeq", 0))
	for request in saved.get("queue", []):
		seq = maxi(seq, int(request["seq"]))
	if not saved.get("end", {}).is_empty():
		seq = maxi(seq, int(saved["end"]["seq"]))
	return seq


## Continues the player's current run `summary` (a RunSummaryResponse) in `run`, a fresh RunController: from the local
## save when it is this run's and at least as far as the server, else rebuilt from the server's log (resume without
## a save). "" or the error. Links the run.
func resume_into(run: RunController, content_index: ContentIndex, summary: Dictionary) -> String:
	var run_id := str(summary["runId"])
	var saved := load_save()
	link(run, run_id)
	if not saved.is_empty() and str(saved["runId"]) == run_id and save_seq(saved) >= int(summary["lastSeq"]):
		if RunState.save_pool_problem(saved) == "":
			return _load_save_into(run, content_index, saved)
		# The save lost or changed the run's card pool: it would hash differently from the server on every action. The server
		# has the real pool, so rebuild from its log instead of playing a run that can only be refused.
		forget_save()
	if str(summary["status"]) != "Active":
		return "run %s is %s on the server" % [run_id, summary["status"]]
	return await _resume_from_server(run, content_index)


func _load_save_into(run: RunController, content_index: ContentIndex, saved: Dictionary) -> String:
	var error := run.load_snapshot(content_index, saved["snapshot"], saved.get("cardPool"))
	if error != "":
		return error
	var floor_seeds: Dictionary = saved.get("floorSeeds", {})
	for floor_index in floor_seeds:  # seeds issued after the snapshot (at the stairs)
		run.state.floor_seeds[str(floor_index).to_int()] = str(floor_seeds[floor_index]).to_int()
	_queue.assign(saved.get("queue", []))
	_last_acked = int(saved.get("lastAckedSeq", 0))
	epoch = int(saved.get("epoch", 0))
	_end_request = saved.get("end", {})
	_snapshot = saved["snapshot"]
	_resumed(run, "save")
	return ""


## Spec main-menu (offline Continue): continues the local save without asking the server first, like Steam Cloud
## playing offline. Its queued actions upload when the server answers; if the server's log has moved on (another
## window played on, the save is out of date) the upload is refused and the run is rebuilt from the server (a 1103)
## or stopped. "" or the error.
func resume_offline(run: RunController, content_index: ContentIndex) -> String:
	var saved := load_save()
	if saved.is_empty():
		return "no saved run"
	var damaged := RunState.save_pool_problem(saved)
	if damaged != "":
		return damaged + ", and the server can't be asked offline; continue it once the server answers"
	link(run, str(saved["runId"]))
	return _load_save_into(run, content_index, saved)


## Spec run-completion R7: continues the save of a run that ended (won or lost) but is not final yet, into its end wait: the
## run loads at its end, what is left uploads (the queue, a win's end) and "Waiting for the server…" shows until the server says
## it is final. Online or offline (no server ask first: the wait offers Go offline). "" or the error.
func resume_completion(run: RunController, content_index: ContentIndex) -> String:
	var saved := load_save()
	if saved.is_empty() or not save_finished(saved):
		return "no run to continue"
	var damaged := RunState.save_pool_problem(saved)
	if damaged != "":
		return damaged
	link(run, str(saved["runId"]))
	return _load_save_into(run, content_index, saved)


## Rebuilds the run from GET /resume: the latest checkpoint snapshot, then the accepted actions after it replayed on a
## run of its own (no screens, no queue), checked against each action's state hash, then loaded into `run`.
func _resume_from_server(run: RunController, content_index: ContentIndex) -> String:
	var data: Dictionary = {}
	for attempt in maxi(resume_attempts, 1):
		var result := await _request("Resume", [_run_id])
		if not result["ok"]:
			_resume_refused_code = int(_code(result["error"]))
			return "resume: " + describe(result["error"])
		data = result["data"]
		if data["snapshot"] != null:
			break
		# Spec run-verify 2.6: the server's own start is rebuilt by a worker a few seconds after the run starts.
		await get_tree().create_timer(retry_base_seconds).timeout
	if data["snapshot"] == null:
		return "resume: the server has no start state for run %s yet" % _run_id
	var replay := RunController.new()
	replay.name = "ResumeReplay"
	replay.silent = true  # the tail already happened: no toasts, no sounds
	add_child(replay)
	var card_pool: Variant = data.get("cardPool")  # spec card-collection 2.5: the server's own pool for this run, or null
	var error := replay.load_snapshot(content_index, data["snapshot"], card_pool)
	var seeds := {}
	for floor_seed in data["floorSeeds"]:
		seeds[int(floor_seed["floor"])] = str(floor_seed["floorSeed"]).to_int()
	var last_seq := int(data["checkpointSeq"])
	for request in data["tail"] if error == "" else []:
		# The server's seeds are handed over as the log needs them, not all at once (RunWire.hash_matches).
		RunWire.provide_waiting(replay, seeds)
		error = await RunWire.apply(replay, request["action"])
		if error == "" and replay.runner_error != "":
			error = replay.runner_error
		if error == "" and not RunWire.hash_matches(replay, str(request["stateHash"]), seeds):
			error = "the replay differs from the server's log at seq %d" % int(request["seq"])
		if error != "":
			error = "resume: seq %d: %s" % [int(request["seq"]), error]
			break
		last_seq = int(request["seq"])
	if error == "":
		RunWire.provide_waiting(replay, seeds)
		for floor_index in seeds:  # every seed the server issued, so a floor the player already holds opens at once
			if not replay.state.floor_seeds.has(floor_index):
				replay.state.floor_seeds[floor_index] = seeds[floor_index]
	var snapshot := replay.snapshot() if error == "" else {}
	var started_again := last_seq == 0 and error == "" and not replay.run_log.is_empty()
	var start_request := {}
	if started_again:
		# Spec run-verify 2.6: the client crashed before its first upload, so the server never saw seq 1. The run starts again from
		# the server's own start state and sends `start_run` as seq 1, an ordinary upload.
		start_request = RunWire.request(replay, replay.run_log[0], 1, replay.state.run_hash(), snapshot, {})
	replay.free()
	if error != "":
		return error
	error = run.load_snapshot(content_index, snapshot, card_pool)
	if error != "":
		return error
	_queue.clear()
	if not start_request.is_empty():
		_queue.append(JSON.parse_string(WireJson.stringify(start_request)))
	_last_acked = last_seq
	epoch = int(data.get("epoch", 0))
	verified_seq = int(data.get("verifiedSeq", 0))
	_end_request = {}
	_snapshot = snapshot
	_resumed(run, "server")
	return ""


## A 1103: the server accepted actions this client doesn't have. The save is discarded and the run rebuilt from the
## server's log (after the battle in progress, if any); whatever was never accepted is gone.
func _rebuild_after_conflict(run: RunController) -> void:
	forget_save()
	_queue.clear()
	if run.current_battle != null:
		await run.battle_finished
	var content_index := run.content
	var wait := StringName("rebuild/" + _run_id)
	begin_wait(wait, wait_server_text)
	var error := await _resume_from_server(run, content_index)
	end_wait(wait)
	if error != "":
		run.stop_on_server_error(error)
	else:
		GameplayMessages.broadcast(GameplayMessageRouter.NOTIFICATION, NotificationMessage.make(conflict_text))
		notice.emit(conflict_text)


## A 1108 (or a poll that shows a new epoch): the verifier rolled the run back to its last verified checkpoint. Like a 1103 the
## save is dropped and the run rebuilt from the server's log (after the battle in progress, if any), with its own message.
func _rebuild_after_rollback(run: RunController) -> void:
	if _rebuilding or run != _run:
		return
	_rebuilding = true
	forget_save()
	_queue.clear()
	_end_request = {}
	if run.current_battle != null:
		await run.battle_finished
	var wait := StringName("rebuild/" + _run_id)
	begin_wait(wait, wait_server_text)
	_resume_refused_code = 0
	var error := await _resume_from_server(run, run.content)
	end_wait(wait)
	_rebuilding = false
	if error != "" and _resume_refused_code == RUN_NOT_ACTIVE:
		# Spec run-completion R4 (found in e2e completion_tamper): a rollback of a run no longer in play (lost, or past its
		# rollbacks) is terminal: the server rejected the run, so it stops as rejected, not with the resume's raw refusal.
		run.stop_on_server_error(rejected_text)
	elif error != "":
		run.stop_on_server_error(error)
	else:
		GameplayMessages.broadcast(GameplayMessageRouter.NOTIFICATION, NotificationMessage.make(rollback_text))
		notice.emit(rollback_text)


func _resumed(run: RunController, source: String) -> void:
	resumes += 1
	save()
	run.announce_resumed()
	if run.waiting_for_floor() >= 0:
		_fetch_floor(run, _run_id, run.waiting_for_floor())
	resumed.emit(source)
	_pump()
	if not _end_request.is_empty() or run.state.status == RunState.LOST:
		_complete(run)   # spec run-completion R7: a finished run continued into its end wait


## Dev only (the console's `server conflict`, spec dev-tools E9): sends the last acknowledged action again with another
## state hash, so the server answers 1103 and the conflict path runs end to end. "" or why not.
func dev_conflict() -> String:
	if not _linked() or _last_sent.is_empty():
		return "no acknowledged action to conflict with"
	var changed: Dictionary = _last_sent.duplicate(true)
	changed["stateHash"] = "conflict-" + str(changed["stateHash"])
	_queue.push_front(changed)
	_pump()
	return ""


# --- Waiting (spec playtest-fixes B9) ----------------------------------------------------------------------------

## The player can't go on until the server answers: `text` shows in the connecting pop-up until end_wait(key). A key
## already waiting gets the new text. Keys with a "/" belong to the linked run (they end when another run is
## linked). Background work (uploads, the heartbeat) never waits this way.
func begin_wait(key: StringName, text: String) -> void:
	_waits.erase(key)
	_waits[key] = text
	if not _wait_started.has(key):
		_wait_started[key] = Time.get_ticks_msec()   # a new text for the same wait keeps its start (spec run-completion R10)
	waiting_changed.emit(waiting_text())


func end_wait(key: StringName) -> void:
	_wait_started.erase(key)
	if _waits.erase(key):
		waiting_changed.emit(waiting_text())


## Spec run-completion R10: seconds since the newest wait began (-1 when the player waits on nothing).
func newest_wait_seconds() -> float:
	var key := newest_wait_key()
	return -1.0 if key == &"" else (Time.get_ticks_msec() - int(_wait_started.get(key, Time.get_ticks_msec()))) / 1000.0


## A newly linked run: the waits of the run before it end (its retries may go on, but nobody waits on them).
func _end_run_waits() -> void:
	var before := _waits.size()
	for key in _waits.keys():
		if String(key).contains("/"):
			_waits.erase(key)
			_wait_started.erase(key)
	if _waits.size() != before:
		waiting_changed.emit(waiting_text())


## The newest wait's text, or "" when the player waits on nothing.
func waiting_text() -> String:
	return "" if _waits.is_empty() else str(_waits.values()[-1])


## Spec playtest-fixes B10: signed in and the last request got an answer.
func connected() -> bool:
	return _has_token and _answered == true


# --- Presence (spec 3.6) ------------------------------------------------------------------------------------------

## POST /presence with what the player is doing (Menu, Map, Battle). A hint; errors are ignored.
func heartbeat() -> void:
	var activity := "Menu"
	if _linked() and _run.state.status == RunState.ACTIVE:
		activity = "Battle" if not _run.pending_battle.is_empty() else "Map"
	await _request("Heartbeat", [WireJson.stringify({"activity": activity})])


## Spec card-collection 2.3: the server cancelled this run (the player abandoned it): drop its queue and save and stop
## uploading for it. The run on screen is the caller's to close.
func release_cancelled(run_id: String) -> void:
	if run_id != _run_id:
		return
	_queue.clear()
	_end_request = {}
	_snapshot = {}
	forget_save()
	_end_run_waits()
	if _run != null and is_instance_valid(_run):
		_run.journal = false
		_run.verify_ends = false


func _linked() -> bool:
	return _run != null and is_instance_valid(_run) and _run.state != null and _run.state.run_id == _run_id


## Spec economy-split E18: the card pool the linked run's start returned while that run is still in play, else null.
func active_run_card_pool() -> Variant:
	if not _linked() or _run.state.status != RunState.ACTIVE or not _run.state.card_pool_set:
		return null
	return _run.state.card_pool.map(func(id: StringName) -> String: return String(id))


## The server answered (any HTTP status), as opposed to no answer at all or a refusal made here before any call.
static func answered(error: Dictionary) -> bool:
	return int(error.get("status", 0)) > 0


## No answer, a server error or rate limiting: worth retrying. A 4xx refusal is not.
static func retryable(error: Dictionary) -> bool:
	var status := int(error.get("status", 0))
	return status == 0 or status == 429 or status >= 500


## One line for the player: "409 Floor not reachable (1105)".
static func describe(error: Dictionary) -> String:
	if error.get("local", false):
		return str(error.get("title", ""))  # refused here, before any call (CardAccount)
	var code: Variant = error.get("errorCode")
	var status := int(error.get("status", 0))
	return "%s%s%s" % ["%d " % status if status > 0 else "no connection: ", str(error.get("title", "")),
		" (%d)" % int(code) if code != null else ""]


## A refusal the run can't go on after: it stops (not a loss). A 1101 means the server already ended this run (two
## windows or devices on one player): nothing here can still be accepted, so the save goes too and the player is told
## plainly instead of seeing the raw error.
func _refused(run: RunController, error: Dictionary) -> void:
	if int(_code(error)) == RUN_NOT_ACTIVE:
		if run == _run:
			_queue.clear()
			forget_save()
		run.stop_on_server_error(ENDED_ELSEWHERE)
	else:
		run.stop_on_server_error(describe(error))


static func _code(error: Dictionary) -> Variant:
	return error.get("errorCode") if error.get("errorCode") != null else 0


## Waits `delay` ±25% jitter, or the Retry-After the server sent.
func _backoff(error: Dictionary, delay: float) -> void:
	var after: Variant = error.get("retryAfterSeconds")
	var wait: float = float(after) if after != null else delay * randf_range(0.75, 1.25)
	await get_tree().create_timer(wait).timeout
	if retired:
		await _never  # the game dropped this link: its loop ends here


func _fetch_floor(run: RunController, run_id: String, floor_index: int) -> void:
	var wait := StringName("floor/%s/%d" % [run_id, floor_index])
	# The player waits only once the run stands at the missing seed (after the rest stop), not while it is being
	# fetched in the background behind the rest stop.
	var on_waiting := func(waiting_floor: int) -> void:
		if waiting_floor == floor_index:
			begin_wait(wait, wait_server_text)
	run.floor_waiting.connect(on_waiting)
	if run.waiting_for_floor() == floor_index:
		begin_wait(wait, wait_server_text)
	var result := await floor_seed_until_issued(run_id, floor_index, wait)
	if is_instance_valid(run) and run.floor_waiting.is_connected(on_waiting):
		run.floor_waiting.disconnect(on_waiting)
	end_wait(wait)
	if not is_instance_valid(run) or run.state == null or run.state.run_id != run_id:
		return  # the run was left meanwhile
	if result["ok"]:
		run.provide_floor_seed(floor_index, str(result["data"]["floorSeed"]).to_int())
		if run == _run:
			save()  # the save knows the seed: resumed there, the floor opens even offline
	elif int(_code(result["error"])) == RUN_ROLLED_BACK:
		await _rebuild_after_rollback(run)  # the rebuilt run asks for this seed again if it still needs it
	else:
		_refused(run, result["error"])


## One call through the bridge with the player's token (fetched first; once more after a 401).
func _request(method: String, args: Array) -> Dictionary:
	if retired:
		await _never  # review fix: a dropped link sends nothing (its run's lambdas may still call in)
	var signed := await _sign_in()
	if not signed["ok"]:
		return signed
	var sent_with := _token_generation
	var result := await _await(bridge.callv(method, args))
	if not result["ok"] and int(result["error"].get("status", 0)) == 401:
		# Expired or from another server: one refresh, then once more. A call refused with a token that has since been replaced
		# (concurrent 401s, spec F6) just tries again with the new one.
		if sent_with == _token_generation:
			_has_token = false
		signed = await _sign_in()
		if not signed["ok"]:
			return signed
		result = await _await(bridge.callv(method, args))
	return result


## Spec player-auth 2.2-2.3: a usable access token in the bridge, once (concurrent callers wait for the same answer): kept while
## more than refresh_margin_seconds remain; else the test account (debug), or a refresh of the stored sign-in. No stored
## sign-in, or a refused one, emits sign_in_needed and returns sign_in_required().
func _sign_in() -> Dictionary:
	if _has_token and Time.get_ticks_msec() < _expires_ms - int(refresh_margin_seconds * 1000.0):
		return {"ok": true, "data": null, "error": {}}
	if _signing_in:
		await _signed_in
		return {"ok": _has_token, "data": null, "error": _sign_in_error}
	if _has_token and Time.get_ticks_msec() < _refresh_retry_ms:
		return {"ok": true, "data": null, "error": {}}   # an early refresh failed moments ago: the token still works
	_signing_in = true
	var still_valid := _has_token and Time.get_ticks_msec() < _expires_ms
	var result := await _acquire_token()
	_signing_in = false
	if result["ok"]:
		_take_session(result["data"])
		_sign_in_error = {}
	elif still_valid and not needs_sign_in and _has_token:
		# Review fix 2026-12-05 (spec 2.2.4): Keycloak or the token file can't be reached for an early refresh, but the access
		# token has not expired yet: keep using it, and try the refresh again in a few seconds.
		_refresh_retry_ms = Time.get_ticks_msec() + int(refresh_retry_seconds * 1000.0)
		_signed_in.emit()
		return {"ok": true, "data": null, "error": {}}
	else:
		_has_token = false
		_sign_in_error = result["error"]
	_signed_in.emit()
	# Spec account-session 2.1: the session is the login, started right after the first sign-in (best effort: a fenced call
	# starts it again if this fails). A refreshed token keeps the session: it is the same login.
	if result["ok"] and account_session == 0 and not session_replaced and not _starting_session and not retired:
		start_account_session()   # in the background (review fix): a fenced call waits for it, other calls do not
	return result if not result["ok"] else {"ok": true, "data": null, "error": {}}


func _acquire_token() -> Dictionary:
	var ready := await _prepare_auth()
	if not ready["ok"]:
		return ready
	var result: Dictionary
	if test_account:
		result = await _await_identity(bridge.SignInTestAccount(WireJson.stringify({"name": player, "roles": test_roles})))
	elif needs_sign_in:
		return sign_in_required()
	else:
		result = await _await_identity(bridge.Refresh())
		if not result["ok"] and str(result["error"].get("reason", "")) == "SignInExpired":
			_need_sign_in("expired")
			return sign_in_required()
		if result["ok"] and player_id != "" and result["data"] is Dictionary \
				and str(result["data"].get("subject", player_id)) != player_id:
			# Review fix 2026-12-05: another window signed another account into the shared token file. This link (maybe
			# mid-run) never switches accounts on its own: the player signs in again here, on purpose.
			bridge.SetToken("")
			_need_sign_in("expired")
			return sign_in_required()
	if not result["ok"] and str(result["error"].get("title", "")) == "AuthFailure":
		# Review fix 2026-12-05: Keycloak's own refusals (a 429, a proxy page, a misconfigured client) are not the game server
		# refusing the call: retried like no answer (spec F1), never a 4xx that stops a run or Go online.
		var error: Dictionary = result["error"].duplicate()
		error["status"] = 0
		return {"ok": false, "data": null, "error": error}
	return result


## Once per link: (player accounts) the token store and who it holds, read first so the player's save is found even with the
## server down; then the realm's address from the server.
func _prepare_auth() -> Dictionary:
	if _auth_ready:
		return {"ok": true, "data": null, "error": {}}
	if not test_account and not _store_read:
		var machine := OS.get_unique_id()
		bridge.OpenTokenStore(WireJson.stringify({"directory": ProjectSettings.globalize_path("user://"),
			"machineId": machine if machine != "" else "rpg-no-machine-id"}))
		var stored := await _await_identity(bridge.LoadStoredAccount())
		if not stored["ok"]:
			return stored   # the token file is busy: try again later
		_store_read = true
		if stored["data"] is Dictionary:
			username = str(stored["data"].get("username", ""))
			player = username
			player_id = str(stored["data"].get("subject", ""))
		else:
			_need_sign_in("")
	var config := await _await(bridge.GetAuthConfig())
	if not config["ok"]:
		return config
	_auth_ready = true
	return {"ok": true, "data": null, "error": {}}


## The error a call gets while the player has to sign in (see sign_in_text).
func sign_in_required() -> Dictionary:
	return {"ok": false, "data": null, "error": {"status": 0, "errorCode": null, "title": sign_in_text, "detail": "",
		"signInRequired": true, "local": true}}


## True for sign_in_required()'s error.
static func needs_sign_in_error(error: Dictionary) -> bool:
	return error.get("signInRequired", false) == true


func _need_sign_in(reason: String) -> void:
	_has_token = false
	needs_sign_in = true
	sign_in_needed.emit(reason)


## Review fix 2026-12-05: everything this link knows about one account (its session, its run in memory, its save folder), so
## another account signing in on the same link inherits none of it. The save on disk stays with its owner.
func _drop_account() -> void:
	account_session = 0
	session_replaced = false
	_sign_in_error = {}
	player_id = ""
	username = ""
	if not test_account:
		player = ""
	_run = null
	_run_id = ""
	epoch = 0
	verified_seq = 0
	_queue.clear()
	_last_acked = 0
	_last_sent = {}
	_end_request = {}
	_snapshot = {}
	if _card_account != null:
		_card_account.give_up()
		_card_account = null


## A signed-in answer from the bridge ({expiresInSeconds, subject, username}): the bridge holds the token from now on.
func _take_session(data: Variant) -> void:
	var session: Dictionary = data if data is Dictionary else {}
	var subject := str(session.get("subject", player_id))
	if player_id != "" and subject != player_id:
		_drop_account()   # another account than the one this link held (an interactive sign-in; a refresh never gets here)
	_has_token = true
	_token_generation += 1
	_expires_ms = Time.get_ticks_msec() + int(float(session.get("expiresInSeconds", 0)) * 1000.0)
	player_id = str(session.get("subject", player_id))
	username = str(session.get("username", username))
	if not test_account:
		player = username
	needs_sign_in = false
	connection_changed.emit()


## Spec player-auth 2.1: the sign-in screen's Sign in: opens the system browser at Keycloak and waits (up to 5 min) for it to
## come back. ok once signed in (the account session starts, waiting calls go on); else cancelled, timed out or refused.
func begin_sign_in() -> Dictionary:
	_sign_in_attempt += 1
	var attempt := _sign_in_attempt
	var ready := await _prepare_auth()
	if attempt != _sign_in_attempt:
		return _sign_in_cancelled()
	if not ready["ok"]:
		return ready
	var started := await _await_identity(bridge.BeginSignIn())
	if attempt != _sign_in_attempt:
		bridge.CancelSignIn()   # cancelled while the bridge started: close its listener, open no browser
		return _sign_in_cancelled()
	if not started["ok"]:
		return started
	open_url.call(str(started["data"].get("authorizeUrl", "")))
	# Spec player-auth 0b: during a run only the run's own account may sign in (the bridge refuses another: WrongAccount).
	var done := await _await_identity(bridge.CompleteSignIn(WireJson.stringify({"expectedSubject": run_owner_id()})))
	if done["ok"]:
		_take_session(done["data"])
		_sign_in_error = {}
		if account_session == 0 and not session_replaced and not _starting_session and not retired:
			start_account_session()
		return {"ok": true, "data": null, "error": {}}
	return done


## The account a run in progress belongs to (its token's sub), or null when no run is linked: a sign-in then accepts anyone.
func run_owner_id() -> Variant:
	return player_id if _run != null and player_id != "" else null


## The waiting screen's Cancel: the browser's answer is no longer waited for (begin_sign_in returns Cancelled).
func cancel_sign_in() -> void:
	_sign_in_attempt += 1
	bridge.CancelSignIn()


func _sign_in_cancelled() -> Dictionary:
	return {"ok": false, "data": null, "error": {"status": 0, "errorCode": null, "title": "AuthFailure", "detail": "",
		"reason": "Cancelled", "local": true}}


## Spec player-auth 2.4: Settings' Sign out. The bridge drops the token first, revokes the refresh token (best effort) and
## deletes the stored sign-in; the run's local save stays.
## Calls that start meanwhile wait for a sign-in instead of refreshing the token being signed out (review fix 2026-12-05). If
## the bridge could not delete the stored sign-in (the token file busy), the player is still signed in: the result says so
## and the next call refreshes from the file again.
func sign_out() -> Dictionary:
	_has_token = false
	_token_generation += 1
	needs_sign_in = true
	var result := await _await_identity(bridge.SignOut())
	if not result["ok"]:
		needs_sign_in = false
		connection_changed.emit()
		return result
	_drop_account()
	_need_sign_in("signed_out")
	connection_changed.emit()
	return result


## A bridge call that talks to Keycloak or the token file, not the game server (its answer says nothing about the server).
func _await_identity(request_id: int) -> Dictionary:
	_identity_calls[request_id] = true
	return await _await(request_id)


func _await(request_id: int) -> Dictionary:
	while not _results.has(request_id):
		await _completed
	var result: Dictionary = _results[request_id]
	_results.erase(request_id)
	return result


func _on_completed(request_id: int, ok: bool, json: String) -> void:
	var parsed: Variant = JSON.parse_string(json)
	var answered := ok or (parsed is Dictionary and int(parsed.get("status", 0)) > 0)
	if _identity_calls.erase(request_id):
		pass   # review fix 2026-12-05: Keycloak or the token file answered, not the game server: the connection state stays
	elif answered != _answered:
		_answered = answered
		if _heartbeat != null:
			_heartbeat.wait_time = heartbeat_seconds if answered else offline_heartbeat_seconds
		connection_changed.emit()
	if ok:
		_results[request_id] = {"ok": true, "data": parsed, "error": {}}
	else:
		_results[request_id] = {"ok": false, "data": null,
			"error": parsed if parsed is Dictionary else {"status": 0, "title": "unreadable error", "detail": json}}
	_completed.emit()
