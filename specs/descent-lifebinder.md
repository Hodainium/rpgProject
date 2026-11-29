# Spec: descent-lifebinder (slice 5j2, after 5j `second-pack`, before 5c `card-balance`)

Status: **spec written 2026-11-26; reviewed and its open questions settled 2026-11-27 (section 7, D1-D5); built 2026-11-28 on
`feat/descent-lifebinder` (review rounds done, spec synced the same day); awaiting the user's playtest. Gate: 344 of 600
(57.33%).** A small slice the user asked for on 2026-11-26: the
**Lifebinder**, first designed for the Blood Moon pack, joins the **Descent Pack** unchanged (its design, playstyle, three
items and approved look), because its nature theme fits neither Blood Moon nor that pack's playstyle (spec `second-pack`
2.3b, D15). Builds on `specs/second-pack.md` (the kit and the kernel hooks B2-B3 it needs), `specs/card-collection.md` /
`specs/pack-shop.md` (sets, catalog, seeding, openability), `specs/cube-style.md` (looks), `specs/level-cap.md` (the
level rhythm), `specs/bot-play.md` (role and fit tags).

## 1. Purpose & enterprise mapping

**Purpose.** The Descent Pack has five characters (Cryomancer, Pyromancer, Ember Knight, Shatterweaver, Plaguewright) and no
healer: all healing comes from the core Cleric. The Lifebinder makes it six, a support whose ult bar fills with **all healing
the party receives** on top of the normal charge and casts its ult by itself when full, a follow-up strike riding on
it (Honkai: Star Rail style; D1). Card counts after the
slice (the catalog as built, 262 cards):

| Set | Characters | Items | Cards |
|---|---|---|---|
| Core (owned by everyone, not sold) | 6 | 115 | 121 |
| Descent Pack | 5 → **6** | 74 → **77** | 79 → **83** |
| Blood Moon Pack (5j) | 5 | 53 | 58 |

**Enterprise mapping.** No new component; the card system end to end with one more character:
- **Catalog:** `build_card_catalog.tscn` adds 4 rows (set `descent`: the Lifebinder, Mythic; Seedling Charm, Common;
  Verdant Heart, Epic; Lifebloom Crown, Legendary) to `infra/economy/card_catalog.json`; `tools/check_card_catalog.sh`
  shows no drift afterwards.
- **Postgres:** `CardSeeder` adds the 4 rows to `cards` (it only refuses a file that takes a core card away); the
  `descent-pack` pack type is unchanged (`setIds` ["descent"]), so the new cards become drawable at once; no migration.
- **Redis:** `CardSeeder` clears `catalog:cards` and `catalog:packs` after it seeds, so nothing to do by hand.
- **RabbitMQ / Redpanda / outbox:** the existing card and run events; no new topic or queue.
- **Verification:** the Lifebinder's moves are ruleset content; its battles are verified by replay like any other.

**Acceptance scenarios covered:** 5 (a tampered battle with a Verdant Lash meter follow-up is rejected 2002: a tampered
golden).

## 2. Sequence flow

1. **Content** (`content/demo/`, the standing content permission): `characters/lifebinder.tres` (tags `Character.Lifebinder`,
   `Card.Set.Descent`, `Unit.Role.Healer`, `Unit.Role.Support`, `Unit.Role.FollowUp`), its abilities, effects and level rows
   as section 2a gives them (D1 changes the kit of `second-pack` 2.3b), its roles and `growth_support` bands from 2.3b; the three items with `Card.Set.Descent`, their
   rarity tags and pools (Seedling Charm: Treasure, Shop, Chest; Verdant Heart: Treasure; Lifebloom Crown: Boss), fit tags
   (`Item.Fit.Healing` + `Item.Fit.FollowUp` for Overflowing Grace's items, `Item.Fit.Ult` for Verdant Heart, D2; the
   Crown carries more from the fit pass: the item files in `content/demo/items/` are the source). The kit uses 5j's hooks: B2 heal events (`Event.Ally.Heal.Received`,
   `Event.Heal.Received`) and B3 meter abilities (Bloom on its ult charge, D29; the Crown on `bloom_meter`, D4), and one new
   opt-in kernel hook, row aims (D5, section 2b); a meter ability's heals carry `Hit.Meter`, so they never refill a meter.
   The kit after D29 is section 2a.
