## Settings (opened from the main menu and the run menu; Back returns to it): the Graphics and Audio sub-menus and the server
## switch, saved in user://game_main.cfg. Presentation only: nothing here changes a run or a battle. Playtest-fixes B25: no
## battle rows (speed, pacing, skip, Auto): the battle HUD's own buttons are the player's controls for those.
extends UIScreen

## Spec main-menu M7: shown instead of the switch while a run is playing.
@export var run_note: String = "Switch modes from the main menu"
## Spec player-auth 3.6: who is signed in (the token's username).
@export var signed_in_text: String = "Signed in as %s"
## The sign-out could not remove the stored sign-in (another game window holds it): still signed in.
@export var sign_out_failed_text: String = "You're still signed in: the sign-out didn't finish (%s). Close other game windows and try again."


func bind(context: UIContext) -> void:
	# Playtest-fixes B25: the visual effects quality, anti-aliasing and fullscreen live on the Graphics screen (graphics_settings),
	# opened by the Graphics button; the Audio button opens audio_settings (5e audio-pass fills it).
	# Spec main-menu M7: the server switch; editable only while no run is playing.
	%Url.text = str(GameMain.load_setting(ServerLink.SETTINGS_SECTION, "url", "")) if context.main.server == null \
		else context.main.server.url
	# Review fix 2026-12-05: a linked player account is not a test-account name; only a test account fills the field.
	%Player.text = str(GameMain.load_setting(ServerLink.SETTINGS_SECTION, ServerLink.TEST_ACCOUNT_KEY, "")) if context.main.server == null \
		else context.main.server.player if context.main.server.test_account else ""
	%Connect.pressed.connect(func():
		%ServerNote.text = context.main.connect_server(%Url.text, %Player.text)
		refresh())
	%Disconnect.pressed.connect(func():
		context.main.disconnect_server()
		%ServerNote.text = ""
		refresh())
	# Spec player-auth 2.4 and 3.6: Sign out (the link then asks for the sign-in screen); the player name names a test-realm
	# account, so it is only in debug builds.
	$Panel/Margin/Box/PlayerRow.visible = OS.is_debug_build()
	%SignOut.pressed.connect(func():
		if context.main.server != null:
			var result: Dictionary = await context.main.server.sign_out()
			if not result["ok"]:
				context.main.show_problem(sign_out_failed_text % ServerLink.describe(result["error"]))
		refresh())
	context.main.server_changed.connect(_on_server_changed)


func _on_server_changed(_link: ServerLink) -> void:
	refresh()


func refresh() -> void:
	if ctx == null:
		return
	var in_run: bool = ctx.main.mode == "run"
	%ModeLine.text = ctx.main.mode_line()
	%Url.editable = not in_run
	%Player.editable = not in_run
	%Connect.disabled = in_run
	%Disconnect.disabled = in_run or ctx.main.server == null
	var link: ServerLink = ctx.main.server
	var signed_in := link != null and not link.test_account and link.username != "" and not link.needs_sign_in
	%SignOut.visible = signed_in
	%SignOut.disabled = in_run
	if not in_run and (%ServerNote.text == "" or %ServerNote.text.begins_with(signed_in_text.get_slice("%", 0))):
		%ServerNote.text = signed_in_text % link.username if signed_in else ""
	if in_run:
		%ServerNote.text = run_note
