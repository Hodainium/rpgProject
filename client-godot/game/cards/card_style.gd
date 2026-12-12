## Spec card-ui 3.2: how every card and pack looks, one per content set (the demo's is DEFAULT_PATH, outside the ruleset
## roots). Loaded by the card screens only: never by `combat/`, the run or the verifier. The face fields (face scenes, elements,
## icons, portraits) arrive with the card faces; the Shop needs the rarities, the pack looks and the name font.
class_name CardStyle
extends Resource

const DEFAULT_PATH: String = "res://presentation/demo/cards/card_style.tres"
## The catalog's rarity names, lowest first (Rpg.Contracts CardRarities.Order).
const RARITY_ORDER: Array[String] = ["common", "rare", "epic", "legendary", "mythic"]

## common, rare, epic, legendary, mythic (the catalog's names).
@export var rarities: Dictionary[StringName, CardRarityLook] = {}
## Pack id (the server's) → its look.
@export var pack_looks: Dictionary[StringName, CardPackLook] = {}
## The look of a pack id with no entry in `pack_looks`.
@export var default_pack: CardPackLook
## Card and pack names (Cinzel); the chrome stays on the theme's font.
@export var name_font: Font

@export_group("Card faces")
## Spec card-ui 7 q1: the face scenes by look name; each root extends CardFaceView. The user picked Look B "Grimoire"
## (2026-11-18) and Look A was removed, so the demo has one; a later look is another entry.
@export var face_scenes: Dictionary[StringName, PackedScene] = {}
## The look in use (console `cardui look [name]`).
@export var face: StringName = &"grimoire"
## Overrides frame and outline for Item.Corrupted cards (the rarity gem stays). Used only when `corrupted_as` is empty.
@export var corrupted: CardRarityLook
## The look Void (Item.Corrupted) cards wear: OWN_RARITY (the default since the user's 2026-12-11 call "only legendaries should
## have that effect": an Epic Void card looks Epic), a rarity's name (its frame, backdrop and effects for every Void card; the
## 2026-11-18 "Void cards show as legendaries" was "legendary"), or empty for the `corrupted` look (the magenta glow).
@export var corrupted_as: StringName = OWN_RARITY
const OWN_RARITY: StringName = &"own"
## A Void card's glyph colour (the one thing that sets it apart; other glyphs are the face's ivory).
## The user's pick of 2026-11-18 (option C of six): a near-black "void" glyph in a magenta glow.
@export var corrupted_glyph: Color = Color(0.07, 0.0, 0.10)
## The halo round a Void card's glyph and its reach in pixels (other glyphs: the face's dark halo).
@export var corrupted_glyph_halo: Color = Color(0.878, 0.251, 0.984, 0.95)
@export var corrupted_glyph_halo_radius: float = 12.0
## physical, fire, ice, void, food, neutral.
@export var elements: Dictionary[StringName, CardElement] = {}
## First match wins, after `element_overrides`.
@export var element_rules: Array[CardElementRule] = []
@export var default_element: StringName = &"neutral"
## Card id → element, before the rules.
@export var element_overrides: Dictionary[StringName, StringName] = {}
## The glyph of a card with no icon (with the validator warning card_icon_missing).
@export var default_icon: Texture2D
## The icons and portraits: files the art builders create (CardArtSet.ICONS_PATH, PORTRAITS_PATH), by path, loaded the first time a
## face asks for art (the Shop, which needs only the rarity and pack looks, loads none of the ~100 textures); the first set that
## has a card wins.
@export_file("*.tres") var art_set_paths: Array[String] = []
## The loaded sets (from art_set_paths on first use; tests set them directly).
var art_sets: Array[CardArtSet] = []
## The set symbol's colour by rarity when it is not the rarity's own colour (user, 2026-11-18: the pale Common silver vanished on
## the parchment name bar; the pick, "E3", is the same silver a few steps darker).
@export var set_symbol_colors: Dictionary[StringName, Color] = {&"common": Color("7f8694")}
## The set marks on a card: set id (core, descent) → glyph.
@export var set_marks: Dictionary[StringName, Texture2D] = {}

@export_group("Pack opening")
## Spec card-ui 3.2: the card back (face-down cards in a pack). None = the back drawn in code (CardBackView: navy and gold, the
## cube emblem).
@export var back_texture: Texture2D
## Spec card-ui 2.4: the choreography's numbers, effects and sounds. None = PackChoreography's defaults.
@export var choreography: PackChoreography

var _default_choreography: PackChoreography


## The choreography in use (`choreography`, else the defaults).
func pack_choreography() -> PackChoreography:
	if choreography != null:
		return choreography
	if _default_choreography == null:
		_default_choreography = PackChoreography.new()
	return _default_choreography

static var _loaded: CardStyle


