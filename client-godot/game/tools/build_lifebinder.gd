## Builder for spec descent-lifebinder (slice 5j2): the Lifebinder (a Descent Pack support whose ult bar fills with the
## healing the party receives, D1), its level rows to 50 and its three items (Seedling Charm, Verdant Heart, Lifebloom Crown),
## written into res://content/demo/ through ResourceSaver like the other content builders, whose helpers it reuses (spec
## second-pack's builder). It writes only this pass's own new files and never overwrites one that exists (they are the user's
## to tune); --force rewrites this pass's own files. Values are first proposals, typed as a designer would; tune them in the files.
##   godot --headless --path client-godot --quit-after 600 res://game/tools/build_lifebinder.tscn [-- --force]
##
## How the kit is wired (section 2a, D5 row aims):
## - Bloom is a meter ult on the ult charge (B3 on `energy` at 100% of `max_energy`, cast by itself), one self-cast follow-up
##   whose rows aim on their own: Verdant Lash at a random enemy (all enemies from Evergreen), the party heal and +20% ATK at
##   every ally, 8% at the most hurt ally. A meter ability's heals carry Hit.Meter, so they never refill a meter.
## - Overflowing Grace: Event.Heal.Received and Event.Ally.Heal.Received add a share of the HP restored as ult charge
##   (EVENT_AMOUNT rows into `energy`, scaled by the Lifebinder's energy_regen like every other charge).
## - The Lifebloom Crown: the same two events fill the hidden `bloom_meter` (D4); at 100% of the holder's max HP a meter
##   ability strikes every enemy and heals the party.
extends "res://game/tools/build_second_pack.gd"

const LB_CHARACTER := "lifebinder"
const HIT_METER := &"Hit.Meter"
const HEAL_SOUND := "rtp.recovery5"  # the Cleric's Heal: an ordinary heal, never an ult's signature
const GRACE_SHARE := 5.0          # % of the HP restored that becomes ult charge
const DEEP_ROOTS_SHARE := 7.0
const DEEP_ROOTS_2_SHARE := 9.0


func _ready() -> void:
	_force = OS.get_cmdline_user_args().has("--force")
	_attributes = load(CONTENT + "attributes/demo_unit_attributes.gd")
	for script in [PERCENT_OF_MAX, EVENT_AMOUNT_CALC]:
		if load(script) == null:
			_quit("Missing %s (run --import once first)." % script)
			return
	_lifebinder()
	_lb_items()
	print("build_lifebinder: made %d, skipped %d existing, failed %d" % [_made.size(), _skipped.size(), _failed.size()])
	for path in _made:
		print("  made    ", path)
	for path in _failed:
		print("  FAILED  ", path)
	_print_lists()
	get_tree().quit(1 if not _failed.is_empty() else 0)


## A tag segment without this pass's file prefix (lb_bloom_2 -> Bloom2).
func _dashboard(name: String) -> String:
	return super(name.trim_prefix("lb_"))


# --- Small builders -----------------------------------------------------------------------------------------------------------

## `row` with its own aim (D5).
static func _aimed(row: ExecutionRow, aim: ExecutionRow.Aim) -> ExecutionRow:
	row.aim = aim
	return row


## A row applying `effect_name` whose spec carries Hit.Meter: the heal sends no heal events, so it never fills a meter (an
## action's heal that the spec counts as the Lash's; a meter ability's own heals carry it already).
func _meter_put(id: String, effect_name: String) -> ExecutionRow:
	var row := _put(id, effect_name)
	row.tags.append(HIT_METER)
	return row


## An instant effect adding the event's amount to `attribute`, scaled by the receiver's `bonus` ("" = none).
func _fill(name: String, attribute: String, bonus: String) -> String:
	var effect := _event_amount_into(attribute)
	if bonus != "":
		effect.executions[0].set("target_bonus", bonus)
	_fx(name, effect)
	return name


## A self-cast meter ability (B3): `attribute` at `percent`% of its owner's `of`; a passive and a follow-up, never pressed.
## `ult`: on the ult charge, with an Ability.Ult.* tag (the HUD shows its ULT bar as AUTO).
func _meter_ability(name: String, title: String, animation: String, rows: Array, text: String, attribute: String, of: String,
		percent: float, ult: bool) -> BattleAbility:
	var ability := BattleAbility.new()
	ability.name = name.to_pascal_case()
	ability.ability_name = title
	ability.description = text
	ability.targeting = BattleAbility.Targeting.SELF
	ability.executions.assign(rows)
	ability.animation = _animation(animation)
	ability.ability_tag = StringName(("Ability.Ult." if ult else "Ability.Passive.") + _dashboard(name))
	ability.activation_query = load(CONTENT + "queries/not_controlled.tres") if ult else null
	ability.meter_attribute = attribute
	ability.meter_threshold_of = of
	ability.meter_threshold_percent_x100 = Fixed.from_typed(percent)
	ability.asset_tags.assign(RolePass.roles_of(ability) + FOLLOW_UP)
	return ability


