## Spec player-inbox 2.5, 3.8: the mailbox (Honkai style, on our theme). Composition only, from the shared parts: the menu frame
## (Back top left, the description window on top: hover previews a mail), a list window of MailRows with Delete read and Claim
## all, and a MessageView with the open mail's Claim and Delete. Opening a mail marks it read. Claim and Claim all are an
## account action (CardAccount kind `claim`): one key until Economy answers, the connecting pop-up's "Reconnecting…" and Go
## offline as in the Shop, so a double click or a lost answer pays once. The first load blocks behind the connecting pop-up.
extends DemoMenuFrame

@export var title_text: String = "Inbox"
@export var list_title_text: String = "Mail"
@export var counts_text: String = "%d / %d · %d to claim"
@export var gems_text: String = "%d gems"
@export var loading_text: String = "Opening the inbox…"
@export var unavailable_text: String = "The inbox is unavailable right now."
@export var offline_text: String = "You must be online to read your inbox."
@export var empty_text: String = "No mail."
@export var older_text: String = "Older mail"
@export var claim_text: String = "Claim"
@export var claim_all_text: String = "Claim all"
@export var delete_text: String = "Delete"
@export var delete_read_text: String = "Delete read"
@export var claimed_text: String = "Claimed"
@export var to_claim_text: String = "%d gems to claim"
@export var meta_text: String = "From %s · %s"
@export var wait_text: String = "Claiming…"
@export var reconnecting_text: String = "Reconnecting to the server…"
@export var paused_text: String = "Claiming is paused right now."
@export var expired_text: String = "That gift has expired (gifts last 30 days)."
@export var gave_up_text: String = "We couldn't confirm your claim. Your gems and mail show what the server has."
@export var claimed_line_text: String = "Claimed %d gems."   # only without a splash scene
## Claim splash (user, 2026-12-09): the window a claim that paid gems shows (the notice window) and its content.
@export var splash_scene: PackedScene
@export var splash_content: PackedScene
@export var today_text: String = "today"
@export var one_day_text: String = "1 day ago"
@export var days_text: String = "%d days ago"
@export var gems_tween_seconds: float = 0.6

const WAIT_KEY: StringName = &"inbox.screen"
const PAGE: int = 100
## How often and how many times a claim is followed until the Inbox has it (_follow_claims).
@export var follow_seconds: float = 0.3
@export var follow_tries: int = 30
## The most ids one read request may carry (the Inbox's limit, 1701 above it).
const MAX_IDS: int = 100
## Review fix: state shown before the Inbox has it. A read is sent again before a delete; a claim the Inbox has not projected yet
## keeps Delete off until the next read of the list (a delete sent now would be ignored and the mail would come back).
const READ_PENDING: String = "_readPending"
const CLAIM_PENDING: String = "_claimPending"

## After each refresh has shown its answer (the console and the tests wait on it).
signal loaded

var loading: bool = false
var _generation: int = 0
var _mail: Array = []           # InboxMailDto dictionaries, newest first (every page read so far)
var _next_before: int = 0       # the next page's cursor; 0 = no more
var _total: int = 0
var _max: int = 100
var _selected: int = 0          # the open mail's id; 0 = none
var _gems: int = -1
var _claiming: bool = false
var _gems_counter: UICountUp
var _claimed_here: Dictionary = {}  # gift id → when it was claimed on this screen
var _refresh_when_free: bool = false  # given up: refetch once the last try is back (it may have paid)
var _following: bool = false  # _follow_claims is reading the page
var _splash: UINoticeQueue  # the claim splash on screen, if any


func bind(_context: UIContext) -> void:
	%Title.text = title_text
	%ListTitle.text = list_title_text
	%Older.text = older_text
	%Older.pressed.connect(load_older)
	%ClaimAll.set_item({"text": claim_all_text, "action": claim_all}, _context)
	%DeleteRead.set_item({"text": delete_read_text, "action": delete_read}, _context)


func on_activated() -> void:
	if ctx != null and ctx.main.server != null:
		var account := ctx.main.server.card_account()
		if not account.reconnecting.is_connected(_on_reconnecting):
			account.reconnecting.connect(_on_reconnecting)
		if not account.busy_changed.is_connected(_on_busy_changed):
			account.busy_changed.connect(_on_busy_changed)
	refresh()