## The demo's style, loaded once; a new empty style (with a warning) when the file is missing.
static func current() -> CardStyle:
	if _loaded == null:
		if ResourceLoader.exists(DEFAULT_PATH):
			_loaded = load(DEFAULT_PATH)
		if _loaded == null:
			push_warning("CardStyle: %s is missing; cards use plain looks" % DEFAULT_PATH)
			_loaded = CardStyle.new()
	return _loaded


## Use `style` instead of the file (tests, a dev preview); null goes back to the file.
static func use(style: CardStyle) -> void:
	_loaded = style


func rarity(name: String) -> CardRarityLook:
	var look: CardRarityLook = rarities.get(StringName(name))
	return look if look != null else CardRarityLook.new()


## The set symbol's colour for `rarity_name`: an override, else the rarity's colour.
func set_symbol_color(rarity_name: String) -> Color:
	return set_symbol_colors.get(StringName(rarity_name), rarity(rarity_name).color)


func element(name: StringName) -> CardElement:
	var look: CardElement = elements.get(name)
	if look == null:
		look = elements.get(default_element)
	return look if look != null else CardElement.new()


## How many of art_set_paths warm_art() has handed to Godot's threaded loader so far, and whether it still feeds them.
var _warm_requested: int = 0
var _warm_feeding: bool = false


## Starts loading the art sets on a background thread (the first card face otherwise loads every icon and portrait at once:
## ~190 ms, measured 2026-11-18, which stalled the first pack's flight). A screen that will show cards calls it as it opens;
## art_for then takes the finished loads (or finishes them).
## One set at a time, the next requested once the one before is done (checked each frame): Godot 4.7.2's headless (dummy)
## renderer loses a texture when two loader threads create textures at once ("Parameter "t" is null" in texture_2d_initialize
## and an RID leaked at exit; the card_ui_run_lock flake, measured 2026-11-29: four requests at once failed in 4 of 15 fresh
## processes, 10 errors, one at a time never). A ResourceLoader.load() inside a WorkerThreadPool task of our own avoids it too,
## but leaks a few objects at exit, so the loading stays on Godot's threaded loader.
func warm_art() -> void:
	if not art_sets.is_empty() or _warm_feeding or _warm_requested > 0:
		return
	var tree := Engine.get_main_loop() as SceneTree
	if tree == null:
		return   # no frames to feed on: art_for loads what it needs
	_warm_feeding = true
	tree.process_frame.connect(_warm_next)
	_warm_next()


## Hands the next art set to the threaded loader once the one before has finished; stops once every set is requested or
## art_for has taken them.
func _warm_next() -> void:
	var busy := _warm_requested > 0 \
		and ResourceLoader.load_threaded_get_status(art_set_paths[_warm_requested - 1]) == ResourceLoader.THREAD_LOAD_IN_PROGRESS
	if art_sets.is_empty() and not busy:
		while _warm_requested < art_set_paths.size():
			var path := art_set_paths[_warm_requested]
			_warm_requested += 1
			if ResourceLoader.exists(path):
				if ResourceLoader.load_threaded_get_status(path) == ResourceLoader.THREAD_LOAD_INVALID_RESOURCE:
					ResourceLoader.load_threaded_request(path)
				break   # one at a time (a set someone else already requested is waited for the same way)
	if not art_sets.is_empty() or _warm_requested >= art_set_paths.size():
		_stop_warm()


func _stop_warm() -> void:
	if not _warm_feeding:
		return
	_warm_feeding = false
	var tree := Engine.get_main_loop() as SceneTree
	if tree != null and tree.process_frame.is_connected(_warm_next):
		tree.process_frame.disconnect(_warm_next)


## A card's art (glyph or portrait) from the art sets, or null.
func art_for(id: StringName) -> Texture2D:
	if art_sets.is_empty() and not art_set_paths.is_empty():
		_stop_warm()
		# In path order: a requested set is waited for (at most one is still loading) before a set never requested loads here.
		for path in art_set_paths:
			var loaded: CardArtSet = null
			if ResourceLoader.load_threaded_get_status(path) != ResourceLoader.THREAD_LOAD_INVALID_RESOURCE:
				loaded = ResourceLoader.load_threaded_get(path) as CardArtSet   # warm_art() began it (waits if not done)
			elif ResourceLoader.exists(path):
				loaded = load(path) as CardArtSet
			if loaded != null:
				art_sets.append(loaded)
	for art_set in art_sets:
		if art_set != null and art_set.textures.has(id):
			return art_set.textures[id]
	return null


## The face scene of `look` (the active one when empty), or null.
func face_scene(look: StringName = &"") -> PackedScene:
	return face_scenes.get(look if look != &"" else face)


func pack(pack_id: String) -> CardPackLook:
	var look: CardPackLook = pack_looks.get(StringName(pack_id))
	if look == null:
		look = default_pack
	return look if look != null else CardPackLook.new()