## A base meter move (no level row).
func _meter_move(name: String, title: String, animation: String, rows: Array, text: String, attribute: String, of: String,
		percent: float, ult: bool) -> void:
	var path := CONTENT + "abilities/%s.tscn" % name
	if _force and FileAccess.file_exists(path):
		DirAccess.remove_absolute(ProjectSettings.globalize_path(path))
	if _exists(path):
		_r["abilities/" + name] = load(path)
		return
	var ability := _meter_ability(name, title, animation, rows, text, attribute, of, percent, ult)
	var keys: Array = ExecutionReader.sequence_for(ability.animation)
	for row in rows:
		if not keys.has(row.id):
			_failed.append("%s: its animation never fires row %s" % [name, row.id])
	_pack(path, ability)
	_r["abilities/" + name] = ResourceLoader.load(path, "", ResourceLoader.CACHE_MODE_REPLACE)


## Bloom's rows: the Lash (`lash`% ATK Physical at a random enemy, or `all`: every enemy), the party heal `heal`, +20% ATK, and
## 8% on the most hurt ally.
func _bloom_rows(lash: float, all: bool, heal: String) -> Array:
	var A := ExecutionRow.Aim
	return [_aimed(_hit("lash", lash, PHYSICAL, {"tough": 20 if all else 30}), A.ALL_ENEMIES if all else A.RANDOM_ENEMY),
		_aimed(_put("bless", heal), A.ALL_ALLIES), _aimed(_put("rally", "lb_bloom_atk"), A.ALL_ALLIES),
		_aimed(_put("mend", "lb_lash_heal"), A.LOWEST_ALLY)]


## A rank of Bloom (the level pass's _rank keeps no meter fields).
func _bloom_rank(level: int, name: String, title: String, base: String, rows: Array, text: String) -> void:
	var ability := _meter_ability(name, title, "lb_bloom", rows, text, "energy", "max_energy", 100, true)
	_add(level, name, title, ability, text, "ult (auto)", _tag_of(base))


func _bloom_text(lash: String, heal: int) -> String:
	return ("Casts itself when the ult bar is full: Verdant Lash, %s; every ally heals %d%% of their max HP and gets +20%% ATK for"
		+ " 2 turns; the most hurt ally heals 8%% more.") % [lash, heal]


# --- The Lifebinder (section 2a) ----------------------------------------------------------------------------------------------

func _lifebinder() -> void:
	var A := BattleAbility.Targeting
	var aim := ExecutionRow.Aim
	_fx("lb_mending_heal", _heal_of(5))
	_fx("lb_wellspring_heal", _heal_of(12))
	_fx("lb_wellspring_regen", _regen(5, 2))
	_fx("lb_lifeline_heal", _heal_of(25))
	_fx("lb_bloom_heal", _heal_of(25))
	_fx("lb_bloom_atk", _attack_up(20, 2))
	_fx("lb_lash_heal", _heal_of(8))
	_fill("lb_grace_fill", "energy", "energy_regen")
	_move("lb_mending_strike", "Mending Strike", "basic", A.SINGLE_ENEMY, _keyed("strike", "lb_mending_strike", ["hit", "mend"]),
		[_hit("hit", 80, PHYSICAL, {"tough": 30}), _aimed(_put("mend", "lb_mending_heal"), aim.LOWEST_ALLY)],
		"80% ATK Physical to one enemy; the most hurt ally heals 5% of their max HP.")
	_move("lb_wellspring", "Wellspring", "skill", A.ALL_ALLIES, _keyed("sanctuary", "lb_wellspring", ["bless", "regen"], HEAL_SOUND),
		[_put("bless", "lb_wellspring_heal"), _put("regen", "lb_wellspring_regen")],
		"Every ally heals 12% of their max HP and gets Regen for 2 turns.", {"cost": _cost(53)})
	_move("lb_lifeline", "Lifeline", "skill", A.SINGLE_ALLY, "purify", [_put("cleanse", "cleanse"), _put("regen", "lb_lifeline_heal")],
		"One ally heals 25% of their max HP and is cleansed of its debuffs.", {"cost": _cost(43)})
	_meter_move("lb_bloom", "Bloom", _keyed("strike", "lb_bloom", ["lash", "bless", "rally", "mend"], "ult.bloom"),
		_bloom_rows(120, false, "lb_bloom_heal"), _bloom_text("120% ATK Physical to a random enemy", 25),
		"energy", "max_energy", 100, true)
	for grace in [["lb_overflowing_grace", Battle.EVENT_HEAL_RECEIVED], ["lb_overflowing_grace_ally", Battle.EVENT_ALLY_HEAL_RECEIVED]]:
		_move(grace[0], "Overflowing Grace", "passive", A.SELF, "siphon_sigil", [_amount("charge", "lb_grace_fill", GRACE_SHARE)],
			"Every heal the party receives fills the ult bar (%d%% of the HP restored as ult charge)." % int(GRACE_SHARE),
			{"event": grace[1]})
	_lifebinder_levels()
	_new_character(LB_CHARACTER, "Lifebinder", Color(0.45, 0.78, 0.58), {"max_hp": 950, "hp": 950, "atk": 360, "def": 260,
		"spd": 101, "max_mp": 70, "mp": 70, "sp_basic": 16},
		["lb_bloom", "lb_mending_strike", "lb_wellspring", "lb_lifeline", "lb_overflowing_grace", "lb_overflowing_grace_ally"] + SP_KIT,
		[&"Unit.Role.Healer", &"Unit.Role.Support", &"Unit.Role.FollowUp", DESCENT_SET], "support", "Support: healer, follow-ups",
		"Heals the party; every heal the party receives fills its ult bar, and at a full bar Bloom casts itself: Verdant Lash strikes, the party heals and gains ATK.")