## Review fix (as the Shop): after giving up, the try still out may land and pay; once it is back, show the server's state.
func _on_busy_changed() -> void:
	if ctx == null or ctx.main.server == null or not active:
		return
	if _refresh_when_free and not _claiming and not ctx.main.server.card_account().busy():
		_refresh_when_free = false
		refresh()
	else:
		_update_buttons()
		_show_open()


func on_deactivated() -> void:
	_end_wait()


## Spec card-ui 2.5: Back waits while a claim is on its way (the pop-up's button is the way out of a long reconnect).
func handles_back() -> bool:
	return _claiming


func refresh() -> void:
	if ctx == null:
		return
	_generation += 1
	var generation := _generation
	var link: ServerLink = ctx.main.server
	if link == null:
		_show_mail([], 0, 0, 100)
		_say(offline_text)
		_finish_loading()
		return
	loading = true
	_update_buttons()
	link.begin_wait(WAIT_KEY, loading_text)
	var page: Dictionary = await link.get_inbox_mail(PAGE)
	if not _current(generation):
		return
	if not page["ok"]:
		_end_wait()
		_show_mail([], 0, 0, 100)
		_selected = 0
		%View.set_item({})
		_say(unavailable_text)
		_finish_loading()
		return
	var wallet: Dictionary = await link.get_wallet()
	if not _current(generation):
		return
	_end_wait()
	var data: Dictionary = page["data"]
	_set_gems(int(wallet["data"].get("gems", -1)) if wallet["ok"] and wallet["data"] is Dictionary else -1, false)
	_show_mail(data.get("mail", []), int(data.get("total", 0)), _cursor(data), int(data.get("max", 100)))
	_say(empty_text if _mail.is_empty() else "")
	if not _mail.is_empty() and _find(_selected).is_empty():
		open(int(_mail[0]["id"]))
	elif not _mail.is_empty():
		open(_selected)
	else:
		_selected = 0
		%View.set_item({})
	_finish_loading()


## The older page (spec 2.5: past the newest 100, F24).
func load_older() -> void:
	var link: ServerLink = ctx.main.server if ctx != null else null
	if link == null or loading or _next_before <= 0:
		return
	var generation := _generation
	loading = true
	_update_buttons()
	var page: Dictionary = await link.get_inbox_mail(PAGE, _next_before)
	if not _current(generation):
		return   # a refresh replaced the list meanwhile (and owns `loading` now)
	if page["ok"]:
		var data: Dictionary = page["data"]
		_show_mail(_mail + Array(data.get("mail", [])), int(data.get("total", _total)), _cursor(data), int(data.get("max", _max)))
	else:
		_say(unavailable_text)
	_finish_loading()


## Opens a mail in the message view; an unread one is marked read (on the server in the background, at once on screen).
func open(id: int) -> void:
	var mail := _find(id)
	if mail.is_empty():
		return
	_selected = id
	if mail.get("readAt") == null and ctx != null and ctx.main.server != null:
		mail["readAt"] = Time.get_datetime_string_from_system(true) + "Z"
		mail[READ_PENDING] = true   # until the server has the read, Delete sends it first (review fix)
		_send_read([id])
	_show_list()
	_show_open()


