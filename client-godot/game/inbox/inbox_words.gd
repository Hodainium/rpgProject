## Spec player-inbox I6, 3.8: how a main-menu prompt reads. The server stores ids and amounts only; the words come from here and
## from content. A prompt names the challenge completed, the character it is for
## (read-optimization RS24), whether it is weekly, and the reward: nothing else (no "verified",
## no summary of the battle, no "Boss defeated"). Pure: no node, no server, never in a hash.
class_name InboxWords
extends RefCounted

const BOSS_PREFIX: String = "boss/"
const WEEKLY_HEADLINE: String = "WEEKLY COMPLETED!"
## Spec daily-challenges DC8: a daily challenge's prompt (its cycle key is a UTC day).
const DAILY_HEADLINE: String = "DAILY COMPLETED!"
const HEADLINE: String = "CHALLENGE COMPLETED!"
const DEFEAT: String = "Defeat %s"
const TIER: String = "%s · Tier %s"
## Spec read-optimization RS24: a reward paid per character: the challenge, then the character ("Defeat The Lich with Vlad").
const WITH: String = "%s with %s"
const REWARDED: String = "You were rewarded"
const ROMAN: Array[String] = ["", "I", "II", "III", "IV", "V", "VI", "VII", "VIII", "IX", "X"]


## "WEEKLY COMPLETED!" for a weekly challenge (its cycle key is an ISO week), "DAILY COMPLETED!" for a daily one (a day), else
## "CHALLENGE COMPLETED!".
static func headline(prompt: Dictionary, words: Dictionary = {}) -> String:
	if bool(prompt.get("weekly", false)):
		return str(words.get("weekly", WEEKLY_HEADLINE))
	if bool(prompt.get("daily", false)):
		return str(words.get("daily", DAILY_HEADLINE))
	return str(words.get("headline", HEADLINE))


## The challenge's name: a boss's mark `boss/<id>` → "Defeat <the boss's name>"; a 4d challenge or a 4j catalog challenge
## (templates expanded, ChallengeView.name_of: one lookup with the Challenges screen, spec challenges 11.6) → its display name,
## plus " · Tier <roman>" when it has more than one tier; the id itself when content does not know it (a newer server).
## A reward paid to one character names it (its id when content does not know it); an old prompt that adds up a party names none.
static func title(prompt: Dictionary, content: ContentIndex, words: Dictionary = {}) -> String:
	var id := str(prompt.get("challengeId", ""))
	var name := id
	if id.begins_with(BOSS_PREFIX):
		var boss: Variant = content.units.get(StringName(id.substr(BOSS_PREFIX.length()))) if content != null else null
		if boss != null and str(boss.display_name) != "":
			name = str(words.get("defeat", DEFEAT)) % boss.display_name
	elif content != null:
		var challenge: Variant = content.challenges.get(StringName(id))
		if challenge != null and str(challenge.display_name) != "":
			name = challenge.display_name
		else:
			name = ChallengeView.name_of(content, id)
	var character: Variant = prompt.get("characterId")
	if character != null and str(character) != "":
		name = str(words.get("with", WITH)) % [name, character_name(str(character), content)]
	var tier: Variant = prompt.get("tier")
	var count: Variant = prompt.get("tierCount")
	if tier != null and count != null and int(count) > 1:
		name = str(words.get("tier", TIER)) % [name, roman(int(tier))]
	return name


## The character's display name; its id when content does not know it (a newer server) or there is no content.
static func character_name(id: String, content: ContentIndex) -> String:
	var character: Variant = content.units.get(StringName(id)) if content != null else null
	return str(character.display_name) if character != null and str(character.display_name) != "" else id


## 1..10 as Roman numerals ("III"); other numbers as digits.
static func roman(value: int) -> String:
	return ROMAN[value] if value >= 1 and value < ROMAN.size() else str(value)


## The item a notice's content scene shows: {headline, title, gems}. `words` overrides the defaults above (the screen's exports:
## weekly, daily, headline, defeat, with, tier).
static func notice(prompt: Dictionary, content: ContentIndex, words: Dictionary = {}) -> Dictionary:
	return {"id": int(prompt["id"]), "version": int(prompt.get("version", 1)), "headline": headline(prompt, words),
		"title": title(prompt, content, words), "gems": int(prompt.get("gems", 0))}
