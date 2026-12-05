# Godot 4.7 (.NET) + GodotGAS Client Rules

GodotGAS v1.1.2 by YulRun (`res://addons/GodotGAS/`, repo `yulrun/godot-gas`) is a pure-GDScript Gameplay
Ability System and the **only** combat implementation. The same project also runs headless as the server's replay
verifier (see "Battle workflow decisions" in the root `CLAUDE.md`), so all combat code must run without rendering.

## 0. Ownership: the user's design work is protected
| Folder | Owner | What lives there |
|---|---|---|
| `combat/` | System (Claude) | Battle kernel (spec `combat-replay-core`): `Battle`, `TurnManager`, `CombatASC`, `BattleAbility`, `ExecutionRow`, gates, recorder, state hasher, replay runner, headless entry `combat/headless/replay_main.tscn`. No balance numbers (safety limits are none: `TURN_LIMIT`, `TriggerQueue.MAX_DEPTH` and `Battle.ULTS_PER_TURN`, 3, the user's choice 2026-11-23 against endless ult loops; `Battle.METER_FIRES_PER_CHECK`, 3, spec second-pack B3, the user's OK 2026-11-26, against a huge refill firing a meter without end). |
| `game/` | System (Claude) | Run layer (spec `game-skeleton`): content types in `defs/`, floor generator, `RunState`, `RunController`, `GameMain` shell (main scene), `ViewGate`, one-time example-set builder `tools/build_demo.tscn`; the UI framework `ui/` (spec `ui-framework`) and the message bus `messages/` (spec `gameplay-messages`). No balance numbers. |
| `game/dev/`, `addons/rpg_dev/` | System (Claude) | Dev tools (spec `dev-tools`): console and its commands, sandbox, validator, templates, room grid ops, seed runner, Play entry scene, dev content (`game/dev/content/`); our editor plugin (dock, room grid, Play buttons). |
| `tests/` (except `fixtures/`) | System (Claude) | In-house test runner `run_tests.tscn`, `TestCase`, system tests in `tests/combat/` and `tests/game/`, fixture builder `tests/tools/`. |
| `content/` | **User** | Abilities, `GameplayEffect` `.tres`, ExecCalcs, characters, cue definitions, balance values. |
| `presentation/` | **User** | Battle scenes, UI, VFX, animation, flare. Listens to `combat/` signals and never changes combat state. |
| `godot_gas/` | **User** (via GodotGAS dashboard) | Tag registry, attribute drafts, generated files. |
| `tests/fixtures/` | System (Claude) | Frozen test-only content for system tests. Never references `content/`. |
| `addons/GodotGAS/` | Vendored | Never edited by anyone; upgrade only by replacing the whole addon. **Approved on-disk patches (2026-10-26, user), each marked "rpgProject patch" in the file:** `effects/gameplay_effect.gd` `overflow_effects` is `Array[Resource]`, not `Array[GameplayEffect]` (Godot 4.7.2 leaks a script at exit that @exports a typed array of its own class); `managers/gameplay_cue_manager.gd` and `utilities/project_settings.gd` reach `EditorInterface` through `Engine.get_singleton` (a bare editor class name fails to parse in export templates, so the cue manager autoload broke every export). **Patches 3 and 4 (2026-11-09, user, spec `vfx-framework`; Unreal's soft cue references and `ShouldSuppressGameplayCues`):** `cues/gameplay_cue_entry.gd` stores its scene as `scene_ref` (a UID or path, `@export_storage`) and keeps `scene` as a getter/setter property over it, so a saved registry loads no cue scene and the dashboard still works (an older registry that stored the scene still loads); `managers/gameplay_cue_manager.gd` loads a cue's scene on first use (`_scene_for`, `preload_cue` for a background load, `has_cue`, `register_cue`, `unregister_cue`) and has `suppress_cues` (execute_cue does nothing, add_persistent_cue returns null), which `FxManager` sets in headless processes so the verifier loads no cue scene and makes no cue node per hit. Patch 4 also stamps each cue node with its tag's registration generation, so a node still playing when its cue is replaced or removed is freed when it finishes instead of re-entering the pool (review fix 2026-11-09, the user's OK). Marked "rpgProject patch" in both files. `test_godotgas_patches` fails when an upgrade brings any of these four back; re-apply the patch then, or drop it once upstream has it. No other addon edits without the user's OK. |