## Claim (the open mail's gift) and Claim all (every unclaimed gift shown): one account action.
func claim(ids: Array) -> Dictionary:
	var link: ServerLink = ctx.main.server if ctx != null else null
	var gifts: Array = []
	for id in ids:
		var mail := _find(int(id))
		if not mail.is_empty() and mail.get("giftId") != null and not _is_claimed(mail):
			gifts.append(str(mail["giftId"]))
	if link == null or _claiming or loading or gifts.is_empty() or link.card_account().busy():
		return {}
	_claiming = true
	_say("")
	_update_buttons()
	link.begin_wait(CardAccount.WAIT_KEY, wait_text)
	var answer: Dictionary = await link.card_account().run(CardAccount.CLAIM, ",".join(gifts.slice(0, PAGE)))
	link.end_wait(CardAccount.WAIT_KEY)
	if not is_instance_valid(self):
		return answer
	_claiming = false
	if answer.get("ok", false):
		var data: Dictionary = answer["data"]
		var now := Time.get_datetime_string_from_system(true) + "Z"
		for gift in Array(data.get("claimed", [])) + Array(data.get("alreadyClaimed", [])):
			for mail: Dictionary in _mail:
				if str(mail.get("giftId", "")) == str(gift):
					_claimed_here[str(gift)] = now
					mail["claimedAt"] = now
					mail[CLAIM_PENDING] = true   # the Inbox learns the claim from Economy's fact a moment later
					if mail.get("readAt") == null:
						mail["readAt"] = now
		_set_gems(int(data.get("balance", _gems)), true)
		if int(data.get("gems", 0)) > 0:
			_show_splash(int(data["gems"]), Array(data.get("claimed", [])).size())
		_show_list()
		_show_open()
		_follow_claims()
	elif answer.get("given_up", false):
		_refresh_when_free = true
		await refresh()
		if is_instance_valid(self):
			_say(gave_up_text)
	elif CardAccount.code_of(answer) == CardAccount.CLAIMS_PAUSED:
		_refuse(paused_text)
	elif CardAccount.code_of(answer) == CardAccount.GIFT_EXPIRED:   # spec data-retention DR15: not an error, the mail is gone
		await refresh()
		if is_instance_valid(self):
			_say(expired_text)
	elif CardAccount.code_of(answer) != ServerLink.ACCOUNT_SESSION_REPLACED:   # that one is the pop-up's
		await refresh()
		if is_instance_valid(self):
			_refuse(ServerLink.describe(answer.get("error", {})))
	if is_instance_valid(self):
		_update_buttons()
	return answer


## Playtest fix (2026-12-09): a claimed gift's Delete waits for the Inbox to have the claim (Economy's fact, about a second
## later). Reads the newest page every `follow_seconds` until every gift claimed here shows claimed, then turns Delete on;
## gives up after `follow_tries` (the next refresh shows it then).
func _follow_claims() -> void:
	if _following:
		return
	_following = true
	var generation := _generation
	for attempt in follow_tries:
		await get_tree().create_timer(follow_seconds).timeout
		if not _current(generation) or ctx == null or ctx.main.server == null:
			break
		var page: Dictionary = await ctx.main.server.get_inbox_mail(PAGE)
		if not _current(generation):
			break
		if not page["ok"]:
			continue
		var landed := {}
		for mail: Dictionary in page["data"].get("mail", []):
			if mail.get("giftId") != null and mail.get("claimedAt") != null:
				landed[str(mail["giftId"])] = mail
		for mail: Dictionary in _mail:
			var gift := str(mail.get("giftId", ""))
			if mail.get(CLAIM_PENDING, false) and landed.has(gift):
				mail.erase(CLAIM_PENDING)
				mail["claimedAt"] = landed[gift]["claimedAt"]
				mail["readAt"] = landed[gift].get("readAt", mail.get("readAt"))
				_claimed_here.erase(gift)
		_show_list()
		_show_open()
		if not _mail.any(func(mail: Dictionary) -> bool: return mail.get(CLAIM_PENDING, false)):
			break
	if is_instance_valid(self):
		_following = false


## The claim splash ("REWARDS RECEIVED", the gems, one OK) on the Modal layer; the line under the list when there is no splash scene.
func _show_splash(gems: int, gifts: int) -> void:
	if splash_scene == null or splash_content == null or ctx == null or ctx.ui == null:
		_say(claimed_line_text % gems)
		return
	_splash = ctx.ui.push(&"UI.Layer.Modal", splash_scene,
		{"items": [{"id": 0, "gems": gems, "gifts": maxi(1, gifts)}], "content": splash_content}) as UINoticeQueue


## The claim splash on screen, or null (the console and the tests).
func splash() -> UINoticeQueue:
	if _splash == null or not is_instance_valid(_splash) or _splash.is_queued_for_deletion() or not _splash.is_inside_tree():
		return null
	return _splash


func claim_open() -> Dictionary:
	return await claim([_selected])


func claim_all() -> Dictionary:
	return await claim(_mail.filter(func(mail: Dictionary) -> bool: return _claimable(mail)).map(
		func(mail: Dictionary) -> int: return int(mail["id"])))


