# Spec: playtest-fixes (the living log of small UI and game adjustments from playtesting)

Status: 🔨 Ongoing (stays open; every small playtest fix is added here) · Started: 2026-10-27
Renamed from `ui-fixes` on 2026-10-27: code comments and commits that cite "ui-fixes Bn" refer to this file.

**What goes here:** any small change found while playtesting, UI or game: a layout bug, a toast, a panel, a value
tweak in content. Each entry is numbered (B1, B2, …) with the date, what was seen, the cause, the change as
`old → new` per file, and the test or screenshot that proves it. Value tweaks in `content/` are the user's (asked first,
`old → new`); one that may move the balance gate gets a smart 4-member report before it is committed.

**What gets its own spec instead:** a change to the run rules, the run's action log or hash, a server contract, or a new
system (e.g. `event-items`, which added the logged `give_to`). If a "small" fix turns out to be one of these, say so
before building it.

**Workflow:** reproduce (a window run: `dev_run --window --shots`, `ui press`, `shot`; or the live playtest window),
propose `old → new` for the user's files, fix, test, add the entry here, then commit as a `design:` + `fix:` pair when
asked.

The first entries (B1–B3) fixed `specs/ff7-ui.md` 2.9 (Use Item and Use Ability) and 2.12 (the shared `menu_frame` and
`description_window`); later ones cover the battle HUD, the run toasts and the battle feed.

## 1. Purpose & enterprise mapping
Two layout bugs, reproduced in a window run (`dev_run --window`: `new` a four-member party, `give` items,
`ui press "Use Item"` / `"Use Ability"`, `shot`):