- `godot_gas/` has an `ask` permission rule: every edit there prompts the user. `content/` and `presentation/` no longer do
  (the user removed those two rules, 2026-11-15), so the protocol below is Claude's own discipline there, not a prompt.
  Create files in these folders only when a spec needs them or the user asks, and edit them with minimal `Edit`s.
- **Standing permission for `content/` (user, 2026-11-06):** Claude may create and edit files in `content/` whenever the work
  calls for it (a spec, or exercising a system feature with real content), not only when asked file by file. An existing file
  is still shown in chat as `old → new` first, and after the work Claude lists every path created and every value it picked.
  `presentation/` and `godot_gas/` keep the stricter rule above.
- **Design help on request:** when the user asks Claude to create abilities, effects, rooms, encounters or other content:
  - New files: fine. List every path created, and every value Claude picked (so the user knows what to playtest).
  - Existing files: **always ask first, in chat**, before changing anything, even when the request implies the change.
    Show each value as `old → new` and name the content that uses that file (other abilities, units, encounters).
    Change only what was agreed: no "while I'm here" tweaks, no reformatting, no reordering.
  - Never delete, rename or move a design file without explicit confirmation.
  - Start from a clean git tree so the result is one reviewable diff. Leave it uncommitted for the user to playtest;
    commit as `design:` only when asked.
  - Reason: small tuning changes cause hard-to-find bugs and need extensive playtesting. Never replace a whole file with `Write`, and never
  remove values, functions, nodes or cues you didn't add in this task. **Never change these folders through shell
  commands** (sed, mv, rm, redirection, or scripts): only `Edit`/`Write`, so every change shows as a reviewable diff.
