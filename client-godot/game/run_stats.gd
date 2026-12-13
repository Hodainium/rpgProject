## Spec daily-challenges 3.2, 3.3 (slice 4l): the run stats, Lyra's player stat tags with a count (ALyraPlayerState::AddStatTagStack).
## RunController.add_stat bumps them where the run layer already tallies the same thing; the step runner reports each replayed
## action's deltas in the StepVerdict (`stats`), and the Challenges service counts them for the `stat` criterion. Never hashed,
## never in a snapshot, never in the log. ALL is the one list the challenge catalog's check reads (a stat subject must be in it).
class_name RunStats
extends RefCounted

## Keys gained (a golden key counts 1).
const KEYS_FOUND: StringName = &"Stat.Keys.Found"
## A key spent on a locked room or chest, a golden key opening a door included.
const KEYS_USED: StringName = &"Stat.Keys.Used"
## Coins gained (battle, chest, event, sale).
const COINS_GAINED: StringName = &"Stat.Coins.Gained"
## Coins paid (shop, event, chest).
const COINS_SPENT: StringName = &"Stat.Coins.Spent"
## A shop purchase, keys and gear included.
const SHOP_BOUGHT: StringName = &"Stat.Shop.Bought"
## An item taken, bought or given, food included; never keys or gear.
const ITEMS_OBTAINED: StringName = &"Stat.Items.Obtained"
## A gear piece taken, bought or given.
const GEAR_OBTAINED: StringName = &"Stat.Gear.Obtained"
## A challenge room's last wave won.
const CHALLENGE_ROOMS_CLEARED: StringName = &"Stat.Rooms.ChallengeCleared"
## An armory entered.
const ARMORIES_VISITED: StringName = &"Stat.Rooms.ArmoryVisited"
## A battle won.
const BATTLES_WON: StringName = &"Stat.Battles.Won"
## A battle won with no party member dying in it (a member already dead when it began does not count).
const BATTLES_FLAWLESS: StringName = &"Stat.Battles.Flawless"
## Every enemy that died in a battle, won or lost: the battle's Kills summed (DC3), as the replay's facts count them.
const ENEMIES_DEFEATED: StringName = &"Stat.Enemies.Defeated"
## One per boss fight won (the Mother Heart's two hearts are one).
const BOSSES_DEFEATED: StringName = &"Stat.Bosses.Defeated"
## A chest opened.
const CHESTS_OPENED: StringName = &"Stat.Chests.Opened"
## An event room entered.
const EVENTS_ENTERED: StringName = &"Stat.Events.Entered"
## The stairs taken (a next_floor action).
const FLOORS_DESCENDED: StringName = &"Stat.Floors.Descended"
## Levels gained by the party, all members summed.
const LEVELS_GAINED: StringName = &"Stat.Levels.Gained"
## A level skill learned.
const SKILLS_LEARNED: StringName = &"Stat.Skills.Learned"
## An enemy's weakness broken by the party.
const BREAKS: StringName = &"Stat.Battle.Breaks"
## A party member's One More turn.
const ONE_MORES: StringName = &"Stat.Battle.OneMores"
## A party member's ultimate, interrupts included.
const ULTIMATES: StringName = &"Stat.Battle.Ultimates"

const ALL: Array[StringName] = [
	KEYS_FOUND, KEYS_USED, COINS_GAINED, COINS_SPENT, SHOP_BOUGHT, ITEMS_OBTAINED, GEAR_OBTAINED, CHALLENGE_ROOMS_CLEARED,
	ARMORIES_VISITED, BATTLES_WON, BATTLES_FLAWLESS, ENEMIES_DEFEATED, BOSSES_DEFEATED, CHESTS_OPENED, EVENTS_ENTERED,
	FLOORS_DESCENDED, LEVELS_GAINED, SKILLS_LEARNED, BREAKS, ONE_MORES, ULTIMATES,
]


## What `after` added to `before` (both stat -> count), only the stats that grew: the step runner's per-action deltas.
static func delta(before: Dictionary, after: Dictionary) -> Dictionary:
	var result := {}
	for stat in after:
		var added := int(after[stat]) - int(before.get(stat, 0))
		if added > 0:
			result[String(stat)] = added
	return result


## The verdict's `stats`: the server's `StatFact(Seq, Stat, Count)` list from seq -> {stat: count}, by seq, then stat as String
## (never a StringName sort: its order is the pointer's, the B24 rule).
static func facts(by_seq: Dictionary) -> Array:
	var seqs: Array[int] = []
	for seq in by_seq:
		seqs.append(int(seq))
	seqs.sort()
	var result: Array = []
	for seq in seqs:
		var stats: Array[String] = []
		for stat in by_seq[seq]:
			stats.append(String(stat))
		stats.sort()
		for stat in stats:
			result.append({"seq": seq, "stat": stat, "count": int(by_seq[seq][stat])})
	return result