2. **Look** (`presentation/`, the user's folder): the approved look of 2026-11-26 joins the main style registry
   (`lifebinder_crown` Top, `face_lifebinder_a` Front, `lifebinder_staff` Right offset (-0.14, -0.1, 0), body colour
   (0.45, 0.78, 0.58), on the character) plus a green glow and green orbs: as built, `fx.blood_glow` with a green `color`
   and `mote_color` (section 7's build choices; the style registry's Lifebinder look). The three shape files are renamed as D3 says (they are no
   longer Blood Moon's). Then a 4K portrait (`build_card_portraits.tscn --only demo.character.lifebinder`), a card face, a
   class-pick preset in `party_presets.tres` (an edit, shown old → new), animations from the default set and sounds by the
   audio pass's rules (its ult sound picked by the user).
3. **Catalog:** `build_card_catalog.tscn` regenerates `card_catalog.json`; the API's `CardSeeder` adds the rows on start.
4. **Play:** an account that opens a Descent Pack can draw the Lifebinder (Mythic) and its items; owned, it joins the class
   pick and the items enter that account's run pools (the run's card pool, as for every card). Nothing changes for an
   account that does not own them.

### 2b. Row aims (D5, 2026-11-28): the one kernel hook

`ExecutionRow.aim` (combat/, default `ABILITY`: the row works on its ability's target list, exactly as before, so no existing
content, golden or hash changes). Any other value builds the row's own list when the row resolves, with the rules of the
ability targeting of that name: `SELF`, `ALL_ALLIES` (living units of the caster's side), `LOWEST_ALLY` (the living ally that is
up with the lowest HP share, ties to the lowest slot, no draw), `ALL_ENEMIES`, `RANDOM_ENEMY` (one opposing unit that is up,
one battle-RNG draw then; field mode takes the first). `targets` (ALL, PRIMARY, ADJACENT, RANDOM) then narrows it. So one
ability can strike an enemy and heal the party (GAS: an ability applies each effect to the targets it chooses). Rows are
never logged: replays re-simulate them. Readers: `RolePass.roles_of` counts a row toward the side it aims at;
`RestoreReader` counts an aimed heal only where it surely lands (`ALL_ALLIES` on every ally, `SELF` on the caster,
`LOWEST_ALLY` on the ally the battle names, never an enemy aim); the validator's `role_mismatch` reads each row's side (its aim, else the ability's
targeting; a row aimed at allies must heal, buff or cleanse), so a self-cast whose rows all strike can't carry Heal, and the
new errors `row_aim_never_lands` (ADJACENT on a one-unit aim) and `row_aim_helps_enemy` (a heal, buff or cleanse aimed at
enemies).
A meter ability whose rows aim on their own heals like the meter when an echo repeats it too (`Hit.Meter`), and a self-side
follow-up whose every row strikes enemies holds, its meter unspent, while no enemy is up (as item-power D20 for other
follow-ups); one with a row for its own side (Bloom's party heal) fires for that row (final review, 2026-11-28).
An ability whose every row aims on its own names the enemies those rows struck (the first as primary and target), not its
SELF target, on its `Event.Attack.FollowUp` and on its `Event.Ability.Used` / `Used.<Type>` / `Used.Skill` (so Alpha's Mark
spares the Lash's enemy, and a "Bleeding enemy" item on a Used event sees World Tree's Lash enemy; review, 2026-11-28; the
aimed rows record what they struck on the action as `struck`). With an `ABILITY` row among them it names its own targets as
before, so an echo never turns a self row onto an enemy.
Auto heals through aimed rows (final review, 2026-11-28, the user's pick): `RestoreReader` counts a `LOWEST_ALLY` heal row on
the ally it lands on (`Battle.lowest_ally`, no draw), never an unaimed row of a move aimed at the enemies on an ally, and
`reads_hp` reads the same rows; `AutoPolicy._heal` weighs a strike that heals through such a row (Mending Strike) like any
heal, aimed at the enemy it scores best, and the validator's `heal_unreadable` covers moves aimed at the enemies too.
Auto reads every row where it is aimed and values a move that strikes and heals by both (final review, the user's call
2026-11-28): `AutoPolicy.score_of` and `damage_estimate` score unaimed rows on the move's own enemy targets and rows aimed at
the enemies on the units they reach (`ALL_ENEMIES` on every enemy that is up, `RANDOM_ENEMY` the average over them), rows
aimed at allies never; a move's value in the damage choice is that plus `party_healing` (the effective healing its rows give
the living allies, 0 on a full party), and an untargeted move for its own side that strikes through an aimed row (World Tree)
competes there too; the heal step ranks by `value`, the effective healing plus the move's hit, so a heal that also strikes
wins over a plain heal of the same size (a pure heal's value is its healing, as before; `HEAL_STEP` compares values), except
while healing is urgent: with an ally under `HEAL_URGENT_BELOW` (35% of max HP, under `HEAL_BELOW` 45; the user's pick
2026-11-28) the value is the healing alone and the hit only breaks ties, so the biggest real heal wins an emergency
(**open tunable**, user 2026-11-28: 35 for the playtest, may move to 40 or 45 after it; the 600-seed gate showed no win-rate
difference between the variants, 344-346 of 600, so the feel in play decides);
`_buff_tags` counts only rows that land on the caster's side, a party buff only from unaimed or `ALL_ALLIES` rows, and a
strike with an `ALL_ALLIES` buff row can be the party buff (aimed at its best-scored enemy). Review fixes (2026-11-28): a
strike's heal counts only on top of a hit worth making, and its best target must score above 0, so Auto never feeds a drain
for what a move also heals or buffs; a narrowed aimed row is scored as Battle resolves it (a random enemy RANDOM-narrowed is
still one full hit, every enemy PRIMARY-narrowed only the first); a party buff never counts a RANDOM row; a heal's reach
includes the other allies a party-aimed row of it reaches (only that row counts on them, `RestoreReader`'s `aimed_only`);
the validator's "helps" reads a purge of any `Status.Debuff.*` and an SP restore, as the role pass does.
**Open (no content needs them yet; build with the first content that does, user 2026-11-28):** (1) a targeted ally move with
an aimed hit (pick an ally, also strike an enemy) stays out of the damage choice; (2) `AutoPolicy._best_ult_target` casts a
self or party ult only on a hurt party (or a revive) and ignores an aimed hit, so such an ult would never be cast for its
damage. (Meter abilities such as Bloom and the Lifebloom Crown fire on their own and are never Auto's choice: nothing to read.)
The validator's `ability_tag_shared` (an error) refuses two ability scenes
with one ability tag, the gap the first Grace slipped through.
Why (the build's review, 2026-11-28): chaining Bloom's heal to the Lash's damage event (a `Hit.Bloom` row tag) let an echo
item double the heal, skipped it on a drained or 0-damage Lash, and double-hit the first enemy on the all-enemy ranks. Later
(not this slice): the "`Ability.Type.X` + a passive on `Event.Ability.Used.X`" pairs of older content can move to row aims.

### 2a. The kit on the ult bar (D1, 2026-11-27)

Like the Bloodbinder (second-pack D29): the meter **is the ult bar** (`energy`), no `meter` attribute.

The numbers live in the Godot files (`content/demo/abilities/lb_*.tscn` and the effects they name, the character
`content/demo/characters/lifebinder.tres` and its level rows, the items' loadouts); this table gives the intent only.

| Move | Kind | Intent (file) |
|---|---|---|
| Mending Strike | basic | A Physical hit on one enemy that also heals the lowest-HP ally a little (a row aimed `LOWEST_ALLY`, D5). `lb_mending_strike.tscn` |
| Wellspring | skill | Heals every ally a share of **their own** max HP (as built: every demo heal reads the target's max HP) and gives Regen. `lb_wellspring.tscn` |
| Lifeline | skill | One ally: a large heal and a cleanse of its debuffs (the shared `cleanse`, which removes every debuff). `lb_lifeline.tscn` |
| Bloom | ult (auto) | **Casts itself when the ult bar is full** (B3 on `energy`, the threshold a share of `max_energy`): one self-cast follow-up whose rows aim on their own (D5): **Verdant Lash** on a random enemy; every ally heals and gets an ATK buff; the lowest-HP ally heals a little more. A meter ability's heals carry `Hit.Meter`, so they never refill the bar. (The old "adds half the threshold to the meter" is dropped: it would refill its own ult.) Sound `ult.bloom` (Pixel Combat, Growing Strength; the user's pick 2026-11-28). `lb_bloom.tscn` |
| Overflowing Grace | passive | **Its ult bar is the meter**: besides normal ult charge, every heal any ally receives (B2: `Event.Ally.Heal.Received` and its own `Event.Heal.Received`) adds a share of the HP restored as ult charge (EVENT_AMOUNT rows on `energy`). `lb_overflowing_grace.tscn`, `_ally` |

Level rows (as built, first proposals; the level-cap rhythm below 12 too, which 2.3b did not list), each rank stronger than
the one it replaces: 3 Green Thumb (more healing given), 5 Lifeline II, 7 Barkskin (a party DEF buff), 9 Lifeline III; then
12 Seedburst (skill: one ally and then the most hurt ally, the same one twice when it is both, a heal and Regen), 15 Bloom II,
20 Deep Roots (a larger heal share into the bar), 25 Wellspring II, 30 World Tree (a party heal, a Lash row and a
lowest-ally row), 35 Deep Roots II, 40 Evergreen (a Bloom rank: the Lash row aims at every enemy), 45 World Tree II, 50 Bloom
III (every enemy). Files: `lb_*.tscn` and their `_2` / `_3` ranks.

Items (the first drafts of 2026-11-22, `second-pack` history): **Seedling Charm** (Common; Treasure, Shop, Chest) more
healing given; **Lifebloom Crown** (Legendary; Boss) each time the party has been healed its holder's max HP in all, heals
the party and strikes every enemy: a B3 meter on a hidden Unit attribute `bloom_meter` (D4; one line in
`godot_gas/attributes_draft.cfg`, the Unit set regenerated by the user; no HUD bar), filled by heal events like
Overflowing Grace, its own heals carrying `Hit.Meter`; **Verdant Heart** (Epic, D2) gives
its holder **`energy_regen`**: any holder's ult bar fills faster from every charge that reads `energy_regen` (D26: no single-character item);
the ult charge Overflowing Grace adds from heals reads `energy_regen` too (its EVENT_AMOUNT calc's `target_bonus`), so the
item also speeds the Lifebinder's heal-fed bar. So does the Bloodbinder's Blood Pool fill (`bm_pool_fill`, fixed in this
slice with the user's OK: it read no `energy_regen`, so its Deep Pool rows did nothing).

A `Hit.Meter` heal sends no heal events at all (`Battle._send_heal_events`), so Bloom's and the Lash's heals also never
fill the Lifebloom Crown on another holder nor trigger other heal-event items: the price of the loop guard, kept as built.

## 3. Data contracts

N/A on the wire: no new record, queue, topic or Redis key. The catalog rows, the pack type and the card events use the
existing shapes; the Godot fields come from 5j (B2-B3) and the row aim (D5, a resource field, never logged). One Godot data
change (D4): the Unit AttributeSet gains the hidden
attribute `bloom_meter` (default 0). The state hash lists every attribute of a unit's sets, so every battle on demo content
hashes one more line: the ruleset version changes anyway with the new content, the fixture goldens (on their own fixture
sets) are unchanged, and as built no committed trace or golden hashes the demo Unit set, so none changed.

## 4. Failure modes

- **5j not built:** the Lifebinder needs B2-B3 (B4 was dropped by D29); this slice starts only after 5j is merged.
- **Catalog drift:** the validator's card rules (`card_set_missing`, `card_rarity_mismatch`, ...) and
  `tools/check_card_catalog.sh` fail until the catalog file is regenerated.
- **Openability:** the Descent set gains a Mythic, an Epic, a Legendary and a Common, so every rarity the pack can give
  still has a card (the seeder and the openability rule of `pack-shop` re-check it).
- **Runs open across the deploy:** the new content and `bloom_meter` give a new ruleset version; the worker verifies only
  its own, so a run started before the deploy cannot be verified after it (the stairs repeat 1107): end or abandon open
  runs before deploying, as for every content change, until ruleset routing (acceptance scenario 6, slice 9).
- **Meter loops:** as in `second-pack` (meter heals never fill meters, at most 3 fires per check, the chain cap).
- **Existing runs and saves:** a run's card pool is fixed at its start and hashed; a run started before the new cards were
  owned keeps its pool, so no hash changes.
- **Balance:** the Lifebinder is measured on the gate after the slice and tuned in 5c with everything else.

## 5. Observability

N/A for new metrics: the existing `rpg_packs_opened_total{pack}`, `rpg_pack_cards_total{pack,rarity}` and
`rpg_cards_owned` cover it. The play report adds the Lifebinder's per-class row and `meterFires` (from 5j). As built: the
per-class row (with Auto's picks); `meterFires` is not in the report yet (5j's open item, `second-pack` section 5).

## 6. Test plan

Godot:
- Content: the Lifebinder and its three items validate (`validate_content.tscn`, `test_content_valid`); card faces render
  (no "Unknown card"); the catalog is in sync; the style validator accepts its look.
- `test_demo_lifebinder`: the ult bar fills from heals the party receives from any source (the Cleric, lifesteal, its
  own) on top of normal charge, Bloom casts itself at a full bar and takes the charge off, Verdant Lash follows it, their
  heals never refill the bar, Deep Roots raises the share, Evergreen hits every enemy, Verdant Heart raises `energy_regen`.
- Row aims (D5) on fixtures (`tests/combat/test_lifebinder.gd`, as built): each aim, the default unchanged, a random draw
  replayed the same, the fallen skipped, the readers (`RolePass`, `RestoreReader` incl. `LOWEST_ALLY` on `Battle.lowest_ally`
  and `aimed_only`), the follow-up and Used events naming what the rows struck, the strike-only hold, the validator codes
  (`row_aim_never_lands`, `row_aim_helps_enemy` incl. a cleanse, a one-debuff purge and an SP restore, the row-side
  `role_mismatch`, `ability_tag_shared`), and Auto: aimed hits scored where they land (incl. narrowed rows), a strike's heal
  and buff rows, healing plus hit as value, urgent healing by healing alone, never feeding a drain for a heal, a targeted
  heal's party-aimed row on everyone.
- A golden `lifebinder-seed-53` (the fixture `verdant`: a hit with an aimed heal, a meter bloom striking a random enemy and
  healing the party), its trace and a tampered copy (rejected 2002), on fixtures like every combat golden; every fixture golden replays unchanged, and a committed
  demo-content trace that hashes the Unit set is refreshed for `bloom_meter` and reported (section 3).
- Auto: the Lifebinder's heals are chosen by `AutoPolicy._heal` (spec `auto-support`; `test_demo_lifebinder`'s
  `test_auto_heals_with_the_lifebinder`, beside its fill, bloom, Deep Roots, Verdant Heart, Evergreen, Crown and
  `energy_regen` tests).

.NET (Testcontainers):
- The seeder adds the 4 rows; a second seeding changes nothing; the Descent pack type stays openable.

Balance: the gate on 100 seeds with the Lifebinder in the pool (spec `gate-size-by-change`), the class row in the report.
As built: 52 of 100 at the build; after the final review's Auto changes (they touch every class's scoring) 600 seeds,
344 of 600 (57.33%), 0 stopped, 0 violations: the new baseline (second-pack's was 346 of 600 without the Lifebinder).

## 7. Decisions, open questions, what stays out

**Decisions (user, 2026-11-26):** the Lifebinder moves to the Descent Pack unchanged (design, playstyle, three items,
look); it is a small slice of its own after 5j.

**Decided (user, 2026-11-26, in second-pack D29):** like the Bloodbinder, the Lifebinder's meter becomes its ult bar: healing
the party receives fills its ult charge on top of the normal charge, and its ult casts itself at 100% (Verdant Lash rides on
it); no `meter` attribute. The kit in second-pack 2.3b is adjusted for that when this slice is built.

**Decisions (user, 2026-11-27, at the start of the build):**
- D1. The kit on the ult bar is section 2a: Bloom casts itself at a full bar and Verdant Lash rides on it; healing received
  fills the bar; "Bloom adds half the threshold" is dropped; Deep Roots raises the heal share instead of lowering a threshold.
- D2 (was Q0). Verdant Heart: +30% `energy_regen` on its holder, for any class.
- D3 (was Q1). The three shape files are renamed `bm_lifebinder_crown` → `lifebinder_crown`, `bm_lifebinder_staff` →
  `lifebinder_staff`, `bm_face_lifebinder_a` → `face_lifebinder_a`, their references updated.
- D4. The Lifebloom Crown keeps its own meter on a new hidden Unit attribute `bloom_meter` (one draft line, regenerated by
  the user); any holder can use it (D26).
- D5 (2026-11-28, after the build's review). Row aims (section 2b), the generic hook the user preferred over a hook for one
  ability; Bloom, Mending Strike, Seedburst, World Tree and the Crown are single abilities on it.
- Build choices (2026-11-28): the Bloodbinder's `bm_pool_fill` now reads `energy_regen` (the user's OK at the build: its Deep
  Pool rows did nothing), the Lifebinder's look effect is `fx.blood_glow` in green (the same glow-and-orbs structure,
  parameterised, instead of a new effect), the class-pick preset Verdant Grove (Lifebinder, Ranger, Ember Knight, Bulwark), the
  card glyphs seedling (Seedling Charm), leaf-swirl (Verdant Heart), laurel-crown (Lifebloom Crown).
- Review choice (2026-11-28, the user's pick): Vlad's Hemorrhage is now `Ability.Bloodhemorrhage` (`bm_hemorrhage.tscn`; the
  builder's `TAG_RENAMES`), since another ability shared `Ability.Hemorrhage`; the new validator error `ability_tag_shared`
  refuses two ability scenes with one tag.

**Stays out:** retuning the Descent Pack's odds and prices (5c), new Descent items beyond the Lifebinder's three, events
for the Lifebinder.
