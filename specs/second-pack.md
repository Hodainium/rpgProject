# Spec: second-pack (before 5c `card-balance`, after `level-cap`)

Status: **spec written 2026-11-22; the Vampire Hunter and its items 2026-11-26 (D8-D14); the roster changed the same
day (D15-D23): the Lifebinder moves to the Descent Pack in its own slice after this one, the Bloodbinder, the Werewolf and
the Bloodletter join (kits approved); all five looks approved (2.6). Built 2026-11-27 on `feat/second-pack` and synced
the same day (2.8 lists what the build changed, approved by the user); awaiting the user's playtest.** The last of four slices the user asked for on
2026-11-22: `bot-play`, `item-power`, `level-cap`, `second-pack` (this). A second card pack, **Blood Moon**, with five
new characters that bring a new playstyle and still fit existing teams, and a set of items built around them.
Builds on `specs/card-collection.md`, `specs/pack-shop.md` and `specs/card-ui.md` (sets, packs, odds, pity, the
catalog, the Shop and pack reveal), `specs/class-pick.md` (the class pick, presets, portraits),
`specs/cube-style.md` (looks), `specs/item-power.md` (hooks K1-K8), `specs/level-cap.md` (the level rhythm),
`specs/bot-play.md` (role and fit tags).

## 1. Purpose & enterprise mapping

**Purpose.** A second pack the player buys and opens beside the Descent Pack, whose cards are five characters and
23 items (28 cards, D20):
1. **The Vampire, Vlad** (user, 2026-11-22; shown as "Vlad", D23): every hit it deals heals it, and its moves cost **HP**, not SP. A damage dealer that
   lives on the edge: strong while it keeps hitting, in danger when it can't.
2. **The Bloodbinder** (user, 2026-11-26; 2.3): a blood support that pays **HP** to heal and buff others, gives the party
   lifesteal, heals harder the lower it is, and its **ult bar is a Blood Pool** that fills with the HP the party loses and casts
   its ult by itself when full (D29), a
   party heal. (The Lifebinder, the first support drafted here, moves to the Descent Pack as it is, 2.3b, D15.)
3. **The Vampire Hunter** (user, 2026-11-26; 2.4): the first crit-focused class. Hits that don't crit build **Focus**
   (crit rate and crit damage), a crit spends it, and its crits **Silver** enemies (half healing received), which counters
   the lifesteal, regen and drained hits the pack's own theme brings. Physical bolts and a Fire flask.
4. **The Werewolf** (user, 2026-11-26; 2.4b): break and follow-ups, stronger when low: under half HP, or after its Howl or
   ult, it takes **Wolf Form** and every action ends with a free claw.
5. **The Bloodletter** (user, 2026-11-26; 2.4c): a DoT and support hybrid whose Bleeds heal the party.
6. **23 Blood Moon items** for lifesteal, HP costs, follow-ups, crits and Wolf Form (2.5).

Each character has the full level rhythm of `level-cap` (2.3 there: similar, not identical, with passives).

**Enterprise mapping.** The card system end to end, on the real backend:
- **Catalog:** `build_card_catalog.tscn` adds 28 rows (set `bloodmoon`) to `infra/economy/card_catalog.json`; the
  server's `CardSeeder` adds them (it only refuses a file that takes a core card away).
- **Pack type:** a second entry in `infra/economy/card_economy.json` (`bloodmoon-pack`), seeded only where no row exists
  (an admin's edit is never overwritten); every pack-type rule of spec `pack-shop` applies, including the openability
  check as built (some rarity with odds has an eligible card, and every rarity the pack can give by odds, pity or a
  first-pack guarantee has a card rate; D28: a set missing a rarity is kept out by the catalog and the validator, not by the
  server).
- **Postgres:** catalog and pack-type rows through the seeders; buys, opens, dust and craft as today
  (`pack_inventory`, `pack_ledger`, `card_ledger`, the outbox events `PackPurchased`, `PackOpened`, ...).
- **Redis:** `catalog:cards` and `catalog:packs` refresh by their TTL (1 h); the deploy notes say to delete both keys
  after seeding so the new pack shows at once. *(Since `read-optimization` PR 4 seeding overwrites them; nothing to delete.)*
- **Redpanda / RabbitMQ:** the existing card events, now also with the new pack id; no new topic.
- **Prometheus:** existing pack metrics carry `{pack}` (a bounded label: one per pack type, two now); no new metric.
- **Verification:** the new characters' moves and the new hooks are combat code and content in the ruleset; runs with
  them are verified by replay like any other.

**Acceptance scenarios covered:** 1 (a duplicate pack open with the same request key opens once: the existing test runs
for both pack types), 5 (a tampered battle with a Vampire HP cost, a Blood Pool burst or a Wolf Form claw is rejected 2002: new
tampered goldens).

## 2. Sequence flow

### 2.1 New kernel hooks (system code in `combat/`; all off unless content uses them)

| # | Hook | What it does |
|---|---|---|
| B1 | **HP costs** | An ability's cost effect may lower `hp` (a cost modifier or cost ExecCalc on `hp`, read by `CostReader.cost_of` as `{hp: n}` beside SP). `CombatASC.can_activate_ability` refuses an HP-cost ability when the cost is **at or above the caster's current HP** (a move never kills its user). `AbilityHint` shows "HP" and the cost; the battle HUD's command window previews it on the HP bar like the SP bar's preview. Paying an HP cost sends `Event.Cost.Hp` to the caster and `Event.Ally.Cost.Hp` to its living allies, payload `{source, amount}` (the HP paid), so the Bloodbinder's Blood Pool and Bloodstone see it (an HP cost sends no `Damage.Taken`, K1). |
| B2 | **Heal events** | Whenever a unit's HP rises from an effect (instant heals, HoT ticks, lifesteal, revives' HP), the battle sends `Event.Heal.Given` to the source and `Event.Heal.Received` to the target, payload `{source, target, amount}` where `amount` is the HP actually restored (overheal excluded), and, through item-power's K1, `Event.Ally.Heal.Received` to the target's living allies. HoT stacks send one event per stack tick. New tags; Thorned Rose listens (2.5). |
| B3 | **Meters** | A triggered ability may name a meter: `BattleAbility.meter_attribute` (an attribute name) and `meter_threshold` (×100; or `meter_threshold_of`, an attribute of the owner and a percent, e.g. 50% of its max HP). After each trigger drain the battle checks every living unit's meter abilities in unit order: while the attribute is at or above the threshold, it subtracts the threshold and queues the ability once (at most 3 fires per check, so a huge heal cannot fire forever). Meters fill through ordinary effects (the Bloodbinder's Blood Pool: passives on `Event.Damage.Taken`, `Event.Ally.Damage.Taken`, `Event.Cost.Hp` and `Event.Ally.Cost.Hp` adding `Data.Event.Amount` to the meter through K6). Heals made by a meter-fired ability carry `Hit.Meter` and **never fill meters**, so a meter heal cannot feed itself. **The Bloodbinder's meter is its ult charge** (D29): its ult is a meter ability on `energy` at 100% of `max_energy`, so it fires by itself when the bar is full, without a cost effect of its own (B3 takes the charge off). A meter-fired ult is a passive: it is never pressed, never counts toward `ULTS_PER_TURN` and sends no `Event.Ability.Used.Ultimate`. |
| B5 | **HP threshold states** | A unit whose definition sets `UnitDefinition.health_states` (off by default, so no existing unit, hash or golden changes) carries `State.Health.Low` while its HP is under 50% of max and `State.Health.Critical` while under 25%, set after every HP change (settled with the death check); crossing into one sends `Event.Health.Low` / `Event.Health.Critical` to it once per crossing, and `Event.Ally.Health.Low` to its living allies (K1; Pool Chalice). A unit is also tracked while it carries `State.Health.Tracked`, which every item that reads these states grants at battle start (D26: "under 50% HP" items work on any holder); the low line is 50% of max HP, or 60% for a holder of Moonstone Pendant (`health_low_at`). Passives gate on the tags with their activation query (the Werewolf's Wolf Form, the Vampire's Undying Hunger); the tags are hashed like any tag. |
| B6 | **Bleed on hit** | One new attribute in the generated `Unit` AttributeSet, `bleed_chance` (×100, 0 by default; a `godot_gas/attributes_draft.cfg` edit, then `generate_attributes.tscn`). After each damaging hit (never a DoT tick, never an HP cost) a unit whose `bleed_chance` is above 0 rolls once on the battle RNG (`randi_range(0, 9999) < bleed_chance`) and on success applies one stack of the content's Bleed effect (a content setting names it) to the target. Items add to it with ordinary stat modifiers, so every Bleed item's chance simply adds up (three +5% items: one 15% roll). Off unless content uses it; whether a 0 attribute changes old hashes is checked with B4's. |
| B7 | **Lifesteal stat** | One new attribute in the generated `Unit` AttributeSet, `lifesteal` (×100, 0 by default). After each damaging hit (never a DoT tick, never an HP cost) a unit with `lifesteal` above 0 heals `lifesteal`% of the damage dealt, one heal through K6 that sends B2's heal events (so it fills meters and counts for Thorned Rose). Items, statuses and passives add to it with ordinary stat modifiers, so all lifesteal adds up (D27). Vlad's own per-move healing (Bite 30%, Blood Lance 40%, ...) stays on its moves, on top. Off unless content uses it. |
| B4 | ~~Meter attribute~~ | **Dropped (D29):** the Bloodbinder's meter is its ult bar (`energy`), so no `meter` attribute and no extra HUD bar. (The fixtures keep a `meter` attribute of their own to test B3 in general.) |

