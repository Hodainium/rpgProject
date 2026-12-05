## Sign-in screen (spec player-auth 2.1 and 3.6; Menu layer): on the main menu it opens by itself when the server link needs a
## sign-in (and from the menu's Sign in button); during a run, from the Sign in button of the connecting pop-up once the run
## waits on the server. Sign in opens the system browser at the sign-in page and waits for it ("Finish signing in in your
## browser", Cancel); during a run only the run's own account is accepted. Go offline plays in local mode for this session
## (from the main menu; in a run it closes the screen). The token itself never reaches GDScript.
extends UIScreen

@export var expired_text: String = "Please sign in again"
@export var waiting_text: String = "Finish signing in in your browser"
@export var unreachable_text: String = "Can't reach the sign-in service"
@export var timed_out_text: String = "The sign-in took too long. Try again."
@export var refused_text: String = "The sign-in didn't work. Try again."
## A run is in progress for another account (spec player-auth 0b): only its own account can continue it.
@export var wrong_account_text: String = "This run belongs to %s: sign in as %s, or abandon the run."

var _waiting: bool = false
## Bumped by every Sign in and Cancel: a stale attempt's answer changes nothing (review fix 2026-12-05).
var _attempt: int = 0


func bind(_context: UIContext) -> void:
	%SignIn.pressed.connect(_sign_in)
	%Cancel.pressed.connect(_cancel)
	%GoOffline.pressed.connect(func() -> void:
		_cancel()
		if not ctx.main.go_offline():
			ctx.ui.remove(self))   # not on the main menu: back to where the player was


## payload {"reason": "" | "expired" | "signed_out"} as ServerLink.sign_in_needed gives it.
func on_pushed(payload: Dictionary) -> void:
	_show(expired_text if str(payload.get("reason", "")) == "expired" else "")


func on_deactivated() -> void:
	_cancel()


func handles_back() -> bool:
	if _waiting:
		_cancel()
		return true
	return false


## The text under the title ("" for none), and whether the player waits on the browser.
func _show(text: String, waiting: bool = false) -> void:
	_waiting = waiting
	%Status.text = text
	%Status.visible = text != ""
	%SignIn.visible = not waiting
	%Cancel.visible = waiting


func _sign_in() -> void:
	var link: ServerLink = ctx.main.server
	if link == null or _waiting:
		return
	_attempt += 1
	var attempt := _attempt
	_show(waiting_text, true)
	var result: Dictionary = await link.begin_sign_in()
	if not is_instance_valid(self) or ctx.main.server != link or attempt != _attempt:
		return
	if result["ok"]:
		_show("")
		ctx.ui.remove(self)   # review fix 2026-12-05: this screen, not whatever a generic Back would close
		return
	_show(text_for(result["error"]))


## What the screen says after a failed sign-in ("" after a Cancel).
func text_for(error: Dictionary) -> String:
	match str(error.get("reason", "")):
		"Cancelled":
			return ""
		"TimedOut":
			return timed_out_text
		"IdentityUnreachable", "StoreBusy":
			return unreachable_text
		"WrongAccount":
			var owner: String = ctx.main.server.username if ctx != null and ctx.main.server != null else ""
			return wrong_account_text % [owner, owner]
	return unreachable_text if not ServerLink.answered(error) else refused_text


func _cancel() -> void:
	if _waiting and ctx != null and ctx.main.server != null:
		ctx.main.server.cancel_sign_in()
	if _waiting:
		_attempt += 1
		_show("")