func _lifebinder_levels() -> void:
	_class = LB_CHARACTER
	var A := BattleAbility.Targeting
	var aim := ExecutionRow.Aim
	_trigger(3, "lb_green_thumb", "Green Thumb", A.SELF, "siphon_sigil",
		[_put("charge", _start_fx("lb_green_thumb", [["heal_mult", ADD, 10]]))], Battle.EVENT_BATTLE_START, "Give +10% healing.")
	_fx("lb_lifeline_heal_2", _heal_of(31))
	_rank(5, "lb_lifeline_2", "Lifeline II", "lb_lifeline", {"regen": {"effect": "lb_lifeline_heal_2"}}, 0,
		"One ally heals 31% of their max HP and is cleansed of its debuffs.")
	_trigger(7, "lb_barkskin", "Barkskin", A.ALL_ALLIES, "rally_horn",
		[_put("rally", _start_fx("lb_barkskin", [["def", PERCENT, 10]]))], Battle.EVENT_BATTLE_START, "The party: +10% DEF.")
	_fx("lb_lifeline_heal_3", _heal_of(37))
	_rank(9, "lb_lifeline_3", "Lifeline III", "lb_lifeline_2", {"regen": {"effect": "lb_lifeline_heal_3"}}, 0,
		"One ally heals 37% of their max HP and is cleansed of its debuffs.")
	_fx("lb_seedburst_heal", _heal_of(18))
	_fx("lb_seedburst_regen", _regen(6, 2))
	_sp_active(12, "lb_seedburst", "Seedburst", A.SINGLE_ALLY,
		_keyed("purify", "lb_seedburst", ["bless", "regen", "bless2", "regen2"]), 53,
		[_put("bless", "lb_seedburst_heal"), _put("regen", "lb_seedburst_regen"),
		_aimed(_put("bless2", "lb_seedburst_heal"), aim.LOWEST_ALLY), _aimed(_put("regen2", "lb_seedburst_regen"), aim.LOWEST_ALLY)],
		"One ally, then the most hurt ally (the same one twice when it is both), heals 18% of their max HP and gets Regen for 2 turns.")
	_fx("lb_bloom_heal_2", _heal_of(30))
	_bloom_rank(15, "lb_bloom_2", "Bloom II", "lb_bloom", _bloom_rows(150, false, "lb_bloom_heal_2"),
		_bloom_text("150% ATK Physical to a random enemy", 30))
	_rank(20, "lb_deep_roots", "Deep Roots", "lb_overflowing_grace", {"charge": {"percent": DEEP_ROOTS_SHARE}}, 0,
		"Healing fills the ult bar faster (%d%% of the HP restored)." % int(DEEP_ROOTS_SHARE))
	_rank(20, "lb_deep_roots_ally", "Deep Roots", "lb_overflowing_grace_ally", {"charge": {"percent": DEEP_ROOTS_SHARE}}, 0,
		"Healing fills the ult bar faster (%d%% of the HP restored)." % int(DEEP_ROOTS_SHARE))
	_fx("lb_wellspring_heal_2", _heal_of(15))
	_rank(25, "lb_wellspring_2", "Wellspring II", "lb_wellspring", {"bless": {"effect": "lb_wellspring_heal_2"}}, 0,
		"Every ally heals 15% of their max HP and gets Regen for 2 turns.")
	_fx("lb_world_tree_heal", _heal_of(30))
	_sp_active(30, "lb_world_tree", "World Tree", A.ALL_ALLIES, _keyed("sanctuary", "lb_world_tree", ["bless", "lash", "mend"], HEAL_SOUND),
		63, [_put("bless", "lb_world_tree_heal"), _aimed(_hit("lash", 120, PHYSICAL, {"tough": 30}), aim.RANDOM_ENEMY),
		_aimed(_meter_put("mend", "lb_lash_heal"), aim.LOWEST_ALLY)],
		"Every ally heals 30% of their max HP; then a free Verdant Lash: 120% ATK Physical to a random enemy, and the most hurt ally heals 8%.")
	_rank(35, "lb_deep_roots_2", "Deep Roots II", "lb_deep_roots", {"charge": {"percent": DEEP_ROOTS_2_SHARE}}, 0,
		"Healing fills the ult bar faster still (%d%% of the HP restored)." % int(DEEP_ROOTS_2_SHARE))
	_rank(35, "lb_deep_roots_ally_2", "Deep Roots II", "lb_deep_roots_ally", {"charge": {"percent": DEEP_ROOTS_2_SHARE}}, 0,
		"Healing fills the ult bar faster still (%d%% of the HP restored)." % int(DEEP_ROOTS_2_SHARE))
	_bloom_rank(40, "lb_evergreen", "Evergreen", "lb_bloom_2", _bloom_rows(60, true, "lb_bloom_heal_2"),
		_bloom_text("60% ATK Physical to every enemy", 30))
	_fx("lb_world_tree_heal_2", _heal_of(36))
	_rank(45, "lb_world_tree_2", "World Tree II", "lb_world_tree", {"bless": {"effect": "lb_world_tree_heal_2"}}, 0,
		"Every ally heals 36% of their max HP; then a free Verdant Lash: 120% ATK Physical to a random enemy, and the most hurt ally heals 8%.")
	_fx("lb_bloom_heal_3", _heal_of(35))
	_bloom_rank(50, "lb_bloom_3", "Bloom III", "lb_evergreen", _bloom_rows(75, true, "lb_bloom_heal_3"),
		_bloom_text("75% ATK Physical to every enemy", 35))