Lifesteal is the B7 stat (D27); Vlad's per-move heals are passives on `Event.Damage.Dealt` healing `Data.Event.Amount` × a
percent (item-power K6).

Focus and Silvered (2.4) need no new hook either: `Battle._send_damage_events` sends `Event.Damage.Dealt` before
`Event.Damage.Dealt.Critical` for the same hit, and the triggers run in that order, so "add a stack on every hit" then
"clear the stacks on a crit" nets to "a hit that doesn't crit adds one, a crit spends them". The crit's damage is computed
in `exec_calc_standard_damage.gd` before either event, so the crit itself gets the full bonus. DoT ticks send only
`Event.Damage.Dealt.Dot` (K2, checked 2026-11-26), never `Event.Damage.Dealt`, so they never build Focus. Silvered is a
`heal_taken` modifier, which every heal ExecCalc and the drained hit already read.

**Numbers (sync 2026-11-27):** the move, item and level-row tables below are the first proposals. The built and tuned values
live in the content under `client-godot/content/demo/` (made by `game/tools/build_second_pack.tscn`), which is the source of
truth; 2.8 lists where the build differs in behaviour.

### 2.2 The Vampire, Vlad (`demo.character.vampire`)

Display name **Vlad** (the id and the spec's name stay "Vampire", D23). Roles `Unit.Role.Damage`, `Unit.Role.Tank` (it survives by hitting). Growth: `growth_damage` bands. No SP: its
skills cost HP (B1), its basic gives no SP (`sp_basic` 0), so SP items fit it as `Item.Fit.Sp` with weight 0.

| Move | Kind | Effect (first proposals) |
|---|---|---|
| Bite | basic | 100% ATK Physical; heals 30% of the damage. |
| Blood Lance | skill | Costs 12% max HP. 220% ATK Physical on one enemy; heals 40% of the damage. |
| Crimson Sweep | skill | Costs 18% max HP. 120% ATK Physical on every enemy; heals 25% of the damage. |
| Night Feast | ult | 300% ATK on one enemy and 100% on its neighbours; heals 60% of the damage; cleanses itself. |
| Thirst | passive | +1% damage for every 2% of max HP missing (up to +40%). |
| Lifesteal | passive | The innate heal of every hit (the percents above), through K6. |

Level rows (`level-cap` 2.3 rhythm, its own mix): 12 Hemorrhage (skill: Bleed on hit), 15 Night Feast II, 20 Blood
Frenzy (passive: a kill refunds the last HP cost), 25 Blood Lance II, 30 Sanguine Tide (signature: every enemy, heals
the party a share of the damage), 35 Thirst II, 40 Undying Hunger (passive: below 25% HP, lifesteal doubles; B5 `State.Health.Critical`, so the Vampire sets `health_states`), 45
Sanguine Tide II, 50 Night Feast III.

Synergy with today's classes: the Cleric and Bulwark keep it above its HP costs; the Bloodbinder's Blood Pool fills from its
HP costs (its ult bar) and its Blood Rite gives the whole party lifesteal; item-power's on-hit items (Chain Bell, Static Ring) add hits that each heal it.

### 2.3 The Bloodbinder (`demo.character.bloodbinder`)

First drafted as the Hemomancer (renamed by the user 2026-11-26, D23: a name about blood magic).

The pack's support (user, 2026-11-26, D16): the Vampire's mirror. The Vampire spends HP to deal damage; the Bloodbinder
spends HP to heal others, heals harder the lower it is, and lives on lifesteal (its own, the party's, the Vampire's).

Roles `Unit.Role.Healer`, `Unit.Role.Support`. Growth: `growth_support` bands. No SP: its skills cost HP (B1), its basic
gives no SP (`sp_basic` 0).

| Move | Kind | Effect (first proposals) |
|---|---|---|
| Blood Bolt | basic | 80% ATK Physical; heals itself 20% of the damage. |
| Transfusion | skill | Costs 10% max HP. One ally heals 30% of the Bloodbinder's max HP. |
| Blood Rite | skill | Costs 15% max HP. The party gets **+20% lifesteal** (B7) for 2 turns. |
| Crimson Communion | ult (auto) | **Cast by itself when the ult bar is full** (B3 on `energy`, D29): every ally heals 25% of their max HP, is cleansed of one debuff and gets +10% lifesteal for 2 turns. |
| Martyr's Grace | passive | Its heals +1% for every 2% of its max HP missing (up to +40%). |
| Blood Pool | passive | **Its ult bar is the Blood Pool** (D29): besides normal ult charge, every HP the party loses fills it: hits taken (`Event.Damage.Taken`, `Event.Ally.Damage.Taken`) and HP costs paid (`Event.Cost.Hp`, `Event.Ally.Cost.Hp`, B1), as ult charge (EVENT_AMOUNT rows on `energy`; the share is tuned in the build and 5c). Sanguine Surge is folded into the ult. |

Level rows (`level-cap` 2.3 rhythm):

| Level | Row | Kind | Effect |
|---|---|---|---|
| 3 | Thick Blood | passive | +10% max HP. |
| 5 | Transfusion II | rank | |
| 7 | Shared Vein | passive | Each HP cost it pays also heals the lowest-HP ally 50% of the cost. |
| 9 | Transfusion III | rank | |
| 12 | Coagulate | skill | Costs HP; a Ward on one ally. |
| 15 | Crimson Communion II | rank | |
| 20 | Deep Pool | passive | The Pool fills 25% faster (HP lost gives more ult charge). |
| 25 | Blood Rite II | rank | 3 turns. |
| 30 | Red Tide | signature | 140% ATK Physical on every enemy; the party heals 50% of the damage. |
| 35 | Deep Pool II | rank | 50% faster. |
| 40 | Last Drop | passive | Once per battle, when an ally would die (`Event.Unit.Dying`, K5), the Bloodbinder pays 20% max HP and the ally stays at 1 HP (not when the payment would kill it, B1). |
| 45 | Red Tide II | rank | |
| 50 | Crimson Communion III | rank | |

Synergy: with the Vampire, Blood Rite makes the whole party lifesteal and the Vampire's HP costs fill the Pool; with the
Hunter, no conflict (Silvered never lands on the party); with the Cleric, two healers from different resources.

### 2.3b The Lifebinder moves to the Descent Pack (D15)

The user likes the Lifebinder's design and playstyle as they are, but its nature theme fits neither the Blood Moon pack
nor its playstyle (2026-11-26). It moves, unchanged, to the **Descent Pack** (which has no healer: its supports are the
Shatterweaver and the Plaguewright) in its own quick slice after this one (roadmap 5j2), with its three items (Seedling
Charm, Verdant Heart, Lifebloom Crown) and its approved look (the `bm_lifebinder_*` shapes of PR #95, renamed there). It
needs B2 and B3, which this slice builds; its meter becomes its ult bar too (D29: healing received fills its ult charge and
Verdant Lash rides on its auto-cast ult; settled in that slice). Its kit, kept here as the record for that slice:

Roles `Unit.Role.Healer`, `Unit.Role.Support`, `Unit.Role.FollowUp`. Growth: `growth_support` bands. Uses SP.

| Move | Kind | Effect (first proposals) |
|---|---|---|
| Mending Strike | basic | 80% ATK Physical; heals the lowest-HP ally 5% of their max HP. |
| Wellspring | skill | Heals every ally 12% of the Lifebinder's max HP and gives Regen for 2 turns. |
| Lifeline | skill | One ally: heals 25% of their max HP and cleanses one debuff. |
| Bloom | ult | Heals every ally 25%; the party +20% ATK for 2 turns; adds 50% of the threshold to the meter. |
| Overflowing Grace | passive (meter) | The meter fills with every heal any ally receives (B2: `Event.Ally.Heal.Received` and its own `Received`). At 50% of the Lifebinder's max HP (B3), **Verdant Lash**: a follow-up of 120% ATK on a random enemy (K4) that also heals the lowest-HP ally 8% (a meter heal: it does not refill the meter). |

Level rows: 12 Seedburst (skill: heal and Regen on two allies), 15 Bloom II, 20 Deep Roots (passive: the threshold
falls to 40%), 25 Wellspring II, 30 World Tree (signature: a big party heal and a free Verdant Lash), 35 Deep Roots II
(35%), 40 Evergreen (passive: Verdant Lash hits every enemy at 60%), 45 World Tree II, 50 Bloom III.

### 2.4 The Vampire Hunter (`demo.character.vampire_hunter`)

The first crit-focused class (user, 2026-11-26; D8). Today every class starts at 5% crit rate / 50% crit damage and the
Ranger at 20% (its Steady Aim, Eagle Eye and Deadeye rows add more), but the Ranger is about weakness marks and
follow-ups; no class is built on crits. The Hunter's crits come on a rhythm (Focus), not on luck alone, and its theme is
the pack's counterweight: it Silvers what heals. (The Duelist draft of 2026-11-22 was turned down, D3; its counter
playstyle stays an idea for a later pack, with the Gambler, Hexblade and Chronomancer.)

Roles `Unit.Role.Damage`. Growth: `growth_damage` bands. Uses SP. Starting crit: 10% rate, 60% damage (placeholders).
Damage: Physical crossbow bolts and one Fire skill (the holy water flask), so it can hit either weakness (D10); no class
mixes damage types this way yet.

| Move | Kind | Effect (first proposals) |
|---|---|---|
| Silver Bolt | basic | 100% ATK Physical on one enemy. |
| Holy Water | skill | A flask: 90% ATK Fire on the target and 45% on its neighbours. |
| Stake | skill | 220% ATK Physical on one enemy; this hit has +25% crit rate. |
| Dawnbreak | ult | 320% ATK Physical on one enemy, always a crit; Focus counts double on this hit. |
| Focus | passive | Every hit that does not crit gives 1 Focus (max 5; each stack +8% crit rate, +12% crit damage); a crit spends them all (2.1: one listener on `Event.Damage.Dealt` adds, one on `Event.Damage.Dealt.Critical` clears). Focus is a stacking status that is **not** dispellable (no `Status.Buff` tag) and shows in the status list (D11). |
| Silver | passive | Its crits apply **Silvered** to the target: −50% `heal_taken` for 2 turns (D12). That also halves a drained hit's heal, so it weakens the drain mirror, regen enemies, the Leech and the Hearts. Enemies only. |

At 5 stacks it crits about 50% of the time for about +120% crit damage; "always a crit" on Dawnbreak is a crit-rate
modifier of +100% for that hit (crit rate above 100% is wasted today, `exec_calc_standard_damage.gd`).

Level rows (`level-cap` 2.3 rhythm, passives at 3 and 7, the innate skill's ranks at 5 and 9):

| Level | Row | Kind | Effect |
|---|---|---|---|
| 3 | Keen Senses | passive | Crits on a Silvered target +20% crit damage. |
| 5 | Holy Water II | rank | |
| 7 | Patient Hunter | passive | Start every battle with 2 Focus. |
| 9 | Holy Water III | rank | |
| 12 | Chain Shot | skill | 3 hits of 60% ATK Physical on one enemy; each hit builds or spends Focus. |
| 15 | Dawnbreak II | rank | |
| 20 | Relentless | passive | A crit keeps 1 Focus. |
| 25 | Stake II | rank | |
| 30 | Purge the Night | signature | 150% ATK Fire on every enemy; Silvers them all. |
| 35 | Keen Senses II | rank | |
| 40 | Final Verdict | passive | A kill by a crit advances its next action by 25% (`ExecutionRow.delay`). |
| 45 | Purge the Night II | rank | |
| 50 | Dawnbreak III | rank | |

Synergy with today's classes: the Ranger's weakness marks and the Hunter's Fire flask cover both weakness kinds; the
Bard's ATK buffs and the crit items of item-power (Lucky Coin, Focus Stone, Glass Lens, Keen Rapier, Opportunist,
Executioner's Seal) find a real owner; against drain mirrors and healing bosses Silvered is the party's answer. With the
Vampire: the pack's two sides of the same night (theme), no mechanical tie (D9: Silvered never touches party units).

Look (presentation, the user's gate, spec `cube-style` round 4 process): a crossbow on the Right socket, silver, a holy
water flask and **a cross: religious symbols are allowed for this character only** (user, 2026-11-26, D13; the rule of
cube-style Set 4b stays for every other unit).

### 2.4b The Werewolf (`demo.character.werewolf`)

The Blood Moon creature itself (user, 2026-11-26, D17): break and follow-ups, stronger the lower it gets, like the
Vampire's Thirst. It owns the pack's follow-up items (Fencer's Glove, Twin Blades) and the two Wolf Form items.

Roles `Unit.Role.Break`, `Unit.Role.FollowUp`, `Unit.Role.Damage`. Growth: `growth_damage` bands. Uses SP (so the pack
has two HP and three SP characters). Physical, heavy toughness damage. Sets `health_states` (B5).

| Move | Kind | Effect (first proposals) |
|---|---|---|
| Rend | basic | 100% ATK Physical, heavy toughness damage. |
| Pounce | skill | 180% ATK Physical on one enemy; if it breaks the target, its next action comes 15% sooner. |
| Howl | skill | Wolf Form for 2 turns; the party +15% ATK for 2 turns. |
| Moonfall Frenzy | ult | 5 claws of 50% ATK Physical at random enemies (K4); then Wolf Form for 2 turns. |
| Wolf Form | passive | While under 50% HP (`State.Health.Low`, B5) or in the Wolf Form status (Howl, the ult): after each of its actions (`Event.Ability.Used.Basic` / `Skill` / `Ultimate`, never on a hit, so a claw cannot chain), **Claw**: a 40% ATK Physical follow-up on the action's primary target; +10% lifesteal (B7) while it lasts. |

Level rows:

| Level | Row | Kind | Effect |
|---|---|---|---|
| 3 | Thick Hide | passive | +15% DEF. |
| 5 | Pounce II | rank | |
| 7 | Pack Instinct | passive | Its follow-ups +20% damage against Broken enemies. |
| 9 | Pounce III | rank | |
| 12 | Savage Maul | skill | 150% ATK on the target and 60% on its neighbours, heavy toughness damage. |
| 15 | Moonfall Frenzy II | rank | |
| 20 | Blood Moon Hunger | passive | Wolf Form under 60% HP instead (B5's `health_low_at` raised for this unit by an effect; default 50). |
| 25 | Howl II | rank | |
| 30 | Lunar Rampage | signature | 8 claws at random enemies. |
| 35 | Alpha | passive | In Wolf Form, Claw hits twice. |
| 40 | Eternal Moon | passive | Always in Wolf Form, whatever its HP (user, 2026-11-26, D22): the Wolf Form status for the whole battle, from battle start. |
| 45 | Lunar Rampage II | rank | |
| 50 | Moonfall Frenzy III | rank | |

Look: a human form and a **wolf form** shown while Wolf Form is on (user, 2026-11-26, D21): presentation hook P1 (2.6).

### 2.4c The Bloodletter (`demo.character.bloodletter`)

A DoT and support hybrid (user, 2026-11-26, D18): its Bleeds hurt the enemy and heal the party. Roles `Unit.Role.Dot`,
`Unit.Role.Support`. Growth: `growth_support` bands. Uses SP. Physical.

| Move | Kind | Effect (first proposals) |
|---|---|---|
| Lancet | basic | 90% ATK Physical; 60% chance of 1 Bleed stack (2 turns). |
| Open Vein | skill | 60% ATK Physical and 3 Bleed stacks (3 turns) on one enemy. |
| Siphon | skill | Detonates every Bleed stack on one enemy (each stack's remaining ticks at once, like the Pyromancer's Detonate); the party heals 50% of that damage, split evenly. |
| Crimson Letting | ult | 2 Bleed stacks on every enemy; for 2 turns, allies' hits on a Bleeding enemy heal them 15% of the damage. |
| Leeching Wounds | passive | Each tick of a Bleed it applied (`Event.Damage.Dealt.Dot`, K2) heals the lowest-HP ally 30% of the tick (K6). |

Level rows: 3 Deep Cuts (passive: Bleed holds 2 more stacks), 5 Open Vein II, 7 Clotting (passive: the party +10% healing
received while any enemy Bleeds), 9 Open Vein III, 12 Bloodmist (skill: 1 Bleed on every enemy, each ally cleansed of one
debuff), 15 Crimson Letting II, 20 Exsanguinate (passive: a tick of its Bleed has 30% to spread one stack to another
enemy, `ExecutionRow.event_effect`), 25 Siphon II, 30 Red River (signature: detonates Bleed on every enemy; the party
heals the total), 35 Clotting II, 40 Lifeblood (passive: Leeching Wounds heals the whole party at 15% instead), 45 Red
River II, 50 Crimson Letting III.

Synergy: the Vampire's Hemorrhage row (Bleed on hit) and the Plaguewright's DoTs stack with it; the Bloodbinder heals the
damage its Bleeds don't cover.

### 2.5 The Blood Moon items (23, set `Card.Set.Bloodmoon`)

Pools follow item-power's rule (an item is in `Pool.Treasure` or `Pool.Boss`, never both; Shop and Chest may share with
Treasure). They appear in a run only when the player owns them (the card pool, as for Descent cards).

| Item | Rarity | Effect | Pools |
|---|---|---|---|
| Blood Vial | Common | On a kill: heal 15% max HP. | Treasure, Shop, Chest |
| Fencer's Glove | Common | Follow-ups deal +15% damage. | Treasure, Shop |
| Blood Bandage | Common | +15% healing received while under 50% HP. | Treasure, Shop, Chest |
| Leech Tooth | Common | +8% lifesteal (B7). | Treasure, Chest |
| Blood Chalice | Rare | +15% lifesteal; +10% ATK. | Treasure, Shop |
| Thorned Rose | Rare | When you are healed, a 40% ATK follow-up on a random enemy. | Treasure |
| Sanguine Pact | Epic | Your HP costs are 30% lower. | Treasure |
| Bloodstone | Epic | Each time you pay HP: +10% ATK for 2 turns (stacks 3 times). | Treasure |
| Heartseeker Fang (weapon) | Epic | +20% lifesteal; +15% crit rate. | Boss |
| Crimson Thirst | Legendary | +2% damage for every 5% of max HP missing (no cap). | Boss |
| Heart of the Red Moon | Legendary | The party: +10% lifesteal; your HP costs are 20% lower. | Boss |
| Twin Blades | Legendary | Your follow-ups hit twice. | Treasure |
| Silver Tip | Common | +8% crit rate. | Treasure, Shop, Chest |
| Whetstone | Common | +15% crit damage. | Treasure, Shop, Chest |
| Hunter's Focus | Rare | Gives its holder the Focus passive (2.4) with at most 3 stacks. | Treasure, Shop |
| Holy Water Vial | Rare | Your crits have a 25% chance to Silver the target; +15% damage against Silvered enemies. | Treasure, Shop |
| Garlic Wreath | Rare | An enemy that hits you gets −25% healing received for 2 turns (a weaker Silvered). | Treasure, Chest |
| Hunter's Crossbow (weapon) | Epic | +30 ATK, +10% crit rate; your crits Silver the target. | Treasure |
| Hunter's Longcoat (armor, body) | Epic | +60 max HP, +8% crit rate; a crit cleanses one debuff from you. | Treasure |
| Rosary of Vigil | Epic | Your crits have a 35% chance to Silver the target; the party: +5% crit rate for each Silvered enemy (up to +15%). | Treasure |
| Moonstone Pendant | Rare | Your low-HP effects start at 60% HP instead of 50% (every "under 50% HP" item, Wolf Form, Undying Hunger; B5 `health_low_at`). | Treasure, Shop |
| Full Moon Charm | Epic | +15% crit rate while under 50% HP (B5). | Treasure |
| Scalpel Kit | Common | +15% Bleed chance (B6). | Treasure, Shop, Chest |
| Blood Jar | Rare | +5% Bleed chance; when a Bleed you applied ticks, heal 10% of the tick. | Treasure, Shop |
| Barbed Lancet (weapon) | Rare | +25 ATK, +5% Bleed chance; your Bleeds last 1 turn longer. | Treasure |
| Tourniquet | Rare | +5% Bleed chance; when a Bleeding enemy hits you, heal 5% of your max HP. | Treasure, Chest |
| Clotted Phial | Rare | +5% Bleed chance; your Bleeds can stack 2 more times. | Treasure, Shop |
| Surgeon's Apron (armor, body) | Epic | +60 max HP, +5% Bleed chance; each Bleed tick you cause heals the lowest-HP ally 10% of the tick. | Treasure |
| Crimson Thread | Epic | +5% Bleed chance; Bleed damage you deal +30%. | Treasure |
| Bloodletting Bowl | Epic | +5% Bleed chance; when a Bleeding enemy dies, its Bleed stacks spread to a random other enemy (K4). | Treasure |
| Burst Vein | Legendary | +5% Bleed chance; your crits on a Bleeding enemy detonate its Bleed (every remaining tick at once, like the Pyromancer's Detonate); the party heals 30% of that damage. | Boss |
| Hemophilia | Legendary | +5% Bleed chance; enemies you Bleed take +15% damage from every source. | Boss |
| Crimson Poultice | Common | Give +10% healing. | Treasure, Shop, Chest |
| Pool Chalice | Rare | The first time each ally drops under 50% HP in a battle (`Event.Ally.Health.Low`, B5), heal them 10% of your max HP. | Treasure, Shop |
| Vein Tap | Rare | Each time you pay HP: +15% healing you give for 2 turns (stacks twice). | Treasure, Shop |
| Martyr's Vial | Rare | Your heals +1% for every 3% of your own max HP missing (up to +30%; stacks with Martyr's Grace). | Treasure, Chest |
| Transfusion Kit | Epic | Your single-target heals also heal the lowest-HP other ally 40% as much. | Treasure |
| Sanguine Ward (armor, head) | Epic | +40 max HP; at battle start, every ally gets a Ward of 8% of their max HP. | Treasure |
| Crimson Accord | Legendary | Your heals are 20% stronger on allies under 50% HP; once per turn, a heal that brings an ally back above 50% gives the party +15% ATK for 2 turns. | Boss |
| Silver Bolt Case | Rare | +5% crit rate; your first hit in each battle is a crit. | Treasure, Shop |
| Blood Moon Amulet | Epic | While under 50% HP (B5): +10% damage dealt and +10% healing received. | Treasure |
| Crimson Eclipse | Epic | At battle start, pay 10% of your max HP (an HP cost, B1: it fills a Bloodbinder's ult bar and Bloodstone) and gain +20% ATK for 3 turns. | Treasure |
| Moonfang Charm | Common | +15% toughness damage. | Treasure, Shop, Chest |
| Rending Claws (weapon) | Rare | +25 ATK; your follow-ups deal +20% toughness damage. | Treasure |
| Pack Sigil | Rare | When you break an enemy, your next follow-up hits twice. | Treasure, Shop |
| Silverbane Pelt (armor, body) | Rare | +60 max HP; take 10% less damage while under 50% HP (B5). | Treasure, Chest |
| Lunar Fury | Epic | Your follow-ups deal +30% damage while under 50% HP (B5). | Treasure |
| Alpha's Mark | Legendary | Your follow-ups +25% damage; each follow-up has a 30% chance to also strike a second random enemy (K4). | Boss |
| Crimson Signet | Rare | +6% lifesteal; your lifesteal is doubled on a crit. | Treasure, Shop |
| Nightcloak (armor, body) | Epic | +60 max HP, +5% lifesteal; +15% more lifesteal while under 50% HP (B5). | Treasure |
| Velvet Fangs | Epic | +8% lifesteal; lifesteal past full HP becomes a Ward, up to 15% of your max HP. | Treasure |
| Night's Embrace | Legendary | +10% lifesteal; once per battle, when you would die (`Event.Unit.Dying`, K5), survive at 1 HP, heal 30% of your max HP over 2 turns and double your lifesteal for those 2 turns. | Boss |
| Stake of Dawn | Legendary | Your crits have a 50% chance to Silver the target (K3 `trigger_chance`); +60% crit damage against Silvered targets; a crit that kills gives a One More (at most once per turn). | Boss |

The counter items of the Duelist draft (Riposte Ring, Duelist's Cloak) are dropped with it; Fencer's Glove and Twin
Blades stay for the follow-ups the Werewolf (Claw), the Ranger and item-power's procs already make (D14). The
last nine are the Hunter's: crit stats, Focus for any holder, Silvered sources and payoffs. Silvered sources besides
the Hunter: Hunter's Crossbow (every crit), and each payoff item carries its own chance on its holder's crits (K3
`trigger_chance`), higher with rarity: Holy Water Vial 25%, Rosary of Vigil 35%, Stake of Dawn 50% (user, 2026-11-26:
a Silvered payoff must work without the character). Garlic Wreath applies its own weaker status, which does not count as Silvered. The Lifebinder's three items move with it
(D15) and three blood items replace them at the same rarities and pools (Blood Bandage, Bloodstone, Heart of the Red Moon;
the user's OK 2026-11-26); Moonstone Pendant and Full Moon Charm were drafted for the Werewolf (D20) and made generic (D26). Rarities of the 23: Common 6,
Rare 6, Epic 7, Legendary 4.

**More items (user, 2026-11-26, D24):** Blood Moon gets **30 more items**, designed and approved 10 at a time, to even out who
they serve (before: Vlad 6, Hunter 9, Bloodbinder 3, Werewolf 4, Bloodletter 0) and lean Rare/Epic like the Descent Pack:
batch 1 the Bloodletter's 10 (approved 2026-11-26, in the table above), batch 2 the Bloodbinder 7, the Hunter 1 and 2
pack-wide (approved 2026-11-26), batch 3 the Werewolf 6 and Vlad 4 (approved 2026-11-26); the 30 are Common 3, Rare 12, Epic 10, Legendary 5. After all three batches:
53 items (Common 9, Rare 18, Epic 17, Legendary 9), each character about 10.

**No single-character items (user, 2026-11-26, D26):** every item must pay off in any party; it may favour a character.
Wolf Form and Blood Pool items were rewritten around low HP (B5, which any holder's item switches on) and healing; every
lifesteal payoff also gives lifesteal (B7, D27). Lifesteal givers by rarity: Common Leech Tooth; Rare Blood Chalice, Crimson
Signet; Epic Heartseeker Fang, Nightcloak, Velvet Fangs; Legendary Heart of the Red Moon (party), Night's Embrace.

**Bleed rule (user, 2026-11-26, D25), for every Bleed item in any pack:** an item whose effect needs a Bleeding enemy also
adds a small Bleed chance (+5%, B6), so any mix of Bleed items builds toward a working Bleed; pure sources add more (Scalpel
Kit +15%). Every Bleed item carries `Item.Fit.Bleed` (beside `Item.Fit.Dot`) so the bots build around it. Stake of Dawn's One More is guarded "once per turn" (a flag status cleared at turn end) on
top of the chain cap, so a crit kill chain cannot make endless turns; confirm in the build that One More from a trigger
works like Persona's (logged `"extra": true`), else it is an action advance of 100% instead (the user's call then).

### 2.6 The pack

`infra/economy/card_economy.json` gains `bloodmoon-pack` ("Blood Moon Pack"), `setIds` ["bloodmoon"], the Descent
Pack's price, card count (5), odds, pity and first-pack guarantees as placeholders (5c tunes both packs). The set holds
every rarity the pack can give (after the three item batches: Common 9, Rare 18, Epic 17, Legendary 9, Mythic 5: the five
characters are Mythic like every character card), so the openability rule passes. 58 cards (D24); dust values are the shared rates.

Presentation (the user's folders; new files only, on the user's go-ahead):
- `CardPackLook` for the pack in `card_style.tres`'s pack list (a crimson foil, a game-icons glyph) — an edit to an
  existing file, shown `old → new`.
- Cube looks for the five characters: a design round with a live preview and the user's gate (spec `cube-style`
  round 4 process: faces, one combined detail each, a floor effect), then 4K portraits by `build_card_portraits.tscn`.
  **Approved 2026-11-26 (the design round ran first, before the build; PR #95 and this one).** The shapes are committed as
  `presentation/demo/style/attachments/bm_*.tres` (36 files); the build adds each look to the main registry once its
  character exists (a look for a unit not in content fails the validator, `style_look_unknown_unit`), wired as below. Sockets:
  T = Top, F = Front, C = Center, L / R = Left / Right, B = Back. Effects were previewed with recoloured existing ones; each
  character gets its own (cube-style rule), keeping the previewed look.

  | Character | Body colour (`display_color`) | Attachments | Floor effect |
  |---|---|---|---|
  | Vlad (Vampire) | pale (0.93, 0.9, 0.9) | `bm_vampire_cloak` C, `bm_vampire_collar` T, `bm_vampire_hair` T, `bm_vampire_peak` F, `bm_face_vampire_a` F, `bm_vampire_cravat` F | a black cloud (previewed: `void_smoke`, colour (0.04, 0.02, 0.03), embers black) |
  | Vampire Hunter | slate (0.24, 0.27, 0.36) | `bm_hunter_coat` C, `bm_hunter_tricorne` T, `bm_face_hunter_d` F, `bm_hunter_bandolier` F, `bm_hunter_hip_flask` L, `bm_hunter_crossbow` R offset (-0.14, -0.04, 0) | none (user, 2026-11-26) |
  | Bloodbinder | pale grey (0.8, 0.79, 0.82) | `bm_bb_hood` C, `bm_bb_robe` C, `bm_face_bb_a` F, `bm_bb_crystal` L offset (0.24, 0.05, 0) and R offset (-0.24, 0.05, 0), both bobbing (BOB, 0.45 /s, 0.06) | dark red smoke (previewed: `void_smoke`, colour (0.45, 0, 0.05), embers black) |
  | Werewolf | grey (0.45, 0.43, 0.42) | `bm_ww_ears_grey` T, `bm_ww_mane_grey` C, `bm_ww_snout_grey` F, `bm_ww_eyes_gold` F, `bm_ww_tail_grey` B (`bm_ww_claws` removed from both forms, user 2026-11-27) | none |
  | Werewolf, rage form (Wolf Form, P1) | black (0.12, 0.1, 0.1) by a colour override, **roughness 1** (a glossy black top reads pale under the top light) | `bm_ww_ears_black` T, `bm_ww_mane_black` C, `bm_ww_snout_black` F, `bm_ww_eyes_red` F, `bm_ww_tail_black` B | none |
  | Bloodletter | pale grey (0.68, 0.66, 0.66) | `bm_bl_scalp` T, `bm_bl_cage` T, `bm_bl_coat` C, `bm_bl_goggles` F, `bm_bl_vials` C, `bm_bl_mouth_stitched` F | one combined effect: a red floor glow and red orbs (previewed: `golden_glow` + `wisp_motes`, colour (0.85, 0.02, 0.06) / (0.9, 0.05, 0.1); a look holds one effect) |
  | Lifebinder (moves to Descent, 2.3b) | sage (0.45, 0.78, 0.58) | `bm_lifebinder_crown` T, `bm_face_lifebinder_a` F, `bm_lifebinder_staff` R offset (-0.14, -0.1, 0) | one combined effect: a green floor glow and green orbs |

  No effect may carry particles the effect's colour does not reach (the user turned down white motes from `holy_ground` and
  blue embers from `void_smoke`'s default `ember_color`).
- **The Bloodbinder's ULT bar** (D29): the battle HUD's party window shows its ULT bar filling from the Pool's sources too; its ULT
  button reads AUTO and cannot be pressed (the ult casts itself at 100%). A live presentation demo first (user, 2026-11-26).
- **P1, state looks (presentation hook, the Werewolf's wolf form, D21):** a look that replaces a unit's own look while the
  unit carries a tag (the Wolf Form status, or `State.Health.Low` for the Werewolf), swapped by `UnitAnimator.restyle()`
  when the tag comes or goes, with a short transform effect (approved 2026-11-26 in a live demo: the cube squashes to
  (1.1, 0.8, 1.1) over 0.16 s while a small burst plays, red going into rage and pale going back, its sparks kept close
  (previewed: `explosion` at size 0.7 on an anchor scaled 0.55), and a light screen shake; the look swaps while it is squashed,
  then it springs to (0.92, 1.18, 0.92) and settles with a back-ease over 0.22 s; no smoke; played once per change, never on
  a loop) (the field's shape is settled in the build: a
  `StyleRegistry.state_looks` list or a `UnitLook` field). Presentation only (cube-style's "state looks" item, never in
  a hash or upload); a replay or a headless run loads no look.
- Known bug found in the demo (fix in the build): an `FxShakeLayer` still running when the window closes raises "Trying
  to assign invalid previously freed instance" (`fx_shake_layer.gd` `ended` / `update`), so its target must be checked.
- Animations from the default set; sounds from the bank by the audio pass's rules. Built 2026-11-27 (the user asked Claude to pick):
  each ult its own new signature sound from Pixel Combat (CC BY): Night Feast `ult.night_feast` (Bats Flying), Dawnbreak
  `ult.dawnbreak` (Flare Nova), Moonfall Frenzy `ult.moonfall_frenzy` (Flying Blades), Crimson Letting `ult.crimson_letting`
  (Thousand Needles), Crimson Communion `ult.crimson_communion` (Shimmering Winds); Night Feast plays its own copy of `crush`
  (`bm_night_feast.tres`). Vlad and the Bloodbinder keep the shared `void_smoke` floor effect, recoloured (user, 2026-11-27).
- Class pick: the five join the turntable when owned; one new preset per character in `party_presets.tres` (an edit).

### 2.7 Bots

- Role tags as in 2.2-2.4c; fit and grant tags on the 23 items (`bot-play` 2.3; HP-cost payoff items as a new
  `Item.Fit.HpCost` beside their own fits, without `Item.Fit.Survival` (user, 2026-11-27, D31: Bloodstone and Crimson Eclipse
  are ATK buffs; Survival would send them to the frailest), worth `hp_cost_other_percent` (25%) on a class with no HP-cost move;
  Wolf Form items as `Item.Fit.FollowUp`, lifesteal items as `Item.Fit.Lifesteal` (new, D27, gathered on one holder like Bleed), Bleed items as `Item.Fit.Bleed` (new, D25) + `Item.Fit.Dot`
  (the chance stacks per holder, so `LootScorer` gathers Bleed items on one carrier: the Bloodletter, the Vampire once it has
  Hemorrhage, or whoever holds the most Bleed already; bot-play's CARRY mode for that tag), crit items as `Item.Fit.Damage` + a
  new `Item.Fit.Crit`, which `LootScorer` weighs up for a unit whose base crit rate is above the default 5% (the Hunter,
  the Ranger) or that holds Focus (built: `crit_holder_percent` 150% of its weight, `crit_holder_abilities`, and CARRY stacking
  in the smart profile; 13 items carry it); Silvered sources and payoffs as `Item.Fit.Damage`). Hunter's Focus grants
  `Item.Grants.Damage`.
- Silvered and Focus need nothing from `AutoPolicy` beyond today's damage scoring; Stake is scored as a damage skill.
- `AutoPolicy` and the smart controller learn HP costs: an HP-cost move is scored like an SP move, refused while it
  would leave the caster under `danger_hp_x100` (25% max HP by default, a policy option) unless the move's lifesteal on
  the expected damage would bring it back above; the Vampire then falls back to Bite, the Bloodbinder to Blood Bolt. The
  Bloodbinder's HP-cost heals go through `AutoPolicy._heal` with HP as the cost (spec `auto-support`), and Blood Rite counts
  as a party buff. Meters and Wolf Form need nothing from the bots (they fire on their own).

### 2.8 As built (sync 2026-11-27, approved by the user)

**Tuned in the balance gate** (the numbers live in content; first proposals in the tables above): Vlad 1000 max HP and 20%
innate lifesteal; the Bloodbinder 950 max HP and 10%; the Werewolf 1050, the Bloodletter 900, the Hunter 850 (crit 10 / 60);
Blood Rite +12% party lifesteal; Transfusion heals 25 / 31 / 37% of the **target's** max HP (not the Bloodbinder's); Crimson
Communion heals 20 / 26 / 32% and cleanses fully; Leeching Wounds heals 20% of the tick.

**Behaviour that differs from the tables:**
- Items: Siphon and Burst Vein heal a fixed share per ally (12.5% and 7.5% each, so 50% and 30% in a party of four);
  Bloodletting Bowl spreads on any kill; Rosary of Vigil gives +5% party crit rate per crit on a Silvered enemy (up to +15%);
  Martyr's Vial has no cap; a Ward is a shield (`shield` attribute, absorbed first by the damage ExecCalc; Coagulate, Sanguine
  Ward, Velvet Fangs); Hunter's Longcoat cleanses every debuff; Alpha's Mark's second strike is 50% ATK; Moonstone Pendant
  overrides the low-HP line; Night's Embrace keeps its own once-per-battle flag; Stake of Dawn marks its crit turn.
- Moves: Dawnbreak has no "Focus counts double"; Pounce's speed-up comes on any break; Silvered is not limited to enemies;
  Moonfall Frenzy and Lunar Rampage claw through RANDOM rows (below), not K4 targeting.
- Level rows: Pack Instinct is `broken_dmg` +15; Clotting is always on (+10 / +20% healing received); Last Drop is a shield
  when an ally drops under 50% HP (`Event.Ally.Health.Low`), not a death save; Blood Frenzy heals 12% on a kill instead of
  refunding the HP cost; Exsanguinate applies a fresh Bleed instead of spreading a stack.

**Kernel pieces beyond 2.1** (system code in `combat/`, each off unless content uses it): `BattleRules`
(`combat/battle_rules.gd`, one per content root: the low and critical lines, `bleed_effect`, `lifesteal_effect`, `bleed_stacks`
(a stack count, raw like `max_stacks`), `overheal_effect`); `ExecutionRow.Targets.RANDOM` (one draw per row among the targets
that are up; none in field mode); `BattleAbility.Targeting.LOWEST_ALLY` (no draw, ties to the lowest slot);
`BattleAbility.subject_query` (a trigger fires only when the event's subject matches); a `State.OneMore` grant queues a One
More; the Bleed cap (`bleed_stacks` + the source's `bleed_stacks`; at the cap a Bleed refreshes every Bleed's turns instead of
adding a stack); lifesteal past full HP becomes a shield (`overheal_shield`, counted from what the heal really restores,
the lifesteal calc's `amount_for`); a hit's damage includes what a shield soaked; `ExecCalcDetonate` (a Bleed's remaining
ticks at once, `Hit.Detonate`); `Event.Attack.FollowUp` carries `primary` and `targets`; the health states add and remove
only the battle's own tag reference; a meter that is turned down is not queued again in the same drain, and meters wait out a
death-save window.

**Presentation:** P1 is `StyleRegistry.state_looks` (a list of `StateLook`: unit id, tags, look, the transform's colours,
burst, shake and timings), read by `UnitAnimator.watch_state_looks` from its battle unit's tags (`Status.WolfForm` or
`State.WolfForm`), wired by the room view at battle start and undone at its end. Four ult cast cues (`Cue.Fx.Ult.Nightfeast`,
`Dawnbreak`, `Moonfallfrenzy`, `Crimsonletting`) with their own signatures, the Bloodletter's `fx.blood_glow`, by
`game/tools/build_vfx_bloodmoon.tscn`; the pack's `CardPackLook` (crimson foil, the `moon-bats` glyph) and set mark.

**Bots:** `AutoPolicy` refuses an HP-cost move under `Options.danger_hp_x100` unless the lifesteal on its damage estimate
(damage rows only, capped at each target's HP) brings it back; a heal's cost is its SP and HP cost, each as a share of its
pool; a RANDOM row is scored once over its pool.

## 3. Data contracts

No new C# records: the catalog rows, the pack type and the card events use the existing shapes (`CardCatalogFile`,
`PackTypeRequest` / seed file, `PackPurchased`, `PackOpened`, ...). The new set id `bloodmoon` is data. Godot fields:
`BattleAbility.meter_attribute`, `meter_threshold`, `meter_threshold_of`; `CostReader` returns `hp`; `AbilityHint`
gains `hpCostX100` (not built yet: the hint shows the HP cost as text); `UnitDefinition.health_states`, and `health_low_at`
as an attribute (B5; the default line is `BattleRules`); the presentation's state looks (P1, 2.8). New attributes in the
`Unit` set (`godot_gas/attributes_draft.cfg`): `bleed_chance`, `lifesteal`, `health_low_at`, `bleed_dmg`, `bleed_stacks`,
`bleed_turns`, `bleed_lifesteal`, `silvered_dmg`, `silvered_crit_dmg`, `follow_up_dmg`, `follow_up_tough`, `shield`,
`overheal_shield`.

## 4. Failure modes

- **Old content and goldens:** B1-B5 are off unless content uses them; the new attribute starts at 0 and is hashed only
  when not 0 (as the state hasher does for optional values; to be confirmed in the build, else the combat goldens are
  re-recorded on purpose with the user's OK and `BattleGoldenTests` rerun).
- **HP cost loops:** a move that would kill its user is refused (B1), so an Auto or script cannot suicide; a refused
  HP move is an ordinary invalid choice (`on_invalid`).
- **Meter loops:** meter heals never fill meters, a check fires at most 3 times, the chain cap holds.
- **Claw loops:** Claw answers actions, never hits, so a follow-up never sets off another Claw; Last Drop fires once per
  battle and never kills the Bloodbinder.
- **Crit loops:** Stake of Dawn's One More fires at most once per turn per holder; Focus is capped at 5 stacks (3 from
  Hunter's Focus), and a crit rate above 100% is wasted, never an error.
- **Pack rules:** the seeder refuses a pack type that fails openability; the e2e card scenario buys and opens a Blood
  Moon pack on the real stack; a duplicate open by request key opens once (scenario 1).
- **Run lock and pools:** Blood Moon items enter a run's pool only when owned, like every card (spec `card-collection`).

## 5. Observability

Existing metrics, no new names: `rpg_packs_bought_total{pack}`, `rpg_packs_opened_total{pack}`,
`rpg_pack_cards_total{pack,rarity}`, `rpg_pack_pity_triggers_total`, `rpg_packs_owned`; the Grafana card panels gain the
second pack's series automatically. The play report adds per-class rows for the five, `hpCostSpent`, `meterFires`,
and for crits `critRate` per class (crits ÷ damaging hits), `focusAtCrit` (the mean stacks a crit spent) and
`silveredHealCut` (healing Silvered took away), `wolfFormActions` and `bleedHealing`. **Not built yet** (2026-11-27): the play
report has none of these fields; the per-class rows come from the existing report, and a LOWEST_ALLY proc is counted under its
own label (`lowest ally`), not K4.

## 6. Test plan

Godot (fixtures for the hooks; content tests for the characters):
- B1: an HP-cost ability lowers HP, is refused at cost ≥ HP, `CostReader` reports it, the hint shows it.
- B2: instant heals, HoT ticks and lifesteal send `Heal.Given` / `Received` / `Ally.Heal.Received` with the restored
  amount; overheal is excluded.
- B3: a meter fills, fires at the threshold, subtracts it, fires at most 3 times per check; meter heals never fill it.
- B3 on the ult charge: a Bloodbinder's ult fires by itself at a full bar, takes the charge off, never counts toward
  `ULTS_PER_TURN`, and the HUD's ULT button shows it as automatic.
- B6: a unit's Bleed chance from several items is one roll per hit at their sum; DoT ticks never roll.
- B7: lifesteal from several sources adds up; one heal per hit with B2 events; DoT ticks and HP costs never heal.
- B5 for items: a holder of a low-HP item is tracked though its class does not set `health_states`.
- B1 events: paying an HP cost sends `Cost.Hp` / `Ally.Cost.Hp` with the amount paid.
- B5: a unit with `health_states` gains and loses `State.Health.Low` / `Critical` as its HP crosses the lines and sends
  each event once per crossing; a unit without it never carries them; every existing golden replays unchanged.
- New goldens `hpcost-seed-*`, `meter-seed-*`, `health-seed-*`, each with a trace and a tampered copy; every existing golden replays.
  Built: `meter-seed-31`, `bleed-seed-37`, `hpcost-seed-41`, `health-seed-43`, `crit-seed-47` (fixture sharpshooter), each with
  a `-tampered-target` copy; `proc-seed-17`'s committed trace was already stale on main and is refreshed (its result unchanged).
- Content: the five characters and 23 items validate; card faces render ("Unknown card" never shows); the catalog is in
  sync (`tools/check_card_catalog.sh`).
- Auto: the Vampire and the Bloodbinder never cast a move they cannot survive; they use their basic when low.
- Bloodbinder: the Pool fills from hits and HP costs, bursts at its threshold, its burst never fills it; Martyr's Grace
  scales; Last Drop saves once. Werewolf: Wolf Form under 50% HP and after Howl, one Claw per action and never from a
  follow-up. Bloodletter: Bleed ticks heal the lowest-HP ally; Siphon detonates and heals.
- Presentation: the Werewolf's look swaps on Wolf Form and back (P1), nothing of it in a hash.
- Hunter (content tests): a hit that does not crit adds 1 Focus, a crit spends all and gets their bonus on that hit,
  DoT ticks add none, the cap holds, Focus survives a dispel; a crit Silvers the target and halves a heal and a drained
  hit's heal on it; Silvered never lands on a party unit; Dawnbreak always crits; Holy Water Vial, Rosary of Vigil and Stake of
  Dawn Silver on a crit at their chances; Stake of Dawn gives at most one One More a turn. A golden `crit-seed-*` with Focus and Silvered (trace + tampered copy).

.NET (Testcontainers, real stack):
- The seeder adds the new catalog rows and pack type; a second seeding changes nothing.
- Buy and open a Blood Moon pack; pity and first-pack guarantees per pack type; openability holds for the new set.
- The existing duplicate-open test runs for both pack types (scenario 1).

e2e: `card_pack_bloodmoon` (`#! cards`): buy, open, own a Vampire, start a run with it, a battle verified by the real
worker.

## 7. Decisions, open questions, what stays out

**Decisions (user, 2026-11-22):**
- D1. The Vampire heals from the damage it deals and pays HP for its moves.
- D2. (Moved with the Lifebinder, D15.) The new support makes follow-up attacks each time a set amount of healing has been done (Honkai style).
- D3. A third character; **the Duelist is not approved** (user, 2026-11-22). Decided 2026-11-26: the Vampire Hunter (D8).
- D4. (Now five, D19.) Three characters in the new pack; each fits a new playstyle and today's teams.
- D5. (Now 28, D20.) The set holds **24 cards**: 3 characters and 21 items (the final list in 2.5, D14).
- D6. (Moved with the Lifebinder, D15.) The Lifebinder's meter fills from **all healing the party receives**.
- D7. Names kept: Vampire, Lifebinder, Blood Moon.

**Decisions (user, 2026-11-26; closes Q1 and Q2):**
- D8. The third character is a crit-focused **Vampire Hunter** (no class is built on crits yet).
- D9. Its loop is **Focus build-up**: hits that don't crit build Focus, a crit spends it. Its tie to the pack is
  **Silvered** anti-heal on its crits (enemies only); no mechanical tie to the Vampire.
- D10. Damage: Physical bolts plus a Fire flask (Holy Water).
- D11. Focus is a stacking status (pure GAS stacking effects, no new hook), not dispellable; not the B4 meter.
- D12. Silvered: −50% healing received (`heal_taken`) for 2 turns.
- D13. Holy water and a cross are fine on the Vampire Hunter's look (an exception to cube-style's no-religious-symbols
  rule, for this character only).
- D14. Riposte Ring and Duelist's Cloak are dropped; Fencer's Glove and Twin Blades stay; 9 new crit and Silvered items
  (2.5). Every Silvered payoff item also Silvers on its holder's crits (Holy Water Vial 25%, Rosary of Vigil 35%,
  Stake of Dawn 50%), so it works without the Hunter (user, 2026-11-26).

**Decisions (user, 2026-11-26, the roster):**
- D15. The **Lifebinder moves to the Descent Pack** unchanged (design, playstyle, its three items, its approved look), in
  its own quick slice after this one (roadmap 5j2); its nature theme fits neither Blood Moon nor its playstyle.
- D16. The pack's support is the **Bloodbinder** (2.3): HP-cost heals and buffs, party lifesteal, the Blood Pool (B3 stays
  in this slice for it; B1 sends cost events). Its three replacement items are approved.
- D17. A fourth character, the **Werewolf** (2.4b): break and follow-ups, Wolf Form under 50% HP; B5 is added for it and
  the Vampire's Undying Hunger. Kit approved as drafted.
- D18. A fifth character, the **Bloodletter**, a DoT and support hybrid (2.4c; kit approved 2026-11-26).
- D19. Five characters in the pack (the Descent Pack has five, six with the Lifebinder).
- D20. 28 cards: five characters and 23 items (the 21 with the Lifebinder's three swapped for blood items, plus Moonstone
  Pendant and Full Moon Charm for the Werewolf).
- D21. The Werewolf shows an **alternate form** while in Wolf Form (presentation hook P1, 2.6); visual demos for the
  Bloodbinder, the Werewolf and the Bloodletter run before the build, like the first three.
- D22. Leveling unlocks a passive that keeps the Werewolf in Wolf Form all the time (Eternal Moon, level 40; Alpha moves
  to 35 in place of Pack Instinct II). (Moonstone Pendant and Full Moon Charm were made generic later, D26.)
- D23. Names: the Hemomancer is the **Bloodbinder** (`demo.character.bloodbinder`); the Vampire is shown as **Vlad** (its id
  stays `demo.character.vampire`). All five looks and the Werewolf's transform are approved (2.6).
- D24. 30 more Blood Moon items in three batches of 10 (2.5); the pack ends at 58 cards. Batch 1 (the Bloodletter's 10,
  Exsanguinator renamed Burst Vein), batch 2 (the Bloodbinder 7, the Hunter 1, 2 pack-wide) and batch 3 (the Werewolf 6, Vlad 4) approved 2026-11-26: 53 items, 58 cards.
- D25. The Bleed rule: every Bleed payoff also adds +5% Bleed chance (hook B6, one stacking attribute and one roll per hit)
  and every Bleed item carries `Item.Fit.Bleed`.
- D26. No item works for only one character: Silverbane Pelt, Lunar Fury, Alpha's Mark, Moonstone Pendant, Full Moon Charm,
  Pool Chalice and Crimson Accord read low HP (B5, which an item switches on for its holder) or follow-ups and heals instead
  of Wolf Form or the Blood Pool. Batch 3 approved with them. The Lifebinder's Verdant Heart gets the same fix in its slice.
- D27. Lifesteal is one stacking stat (B7); every lifesteal item gives some (Rare, Epic and Legendary givers included), and
  lifesteal items carry `Item.Fit.Lifesteal`.

- D28. The pack-shop openability rule stays as built (a card rate for every rarity the pack can give, an eligible card for
  some rarity with odds); the set's completeness is the catalog's and the validator's job (user, 2026-11-26, found in the
  build's review).
- D29. The Bloodbinder's Blood Pool **is its ult bar** (user, 2026-11-26): HP the party loses fills its ult charge on top of the
  normal charge, and Crimson Communion casts itself at 100%; Sanguine Surge is folded into the ult; no `meter` attribute (B4
  dropped) and no extra HUD bar. The Lifebinder gets the same treatment in its slice.

**Decisions (user, 2026-11-27, in the build):**
- D30. The Reflection (`demo.enemy.reflection`) gets the bosses' overtime clock (turn 50, `enrage.tres` and `exhaustion.tres`):
  a party with lifesteal against its own mirror stalled to the turn limit (seed 991827).
- D31. HP-cost payoff items carry `Item.Fit.HpCost` without `Item.Fit.Survival` (2.7); Burst Vein and Crimson Signet carry
  `Item.Fit.Crit` too.
- D32. Every build difference in 2.8 is approved; the Werewolf wears no claws in either form.

**Open questions:** none for the design. Numbers are first proposals, tuned in the build's
playtest and 5c.

**Stays out:** pack odds and prices (5c), more packs, analytics, new events for the new characters (class choices in
events can come with 5c or a later event pass).

## 8. Measurements

To be filled by the build: per-class win rates for the five, `hpCostSpent`, `meterFires`, pairs with lift.

**Measured 2026-11-27** (the smart gate, `game/dev/balance_seeds.json`, 600 seeds, party size 4, after the review fixes and
the bot changes): **346 of 600 won (57.67%)**; main before this slice 296 (49.33%); the first build of this slice 337
(56.17%); the old roster alone, on the first 100 seeds, 40%. Per class (wins / runs):

| Class | Won | Class | Won |
|---|---|---|---|
| Bloodbinder | 111/141 (79%) | Ranger | 86/151 (57%) |
| Cleric | 105/141 (74%) | Werewolf | 86/152 (57%) |
| Bard | 92/146 (63%) | Shatterweaver | 77/145 (53%) |
| Vlad | 88/148 (59%) | Vampire Hunter | 88/167 (53%) |
| Warrior | 82/140 (59%) | Cryomancer | 81/158 (51%) |
| Bloodletter | 94/161 (58%) | Pyromancer | 73/144 (51%) |
| Bulwark | 89/155 (57%) | Arcanist | 71/145 (49%) |
| Plaguewright | 93/163 (57%) | Ember Knight | 68/143 (48%) |

The Bloodbinder is the strongest class (a healer, like the Cleric); left for 5c. One violation: a turn limit on seed 211944
(floor 9, `demo.encounter.familiars`): a lone Pyromancer against the Bound Demon (`Drain.Fire`) can only feed the drain, so
Auto guards to the cap, main's open drain stalemate on a regular encounter (no overtime clock there); not a hook of this
slice. Fixed later by roadmap 5j3 `overtime-all` (user, 2026-11-27: every enemy gets an overtime clock). The chain cap was hit 433 times in 61514 battles (as before this slice: the counter and Fire items); the run hash
averages 1.7 ms (max 18 ms, budget 3 ms). `hpCostSpent`, `meterFires` and pair lift are not in the report yet (section 5).
