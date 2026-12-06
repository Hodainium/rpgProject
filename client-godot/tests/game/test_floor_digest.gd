## Spec game-analytics G15, 6.1: the floor digest is a dependency of the Analytics service, which reads `chapter` and, per room,
## `cell`, `kind`, `encounter` and `event` (FactProjector.Floor). This pins those keys and writes the golden the C#
## `AnalyticsContractTests` parse with the same reading. Fixtures only.
extends TestCase

const GOLDEN_FILE: String = "res://tests/fixtures/golden/game/floor_digest.json"
const PARTY: Array = ["fixture.character.knight", "fixture.character.medic"]


func _run(seed_text: String) -> RunController:
	var run := RunController.new()
	host.add_child(run)
	eq(run.start_run(fixtures(), PARTY, seed_text, &"fixture.run.two_floors"), "", "the run starts")
	return run


func test_the_digest_keeps_the_keys_analytics_reads() -> void:
	var run := _run("7")
	var digest := run.floor_digest()
	eq(digest["floor"], 0, "the floor")
	eq(digest["chapter"], String(run.state.chapter_id), "the chapter, as text")
	var rooms: Array = digest["rooms"]
	eq(rooms.size(), run.state.map.cells.size(), "one entry per room")
	var encounters := 0
	var events := 0
	for room: Dictionary in rooms:
		check(room["cell"] is int, "cell is a whole number (Analytics skips a room whose cell is not)")
		check(room["kind"] is String and room["kind"] != "", "kind is text")
		var content: Dictionary = run.state.map.cells[room["cell"]]["content"]
		if String(content.get("encounter", "")) != "":
			eq(room.get("encounter"), String(content["encounter"]), "a fight names its encounter")
			encounters += 1
		if String(content.get("event", "")) != "":
			eq(room.get("event"), String(content["event"]), "an event room names its event")
			events += 1
	check(encounters > 0, "the floor has fights")
	run.queue_free()


func test_the_digest_matches_its_golden() -> void:
	var run := _run("7")
	var text := WireJson.stringify(run.floor_digest())
	run.queue_free()
	if update_goldens:
		var file := FileAccess.open(GOLDEN_FILE, FileAccess.WRITE)
		file.store_string(text)
		file.close()
	eq(text, FileAccess.get_file_as_string(GOLDEN_FILE),
		"the digest matches its golden (the C# AnalyticsContractTests read the same file)")