# --- The three items (2a; D2, D4) --------------------------------------------------------------------------------------------------

## An item of this slice: its pools, rarity, the Descent set and its fit tags.
func _lb_item(name: String, title: String, pools: Array, rarity: StringName, fits: Array, abilities: Array, effects: Array,
		text: String) -> void:
	var path := CONTENT + "items/%s.tres" % name
	if _force and FileAccess.file_exists(path):
		DirAccess.remove_absolute(ProjectSettings.globalize_path(path))
	var tags: Array = pools + [rarity, DESCENT_SET]
	for fit in fits:
		tags.append(StringName("Item." + fit))
	_described(name, title, tags, PRICES[rarity], _grants(abilities, effects), text)


func _lb_items() -> void:
	var A := BattleAbility.Targeting
	var aim := ExecutionRow.Aim
	_lb_item("seedling_charm", "Seedling Charm", [T, S, C], COMMON, ["Fit.Healing", "Fit.FollowUp"], [],
		[_stat_fx("lb_i_seedling_charm", [["heal_mult", ADD, 15]])], "Give +15% healing.")
	_lb_item("verdant_heart", "Verdant Heart", [T], EPIC, ["Fit.Ult"], [],
		[_stat_fx("lb_i_verdant_heart", [["energy_regen", ADD, 30]])], "Your ult bar fills 30% faster.")
	_fill("lb_i_crown_fill", "bloom_meter", "")
	_heal_fx("lb_i_crown_heal", 15)
	for fill in [["lb_i_crown_fill", Battle.EVENT_HEAL_RECEIVED], ["lb_i_crown_fill_ally", Battle.EVENT_ALLY_HEAL_RECEIVED]]:
		_move(fill[0], "Lifebloom Crown", "passive", A.SELF, "siphon_sigil", [_amount("charge", "lb_i_crown_fill", 100)],
			"Every HP the party is healed fills the Crown.", {"event": fill[1]})
	_meter_move("lb_i_lifebloom", "Lifebloom Crown", _keyed("strike", "lb_i_lifebloom", ["bloom", "regen"]),
		[_aimed(_hit("bloom", 100, PHYSICAL, {"tough": 20}), aim.ALL_ENEMIES), _aimed(_put("regen", "lb_i_crown_heal"), aim.ALL_ALLIES)],
		"Every 100% of your max HP the party is healed: 100% ATK Physical to every enemy, then the party heals 15% of their max HP.",
		"bloom_meter", "max_hp", 100, false)
	_lb_item("lifebloom_crown", "Lifebloom Crown", [B], LEGENDARY, ["Fit.Healing", "Fit.FollowUp", "Fit.Party", "Grants.FollowUp", "Fit.Break", "Fit.Survival"],
		["lb_i_crown_fill", "lb_i_crown_fill_ally", "lb_i_lifebloom"], [],
		"Every 100% of your max HP the party is healed: strike every enemy for 100% ATK, then the party heals 15% of their max HP.")