- **B1. The description window is covered by the content below it.** `menu_frame.tscn` gives the description window
  a fixed slot (`Top`, y 16–108, so 92 px), and `Content` starts at y 124. A description with three lines (the
  name, the text and the gold `extra` line: "Held by: Warrior" in Use Item, "Equipped by: …" in Equipment and Armor) is
  113 px tall (measured; the theme's window margins included). The window grows past its slot, `Content` is drawn over it, and its bottom border is hidden. Use
  Ability looks right because its descriptions usually have two lines. Seen with the Potion and the Phoenix Feather.
- **B2. The Use Item and Use Ability list fills the whole upper screen.** In `use_screen.tscn`, `ListWindow` expands
  (`size_flags_vertical = 3`) and takes all of the space above the party window, even with two entries.

- **B3. The battle HUD is empty when a battle starts from a clicked room** (reported 2026-10-27, seen in the editor
  playtest, seed 30445776023: big map → boss room). The party window and command window show with nothing inside, and
  the turn order has no cards. Cause: a click is handled at the start of a frame, `GameMain` waits for
  `process_frame` (in that same frame) and then the battle starts, but the battle panels are created by the UI
  state's deferred apply at the end of the frame. `UIBattlePanel` takes the battle only from `battle_started`, so
  panels made after it never get it (they catch up the recorder, not the battle). Console runs fire from inside
  `process_frame` and wait a whole frame, so they never showed it.
- **B4. The run toasts jump, show one at a time and are too tall** (reported 2026-10-27). The set was a QUEUE with
  `max_visible = 1`: a leaving toast kept its place in the `VBoxContainer` while it faded, so the next one appeared
  below it and snapped up when it was freed. Each toast had two lines (title, then subtitle) and was 65–95 px tall.
  Wanted: oldest on top, one line each, thinner. **Four is a soft cap (user, 2026-10-27):** more may show; being over
  it only makes the oldest toasts expire faster (2–3×), never removes them at once.
- **B5. Battle feed text hugs the left edge** (reported 2026-10-27). `feed_line.gd`'s slide-in tweened the label to
  x 0, over the line's 12 px content margin, so the text sat at the left edge with twice the space on the right.
- **B6. The Tab floor banner appears in place while only its text slides down** (reported 2026-10-27). `toast.gd`
  slid `%Lines` inside the window; the window itself was placed at once by the stack layout.
- **B7. Entering an event room logs an engine error** (found 2026-10-27 while building `event-items`). `party_strip.gd`
  binds one handler with one optional argument to six run signals; `event_page_shown` sends two, and it fires while
  the strip is still up (the room is entered from the map). Fix: the handler takes a second optional argument.
  Test: `test_explore_hud::test_party_strip_takes_event_pages` (any engine error fails it).
- **B8. Some battle feed lines still hug the left edge** (reported 2026-11-01: "only sometimes"; B5 fixed most of them).
  B5's slide read the label's laid-out x on the slide tween's first step. Most lines are pushed from a tween step,
  and that worked. A line pushed from a **timer** (the battle's presentation pauses) had its new tween stepped in that
  same frame, before the container's deferred sort, so the slide read x 0 and ended there: 0 px left, 24 px right.
  Reproduced by `test_battle_hud::test_feed_line_centred_from_any_step` (`left 0.0, right 24.0` before the fix).
- **B9. A connecting pop-up while the game waits on the server** (asked 2026-11-01). A reusable spinner and a
  pop-up show whenever the player can't go on until the server answers: a server run starting or resuming, a floor
  seed at the stairs (the wait begins when the rest stop ends and the floor really has no seed, `RunController.floor_waiting`,
  not when the seed is first requested behind the rest stop; fixed 2026-11-01), a won run's verification, a run rebuilt after a 1103 conflict. Background work (the action
  queue's uploads, the heartbeat) never shows it. It appears only after the wait has lasted 0.3 s, so a quick answer
  never flashes it, and it blocks clicks while shown.
- **B10. Server status in the bottom left corner** (asked 2026-11-01; a debug aid for now). In server mode, a bright
  green line "Connected: <player> (<player id>)" sits just above the footer's message line. It turns yellow
  ("Offline: <player> (no answer from the server)") while the server isn't answering, and is hidden in local mode.
- **B11. "Connected" in green, but the message line still says "Server: no connection: HttpRequestException"**
  (reported 2026-11-01, in the user's first try of B10). Server mode was set while the server was off, so the resume at
  app start (or Start run) failed and put that line in the footer. The footer keeps its last message until another one
  replaces it, and nothing did once the server came up (or the console's `server <url>` linked again). Fix: after
  `GameMain` shows a server problem, or a link stops answering, the next answer shows "Connected to the server as
  <player>". Test: `test_server_ui::test_server_error_cleared_when_connected`.
- **B12. The resume at app start is retried when the server comes back** (asked 2026-11-01). With the server off at app
  start, the run the server holds only continued after a restart or the console's `server resume`. Now a start-up
  resume that got no answer (or a 5xx) is tried again at the server's first answer, if the player is still on the
  title with no run playing; starting a new run, or local mode, drops the retry. While the server isn't answering, the
  heartbeat runs every 5 s (`offline_heartbeat_seconds`) instead of 30, so its return is seen soon.
- **B13. The slash effect lands beside the unit** (reported 2026-11-10, VFX playtest of slice 5a2 `vfx-content-pass`; findings in
  `H:\claudeOutShots\2026-11-10 vfx playtest\findings.md`). In real battles a physical hit's crescent sat about one cube width to the
  right of its target, and Cleave's signature arc far to the right of the Lich. Not the sockets, `FxAttach` or the layer's offset: the
  quad sits on the unit's `Hit` socket (the cube's origin). The shader `slash_3d` drew the crescent on the rim of a radius-0.9 circle
  inside its quad, so the cut never crossed the quad's centre: its centroid was at (0.21, 0.44) half-widths, and at x +0.65..0.78 while
  it showed (the sweep left only its last stretch lit), about 1 world unit off on a 2.8-unit quad. It affects `fx.slash_hit`,
  `fx.cleave_strike` and `fx.execute_strike` (all three use the shader).
- **B14. Big camera-facing effects are cut off by the floor** (reported 2026-11-10, same playtest). Supernova's discs showed a hard
  horizontal edge where they met the floor. A camera-facing quad on a unit's `Hit` or `Center` socket (0.4 above the floor on the
  cube) leans its lower half toward the high battle camera and into the floor; the depth bias (the unit's radius, about 0.7) only
  covers the unit's own mesh, not a quad 3–7 units wide. It affects every standing quad wider than about 2.5–3 units: the
  expanding rings (Supernova, Shatterchorus, Oblivion, Explosion, Systole, Blackmass, Drain, Break, Pandemic, Finale), the
  sunbursts (Phase change, Judgement, Supernova, Ult flourish) and Cleave. Effects that lie flat on the floor are not affected.
  Taller units (humanoids, later) raise the sockets and shrink it, but don't remove it for the biggest ones. Options weighed with
  the user: a size-aware bias (paints over units in front), lifting the quads (they float), laying shockwave rings flat
  (`presentation/` per effect); the user chose the soft fade, Unreal's DepthFade, in the shared include.

- **B15. "Weak!" / "Resist" labels overlap the damage number and can show twice** (reported 2026-11-13, open, not yet
  reproduced). In some hits a weakness or resist label is drawn twice over itself, and over the damage number, which makes the
  number hard to read. Leads (2026-11-13, from the data, unconfirmed): the number's own small line (`cue_number.tscn` styles
  `Weak!` for `Hit.Weakness`) and a separate `RESIST` text effect on `Message.Battle.Resisted` (a resisted *status*, from
  `battle.status_resisted`, `moment_fx_rules.tres`) both anchor on the target, so a hit that lands and has its debuff resisted
  stacks two texts in one place; multi-hit abilities and per-hit numbers on one target may stack labels the same way. To do:
  reproduce with a window run (`--manual`, a weakness hit with a debuff roll), find which sources draw, then offset or merge
  them (an Honkai-style stack that pushes earlier numbers up, or one label per hit).

- **B16. A spinning ability turns back the other way when it ends** (reported 2026-11-13, a long-standing bug). After an
  ability that spins the cube 0 → 360°, the cube turned 360 → 0 back the other way. Cause: 54 ability animations spin with a
  `Body:rotation` track ending on 2π; the montage's 0.1 s fade-out blends the angle by plain lerp toward rest (0), so the
  fade itself is a full turn backwards. Not gimbal lock. Godot 4.7.2's shortest-path interpolation (`LINEAR_ANGLE`) works on
  float tracks only (checked: a `Vector3` track falls back to plain lerp), so the fix rewrites the track instead.
- **B17. Passives with nothing to show hold the battle, sometimes for half a second** (reported 2026-11-13). Measured in a
  window run (Golem and Bog fights on the player's Auto): the bookkeeping passives (Ult Charge, Ult Charge Hit, SP Gain,
  Hunter's Instinct, Kindling, Encore, Quarry) took 0, 50 or about 530 ms at random with nothing on screen. Their animations
  only set `Body:visible` and fire the `execute` key the battle needs (an ability's hits land on its animation's keys), yet the
  view played them as a montage and waited; a montage shorter than the OneShot's 0.1 s fades (0.05 s) was often never seen
  active, so it sat on the 0.5 s safety timer.
- **B18. Auto battles run too fast and unevenly** (reported 2026-11-13). Nothing spaced the actions out: each lasted exactly
  its animation (0.05–1.2 s, median 0.5 s) and the next actor started in the same frame (measured gaps: 0 ms). The user asked
  for a slower default and a faster option (decisions 2026-11-13: speeds 1× / 2× / 3×, pacing on every battle, 1.0 s minimum
  per action and a 0.4 s pause, both in the Settings).
- **B19. A damage number raised a script error** (seen 2026-11-13 during the B18 measurement). `FxNumberPopCue` stopped the
  oldest number on a unit while that number's node had already left with its anchor; `FxService.stop_handle` passed the freed
  node to `FxTextLayer.stop` (`previously freed`). Tests and dev runs fail on any script error.

- **B20. The battle shows another room's walls; the doors move when it ends** (reported 2026-11-14: a boss fight in a room
  with several doors). Entering a room by a click starts its battle in the same frame, before the room view's queued rebuild
  runs; the rebuild then saw a battle on and skipped everything, walls included, so the fight stood in the previous room's
  box. The console's `enter` happened to resume after the rebuild, which is why scripted runs never showed it.

- **B21. Cubes blink when they act, and passives spin at the start of a battle** (reported 2026-11-14). 86 ability animations
  (the Arcanist's Arcane Bolt and Spellweave among them) flash `Body:visible` off and on as their cast, so the actor vanished for
  a moment (filmed: the Ranger gone during Mark Prey); the user wants a blink only when a cube is hit. And 15 battle-start
  passives share `oath_warrior.tres`, a spin, so every unit with one spun in turn as the battle began (the Cleric twice: two
  such passives); Shield Wall spun at every turn start. Decision (user): passives never animate; a follow-up attack is an attack.
- **B22. Damage numbers over the party after every battle** (reported 2026-11-14). Freeing the battle removes every unit's
  effects (GodotGAS `cleanup`), which changes HP and max HP: `hp_changed` reached the message bridge, still attached, and the
  number effects popped on the party; each removed effect also played its removal cue. Field battles (the party's bookkeeping
  copies built after a fight for stats and XP) re-applied every gear and level effect on setup and played those cues on the
  party's cubes too.
- **B23. The Collector's top hat flickers while it has Ward** (reported 2026-11-15, fixed 2026-11-15). Ward's look
  `fx.status_skin` is a fresnel shell (`FxFresnelLayer`, `game/fx/shaders/material/fresnel_overlay.gdshader`: additive,
  `depth_draw_never`) on the cube body only, pushed out by `grow 0.03`. Its top face ends exactly at the top of the hat's brim
  (`presentation/demo/style/attachments/collector_hat.tres`: a brim 0.03 tall standing on the body), so the two coplanar
  surfaces z-fight and the glow flickers across the brim. Found by replaying the run's server checkpoint in a window and
  stopping each live effect on the Collector in turn (`fx.status_skin`, `fx.stat_arrows`, `fx.gold_hoard`; shots in
  `H:\claudeOutShots\2026-11-15 collector-hat\`). Any attachment whose top sits `grow` above its body would flicker the same
  way under a skin status: a check over every look found 51 exact ties in about 40 shapes, the Bard's top hat, the Bell Ringer's
  yoke, the Sentry's crest and the Mimic's jaw on top, and about 35 face details (eyes, mouths, visors) on the front, because parts
  are built from round sizes (0.01, 0.015, 0.03) and so were the skins' `grow` values. Options weighed with the user: a depth
  push in the shader (built, then undone: the user preferred no rendering workaround), moving the hats and faces (about 45 look
  edits), or taking the skins off the round-number grid (chosen). The user also chose that effects drawn on a unit cover what it
  wears, as status overlays do in most games.

- **B24. A server run is rolled back again and again on floor 10** (reported 2026-11-15, fixed 2026-11-15). The verifier
  rejected the same step twice (2002 `StateHashMismatch` at the `equip` of a bought Mage Robe), and each rejection rolled the run
  back to the floor's checkpoint. Not cheating and not the floor-chest or B23 work: the run hash listed a member's worn pieces
  in an order that depends on the process. `RunState.canonical_lines` sorted the equipment slot names with a plain `sort()`,
  and Godot orders `StringName`s by their interned pointer, not their text; a windowed game creates names in a different order
  than the headless verifier, so a member wearing two or more pieces hashed differently on each side. Found by rebuilding the
  rejected step request from Postgres and playing it in the game with a window (it reaches the client's hash) and headless (the
  verifier's), then diffing the hashed lines: only the gear order differed. The same mistake in `RunController.party_capture`
  (each member's `equipmentIds` in a battle's conditions, which the verifier compares: a `ConditionsMismatch` waiting to
  happen), and harmlessly in `ContentIndex.challenges_for`, `CardCatalog` and two more sorts.

- **B25. Thin edges shimmer; no anti-aliasing** (reported 2026-11-15 in the Lich redesign's live window, fixed 2026-11-15). The
  redesigned Lich's thin horizontal gold trims flickered while it stood idle. After two rounds of moving coplanar faces apart,
  the flicker stayed on the horizontal edges only: the project had no anti-aliasing at all (no MSAA, FXAA or TAA), so a thin
  line on a bobbing unit jumps between pixel rows. The same window with 4× MSAA was clean (user: "window 2 fixed it"). The user
  asked for anti-aliasing as a graphics setting: an "Anti-aliasing" row (Off, FXAA, MSAA 2×, 4×, 8×), **MSAA 4× by default**,
  applied at once and at boot. Then (same day) a **fullscreen toggle**, and Settings split into **Graphics** and **Audio**
  sub-menus opened by buttons: Graphics holds Visual effects (moved from Settings), Anti-aliasing and Fullscreen; Audio is a
  placeholder until 5e `audio-pass` adds the volume sliders (user's choice). The battle rows came off Settings (user: "I don't
  want the player to be able to adjust any of those settings. What we have during a battle in the battle menu is sufficient"):
  Battle speed, Action time, Pause between actions, Skip battle animations, Start battles on Auto, Auto casts ultimates. The
  game still reads their saved keys (`battle_speed`, `skip_animations`, `auto_battle`, `auto_ults`, `battle_min_action`,
  `battle_pause`), but nothing a player can reach writes them any more: the battle HUD's speed, Skip and Auto buttons apply to
  the session only, as before, and only the dev console (`pace`, `auto`) still saves. A new player therefore always starts on
  the defaults (1×, no skip, Auto off, Auto casts ults, 1.0 s / 0.4 s); a file saved earlier keeps its values (the user's own
  file holds only `auto_battle=false`, the default; checked 2026-11-15). `specs/auto-battle.md` A1/A2's two Settings rows and
  B18's pacing rows are gone with this.
  Code review (2026-11-15): MSAA 4× is now the default, while spec `vfx-stencil`'s claims were probed with MSAA off. The probe
  gained `--msaa 2|4|8` and was run both ways on the pinned build: K1 (fails), K2, K5 (partly), K6 and K7 give the same verdicts
  at 4×, which are the ones the over-own-unit stencil relies on; only K4 differs (with MSAA no compositor can copy the main
  stencil at all, a path the design never uses). A pipeline is compiled per sample count, so changing the anti-aliasing during a
  session makes the stencil prepare draw its copies again (`FxStencilShaders.forget_prepared`; the next prepare, at run or battle
  start, redraws them).
- **B26. The Warrior's and the Bulwark's helms show facets** (reported 2026-11-15 on the card portrait shots, fixed 2026-11-15).
  A lathe part had one flat normal per face, so a dome showed its slices and bands as a grid; more slices only made the grid
  finer. The user asked for the Bulwark's helm to be smoother and the Warrior's to be spherical with no grid. A lathe part gains
  `smooth` (off by default, so no other look changes): each vertex takes the profile's normal at that point, averaged across
  corners gentler than 60 degrees, so a dome shades round while its flat base stays sharp. Both helm domes use it, with a
  16-point profile and 64 slices: the Warrior's kettle helm is a true half-sphere of its old size (radius and height 0.27), the
  Bulwark's horned helm keeps its outline (0.34 wide, 0.32 high), its horns stay as they were.

### Reported 2026-11-21 (floor-rooms playtest, PR #79), open: to fix soon in a new chat

- **B27. Wooden and Gilded chests show their name above them** (reported 2026-11-21). The user wants no text over a chest.
  Cause: `presentation/demo/room_view_3d.gd` `_build_chests` passes the chest's `display_name` as the label to
  `PropView.chest(look, state, title)` (and to the plain prop fallback). Fix: no label on chests (the Open row of the pickup panel
  still names them). Presentation only. **Fixed 2026-11-21:** `_build_chests` passes no label (the plain
  prop fallback too: `_prop` adds no Label3D for an empty text); the `style props` showcase keeps its captions.
- **B28. Holding Tab cycles the focused button; Tab should toggle the map** (reported 2026-11-21). Cause: Tab is Godot's
  built-in `ui_focus_next`, so while it is held focus walks the buttons, and the map's Tab view (`map_panel.gd`,
  `show_floor_info`) grows only while Tab is held. Fix: Tab no longer moves focus on the run screens, and one press shows the grown
  map, the next hides it (`tab on|off` in the console stays). Check the card screens, which walk their cards with Tab on purpose
  (`pack_stage.gd`), and every other screen that relies on Tab focus before changing the action map. **Fixed 2026-11-21:**
  `UIToggles` (`game/ui/`, one on/off state per action, shared by every panel) and `UIManager.toggle_actions`
  (`show_floor_info`): in `_input`, while the state has `UI.State.Run` and no text field has focus, a press flips the toggle and
  every event of the action (echoes too) is marked handled, so it never reaches Godot's focus walk; the main menu and the card
  screens (no run state) keep Tab as before, and so does the dev console's line. `map_panel.gd` and `UIToastHost` read the toggle
  (an action that is not a toggle still works while held); `tab on|off` sets it. A pinned toast (Tab on across floors) no longer
  doubles a live toast of its rule and shows the newest message of its rule. Tests: `test_tab_toggles_the_map_and_keeps_focus`,
  `test_toast_pin_follows_the_newest`.
- **B29. The Shaman has no face; the Rat King has no eyes** (reported 2026-11-21). Cube-style looks: the Shaman wears a totem staff
  and a feather headdress only, the Rat King a crown, tail and mouse muzzle. Fix: a face for the Shaman and eyes for the Rat King,
  following the cube design lessons (face details on the camera side, no clipping), shown live before the user picks.
  Presentation files (`presentation/demo/style/`), the user's OK. **Fixed 2026-11-21 (the user's picks):** the Shaman wears
  `attachments/shaman_face_paint.tres` (spirit-green eyes with pupils, angry brows, white war-paint stripes under the eyes, a
  frown), the Rat King `attachments/rat_eyes_tiny_brows.tres` (tiny black eyes and angry brows above its muzzle), both on the
  Front socket in `style_registry.tres`.
- **B30. Cultists never attack** (reported 2026-11-21). Cause: `content/demo/enemies/cultist.tres` has only Hex (applies
  Vulnerable) and Curse (applies Weaken), on a `PatternBrain` rotating the two, so a Cultist only ever debuffs. The user wants it
  to check whether its target already has Vulnerable and attack when it does. Fix: a damaging ability for the Cultist and a brain
  rule "attack a target that has Vulnerable, else Hex it". `PatternBrain` and `TacticalBrain` have no condition on the target's
  statuses today, so this is a small brain addition (system code: a data-driven condition, no Cultist-specific code), plus the
  Cultist's content (the user's file). Moves the balance: a smart 4-member report before committing. **Fixed 2026-11-21:**
  `EnemyTargetRule` (`combat/`: an ability tag and `target_has` tags, children match) in `EnemyBrain.target_rules`, checked in
  order before the usual choice (`rule_choice`; in a `PatternBrain` before the pattern, whose step does not advance): the first rule
  whose ability can activate and has a living candidate carrying every tag fires, its target drawn with the battle RNG from those
  candidates; checking draws nothing, so content without rules replays as before (no golden moved). Validator
  `target_rule_invalid` (not one of the enemy's turn actions, or no tag). The Cultist gained `strike.tscn` and the rule "Strike a
  target with `Status.Debuff.Vulnerable`" (pattern Hex, Curse unchanged). Smart 4-member report on 300 balance seeds: win rate
  29.7% → 30.0%, 0 violations. Test `test_target_rule_fires_on_tagged_target`.
- **B31. Shop and item choices stretch the map preview and enlarge the member picker** (reported 2026-11-21). When a pickup panel
  (shop shelf or another item choice) opens, the map preview stretches and the "who gets it" character choice grows larger. The
  user wants both to keep their normal size. To reproduce in a window run (`ui press`, `shot`) and find which container expands
  (likely a size flag or a minimum size in the pickup panel's layout pushing the HUD slots). **Map fixed 2026-11-21:** the
  pickup panel (540 wide) shares `UI.Slot.Hud.Right` with the minimap, whose panel filled the column's width; `map_panel.tscn` now
  shrinks to its own width at the right edge (`size_flags_horizontal` SHRINK_END), also in the Tab view. **Member picker fixed
  2026-11-21:** at a Void altar the row's name also carries the price curse's name and description, so it wraps to several lines
  and the "give to" picker and the Take button (default fill) stretched to the row's height; both now keep their own height at the
  row's top (`pickup_row.tscn`, `size_flags_vertical` 0). Test `test_pickup_row_picker_keeps_its_height`.
- **B32. The route bosses still give an item** (reported 2026-11-21, fixed 2026-11-21). The user had asked before that the
  floor 9 bosses (the Cathedral's and the Coven's) and the final bosses give nothing, but that decision was never written into a
  spec: spec `food-items` Q4 only stopped enemy drops (`drop_item`) in the battle that wins the run, and spec `playable-demo` still
  said every boss encounter rewards a `Pool.Boss` item. The four route bosses give theirs through encounter rewards (a GiveItem
  on `Pool.Boss`), a separate path. Fix (option 1, content only; a chapter-level switch was rejected because it needs new code):
  the reward removed from `content/demo/encounters/hallowed_judge.tres`, `high_witch.tres`, `collector.tres` and `nameless.tres`
  (the `rewards` line, its GiveItem and query sub-resources and their three script references; the encounter is otherwise
  unchanged). None of the four bosses has a `drop_item`. Spec `playable-demo` now records the rule. A future route boss must
  be added without a reward.
- **B33. Boss drops should land on the floor, and the player picks who gets them** (reported 2026-11-21). Today a boss's drop
  (`EnemyDefinition.drop_item`: the Golem, the Rat King, the Mother Heart) and a CHOOSE encounter reward are gifts that wait for
  the logged `give_to` in the Give-to panel. The user wants them to drop onto the room's floor as pickups (like a chest's items,
  spec `floor-chests`), taken with the usual member choice. **Its own spec:** it changes how drops enter the run (pickups on the
  cell instead of pending gifts), the run log (`take` instead of `give_to`), the hash and the bots, and it touches spec
  `event-items` and `food-items` (food is eaten on pickup).

- **B34. The Death Ray misses its target cube** (reported 2026-11-21). The Lich's ult Death Ray (`content/demo/abilities/death_ray.tscn`,
  on `content/demo/enemies/lich.tres`, so it lands on a party cube; `cue_ult_deathray.tscn`:
  `ult_flourish` on the caster, `deathray_strike` on each target through `FxCueNotify.target_fx`) draws its beam beside the cube,
  not on it. `deathray_strike.tres` ("a thick beam of light drops from the sky onto the target ... a ring where it lands") mixes
  layers anchored at the unit's `Base` socket with layers on the unit's centre, and animates a quad's `position:y` and
  `rotation_degrees:x`. Likely cause, to confirm live (`fx play` / the FX gallery on a cube, then a real cast, shots from the
  battle camera): the beam quad is placed or turned in the effect's own frame rather than over the target, so from the battle
  camera's angle it lands off the cube. Presentation only (the user's effect file, OK first); demo the fix live before choosing.
  **Cause confirmed 2026-11-21:** the beam is a camera-facing quad 9 high raised 4 above the unit's centre; it took the camera's
  whole rotation, so in perspective its foot landed beside and below the target (worst at the frame's edge). `FxShaderQuadLayer.upright`
  (3D, with `face_camera`: turn around the world's up axis only) keeps a beam vertical with its foot on the unit; demoed on every
  party slot from the battle camera. **Fixed 2026-11-21** (the user's OK): `upright = true` on the beam layer of `deathray_strike.tres`.

- **B35. A chest stands in the middle of the room; no "from the X" on pickup rows** (reported 2026-11-21, the boss-drops
  playtest). **Fixed 2026-11-21** (presentation only, `presentation/demo/room_view_3d.gd`, `ui/pickup_panel.gd`,
  `ui/pickup_row.gd`): a closed chest, or one opened during this visit, stands on the room's centre tile (more chests nearest
  it, the door lanes allowed), and what it puts out pops onto the tile right under it (nearer the camera); once the room is
  left the opened chest is gone (`_opened_here`, cleared on `room_entered` / `floor_entered`) and its untaken items lie in the
  middle like a battle's drops (spec `boss-drops` D6: the centre tile first). Pickup rows name only the item: the chest
  item's "from the <chest>" (`from_chest_format`, spec `floor-chests` 2.6) is gone, and a battle's drop never had one.

### Reported 2026-12-14 (data-retention review), open: to build after spec `data-retention` PR 1

- **B36. The mailbox shows when each message expires** (requested 2026-12-14, user, during the `data-retention` review).
  Spec `data-retention` DR15 makes every mail message expire 30 days after it was sent, read or not, claimed or not, and
  adds `ExpiresAt` to `InboxMailDto`. The mailbox shows it on each message, e.g. "Expires in 3 days" (and "Expires today"
  on the last day), so a player sees an unclaimed gift before it is lost. Wording and placement to be shown live before
  building (a window run with a seeded mailbox). Waits for `ExpiresAt` to ship in `data-retention` PR 1.

Enterprise mapping: N/A: these are client-only presentation fixes. No backend component, run log, hash or replay is
involved. B9 and B10 only show the state of the client's existing calls (no new request, field or header); they are the
player-facing side of the offline-first retries in `server-authority` 2.1–2.4.

## 2. Sequence flow
N/A: no client↔server traffic. Within the client nothing changes except layout: screens still call `describe()`, and
`description_window.gd` shows the same parts.

## 3. Data contracts
N/A: no DTOs, queues, topics or Redis keys.

## 4. Failure modes
N/A: no idempotency, retries or queues apply, and none of the acceptance scenarios is touched. The behaviour to fix:

### Fix for B1 (every screen built on the menu frame: Equipment, Armor, Use Item, Use Ability, Status, the big map)
| File | Change |
|---|---|
| `description_window.tscn` | `custom_minimum_size` `(800, 92)` → `(800, 113)`: three lines always fit, and the window keeps the same height while the player hovers between entries with and without an `extra` line. |
| `menu_frame.tscn` | `Top.offset_bottom` `108` → `129`; `Content.offset_top` `124` → `145` (a 16 px gap). |
| `menu_frame.gd` | When the description window resizes (`resized`, `item_rect_changed`; `Top`'s own `resized` did not fire when it grew), `Content.offset_top` is set to at least the window's bottom + `content_gap` (16, an `@export`). A description that wraps to a fourth line then moves the content down instead of being covered. |
| `gear_screen.tscn` | `Dim.offset_top` and `MenuCenter.offset_top` `124` → `145`, so the gear pop-up still lines up with the content. |

### Fix for B2 (Use Item and Use Ability)
| File | Change |
|---|---|
| `use_screen.tscn` | A new empty `Spacer` (`Control`, `size_flags_vertical = 3`, mouse ignored) between `ListWindow` and `PartyWindow`. The list keeps its scroll, the party window stays at the bottom, and the space between them is shared by stretch ratio. |

**Decided (user, 2026-10-27): half.** The Spacer keeps the default `size_flags_stretch_ratio = 1`, so the list gets
half of the space above the party window (about 9 rows or 18 entries before it scrolls). Setting the Spacer's ratio
to `2` gives the list a third. It is one inspector value.

### Fix for B3 (system code)
| File | Change |
|---|---|
| `game/run_controller.gd` | `current_battle`: the battle `fight()` is playing, set just before `battle_started` and cleared when `battle.run()` returns; null otherwise. |
| `game/ui/ui_battle_panel.gd` | `bind()` also takes `ctx.run.current_battle` when a battle is already running, the same way it already takes the recorder and gate. |

### Fix for B4 (run toasts; the battle feed keeps its own line scene)
| File | Change |
|---|---|
| `game/ui/ui_toast_set.gd` (system) | `overflow_seconds` (STACK only): `0` keeps `max_visible` a hard cap (the battle feed); above `0` it is a soft cap. |
| `game/ui/ui_toast_host.gd` (system) | Hard cap: a toast pushed out leaves at once. Soft cap: each toast over the cap gets an early expiry, the oldest first, chained one `overflow_seconds` after the other (a burst keeps the pace). Either way it leaves through its entry's `leave_fast()` when it has one (else `leave()`). |
| `run_toasts.tres` | `stack` QUEUE → STACK, `max_visible` `1` → `4`, `overflow_seconds` `0.25`. |
| `run_toasts.tscn` / `run_toasts.gd` | `Toasts` `VBoxContainer` → `Control`; the host lays the toasts out top-down, centred, `separation` 6, and each glides to its place at `glide_speed` 600 px/s, so the ones below a leaving toast wait for its fade and then glide up (no snap). A new toast starts at its place. |
| `toast.tscn` | `Lines` `VBoxContainer` → `HBoxContainer` (kicker, title and subtitle on one line, separation 12, centred vertically); the subtitle no longer wraps (its 520 px minimum width removed). |
| `toast.gd` | `leave_fast()`: the fade at `pushed_fade_speed` (3×) speed; the slide-in ends where the layout put the line (it used to end at y 0, top-aligning the text). |
| `ui_theme.tres` | `toast` window `padding` `10` → `4`; `ToastTitle` font size `28` → `22`. A toast is about 44 px tall. |

### Fix for B5
| File | Change |
|---|---|
| `feed_line.gd` | The slide-in starts on the tween's first step (the line laid out) and ends at the label's laid-out x, not 0 (as `toast.gd` in B4). |
| `feed_line.tscn` | `Text.horizontal_alignment` left → centre. |

### Fix for B6 (every run toast, not only the floor one)
| File | Change |
|---|---|
| `toast.gd` | A `drop` offset tweened from −`slide_distance` (40) to 0 over `slide_seconds` replaces the `%Lines` slide. |
| `run_toasts.gd` | The layout keeps each toast's glided place in a meta and sets `position.y` = place + `drop`, so the window and its text come down together. |

### Fix for B8
| File | Change |
|---|---|
| `feed_line.gd` | The slide is an offset (`_slide`, tweened −`slide_distance` → 0 with `tween_method`) added to the label's x on the line's `sort_children` signal, after every layout pass; each step calls `queue_sort()`. The slide no longer reads a laid-out x once, so it can't end at a place read before layout. |

### Fix for B9 and B10
| File | Change |
|---|---|
| `game/ui/ui_spinner.gd` (system, new) | `UISpinner`: a spinning arc drawn in code (`color`, `track_color`, `thickness`, `arc_degrees`, `speed` turns/s, real time), reusable in any screen that waits. |
| `game/server_link.gd` (system) | B12: the heartbeat timer's period is `offline_heartbeat_seconds` (5) while requests get no answer, `heartbeat_seconds` (30) again after one. `begin_wait(key, text)` / `end_wait(key)` / `waiting_text()` (the newest wait shows) and `waiting_changed(text)`. Keys with a `/` belong to the linked run and end when another run is linked, so an abandoned run's retries never keep the pop-up up. Waits: `floor/<run>/<n>` around `_fetch_floor`, `end/<run>` around the win's drain, end and poll, `rebuild/<run>` around a conflict's rebuild. Texts `wait_floor_text`, `wait_end_text`, `wait_rebuild_text`. `connected()` (signed in and the last request got an answer, any HTTP status), `player_id` (from `DevTokenResponse.playerId`), `connection_changed`. |
| `game/game_main.gd` (system) | B12: `_resume_pending` (the start-up resume's `GET /runs/current` failed and is retryable); at the current link's next answer, on the title with no active run, `resume_server_run()` again (once); cleared by `start_run` in server mode and by local mode. B11: `_server_problem_shown` (set by a failed start or resume, or a link that stops answering); the current link's next answer shows `reconnected_text` "Connected to the server as %s" (`@export`) on the message line. `server_changed(link)` from `use_server`; waits `start` around `POST /runs` and `resume` around the resume at app start (`wait_start_text`, `wait_resume_text`, `@export`). |
| `godot_gas/tag_registry.tres` | New tag `UI.Slot.Overlay` (`sync_tags` regenerated `gameplay_tags.gd`). |
| `layout.tscn` | New last child `Overlay` (`MarginContainer`, full rect, mouse ignored, `UIExtensionPoint` slot `UI.Slot.Overlay`): above every layer stack and the footer. |
| `ui_policy.tres` | Two always-on extensions in `UI.Slot.Overlay`: `server_status.tscn` (order 0) and `connecting_popup.tscn` (order 1, on top). |
| `connecting_popup.tscn` / `.gd` (new) | `Popup` (hidden): a 50% black dim that stops clicks, and a centred theme window (360 px min) with a 36 px `UISpinner` and the wait's text. It follows `GameMain.server_changed` and `ServerLink.waiting_changed`, and shows after `show_after_seconds` (0.3, real time). |
| `server_status.tscn` / `.gd` (new) | A 16 px label with a black outline, bottom left (x 8, y −54 to −32, above the footer). `connected_format` "Connected: %s (%s)" in `connected_color` (0.25, 1, 0.35); before the first answer `waiting_format`, after a lost answer `offline_format`, both in `offline_color` (1, 0.8, 0.25). Hidden with no link. |

### Fix for B13 (system code)
| File | Change |
|---|---|
| `game/fx/shaders/slash_3d.gdshader` | The blade is a band around an arc of radius 1.6 whose top passes through the quad's centre, widest in the middle (`0.04 + 0.32 × thickness` half-width) and tapering to points at x ±0.92, with a hot core along the arc. The sweep keeps the cut drawn behind its head (it used to show only a band near the head), then the whole cut fades from progress 0.55. Same uniforms, so no effect file changes; the header says why. Centroid of the finished cut: (0.21, 0.44) → (0.02, −0.06) half-widths. |

### Fix for B14 (system code)
| File | Change |
|---|---|
| `game/fx/shaders/fx_depth_bias.gdshaderinc` | New uniforms `depth_fade` (world units, default 0.3) and `fx_scene_depth` (the engine's depth texture). `fx_depth_fade()` multiplies the alpha: 0 at the depth cut (the scene `depth_bias` in front of the fragment), rising to 1 over `min(depth_fade, depth_bias / 2)` toward the fragment. The fade is inside the bias and never moves the cut, so nothing shows through more than before; a unit's front face sits about 0.3 inside its 0.7 bias and keeps its effect at full strength. `fx_depth_moved()` and `fx_scene_gap()` helpers. (A first version extended the cut by `depth_fade` 0.8 past the bias and faded there; every effect then showed through units up to 1.5 in front of it. Replaced the same day.) |
| `game/fx/layers/fx_shader_quad_layer.gd` | `flat_depth_bias` (0.05): a 3D quad that does not face the camera (a ring laid on the floor) takes at most this bias, whatever the effect's `depth_bias` parameter says (`rebind`). The unit-radius bias is for camera-facing quads centred in a unit; with it, floor rings showed through the lower part of units standing in front of them. Now a floor ring behaves like a decal: hidden by what stands on it. |
| `slash_3d`, `burst_3d`, `rays_3d`, `glow_3d`, `beam_3d`, `rune_circle`, `crack_ground` (`.gdshader`) | Write `DEPTH` when `fx_depth_moved()` (was: `depth_bias != 0`) and multiply `ALPHA` by `fx_depth_fade(...)`; headers document the two uniforms. |
| `material/particle_3d.gdshader` | The same depth fade; its own sampler `depth_texture` is replaced by the include's `fx_scene_depth` (the soft-particle fade, `soft_distance`, is unchanged and uses `fx_scene_gap`). |

No effect file changes: the defaults apply to every effect. A layer can set its own through `shader_params` (`"depth_fade": 0`
turns the fade off). What stays: an effect still shows through a unit less than its bias (about 0.7) in front of it, as before
(units overlapping in formation).

### Fix for B16 (system code)
| File | Change |
|---|---|
| `game/view/unit_animator.gd` | `unwound(animation)` (static, cached): a `rotation` / `rotation_degrees` value track that leaves half a turn is resampled at 60 Hz through its own interpolation (easing kept) and wrapped into ±half a turn; where an axis crosses half a turn, two keys 0.1 ms apart carry the wrap. Same pose at every moment, and the ends sit at rest, so the fades turn nothing. `play()` plays `unwound()` of the ability's animation. Your animation files are unchanged. |

### Fix for B17 (system code)
| File | Change |
|---|---|
| `game/view/unit_animator.gd` | A triggered passive whose animation shows nothing releases the gate at once (its keys resolve in order, as headless): no montage, no wait (first as `shows_anything`, replaced by B21's `plays_nothing`: no passive animates except a follow-up attack). `SAFETY_SECONDS` 0.5 → 0.05: a montage ends at its length, on a timer on the same scaled clock, so a short one never waits for a safety; the 0.05 s lets the tree reach a key at the montage's very end first (review fix). |

### Fix for B18 (system code; your UI files with your OK)
| File | Change |
|---|---|
| `game/view_gate.gd` | Pacing: an action (any ability that is not a triggered passive) or a follow-up attack stays on screen at least `min_action_seconds` (1.0) and then `pause_seconds` (0.4) pass, in game time (the minimum on a scene timer, so a speed change mid-action counts at once; review fix). Its hits still land on the `execute` keys; only the end waits. `ViewGate.saved_min_action` / `saved_pause` / `save_pacing` / `apply_settings` are the only code that names the two keys (GameMain, `pace` and the Settings screen use them). `skip()` and `skip_all` cut it short; 0 turns either off. |
| `game/game_main.gd` | Each battle's gate takes the two values from the Settings (`battle_min_action`, `battle_pause`). |
| `game/dev/commands/pace.gd` (new) | `pace [<min> [<pause>]]`: shows or sets them (saved; the current battle takes them at once). |
| `presentation/demo/ui/settings.tscn`, `settings.gd` | Rows "Action time (s)" (0–3, step 0.1) and "Pause between actions (s)" (0–2); a change applies to the battle on screen at once and is saved once, when the screen closes (`on_deactivated`, only if changed). Speeds `[1, 2]` → `[1, 2, 3]`. |
| `presentation/demo/ui/command_panel.gd` | Speeds `[1, 2]` → `[1, 2, 3]`. |

Measured after (same two fights): every action 1.4 s (an animation up to 1.0 s held to 1.0, then the pause); the invisible
passives 0–2 ms (were 0–530 ms).

### Fix for B19 (system code)
| File | Change |
|---|---|
| `game/fx/fx_service.gd` | `_gone(handle)`: `stop_handle`, `set_handle_param` and `_requalify` finish a handle whose anchor or instance nodes left (a unit view freed) instead of reaching its freed nodes, as `advance` already did (review fix); `stop_handle` also skips a running layer whose node is gone. |

### Fix for B20 (your file, with your OK)
| File | Change |
|---|---|
| `presentation/demo/room_view_3d.gd` | `_sync_box(run)`: the walls, floor and mood of the current room, rebuilt when the room changed (the code `_build` had inline). `_build` calls it, and so does `_on_battle_started`, so a battle always stands in its own room; the props and the party still wait for the battle's end. |

### Fix for B21 (system code)
| File | Change |
|---|---|
| `game/view/unit_animator.gd` | `plays_nothing(ability)`: a triggered passive that is not `Ability.Type.FollowUp` plays nothing (its keys resolve at once, as headless); replaces the B17 rule. `without_blinks(animation)` (cached): ability animations are played without their `visible` value tracks; one that then moves nothing gets the set's `cast` hop merged in like any keys-only animation. The hit reaction keeps its own flash. Your animation files are unchanged. |

### Fix for B22 (system code)
| File | Change |
|---|---|
| `game/messages/battle_messages.gd` | After `Message.Battle.Ended` nothing more is broadcast. |
| `game/game_main.gd` | The battle's `FxTagCues` (Broken, Downed looks) are detached at `battle_finished`, before the teardown removes the tags (review fix). |
| `game/fx/fx_cue_notify.gd` | A cue on a unit whose cues are closed plays nothing: GodotGAS spawns persistent cues through `GameplayCueManager.add_persistent_cue`, past `execute_cue` (review fix). |
| `combat/combat_asc.gd` | `cues_closed`: `execute_cue` does nothing while it is set (persistent cues are still ended). Presentation only: cues are never in a hash. |
| `combat/battle.gd` | Closes every unit's cues when the battle ends and when the Battle node is deleted (before its units clean up); a field battle's cues are open only inside `perform` / `apply_to_units` (a heal on the map, eating food). |
| `combat/battle_unit.gd` | A field battle's units start with cues closed. |

What stays: the status loops a fight leaves on the party fade out over about a second after it (their particles live out).

### Fix for B25 (system code; the Settings screens with your OK)
| File | Change |
|---|---|
| `game/view/graphics_settings.gd` (new) | `GraphicsSettings`: anti-aliasing modes `off`, `fxaa`, `msaa_2x`, `msaa_4x`, `msaa_8x` (default `msaa_4x`), saved as `anti_aliasing`; `apply_aa(viewport, mode)` (MSAA on `msaa_3d`, FXAA on `screen_space_aa`), `set_aa` (apply and save; nothing saved for an unknown mode), `saved_aa`, `current_aa`. Fullscreen saved as `fullscreen` (default off): `apply_fullscreen`, `set_fullscreen`, `saved_fullscreen`, `is_fullscreen` (nothing headless). `apply_saved(viewport)`: the boot rule, anti-aliasing always, fullscreen only when saved on, so a window started with `--fullscreen` (the playtest launches) is never turned back into a window. All in `user://game_main.cfg` [settings]. Presentation only. |
| `game/game_main.gd` | `_ready` calls `GraphicsSettings.apply_saved`; fullscreen only when GameMain is the main scene (the game's own window), so `dev_run` windows, previews and release checks stay windowed. |
| `game/fx/fx_stencil_shaders.gd` | `forget_prepared()`: every copy counts as not drawn again; `GraphicsSettings.apply_aa` calls it when the sample count changes. |
| `game/fx/fx_stage.gd` | A hybrid card stage's SubViewport takes the player's MSAA (`GraphicsSettings.msaa_of(saved_aa())`) instead of a fixed 4×. |
| `game/tools/fx_stencil_probe.gd` | `--msaa 2\|4\|8`: every probe scene at that sample count (recorded in `findings.json` as `engine.msaa_3d`). |
| `game/ui/ui_push_button.gd` | `same_layer`: open on the layer of the screen the button sits in (`target_layer()`: its UIScreen's stack), so a sub-menu follows Settings onto the Menu layer (main menu) or GameMenu (run menu); falls back to `layer` outside a stack and on a stack that never pops (a HUD panel on the Game layer), so the screen can always be closed. |
| `game/dev/commands/graphics.gd` (new) | Console `graphics [aa <mode> \| fullscreen on\|off]`: shows both settings, or applies and saves one (the Graphics screen). |
| `presentation/demo/ui/graphics_settings.tscn` + `.gd` (new) | The Graphics screen: Visual effects (moved from Settings), Anti-aliasing, Fullscreen, Back. |
| `presentation/demo/ui/audio_settings.tscn` (new) | The Audio screen: a note ("Volume settings come with the audio pass.") and Back; 5e fills it. |
| `presentation/demo/ui/settings.tscn`, `settings.gd` | The "Visual effects" row and its code move to Graphics; in their place two buttons, Graphics and Audio (`UIPushButton`, `same_layer`). The six battle rows (speed, action time, pause, skip, start on Auto, Auto casts ultimates) and their code are removed; Settings keeps the two buttons and the Server section. |
| `game/view_gate.gd`, `tests/game/test_battle_pacing.gd` | Comments and a message no longer name the Settings screen's pacing rows. |
| `tests/game/test_fx.gd` | The quality selector test opens the Graphics screen. |

Cost: MSAA 4× renders the 3D at four samples per pixel on the edges; Off or FXAA are there for weak GPUs.

### Fix for B26 (system code; the two helm files with your OK)
| File | Change |
|---|---|
| `game/view/attachment_part.gd` | `smooth: bool` (LATHE only, default false), part of `mesh_key()`. |
| `game/view/attachment_mesh.gd` | `lathe(profile, sides, smooth := false)`; `_smooth_lathe`: per-vertex normals from the profile, blended across corners under `SMOOTH_CORNER_DEGREES` (60), edges along the axis skipped (they spin into zero-area triangles). |
| `presentation/demo/style/attachments/kettle_helm.tres` | Dome: profile 6 → 18 points (a half-sphere, radius 0.27), segments 32 → 64, `smooth = true`. |
| `presentation/demo/style/attachments/horned_helm.tres` | Dome: profile 6 → 18 points on the same outline, segments 28 → 64, `smooth = true`. |
| `tests/game/test_cube_style.gd` | `test_smooth_lathe_shades_a_dome_round`. |
| `game/view/attachment_mesh.gd` (follow-up, 2026-11-15, found by the pack-shop review) | `_on_axis`: a vertex on the spin axis (a dome's apex) points straight along the axis. It kept its last edge's tilted normal turned to each side's angle, so the tip of a smooth dome shaded as a small star. |

### Fix for B24 (system code)
| File | Change |
|---|---|
| `game/run_state.gd` | The hashed gear line sorts slot names by name (`String(a) < String(b)`). |
| `game/run_controller.gd` | `party_capture` lists `equipmentIds` in slot-name order. |
| `combat/content_index.gd`, `combat/battle_unit.gd`, `game/cards/card_catalog.gd`, `game/cards/card_core_pass.gd` | The same by-name sort (challenge order, stat application order, catalog and checks: no change for plain strings, stable for StringNames). |
| `tests/game/test_determinism_guard.gd` | New guard: a plain `.sort()` in `combat/` or `game/` (not dev, tools, UI, effects or views) fails unless the array is typed as strings or numbers or the line says `# sort-ok: <why>`. |
| `client-godot/CLAUDE.md` section 3 | The rule, for every new feature. |

A run started before the fix cannot be finished after it: its verified checkpoints were hashed the old way.

### Fix for B23 (system code; your effect, cue and attachment files with your OK)
| File | Change |
|---|---|
| `game/view/attachment_shape.gd` | `role`: `WORN` (the default: hats, masks, faces, horns, wings), `HELD` (in hand), `LOOSE` (floating, orbiting). |
| `game/view/unit_attachment.gd` | `role_override` (`SHAPE` = the shape's role) and `role()`. |
| `game/view/unit_animator.gd` | Keeps the meshes of WORN attachments when it builds them, and `worn_generation`; `overlay_meshes()`: the body and every worn mesh (no tree walk). |
| `game/fx/layers/fx_mesh_flash_layer.gd` | The overlay (and `FxFresnelLayer`'s shell) goes on every mesh `overlay_meshes()` names, one material for all, each mesh's old overlay put back; anything that is not a unit view keeps the first mesh. A running overlay also covers the new worn meshes when the view rebuilds its attachments (a restyle: `UnitAnimator.worn_generation`). All 26 overlay effects (status skins, hit flashes and other fresnel looks) now cover worn pieces; the death fade (`DeathFadeDriver`) fades the whole view as before, whatever the role. |
| `game/dev/fx_validator.gd` | `skin_grows`: every shell distance the effects and cue scenes use. |
| `game/dev/style_validator.gd` | `skin_tie_problems` / `attachment_skin_ties`: warning `style_attachment_skin_tie` for any attachment's outward face (box faces, cylinder caps; quarter turns only; Top, Front, Back, Left, Right) at a skin's `grow` off the body, within 0.0002. In `validate_content.tscn`. Known limits: Center and Base, prisms, lathes, tubes and extruded outlines are not checked, nor the side sockets of a registry that turns units by other than quarter turns; grows set at run time (a payload, tags, a curve track) are not collected. The demo uses none of these for skins today. |
| 12 effects in `presentation/demo/fx/` (`poison_tick`, `absolute_zero_strike`, `broken_state`, `frozen`, `ice_hit`, `pandemic_strike`, `burning`, `drain_absorb`, `fire_hit`, `overheat_strike`, `phase_shift`, `combustion_strike`), `status_skin`'s `grow` default, and 13 cue scenes in `presentation/demo/cues/` | `grow` + 0.0005 (0.008 → 0.0085, 0.01 → 0.0105, 0.012 → 0.0125, 0.015 → 0.0155, 0.02 → 0.0205, 0.025 → 0.0255, 0.03 → 0.0305): off the round-number grid parts are built on, so no shell lands on a face. |
| 27 shapes in `presentation/demo/style/attachments/` | `role = 1` (HELD): `item_bow`, `item_ice_staff`, `item_lute`, `item_round_shield`, `item_spellbook`, `item_sun_staff`, `item_sword`, `sword`, `kite_shield`, `halberd`, `forge_hammer`, `smith_hammer`, `hag_staff`, `totem_staff`, `ritual_dagger`, `smelter_ladle`, `penitent_lantern`, `judge_scales`, `abacus`; `role = 2` (LOOSE): `coin_orbit`, `shard_orbit`, `void_shards`, `echo_rings`, `halo`, `guardian_halo`, `rose_window`, `ringer_bell`. |

What changes on screen: hats, helms, masks, faces, horns and wings glow, burn, freeze and flash with the body; weapons, items in
hand, halos and orbiting pieces stay plain. The shells keep their look (0.0005 is far below a pixel). Cost, the Collector fight
with the party's statuses on: 673 → 726 draw calls, frame time unchanged at 16.4 ms (vsync-capped at 60 fps). Presentation only:
no hash, snapshot, replay or golden.

## 5. Observability
N/A: no server metrics.

## 6. Test plan
- **`tests/game/test_menu_frame_layout.gd`** (new, headless; layout runs without a window). It pushes `use_screen` on a
  run with held items and checks:
  - the description window's rect ends above `Content`'s rect when the description has three lines (name, text, `extra`)
    and when it has four (a long text that wraps);
  - in item mode and in ability mode, `ListWindow`'s height is at most the chosen share of `Stack`'s height (plus the
    separation), and `PartyWindow` stays at the bottom of `Stack`.
- **B3:** `test_battle_hud::test_panels_made_after_battle_started` binds a party window and a turn order after the battle
  started and checks they draw it (2 rows, 7+ cards), and that `current_battle` is null after the battle. It fails
  without the fix (0 rows).
- **B4:** `test_ff7_ui::test_toast_stack_soft_cap` (system, on the test clock): 8 at once over a soft cap of 4 all
  show, then one leaves every `overflow_seconds`, oldest first, down to the newest 4. `test_explore_hud::
  test_run_toasts_stack_four`: four toasts at once, one thin line each (< 50 px), each below the one before; a fifth
  shows too, the oldest stays until `overflow_seconds`, then fades in under 200 ms (a normal fade is 300) and four
  remain; the next one glides up (not a snap) and reaches the top.
- **B4, filmed** (window run, a throwaway command logging each toast's y and alpha every 50 ms): 7 toasts 100 ms apart
  expire early at 0.70, 0.95 and 1.20 s; 8 in one frame leave at 0.38, 0.62, 0.88 and 1.13 s, down to 4; each fast
  fade takes about 0.1 s and the glide up about 0.1 s, before the next fade starts. `test_run_toasts_cover_keys_and_chests` now expects the key and
  chest toasts together.
- **B5:** `test_battle_hud::test_feed_line_centred`: after the slide-in, a feed line's text has equal space left and
  right (more than 4 px each).
- **B6:** `test_explore_hud::test_floor_toast_slides_as_one`: holding Tab, the floor banner starts above its place and
  comes down to it while its text keeps the same y inside it. Filmed: the banner goes −36.8 → 0 over 0.3 s with alpha
  0 → 1, its text at y 8 throughout.
- **B8:** `test_battle_hud::test_feed_line_centred_from_any_step` pushes lines from a tween step, a timer and a process
  step; each one's text has equal space left and right after the slide-in.
- **B9:** `test_server_mode::test_server_link_waits` (newest wait shows, run waits end on a new link, each change
  once) and `test_stairs_wait_shows_while_offline` (the stairs wait while the seed has no answer, then stop).
  `test_server_ui::test_connecting_popup` (demo policy, fake bridge): hidden in local mode, not shown at once, shown
  after 0.45 s with the wait's text, a spinner, and clicks stopped; gone when the wait ends.
- **B10:** `test_server_mode::test_server_link_connection` (connected after an answer, with the player id; not
  connected with no answer; again after one) and `test_server_ui::test_server_status_line` ("Connected: tester (p)" in
  the green, bottom left; "Offline: …" with no answer; hidden again in local mode).
- **B11:** `test_server_ui::test_server_error_cleared_when_connected`: a failed resume puts "Server: no connection…"
  on the message line, and a new link's first answer replaces it with "Connected to the server as tester".
- **B12:** `test_server_ui::test_resume_retried_when_connected`: offline at start (no resume reaches the server, the
  heartbeat at 5 s), then the server answers: the resume is tried once (`GET /runs/current`), the heartbeat is back at
  30 s, and a later drop and return doesn't retry again (the server had no run).
- **B9, B10 visual check:** a window run with a throwaway command linking the fake bridge; screenshots in
  `H:\claudeOutShots\2026-11-01 server-overlay\` (title with the green line; the pop-up over the title menu).
- **B13, seen** (no automated test reads a picture; `test_fx` still checks the shader's documented uniforms): before, the gallery
  sheet `gallery/fx.slash_hit.png` and the battle frames `battle/strips/w_1.png` and `u_cleave.png` show the cut beside its target;
  after, `after/fx.slash_hit.png`, `after/strips/s_1.png` and `s_cleave.png` show it across the cube and across the Lich (all in
  `H:\claudeOutShots\2026-11-10 vfx playtest\`). The battle shots come from window runs with animations on (a throwaway scratchpad
  command that turns the view gate back on and screenshots at set times after an action).
- **B14:** `test_vfx_content::test_flat_quads_cap_the_depth_bias`: with a 0.7 bias, a camera-facing quad keeps 0.7 and a floor
  quad gets 0.05, also after a parameter change. `test_fx` checks the new uniforms are documented in every shader.
- **B14, seen** (no test reads a picture): the Lich fight with four ults. Before, `battle/u_supernova_1_0.40s.png` (the Lich's
  disc cut flat at the floor) and `battle/u_sanct_3_1.00s.png`; the first version in `after_fade/` (the ring fades, but every
  effect shows through the cubes); the fix in `after_fade2/`: the disc fades into the floor, the cubes in front of the
  Pyromancer's burst and of Sanctuary's circles hide them.
- **B16:** `test_battle_pacing::test_a_spin_stays_within_half_a_turn_and_keeps_its_motion` (1, 2 and −1 turns: every key within
  about half a turn, start and end at rest, the same pose as the original every 10 ms; a small turn is played as it is).
- **B17:** `test_battle_pacing::test_an_invisible_passive_takes_no_screen_time` (and B21's tests); `test_animation_sets` still passes
  (a stuck montage is released at its length).
- **B18:** `test_battle_pacing::test_the_gate_paces_actions_and_skips_cut_it_short` (an action waits its minimum and the pause in
  game time with its hits released at once; skip, skip_all, a triggered passive and 0/0 do not wait), `test_the_pace_command`.
- **B20, seen** (no automated test builds the room view): a window run on seed 3 entering room 39 with the rebuild still queued when
  the battle starts (the click timing); `H:/claudeOutShots/2026-11-14 battle doors/click/click_mid.png` shows room 39's walls
  (doors west and east, none south; the start room has one south) during the fight.
- **B21:** `test_battle_pacing::test_passives_play_nothing_but_follow_ups_do`, `test_casts_never_blink`. **Seen:** the battle-start film
  (`H:/claudeOutShots/2026-11-14 battle start film/after/`): the Ranger hops through Mark Prey instead of vanishing.
- **B22:** `test_battle_pacing::test_a_finished_battle_tears_down_silently` (a fixture battle with the bridge: the end is broadcast,
  every unit's cues are closed, freeing it broadcasts nothing more). **Seen:** no damage number in the frames after a win (`after2/`).
- **B23:** `test_cube_style::test_worn_attachments_share_the_units_overlays` (roles and overrides; a flash covers exactly the
  worn meshes and comes off them all), `test_skin_ties_are_found_on_flat_faces_only` (a brim and a face at a grow tie; half a
  thousandth off, a hat set lower, a tilted part and a cylinder's round side do not), `test_skin_grows_come_from_effects_and_cues`,
  `test_demo_looks_have_no_skin_ties` (the demo's looks against its effects and cues; 51 ties before the grow change, 0 after);
  `validate_content.tscn` 0 errors, 0 warnings. **Seen:** the run's server checkpoint replayed in a window, before and after
  (`H:\claudeOutShots\2026-11-15 collector-hat\wrap\collector_sheet.png`, `party_sheet.png`): the hats glow with Ward, the lute,
  shield, halo and coins stay plain, the brim is steady.
- **B24:** `test_run_authority::test_worn_pieces_hash_in_name_order`, `test_battle_conditions_list_gear_in_name_order`,
  `test_determinism_guard` (the guard and its shapes); the rejected step replayed windowed and headless now reaches identical state
  and hashes at every action (seq 183-190); the card catalog rebuilds unchanged.
- **B26:** `test_cube_style::test_smooth_lathe_shades_a_dome_round` (every dome vertex's normal within 0.98 of the sphere's, the
  flat base still facing down, the default lathe still one normal per face, `smooth` in the cache key; the follow-up: every apex
  vertex within 0.00001 of straight up). **Seen:** both helms
  round in the portrait shots (`H:\claudeOutShots\2026-11-15 card portraits\warrior.png`, `bulwark.png`).
- **B25:** `test_graphics_settings` (every mode applies to a viewport and reads back, an unknown mode changes and saves nothing,
  the Graphics screen's rows (anti-aliasing with the saved mode, fullscreen, the moved quality selector), Settings opening Graphics
  and Audio on its own layer from the main menu and inside a run and Back returning to it, a push button outside a stack, the
  console's `graphics`; the tests never write the player's settings file), `test_fx::test_the_graphics_screen_has_the_effects_quality_selector`. **Seen:** the Lich's live window with and without 4× MSAA (the gold edges stop flickering).
- **Unchanged:** `test_demo_ui_policy`, the existing explore HUD and gear tests, and `validate_content.tscn`
  (`UIPolicyCheck`) still pass.
- **Visual check:** the window run from section 1 again, with new screenshots of Use Item (Potion hovered), Use Ability,
  Equipment and Status in `H:\claudeOutShots\2026-10-27 ui-fixes\`.
- Both suites (`tools/godot_tests.sh`, `tools/dotnet_test.sh`) pass.