- **Builders only create new files (user, 2026-11-09), with one additive exception:** a builder never re-saves or rewrites an existing design file. The one exception, approved by the user the same day ("change files and their dependent registries in the same stroke"), is the effect registry through `game/tools/registry_patch.gd` (`RegistryPatch.add_missing_effects()`): a text patch that only appends an `ext_resource` line and the new entry to `definitions` / `rule_sets`, never touches or removes an existing line, and prints what it added. It is not for anything else (tag cues, the cue registry and every other existing design file still go through `Edit`). `FxValidator.sync_problems` (in `validate_content.tscn` and `test_vfx_content`) fails when a registry is missing a file, whoever forgot it.
- **Fit pass (spec `bot-play`, the user's one-off OK 2026-11-22):** `game/tools/build_fit_pass.tscn -- --write` adds the
  proposed `Item.Fit.*` / `Item.Grants.*` tags to the `tags` line of existing items and gear in `content/` as a text edit
  (nothing else in a file changes; a dry run without `--write` prints what it would add). Like `build_role_pass --write`,
  each later `--write` run needs the user's OK again.
- **One approved exception:** `game/tools/build_demo.tscn` (spec `game-skeleton` 3.8) writes the example set through
  `ResourceSaver` into `content/demo/` and `presentation/demo/` only, and never overwrites an existing file. Run it
  only with the user's go-ahead. `game/tools/build_animation_sets.tscn` (spec `animation-sets` 3.3) works the same way
  for `presentation/demo/animation_sets/` (the default unit animation set).
- **Second approved builder (spec `vfx-framework`, 2026-11-09, the user's go-ahead):** `game/tools/build_fx_set.tscn` writes the
  proof set of effects and their cue scenes through `ResourceSaver` into `presentation/demo/fx/` and `presentation/demo/cues/`
  only, never overwrites an existing file (`-- --force` rewrites this set's own files and discards tuning). The shader library
  and the framework are system code in `game/fx/`.
- **Third approved builder pair (spec `audio-pass`, 2026-11-15, the user's go-ahead):** `game/tools/build_audio_bank.tscn` creates the
  sound bank's files (new files only, `--force` rewrites its own): `presentation/audio/sfx/bank/*.tres`, `presentation/demo/cues/sfx/`,
  `presentation/demo/fx/sfx_rules.tres` (added to the registry by `RegistryPatch`) and `default_bus_layout.tres`.
  `game/tools/build_audio_pass.tscn [-- --dry-run]` is **the one builder that edits existing design files**, and only as narrow text
  patches: an animation's audio track stream (→ a bank entry) and its `Audio:volume_db` key (→ 0 dB) in `content/demo/animations/`,
  and the `Cue.Sfx.*` tags beside the visual cues in `content/demo/effects/`; each patched animation is reloaded and compared with the
  original (length and every non-audio track, the `execute` keys combat reads) before it is written. Its report goes to
  `../build/audio_pass_report.md`. The WAVs come from `../tools/audio_import.py` (Python + ffmpeg, outside Godot), which writes only
  `presentation/audio/sfx/<pack>/`, the manifest's `measured` fields and `CREDITS.md`'s sound section. The cue registry still changes
  only through `Edit`.
- **Level pass (spec `level-cap`, the user's one-off OK 2026-11-24):** `game/tools/build_level_pass.tscn` creates the level-cap moves,
  effects and SP costs (new files only, `--force` rewrites its own); `-- --apply` adds the level rows and growth bands to the eleven
  character files as a text edit (nothing is written unless every file can be patched) and prints each change `old → new`. Each later `--apply` run needs the user's OK
  again.
- **Approved generators (2026-10-20):** `game/tools/generate_attributes.tscn` (the dashboard's attribute Generate,
  headless) and `game/tools/sync_tags.tscn` write GodotGAS's generated files in `godot_gas/` the way the dashboard
  does. Claude runs them after editing `attributes_draft.cfg` or the tag registry (each edit itself still prompts).
- If system code needs something from a design file (a new signal, field or tag), propose the exact change and say why.
  Don't restructure the file.
- **System tests run only against `tests/fixtures/`**: determinism, tamper detection, turn order, hash stability.
  The user's tuning in `content/` must never be able to fail them. A failing system test means system code changed.
- **Content golden replays** (recorded from real `content/`) are expected to change when the user tunes. When they
  fail, ask whether the change was intentional. If it was, re-record them and suggest `/sync-spec`. Never "fix" content to make them pass.
- **Godot editor:** before editing any `.tscn`/`.tres`, remind the user to Save All in the editor if it might be open.
  Afterwards, tell them to accept Godot's "reload from disk" prompt.

## 1. Language split (decided 2026-10-19)
Rule: **GDScript for anything that touches GodotGAS or is authored in the editor; C# for everything else that gains
from C#.**
- **GDScript (GodotGAS):** all combat: `AbilitySystemComponent` nodes, `GameplayAbility` scripts,
  `GameplayExecutionCalculation` scripts, `GameplayEffect` resources, `GameplayCue`s, the turn manager, and the seeded RNG.
  Also content types (rooms, items, events, loadouts…), the run layer (`game/`: floor generator, run state, run
  controller), dev tools, and **any UI that reads GAS values**, as long as it isn't performance-critical.
- **C# (.NET):** the backend (server, verifier-worker host, outbox relay), `Rpg.Contracts`, `Rpg.Client`, and in
  Godot: server sync (HTTP, retries, quick messages, offline queue), save/load, settings, telemetry, platform services,
  physics/movement (in-room walking, later), pathfinding, procedural meshes and other heavy computation with no GAS
  dependency. UI that never reads GAS values may be either. Never put combat math or RNG in C#, and never re-implement
  run rules in C# (the server verifies runs through headless Godot, like battles).
- **The boundary is coarse and data-only:** C# and GDScript exchange whole records as JSON: `Rpg.Contracts` records for
  server traffic, `Rpg.Client` records for client-local calls that never reach the server (the sign-in and token store,
  `Rpg.Client/Auth/BridgeRecords.cs`, names pinned by `BridgeRecordsTests`; user 2026-12-05) (`WireJson`
  on the GDScript side) through one adapter, never chatty `Call()`/`Get()` glue. Glue loses compile-time checking,
  converts every value through `Variant`, mixes `await` and `Task` badly, and invites determinism bugs (locale
  `ToString`, `Dictionary` order, float math) that show up as false 2002 rejections.
  `rpgDemo.csproj` (`Godot.NET.Sdk/4.7.2`, `net10.0`) references `src/Rpg.Client`; its one C# script is `net/ServerBridge.cs` (spec `server-authority` 3.7), loaded only in server mode, so local mode and the tests never need the assembly. The local
  `Directory.Build.props`/`Directory.Packages.props` deliberately shield it from the repo-root build settings.

## 2. GodotGAS conventions (verified against addon source)
- **Extending GodotGAS (Lyra-style):** subclassing addon classes in `combat/` to make them bespoke to this project is
  allowed (e.g. `CombatASC extends AbilitySystemComponent`, `BattleAbility extends GameplayAbility`). Keep each subclass
  minimal and in GodotGAS's design philosophy: add project concepts, don't reimplement or fight the addon. Never edit
  the addon itself. Where a subclass relies on addon internals (`_`-prefixed members), pin that behaviour with a test.
- **Generated files:** `res://godot_gas/gameplay_tags.gd` and the AttributeSet scripts in `res://godot_gas/attributes/`
  are generated by the GodotGAS editor dashboard from `tag_registry.tres` / `attributes_draft.cfg`. Edit the
  registry/draft, then regenerate (tags: `sync_tags.tscn`; attribute sets: `generate_attributes.tscn`, same text as the
  dashboard's Generate, pinned by `test_attribute_generator`). Never hand-edit the generated output. (Paths are the defaults in
  `addons/GodotGAS/utilities/project_settings.gd` and can be changed under Project Settings → `godot_gas/`.)
- **Tag format:** dot-separated PascalCase segments, any depth (`^([A-Z][a-zA-Z0-9]*)(\.[A-Z][a-zA-Z0-9]*)*$`).
- Use `GameplayTagQuery` resources on abilities and effects. Exported tag fields use `@export_custom(PROPERTY_HINT_NONE, "gas::tag")`.
- `GameplayAbility.try_activate()` is a coroutine returning `bool`. Await it when you need the result.
- Payload path: `TargetData → GameplayEffectContext → GameplayEffectSpec → AbilitySystemComponent`.
- Never assign `AttributeData.base_value`/`current_value` directly during gameplay. Use an instant effect.

## 3. Determinism rules for combat
- **Turn-based durations only:** use `DurationPolicy.TURN_BASED` (`duration_turns`, `period`, `tick_on_turn_start`).
  The battle drives them through `CombatASC.turn_start()` (DoTs/HoTs tick) and `turn_end()` (buffs/debuffs count
  down); never call GodotGAS's `advance_turn()`. Never use `DURATION` or real-time `period` on combat effects; those
  run on `_process(delta)`.
- **Abilities await only the presentation gate:** a `BattleAbility` resolves its execution sequence (read from its
  animation's `execute` keys) and awaits nothing but `battle.gate` between executions. Never `task_wait_delay`,
  `task_play_animation`, timers or signals in combat abilities: in replay that is a runner error (`ContentAwaitedFrame`).
  Animation `execute` keys only release the gate; they never apply effects, change attributes or draw from the RNG.
- **Avoid concurrent activation in combat:** `asc.try_activate_abilities_by_tag()` does not await the abilities
  it starts, so passives triggered by events can interleave. Activate combat abilities one at a time with `await`.
- **Fixed-point ×100, whole numbers only:** designers type values with up to 2 decimals (`150` = 150%, `80.5`); authoring
  fields save them ×100 as whole numbers, once, at edit time. Attributes are GodotGAS `float`s but always hold whole
  hundredths. In ExecCalcs and `pre_attribute_change`, use the `combat/fixed.gd` helpers (integer division truncating
  toward zero) and nothing else: no `roundi`/`floori`/`round` in combat math, and no `pow`/`sqrt`/`exp`/trig, whose last
  digit can differ between Windows and Linux. The only rounding is the edit-time conversion and the `CombatASC` snap.
- **Order matters for instant effects:** aggregation is order-independent only for active, non-periodic modifiers.
  Instant and periodic effects mutate `base_value` in application order.
- **One seeded RNG per battle:** combat draws only from the battle's single `RandomNumberGenerator` instance, seeded with
  the server-issued seed. Never use the global `randf()`/`randi()`/`randomize()`, and never create other RNG instances in combat.
  Percentage rolls use `rng.randi_range(0, 9999) < chance` (chance stored ×100, so 5.25% = `525`); avoid `randf()`, which goes through floats.
  Every roll is part of the replay, so the number and order of rolls must depend only on combat state, never on visuals or timing.
- **Triggered passives go through the trigger queue:** an ability with `trigger_event_tag` never activates inside
  `send_gameplay_event`; `CombatASC` queues it (`Battle.triggers`, FIFO, chain cap 10) and the battle drains the queue
  after battle start, turn start, each action and turn end, awaiting each one. Never activate abilities from signal
  handlers. Triggered abilities are never actions (`action_abilities()` skips them).
- **Field mode (out of battle) is a Battle too:** `Battle.setup_field` builds the party only, tags every unit
  `State.Infield`, and `perform()` / `apply_to_units()` change it through GAS; the run reads HP/MP/ult charge back.
  Map-only spells use an activation query requiring `State.Infield`. Run-level randomness uses only `RunSeeds` streams
  (`floor/<n>/...`), never the battle RNG or global `randi()`.
- **Contract JSON goes through `WireJson.stringify`:** Godot parses every JSON number as a float; `WireJson` writes whole
  numbers as integers so the C# records can read them.
- **Never order `StringName`s by pointer (found 2026-11-15, playtest-fixes B24).** `Array.sort()`, `min()`/`max()` and `a < b` on
  `StringName`s compare their interned pointers, not their text, and the pointer order depends on which names a process created
  first: a windowed client and the headless verifier get different orders. Anything that is hashed, uploaded, compared by the
  verifier or decides play (run and battle state, snapshots, battle conditions, logs, facts, picks) must sort by name:
  `sort_custom(func(a, b) -> bool: return String(a) < String(b))`, or sort `String`s. Dictionary keys of tags and ids are
  `StringName`s, so `dict.keys()` then `sort()` is the usual trap. It shows up as a 2002 (`StateHashMismatch` or
  `ConditionsMismatch`) that replays fine headless and only fails against a real client (a member wearing two pieces hashed
  in either order, rejected at every equip and rolled back). `test_determinism_guard::test_no_pointer_ordered_sorts` fails on a
  plain `.sort()` in `combat/` or `game/` unless the array is typed as strings or numbers or the line says `# sort-ok: <why>`.
  When adding a feature: no new pointer sort, and check a new hashed or uploaded field by running the same actions windowed and
  headless (the B24 repro: a scratch command loading a step request into the game) when in doubt.

## 4. Running tests and replays
- **Headless Godot must always exit:** run it through `../tools/watch.sh` (liveness every 30 s; killed with exit 124
  after 180 s of silence) and pass `--quit-after <frames>`. The `Watchdog` autoload quits a headless run whose main
  scene script failed to load (exit 70), that gets no `Watchdog.beat()` for `--idle-limit` seconds (default 180, exit
  124), or that makes no progress for 30 s after a script or engine error (exit 71, the errors printed); call
  `Watchdog.beat(label)` in any new long-running tool loop. **No error passes silently:** tests, play reports,
  `seed_report` and `dev_run` fail on any script or engine error (`ScriptErrorLog`; `push_error` is allowed). Script errors once left headless scenes idling
  (9 minutes in 2026-10-19, six report shards in 2026-10-26). Game goldens live in `tests/fixtures/golden/game/`.
- **Parallel by default:** the suite runs as `../tools/godot_tests.sh` (shards by test, default 8); reports shard
  with `game/tools/play_sharded.sh`; independent jobs start together and are waited on.
- **Exported builds** (spec `playable-demo` 3.12): `../tools/export.sh player|dev|full` → `../build/demo|dev|full/`.
  Templates take no scene or `--path` on the command line and ignore `--script`; the dev and full builds open a scene
  through the user arg `--scene`: `../build/dev/rpgDemo.console.exe --headless --quit-after 100000 -- --scene
  res://game/tools/dev_run.tscn --script <file> --out <json>`. The suite inside the full build:
  `../tools/godot_tests.sh --build ../build/full/rpgDemo.console.exe`; a test that reads project source starts with
  `if skip_in_export(): return`, a test that starts a child Godot builds its arguments with `scene_args(scene, args)`.
  The player build is checked from outside with `../tools/release_check.sh <shots> [player|dev]`. A new `class_name`
  or `preload` from shipped code into `game/dev/` or `game/tools/` fails `test_export_keeps_what_runs`: ship the file
  or drop the reference.
- **System tests:** `godot --headless --path client-godot res://tests/run_tests.tscn` (add `-- --filter <text>` to
  narrow). They run as a **scene**, not with `--script`: GodotGAS needs its `GameplayCueManager` autoload, which
  `--script` mode doesn't load. A test file that fails to compile counts as a failure, and so does any script or
  engine error during a test (`ScriptErrorLog`; a test that causes one on purpose calls `expect_error("text")`).
  `push_error()` is deliberate logging and never fails a test.
- **Goldens:** regenerate only on purpose with `-- --update-goldens --filter test_golden`, then rerun the C# tests
  (`BattleGoldenTests` cross-checks the same files).
- **Tag checkpoint:** `res://game/tools/sync_tags.tscn` checks every `gas::tag` field under `res://content/` plus the
  code's system tags against the registry, and regenerates `gameplay_tags.gd` with GodotGAS's own generator. It writes
  the registry only with `-- --add-missing` (adds the missing tags) or `-- --remove Tag,Tag` / `-- --remove-unused` (removes exactly those tags, and refuses any that the code or content still uses). Run it after adding or retiring content or tags.
- **Attribute checkpoint:** `res://game/tools/generate_attributes.tscn [-- --check] [--set Unit]` regenerates each
  AttributeSet script from `attributes_draft.cfg`; `--check` writes nothing and exits 1 while one is out of date.
  After a GodotGAS upgrade, Generate once in the dashboard and copy draft + output into
  `tests/fixtures/attribute_generator/` so the test pins the new builder.
- **Fixtures:** `res://tests/tools/build_fixtures.tscn` rebuilds `tests/fixtures/`; rerun only when fixtures must change.
- **Replay one battle:** `godot --headless --path client-godot res://combat/headless/replay_main.tscn -- --in req.json
  --out result.json [--content-root res://content/]`; exit code 0 Verified, 2 Rejected (2002), 3 Malformed (a request it refuses: a Rejected result with the reason `MalformedRequest`), 1 runner error.
- **Verify one run step** (spec `run-verify`): `godot --headless --path client-godot res://game/verify/step_main.tscn -- --in step.json
  --out verdict.json [--content-root res://content/]` (a `StepRequest` in, a `StepVerdict` out; the same exit codes). The server's verifier
  worker runs it per step; `tests/game/test_step_runner.gd` builds steps from the committed runs the way the server cuts them.
- **Find where a battle diverges** (spec `atomic-battles`; the log has no per-action hashes): `trace_main.tscn -- --in
  req.json --out trace.json --lines [--content-root ...]` writes the hash and canonical lines after every action;
  `trace_main.tscn -- --diff a.json b.json` prints the first divergent action and the differing lines (exit 0 match,
  3 diverged). The client side comes from the console's `trace on` (`user://traces/`).
- After adding or renaming a `class_name` script, run `godot --headless --path client-godot --import` once so the
  global class cache is current.
- **Godot 4.7.2 GDScript quirks hit here:** inside a class, its own enum `Side` and `BattleUnit.Side` count as different
  types (pass enums as `int`); building, sorting and reading arrays in one static function corrupted entries (see
  `ExecutionReader`); a static method Callable from a static function passed bad arguments to `sort_custom` (use a lambda).

## 5. Dev tools (spec `dev-tools`): how Claude uses and extends them
- **Every tool works without a window.** Each editor button has a console command running the same code (`create`,
  `grid`, `play`, `validate`), checked by `test_tool_parity` in `tests/game/test_dev_console.gd`. A new tool or
  button must ship with its command (add it to that test).
- **Play the game headless** with the script runner: one console command per line in a text file, then
  `godot --headless --path client-godot --quit-after 100000 res://game/tools/dev_run.tscn -- --script <file>
  --out <state.json> [--content-root res://tests/fixtures/] [--commands <folder>] [--manual]`. Battles run on auto
  unless `--manual` (then `act`). Exit 0 ok, 2 a command failed or raised a script or engine error (named; the JSON
  has the command's `"errors"`), 1 tool error. `--window --shots <dir>` (no
  `--headless`) lets `shot <name>` save screenshots.
- **Add a command:** copy `game/dev/commands/_template.gd` (one file, found automatically; give it a test). For a
  one-off check, write it in the scratchpad and pass `--commands <folder>`: it is copied to `user://dev_commands/` and
  leaves nothing in the repo. Commands change units through GAS (effects, items) and the run through `RunController`
  (cheats: its `dev_*` methods, or `run.dev_log()` first). If a command needs a hook the run layer lacks, add a small
  method to system code, never to content.
- **Never point `create`, `grid ... save` or the dock at `res://content/` on Claude's own initiative.** Test on
  `user://` copies or fixtures; the user's files change only through `Edit`/`Write` and their permission prompt.
- **Play whole runs headless** (spec `playable-demo`): `res://game/tools/seed_report.tscn -- --play [--policy chaos]
  [--check] --count 200 --out <report.json>` (large `--quit-after`). Auto plays `RunPlayer`'s policy; chaos plays
  bad and illegal moves on its own seeded stream, checks invariants and replays every battle; failing battles are saved
  next to the report for `replay_main` / `trace_main --diff`. Exit 3 on a stopped run, a violation or a script or
  engine error (the report's `"errors"`, per seed).
  Balance on the gold standard first, alone: `game/tools/play_sharded.sh 12 <out.json> 1 300 --policy smart
  --party-size 4 --check` (12 parallel shards, merged exactly; about 45 s instead of 4 min). Other policies only
  after it is on target.
- **Check content:** `res://game/tools/validate_content.tscn` (exit 3 on content errors) and the `test_content_valid`
  content test. Seed statistics: `res://game/tools/seed_report.tscn -- --count 1000 --floor 0`.
- Rebuild generated dev and test data only on purpose: `game/tools/build_dev_content.tscn` (dev effects and stat items),
  `tests/tools/build_broken_fixtures.tscn` (validator fixtures).


## 6. UI (spec `ui-framework`): how screens are added
- **The UI is data:** `presentation/demo/ui/ui_policy.tres` (a `UIPolicy`) names the layout, the screens (pushed onto
  layer stacks `UI.Layer.Game/GameMenu/Menu/Modal` by `UI.State.*` tag queries), the HUD panels (plugged into
  `UIExtensionPoint` slots `UI.Slot.*`), the Esc screens and the confirm dialog. Framework code is `game/ui/` (system).
- **A new screen or panel = a scene whose root extends `UIScreen` + one entry in the policy.** Never wire screens in
  `GameMain` or from another screen's code. A menu inside a menu is a `UIPushButton` (scene and layer set in the
  inspector) or `ctx.ui.push(layer, scene, payload)`; Back is Esc, `UIBackButton` or `ctx.ui.back()`.
- Screens read the game through `ctx` (`ctx.main`, `ctx.run`, `ctx.state`), connect to the run with
  `ctx.on_run(self, "signal", callable)` (rebinds on each new run), and change it only through `RunController`.
- Repeated rows are `UIList` + an entry scene with `set_item(item, ctx)`; looks (colors, sizes, rarity) are theme type
  variations in `ui/ui_theme.tres`, and screen texts are `@export`s, not literals in code.
- Check it: `test_ui` (framework, built in code), `test_demo_ui_policy` and `validate_content.tscn` (`UIPolicyCheck`),
  window runs driven with the console's `ui press <name or text> [n]` / `ui back` / `ui`.
- **Events reach screens as gameplay messages** (spec `gameplay-messages`, Lyra's message router): a screen listens
  with `GameplayMessages.listen(channel, callback, GameplayMessageRouter.Match.EXACT or PARTIAL, payload type, self)`
  (the listener leaves with the screen) and reads `VerbMessage` / `NotificationMessage` fields. Spec `ui-feedback`:
  nothing writes a line at the bottom of the screen. A refused action is `ctx.main.refuse(text, who, UIRefusal.for_...(...))`
  (`Message.Ui.Refused` with `data.target`: the refused sound, and the screen that owns that widget flashes it with
  `UIFlash.listen(self, resolve)`; never play the Refused sound yourself); a rare, important problem is
  `ctx.main.show_problem(text)` (a one-button dialog); `ctx.main.show_message(text)` (`Message.Notification`) only reaches
  the dev log and listeners, never the screen. An ability's on-screen name is
  `AbilityName.of(ability)` (GodotGAS `ability_name` when set, else the scene file's name), never its tag. Messages are for things that happen;
  panels that redraw state stay on the run's signals. A kill feed or toast stack is a listener + a policy entry.
  Listeners never change run or battle state; the battle kernel never broadcasts (`BattleMessages` bridges the
  battles `GameMain` shows). New channels are `Message.*` tags (`sync_tags`); `messages on` logs them.
- **Spec ff7-ui: build from the shared parts** (`specs/ff7-ui.md` 2.12). Look comes from `ui_theme.tres` (FF7 windows
  are `UIWindowStyle`); a new toast is a rule in a `UIToastSet` (`run_toasts.tres`, `battle_feed.tres`), never code; a
  battle panel extends `UIBattlePanel`; a menu screen inherits `menu_frame.tscn` (Back top left, description window
  on top, characters at the bottom) and reuses `list_entry`, `member_row`, `map_cell`, `description_window`; hover
  previews, click selects. Esc reaches HUD panels with pages (`handles_back`). Console: `tab on|off` holds Tab.


## 7. Effects (spec `vfx-framework`): how an effect is added
- **An effect is data:** an `FxDefinition` `.tres` (exposed parameters + layers) listed in `presentation/demo/fx/fx_registry.tres`;
  play it with `FxManager.play(&"fx.id", FxAnchor.control(card) / .node3d(n) / .unit("P1") / .on_stage(stage, mesh) / .screen(),
  {color = ...})`. Layers bind their properties to parameters (`FxBinding`) or animate over time (`FxCurveTrack`). A new layer
  kind is one small script extending `FxLayer` (override `build`, `apply`, `start`, `update`, `stop`, `ended`); a new look is a
  shader in `game/fx/shaders/` with a documented header (`// @uniform name text`, checked by `test_fx`).
- **From GodotGAS:** an `FxCueNotify` scene (set `fx`, `bindings`) registered under a `Cue.*` tag in `godot_gas/cue_registry.tres`,
  then any effect lists that tag in `application_cue_tags` / `persistent_cue_tags` / `periodic_cue_tags` / `removal_cue_tags`, and an ability lists it in `BattleAbility.cast_cue_tags` (executed on its caster when it activates; plain GAS cue tags, never in a log or hash).
  From a screen: an `FxListener` (message channel → effect) or `FxManager.play` directly. Hybrid card screens put an `FxStage`
  in the screen and anchor with `FxAnchor.on_stage`.
- **Presentation only:** never touch combat or run state, never draw from a run or battle RNG (the sound layer has its own),
  `combat/` never names an FX class (checked by `test_combat_never_references_the_effects_system`). Headless `FxManager.enabled`
  is false and `play` is inert.
- **Look at it:** console `fx list | params <id> | play <id> key=value | check | stats | quality`; `game/tools/fx_smoke.tscn`
  (headless, every effect at every tier); the window gallery `res://game/dev/fx_gallery.tscn -- --play fx.a,fx.b --shots <dir>` (also opened by the inspector's "Preview in the FX gallery" button on an `FxDefinition`)
  (one contact-sheet PNG per effect: take the pictures to `H:\claudeOutShots\<date> <topic>\`); a windowed `dev_run` needs
  `--local` (it then ignores the Settings' server and writes no Continue save: without it a window run can write
  `user://saves/local/run.json`).
