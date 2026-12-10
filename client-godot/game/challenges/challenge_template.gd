## Spec challenges 3.3 (slice 4j): many entries from one pattern, so a new enemy, class or chapter gets its challenges with
## no catalog edit. `source` picks what it expands over; `query` filters by tags (GodotGAS `GameplayTagQuery`, matched on the
## definition's tags as TagMatch does); `exclude_ids` drops single ids. `id_pattern` names each entry from the short names
## ({enemy}, {class}, {chapter}: the id's last segment), and the expansion puts the full id into the criterion:
## {enemy} into `subjects`, {class} into `party_includes`, {chapter} into `chapters`.
@tool
class_name ChallengeTemplate
extends Resource

enum Source { ENEMIES, CLASSES, CHAPTERS, CLASSES_X_CHAPTERS }

@export var source: Source = Source.ENEMIES
@export var query: GameplayTagQuery
@export var exclude_ids: Array[StringName] = []
## e.g. "kills.{enemy}", "weekly.{class}.{chapter}".
@export var id_pattern: String = ""
## e.g. "Defeat {enemy}", "Win through {chapter} with the {class}" (display names).
@export var name_pattern: String = ""
## The pattern entry: tab, cycle, criterion type, tiers, reward rule, group, and any fixed filter.
@export var entry: ChallengeCatalogEntry


## The entries this template makes against `content`, in id order (String).
func expand(content: ContentIndex) -> Array[ChallengeCatalogEntry]:
	var made: Array[ChallengeCatalogEntry] = []
	if entry == null:
		return made
	match source:
		Source.ENEMIES:
			for enemy in _pick(content.units, true):
				made.append(_make({"enemy": enemy}))
		Source.CLASSES:
			for character in _pick(content.characters, false):
				made.append(_make({"class": character}))
		Source.CHAPTERS:
			for chapter in _pick(content.chapters, false):
				made.append(_make({"chapter": chapter}))
		Source.CLASSES_X_CHAPTERS:
			for character in _pick(content.characters, false):
				for chapter in _pick(content.chapters, false):
					made.append(_make({"class": character, "chapter": chapter}))
	made.sort_custom(func(a: ChallengeCatalogEntry, b: ChallengeCatalogEntry) -> bool: return String(a.id) < String(b.id))
	return made


## The definitions of `table` this template takes, sorted by id as String. `enemies_only`: units that are not characters.
func _pick(table: Dictionary, enemies_only: bool) -> Array:
	var picked: Array = []
	for key in table:
		var definition: Resource = table[key]
		if enemies_only and definition is CharacterDefinition:
			continue
		if exclude_ids.has(definition.get("id")):
			continue
		var tags: Variant = definition.get("tags")
		if query != null and not TagMatch.matches(query, tags if tags is Array else []):
			continue
		picked.append(definition)
	picked.sort_custom(func(a: Resource, b: Resource) -> bool: return String(a.get("id")) < String(b.get("id")))
	return picked


func _make(by: Dictionary) -> ChallengeCatalogEntry:
	var made := entry.duplicate(true) as ChallengeCatalogEntry
	var id_text := id_pattern
	var name_text := name_pattern
	for key in by:
		var definition: Resource = by[key]
		var full := String(definition.get("id"))
		id_text = id_text.replace("{%s}" % key, full.get_slice(".", full.get_slice_count(".") - 1))
		var shown: Variant = definition.get("display_name")
		name_text = name_text.replace("{%s}" % key, str(shown) if shown is String and shown != "" else full)
		match key:
			"enemy":
				made.subjects.append(StringName(full))
			"class":
				made.party_includes.append(StringName(full))
			"chapter":
				made.chapters.append(StringName(full))
	made.id = StringName(id_text)
	made.display_name = name_text
	return made