## Delete: only a read mail whose gems (if any) are claimed (I12); gone from the screen at once. A read only shown so far is
## sent (and answered) first, so the Inbox never ignores the delete.
func delete(id: int) -> void:
	var mail := _find(id)
	if mail.is_empty() or not _deletable(mail) or ctx == null or ctx.main.server == null:
		return
	var link: ServerLink = ctx.main.server
	_remove([id])
	if mail.get(READ_PENDING, false) and not await _send_read([id]):
		refresh()   # the read never landed, so the Inbox would ignore the delete: show what it holds
		return
	var answer: Dictionary = await link.delete_mail([id])
	if not answer["ok"] and is_instance_valid(self) and active:
		refresh()   # not deleted: show what the Inbox holds (review fix)


## Delete read: every read and claimed mail (on the server too, beyond the pages shown), then the list is read again so the
## counts are the server's.
func delete_read() -> void:
	if ctx == null or ctx.main.server == null:
		return
	var link: ServerLink = ctx.main.server
	var shown: Array = _mail.filter(func(mail: Dictionary) -> bool: return _deletable(mail))
	var pending: Array = shown.filter(func(mail: Dictionary) -> bool: return mail.get(READ_PENDING, false)).map(
		func(mail: Dictionary) -> int: return int(mail["id"]))
	_remove(shown.map(func(mail: Dictionary) -> int: return int(mail["id"])))
	if not pending.is_empty():
		await _send_read(pending)   # a read that failed leaves that mail unread: the refresh below shows it again
	await link.delete_mail([], true)
	if is_instance_valid(self) and active:
		refresh()


## Marks `ids` read on the server, 100 at a time (the request's limit); clears the pending mark of those answered. True when all were.
func _send_read(ids: Array) -> bool:
	var link: ServerLink = ctx.main.server if ctx != null else null
	if link == null:
		return false
	var all_ok := true
	for start in range(0, ids.size(), MAX_IDS):
		var chunk := ids.slice(start, start + MAX_IDS)
		var answer: Dictionary = await link.mark_mail_read(chunk)
		if not is_instance_valid(self):
			return false
		if answer["ok"]:
			for mail: Dictionary in _mail:
				if chunk.has(int(mail["id"])):
					mail.erase(READ_PENDING)
		else:
			all_ok = false
	return all_ok


func _remove(ids: Array) -> void:
	_mail = _mail.filter(func(mail: Dictionary) -> bool: return not ids.has(int(mail["id"])))
	_total = maxi(0, _total - ids.size())
	_show_list()
	if ids.has(_selected):
		_selected = 0
		if not _mail.is_empty():
			open(int(_mail[0]["id"]))   # the next mail opens as any other: marked read (review fix)
	_show_open()
	_say(empty_text if _mail.is_empty() else "")


func _show_mail(mail: Array, total: int, next_before: int, max_mail: int) -> void:
	_mail = mail.duplicate(true)
	for one: Dictionary in _mail:   # claimed here, not yet projected by the Inbox: still claimed on screen (review fix)
		var gift := str(one.get("giftId", ""))
		if _claimed_here.has(gift) and one.get("claimedAt") == null:
			one["claimedAt"] = _claimed_here[gift]
			one[CLAIM_PENDING] = true
	_total = total
	_next_before = next_before
	_max = max_mail
	_show_list()


func _show_list() -> void:
	var items: Array = []
	for mail: Dictionary in _mail:
		var id := int(mail["id"])
		items.append({"mail": mail, "age": age(str(mail.get("createdAt", ""))), "selected": id == _selected,
			"action": open.bind(id), "hover": _preview.bind(id)})
	%Mail.set_items(items)
	%Older.visible = _next_before > 0
	var to_claim := _mail.filter(func(mail: Dictionary) -> bool: return _claimable(mail)).size()
	%Counts.text = counts_text % [_total, _max, to_claim]
	_update_buttons()


func _show_open() -> void:
	var mail := _find(_selected)
	if mail.is_empty():
		%View.set_item({})
		return
	var gems := int(mail.get("gems", 0))
	var actions: Array = []
	if gems > 0 and not _is_claimed(mail):
		actions.append({"text": claim_text, "action": claim_open, "disabled": _busy()})
	actions.append({"text": delete_text, "action": delete.bind(_selected), "disabled": not _deletable(mail) or _busy()})
	%View.set_item({"title": str(mail.get("title", "")),
		"meta": meta_text % [str(mail.get("sender", "")), age(str(mail.get("createdAt", "")))],
		"body": str(mail.get("body", "")),
		"rewards": [{"currency": "gems", "amount": gems, "claimed": _is_claimed(mail)}] if gems > 0 else [],
		"actions": actions})


func _preview(id: int) -> void:
	var mail := _find(id)
	if mail.is_empty():
		return
	var gems := int(mail.get("gems", 0))
	describe({"name": str(mail.get("title", "")), "kind": str(mail.get("sender", "")),
		"text": "" if gems == 0 else claimed_text if _is_claimed(mail) else to_claim_text % gems})


func _update_buttons() -> void:
	var busy := _busy()
	%ClaimAll.disabled = busy or not _mail.any(func(mail: Dictionary) -> bool: return _claimable(mail))
	%DeleteRead.disabled = busy or not _mail.any(func(mail: Dictionary) -> bool: return _deletable(mail))
	%Older.disabled = busy


func _busy() -> bool:
	var busy := _claiming or loading
	if ctx != null and ctx.main.server != null:
		busy = busy or ctx.main.server.card_account().busy()
	return busy


func _on_reconnecting() -> void:
	if ctx != null and ctx.main.server != null and _claiming:
		ctx.main.server.begin_wait(CardAccount.WAIT_KEY, reconnecting_text)


## "today", "1 day ago", "n days ago" from an ISO time (UTC).
func age(created_at: String) -> String:
	if created_at.length() < 19:
		return ""
	var created := Time.get_unix_time_from_datetime_string(created_at.substr(0, 19))
	var days := int((Time.get_unix_time_from_system() - created) / 86400.0)
	return today_text if days <= 0 else one_day_text if days == 1 else days_text % days


static func _cursor(data: Dictionary) -> int:
	var next: Variant = data.get("nextBefore")
	return int(next) if next != null else 0


static func _is_claimed(mail: Dictionary) -> bool:
	return mail.get("claimedAt") != null


static func _claimable(mail: Dictionary) -> bool:
	return int(mail.get("gems", 0)) > 0 and mail.get("giftId") != null and not _is_claimed(mail)


static func _deletable(mail: Dictionary) -> bool:
	return mail.get("readAt") != null and not mail.get(CLAIM_PENDING, false) \
		and (int(mail.get("gems", 0)) == 0 or _is_claimed(mail))


func _find(id: int) -> Dictionary:
	for mail: Dictionary in _mail:
		if int(mail["id"]) == id:
			return mail
	return {}


func _set_gems(gems: int, animate: bool) -> void:
	_gems = gems
	%Gems.visible = gems >= 0
	if gems < 0:
		return
	if _gems_counter == null:
		_gems_counter = UICountUp.new(%Gems, gems_text, gems_tween_seconds)
	_gems_counter.set_value(gems, animate)


func _say(text: String) -> void:
	%Message.text = text
	%Message.visible = text != ""


func _refuse(text: String) -> void:
	_say(text)
	ctx.main.refuse(text)


func _end_wait() -> void:
	if ctx != null and ctx.main.server != null:
		ctx.main.server.end_wait(WAIT_KEY)


func _finish_loading() -> void:
	loading = false
	_update_buttons()
	_show_open()   # its buttons were drawn while loading (review fix)
	loaded.emit()


func _current(generation: int) -> bool:
	return generation == _generation and is_instance_valid(self) and is_inside_tree()


## The screen as shown: {mail: [{id, title, dot, claimed, read}], selected, counts, gems, message, view, older}: the console, tests.
func shown() -> Dictionary:
	return {"mail": _mail.map(func(mail: Dictionary) -> Dictionary: return {"id": int(mail["id"]), "title": str(mail["title"]),
			"gems": int(mail.get("gems", 0)), "read": mail.get("readAt") != null, "claimed": _is_claimed(mail)}),
		"selected": _selected, "counts": %Counts.text, "gems": _gems, "message": %Message.text if %Message.visible else "",
		"view": %View.shown(), "older": %Older.visible}
