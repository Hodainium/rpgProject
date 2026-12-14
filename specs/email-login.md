# Spec: email-login (slice 7a): sign in with an email, shown as Steve#86B49B

Status: **❌ Withdrawn by the user 2026-12-14, after it was built and reviewed, before any PR** (section W). The design
below is kept as it was approved (2026-12-14), as the record of what was considered. Slice 7a, right after 7 `live-dashboard`.

## W. Withdrawn (user, 2026-12-14)

**Decision: players keep signing in with their unique, public username** (or their email: `loginWithEmailAllowed` stays on),
and the username stays the name shown everywhere. The accepted risk: anyone who sees a username knows half of that player's
login. It is mitigated by Keycloak's brute-force protection (`bruteForceProtected: true` in both realms), as on platforms
that show login names publicly. Usernames are unique and cannot be changed (`editUsernameAllowed: false`), so no tag is needed.

**What happened.** The slice below was built in full on a local branch: the Keycloak extension `rpg-name-tags`, the realm
changes, the migration tool, the copies in Economy and Analytics, the dashboard, the game's save key. It went through
`code-review` (three rounds) and `security-review`, with every suite passing. Before the PR, the user asked whether a
senior engineer would accept custom code in the identity provider. The answer was no, for a cosmetic tag:
- Three of the extension's four extension points are internal Keycloak SPIs (Keycloak warns at every start,
  KC-SERVICES0047): every Keycloak upgrade becomes a Java rebuild and retest, and may break.
- Our code runs in every sign-in. Review round 2 found that it opened a second database connection per sign-in, a
  pool-exhaustion risk under load. That is exactly the class of risk a reviewer objects to in an identity provider.
- It adds a Java toolchain and a second build to the stack.

**Alternatives weighed the same day, and why each was dropped:**
| Option | Why not |
|---|---|
| Economy assigns the tag (a unique index on its `accounts`) | Economy must not own identity; it only keeps copies of the token's name. |
| A new Profile service owns handles and tags | The textbook answer, but a whole service, database and fact stream for a tag only the staff dashboard shows. The step to take once players see or type each other's names (a friends list, chat, search). |
| A tag derived from the account id, with no owner (8-12 hex of SHA-256) | Stateless and simple, but never guaranteed unique: a bounded-length function of a 128-bit id must collide (pigeonhole), and adding inputs (the name) does not change the odds. |
| Display names plus the GUID to tell same-named players apart | Sound, but it leads back to where the project already was: unique usernames already tell every player apart. |

**Why going back is enough here:** the game shows no player names (Q2); names appear only on the staff dashboard, where the
account id is always at hand. The private-login goal of 7a is a later slice, worth doing once names reach other players. It
would come with a Profile service (option 2 above), not with code inside Keycloak.

**Lessons recorded:** test a design against "keep the identity provider stock" before building on internal SPIs; ask
early who actually sees the thing being designed (here only staff); prefer the option that adds no state when the
benefit is cosmetic.

**Where the build is:** archive commit `f93082c` on the local branch `feat/email-login` (never pushed, never to be
merged). The local stack was restored the same day: Keycloak recreated without the extension, the `rpg-test` realm
re-imported from its file, the extension's two tables dropped from Keycloak's database. None of the slice's migrations had
reached the local Economy, Analytics or Challenges databases.

## 0. Decisions

What exists (surveyed 2026-12-14):
- Keycloak 26.8.2 on its own Postgres (`infra/docker-compose.yml`, `KC_DB: postgres`); `KeycloakFixture` (API tests) runs
  the same image on its default dev database and maps the theme folder in. Realms `rpg` and `rpg-test`
  (`infra/keycloak/realms/*.json`): `registrationEmailAsUsername` **false**, `loginWithEmailAllowed` true,
  `duplicateEmailsAllowed` false, `verifyEmail` true, `editUsernameAllowed` false; the declarative user profile has
  `username` (3-20 characters, `^[A-Za-z0-9._-]+$`) and `email` (required); the registration flow "registration with
  password" (page form → user creation → password → recaptcha → terms). The CSS-only login theme `rpg` (spec
  `keycloak-theme`) styles whatever fields the profile shows. **No Keycloak extension (provider JAR) exists yet.**
- **The name everywhere is `preferred_username`, which is also the login name.** `PlayerAuth` reads it into
  `Player.Name` (`src/Rpg.Hosting/Auth/PlayerAuth.cs`). From there: Runs' `players.display_name` (`RunStore`), the
  run-start call's `RunStartCheckRequest.DisplayName` → Economy's `accounts.display_name` (`RunLocks`, filled only while
  empty), the account session start (`CardStore.StartSessionAsync`, the token's name first) → `PlayerSessionStarted.DisplayName`
  on `economy.facts` → Analytics' `players (player_id, display_name, name_at)` → `DisplayName` on the feed, leaderboards
  and flags (spec `live-dashboard` L10, L17).
- **The hex tag today** (L10): `#` + the first 6 hex digits, upper case, of SHA-256 of the account id as lower-case text
  (`#86B49B`), computed only in the browser (`web-dashboard/src/lib/playerTag.ts`). Not unique, not owned by anyone.
- **The game never shows the player's name.** It uses the username for one thing: the folder of the local server-mode save
  (`ServerLink.player`, `user://saves/<username>/`), from `TokenSet.Username` (`OidcClient` reads `preferred_username`)
  and the `TokenStore` file.
- `TestAccounts` (`src/Rpg.Client.Testing`) creates `rpg-test` users by username through the admin API and signs them in
  by password grant.
- Prometheus scrapes Keycloak's management port (`keycloak:9000`, spec `player-auth` 5).

| # | Decision | Proposed | Why |
|---|---|---|---|
| E1 | How players sign in | **Email and password only.** Both realms set `registrationEmailAsUsername: true`: the register page asks for email, display name, password; the sign-in page asks for email and password. Keycloak keeps the email as the account's `username` internally. | The login name stops being public (roadmap 7a). |
| E2 | The display name | **A required user-profile attribute `display_name`** on the register page, label "Display name" (the term everywhere, user 2026-12-14; not "nickname"). Rules: **3 to 20 characters**; letters (any script, `\p{L}`), digits, space, `.`, `_`, `-`; no `#` (it separates the tag), no leading or trailing space, no two spaces in a row. **Not unique.** View: admin, user; edit: admin, user (Keycloak shows a field at registration only when the user can edit it, Q1). | 3-20 and `._-` keep every current username valid as a display name (E10). Not unique: the tag tells players apart (E4). |
| E3 | Into the token | Two user-attribute protocol mappers on `rpg-game` and `rpg-dashboard` in both realms: `display_name` → claim **`display_name`**, `name_tag` → claim **`name_tag`** (both strings), in the access and ID tokens. **`PlayerAuth` resolves `Player(Id, Name, Tag)` from `sub`, `display_name`, `name_tag`, and never reads `preferred_username`** (now an email); missing claims give `""` and null. `OidcClient`'s `TokenSet` gains `DisplayName` and `NameTag`. | Every service gets the whole public identity from the token it already validates: no call, no lookup, no computing. The email must not reach Runs, Economy, Kafka facts, Analytics or the logs. |
| E4 | The tag (user, 2026-12-14) | **The hex tag of the account id, made unique per display name:** the upper-case hex of SHA-256 of the user id (lower-case text, as L10), **the shortest prefix of at least 6 characters that no other account in the realm with the same name key holds.** Name key: trimmed, NFKC, lower-case with `Locale.ROOT` (`Steve`, `steve` and full-width `Ｓｔｅｖｅ` are one name). Nearly every player gets 6 characters (`Steve#86B49B`); a player whose first 6 match another Steve's gets 7 or more (`Steve#86B49B1`). Shown with `#` by each UI; stored and sent without it. | Keeps the tag the dashboard already shows, derived from the id so most tags are known before they are assigned; uniqueness is checked once, by the service that knows every account's name. |
| E5 | Who assigns it (user, 2026-12-14) | **Auth: a Keycloak extension `rpg-name-tags`**, a provider JAR built from `infra/keycloak/extensions/rpg-name-tags/` (Java 21, Maven). It owns a table in Keycloak's own database and writes the user attribute `name_tag` (read-only to users and admins in the profile; only the extension writes it), which E3 maps into the token. **No .NET service assigns, extends or computes a tag**; Economy and Analytics keep a copy for display, as they do the name. | The tag is public identity, which belongs to the identity owner. Stock Keycloak cannot hash or check other accounts' names; its supported extension points (SPI) can, without forking it. An outside service writing back through the admin API would need a privileged account and a call at sign-in, and the first token would lack the tag. |
| E6 | When a tag is assigned or changed | (a) **Registration**: a form action `rpg-name-tag` after "registration user creation" assigns it in the same request. (b) **Display name change** (account console, admin console): an event listener on the user's `UPDATE_PROFILE` event and the admin `UPDATE` of a user re-checks under the new name key; the tag stays the same unless it clashes there, then it grows. (c) **Any account without a tag** at sign-in (migrated accounts, users an admin made, a failed (a) or (b)): the same listener on `LOGIN` assigns one **(verify that an attribute written on `LOGIN` is in that sign-in's token; else the first refresh carries it)**. (d) **User deleted**: the row is deleted. **A tag never changes otherwise:** a later Steve with the same 6 characters gets the longer tag; the earlier one keeps his. | Every path that creates or renames an account is covered; (c) heals whatever slipped through. First come keeps the short tag, so a player's shown tag is stable. |
| E7 | Uniqueness under concurrency | The extension's table `RPG_NAME_TAG (USER_ID varchar(36) PK, REALM_ID varchar(36), NAME_KEY varchar(255), TAG varchar(64))` with **`UNIQUE (REALM_ID, NAME_KEY, TAG)`**, created by its Liquibase changelog through Keycloak's `JpaEntityProvider` SPI (portable: Postgres on the stack, the dev database in the tests). **No lookup decides: the insert does.** Each try is **its own short transaction** (`KeycloakModelUtils.runJobInTransaction`): insert (or, on a rename, update) the row with the 6-character prefix through JPA and flush; the database checks the index as part of that write, atomically. A unique violation (taken earlier, or at that same moment) rolls back only that try, and the next try uses the next length, up to 64. A read first ("which lengths are taken for this key?") may pick the starting length, as an optimisation only. Then it writes the `name_tag` attribute. A failure (the database unreachable) leaves no tag, logged and counted, healed at the next sign-in (E6 c). | The index decides, not a check-then-write. Its own transaction keeps a violation from poisoning Keycloak's registration transaction. Collisions are so rare that the loop almost never runs twice. |
| E8 | A user created then rolled back | If registration fails after the allocator committed, a row is left for a user id that does not exist; it only blocks its own prefix under its own name. The extension's startup and `tools/keycloak_email_login.sh` delete rows whose user does not exist. | A rare, bounded leftover, cleaned without a scheduler. |
| E9 | What the services do with it | **They copy, never decide.** Runs stores the display name in `players.display_name` as now. Economy keeps the token's display name **and tag** on `accounts` (new column `name_tag`, overwritten from the token at each session start, as the name is) and publishes both on `PlayerSessionStarted`. Analytics stores both on `players` (newest by occurrence time, together, L17) and answers `NameTag` beside `DisplayName`. The dashboard shows the answer; `playerTag.ts` is removed. Separate fields everywhere, never a joined string. | The existing name path (L17) carries one more field. The browser's own hash could disagree with auth for a lengthened tag. |
| E10 | Existing accounts | **`tools/keycloak_email_login.sh [--apply] [realm ...]`**, dry run by default, idempotent, through the admin API: for every user that is not a service account, (1) no `display_name` → set it to the current username; (2) has an email and the username is not the email → set the username to the email; (3) purge orphan tag rows (E8) through the extension's admin resource. Prints each change; lists users without an email (they keep signing in with their old username, which Keycloak still accepts). Their tags come at their next sign-in (E6 c) and are, almost always, the 6 characters the dashboard already showed them with. | Current players keep their name (as display name) and their tag, and move to email login. No account is deleted (unlike a full reimport). |
| E11 | No display name at all | An account without a `display_name` at sign-in (made by an admin by hand) gets **"Player"** as its display name from the extension (E6 c), then a tag as usual. | Every account shown anywhere has a name (roadmap 7a: "accounts with no name get a default one"). |
| E12 | The game's local save | Keyed by the **account id (`sub`)**: `user://saves/<sub>/`. On the first sign-in after the update an existing `user://saves/<old username>/` is moved there once (the old username comes from the stored token file). Debug test accounts keep their name keys. | The username becomes the email: an email in a folder name, and every player's save would seem to vanish. The id never changes. |
| E13 | Test realm and `TestAccounts` | `rpg-test` gets the same settings, mappers, flow step and extension. `TestAccounts` creates a test name `alice` as email `alice@rpg-test.invalid` with `display_name` `alice`, and signs in with that email; the tag arrives at the first sign-in (E6 c). `.invalid` never routes (RFC 2606). | Tests run the login shape players use. |
| E14 | Building and shipping the JAR | `tools/keycloak_extension.sh build` builds it in the `maven:3.9-eclipse-temurin-21` image (no local JDK) into `infra/keycloak/providers/rpg-name-tags.jar` (git-ignored, a build output); `tools/dev_stack.sh` builds it when it is missing or older than its sources. Compose mounts `./keycloak/providers:/opt/keycloak/providers:ro`; `start-dev` picks up providers at start. `KeycloakFixture` maps the same JAR and fails with "run tools/keycloak_extension.sh build" when it is missing. Keycloak's version is pinned in the `pom.xml` to the image's (26.8.2); a test checks the two match. | No local Java toolchain; one pinned version, so a Keycloak upgrade is a deliberate change that reruns the extension's tests. |

Out of scope (section 7): an in-game rename screen (Q1), showing names in the game (Q2), profanity or reserved-name filtering (Q3), a
friends list or player search, email change flows, social logins.

**Alternatives considered for the tag** (2026-12-14): Discord-style random numbers assigned by the same extension (`#0042`;
easier to say, but the tag would no longer follow from the id, and the dashboard's existing tags would all change; worth
it once players must type a tag, for a friends list or search); a 6-character hex tag computed anywhere with no owner (not
unique: about 1 in 30,000 pairs of same-named players clash); the shortest unique prefix computed by Analytics when it
answers (unique, but Analytics would own public identity and the game could not know its own full tag). Discord itself
moved in 2023 from `Name#1234` to unique handles (first come, first served under one unique index, in the service that
owns users) plus free display names, because a number is hard to remember when adding friends.

## 1. Purpose & enterprise mapping

Players sign in with their email; the name others see is a display name they choose, plus a tag that tells same-named players
apart. Login identity (private: the email) and public identity (display name + tag) are split, both owned by the identity
provider; the email never leaves Keycloak, and every service reads the public identity from the token it already validates.

Components used: **Keycloak** (realm settings, the user profile, two protocol mappers, one registration flow step, and the
`rpg-name-tags` extension: a form action, an event listener, a JPA entity with its changelog, an admin resource),
**`Rpg.Hosting`** (`PlayerAuth` reads the two claims), **`Rpg.EconomyApi` / `Rpg.Economy`** (one copied column, one fact
field), **Kafka `economy.facts`** (one additive field on an existing fact), **`Rpg.Analytics`** (one column, one field on
three read DTOs), **`Rpg.GameServerApi`** (stores the display name instead of the username; no new endpoint), **`Rpg.Client`**
(the claims, the token file), **Godot** (the save key), **`web-dashboard`** (the cell). No new .NET service, topic, queue or
Redis key.

## 2. Sequence flow

**Register**
1. Game → system browser → Keycloak register page (themed): email, display name, password. The user profile validates the
   display name (E2).
2. Keycloak's registration flow creates the user; the form action `rpg-name-tag` runs next: name key from the display name,
   SHA-256 hex of the user id, the 6-character prefix inserted into `RPG_NAME_TAG` in its own transaction (a unique
   violation → 7 characters, and so on, E7), then the user attribute `name_tag`. The verify mail goes out as now.
3. Keycloak → loopback → `Rpg.Client`: the access token carries `sub`, `preferred_username` (= email, ignored), `display_name`,
   `name_tag`. `TokenStore` keeps `Subject`, `DisplayName`, `NameTag`; `ServerLink.player` = `sub` (E12).

**Every sign-in**
4. Keycloak `LOGIN` event → the listener: a tag under the current name key → nothing; else assign or re-check it (E6 c,
   E11).
5. Game → `POST /api/v1/economy/account/session` (Runs proxies to Economy as today). `PlayerAuth` → `Player(sub, display_name,
   name_tag)`.
6. Economy, in the transaction that holds the account lock (existing): copy name and tag onto `accounts`, bump the session,
   write `PlayerSessionStarted(Session, DisplayName, NameTag)` to its outbox; commit.
7. Economy's relay → `economy.facts` → Analytics upserts `players(player_id, display_name, name_tag, name_at)`, the newest
   by occurrence time (L17, both fields together).
8. Dashboard → Analytics read API → `DisplayName` + `NameTag` → `Steve#86B49B`.

**Rename** (account console or admin console): `UPDATE_PROFILE` / admin `UPDATE` → the listener re-keys the row (the same
tag unless it clashes under the new name) and updates `name_tag`; the next token carries both, the next session start
carries them to Analytics.

**Run start**: unchanged; Runs stores `player.Name` (now the display name) and passes it on the run-start call.

**Migration (once per environment)**: build the JAR, restart Keycloak (the extension's changelog creates its table),
`tools/keycloak_reimport.sh --settings` for the realm settings, the mappers and the registration flow step **(verify what
`--settings` and `--add-missing` cover; the new tool applies whatever they don't through the admin API)**, then
`tools/keycloak_email_login.sh --apply` (E10).

## 3. Data contracts

`src/Rpg.Contracts`:

```csharp
// Facts/EconomyFacts.cs: additive in v1 (omitted when null, BACKWARD compatible; PlayerSessionStarted.v1.json regenerated).
// DisplayName now holds the display name; NameTag the tag without '#', upper-case hex, 6 to 64 characters.
public sealed record PlayerSessionStarted(long Session,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DisplayName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NameTag = null);

// Analytics/Analytics.cs: each gains `string? NameTag = null` after DisplayName (null while Analytics has none).
public sealed record LeaderboardEntry(..., string? DisplayName = null, string? NameTag = null);
public sealed record FeedItem(..., string? DisplayName, ..., string? NameTag = null);
public sealed record ReviewFlagRow(..., string? DisplayName = null, string? NameTag = null);
```

`AccountSessionResponse` is **unchanged**: the game reads its own display name and tag from its token.
`RunStartCheckRequest.DisplayName`: unchanged; documented as the display name.

`Rpg.Hosting`: `public sealed record Player(Guid Id, string Name, string? Tag);` with `PlayerAuth.DisplayNameClaim =
"display_name"`, `NameTagClaim = "name_tag"`; `UsernameClaim` removed. `Rpg.Client`: `TokenSet` gains `DisplayName`, `NameTag`;
`StoredToken.Username` becomes `DisplayName` + `NameTag` (an old file's `username` is read once, for the E12 move).

Keycloak, both realm files:
```jsonc
"registrationEmailAsUsername": true,
// user profile: the username attribute's rules dropped (it is the email now); added:
{ "name": "display_name", "displayName": "Display name", "required": { "roles": ["user"] },
  "validations": { "length": { "min": 3, "max": 20 },
                   "pattern": { "pattern": "^(?! )(?!.*  )[\\p{L}0-9._ -]+(?<! )$",
                                "error-message": "Use 3 to 20 letters, digits, spaces, '.', '_' or '-'." } },
  "permissions": { "view": ["admin", "user"], "edit": ["admin", "user"] } },
{ "name": "name_tag", "displayName": "Tag",
  "permissions": { "view": ["admin", "user"], "edit": [] } }          // only the extension writes it
// rpg-game and rpg-dashboard protocolMappers: oidc-usermodel-attribute-mapper
//   user.attribute display_name → claim "display_name", name_tag → claim "name_tag" (String); access + id token.
// registration flow "registration form with password": + { "authenticator": "rpg-name-tag", "requirement": "REQUIRED" }
//   after "registration-user-creation".
// "eventsListeners": [..., "rpg-name-tags"], user events UPDATE_PROFILE and LOGIN enabled, admin events on.
```
**(verify)** on 26.8.2: Java regex `\p{L}` in the pattern validator; the register page's field order; `edit: []` accepted
and still writable by the extension's own model calls; that a listener sees admin events only with `adminEventsEnabled`.

The extension (`infra/keycloak/extensions/rpg-name-tags/`):

| Piece | SPI | Job |
|---|---|---|
| `NameTagEntity` + `META-INF/rpg-name-tags-changelog.xml` | `JpaEntityProvider` | The `RPG_NAME_TAG` table and its unique index (E7) |
| `NameTags` | plain class | `key(displayName)` (trim, NFKC, `toLowerCase(Locale.ROOT)`); `hex(userId)` (SHA-256, upper case); `assign(realm, user)` (E6, E7: own transaction, prefix lengths 6..64, then the attribute) |
| `NameTagFormAction` | `FormActionFactory` | E6 a, after user creation |
| `NameTagListener` | `EventListenerProviderFactory` | E6 b, c, d (`UPDATE_PROFILE`, `LOGIN`, admin `UPDATE` / `DELETE` of a user) |
| `NameTagAdmin` | `RealmResourceProviderFactory` | `POST /realms/{realm}/rpg-name-tags/orphans/purge` (realm-management `manage-users` required), answers `{ "deleted": n }`; used by E10. Startup runs the same purge (E8) |

Economy migration `0006_name_tags.sql`: `ALTER TABLE accounts ADD COLUMN name_tag text;` (a copy; no index).
Analytics migration `0007_name_tags.sql`: `ALTER TABLE players ADD COLUMN name_tag text;`

Topics: none new. Redis: none. Queues: none.

## 4. Failure modes

| # | Failure | Behaviour | Test |
|---|---|---|---|
| F1 | Two Steves whose ids share the first 6 hex characters | The second to be assigned gets 7 (or more); the first keeps 6 (E6) | `NameTagsIT.sixCharClash_secondGrows` (a test hook supplies the hash, so the clash is forced) |
| F2 | The same clash, both registering at the same moment | The unique index refuses one; it tries the next length (E7) | `NameTagsIT.concurrentClash_bothUnique` (50 parallel assigns, forced shared prefix) |
| F3 | The same prefix under different names | No change: only same-name accounts compete | `NameTagsIT.differentNames_staySix` |
| F4 | A repeated sign-in, a refreshed token | Same name key → the row is untouched, the same tag | `NameTagsIT.sameKey_keepsTag` |
| F5 | A rename | The tag stays unless it clashes under the new name, then grows | `NameTagsIT.rename_keepsTag`, `..._growsOnClash` |
| F6 | `Steve` / `steve` / `Ｓｔｅｖｅ` / Turkish `İ` | One key; `Locale.ROOT`, so the server's locale changes nothing | `NameTagsTest.key` (unit) |
| F7 | No display name, or a token without the claims | The extension sets "Player" + a tag at sign-in (E11); `PlayerAuth` gives `""`/null, never the email | `NameTagsIT.noDisplayName_isPlayer`; `PlayerAuthTests.NoClaims_NeverPreferredUsername` |
| F8 | The email leaks into a name | `PlayerAuth` never reads `preferred_username`; a guard asserts no `@` in any `display_name` the API suite's sign-in flows wrote, in Runs, Economy and the facts | `EmailNeverStoredTests` |
| F9 | Registration fails after the tag committed | Orphan row; purged at startup and by the tool (E8) | `NameTagsIT.orphan_purged` |
| F10 | The JAR is missing | The stack (`dev_stack.sh`) builds it first and the fixture refuses to start without it (E14); what Keycloak itself does with a flow step whose provider is missing is **(verify)**. A token without `name_tag` shows the name alone | `KeycloakFixture` start check; `ExtensionVersionTests` |
| F11 | Out-of-order facts | Analytics keeps the newest by occurrence time for name and tag together; a fact without `nameTag` never clears a newer tag | `PlayersProjectorTests.OlderFact_DoesNotOverwriteTag` |
| F12 | A player updates the game after the migration | The save folder moves from the old username to `sub` once; a second start finds nothing to move | GDScript `test_server_link_save_key_moves_once` |
| F13 | A user without an email after the migration | Keeps signing in with the old username; the tool lists them | `KeycloakEmailLoginToolTests` |

Root acceptance scenarios: **1** (duplicates) in the narrow sense of F4, a repeated sign-in gives one tag. 2-7 are
untouched (no verification, job or cache path changes). No replay verdict is involved, so no 2002.

## 5. Observability

- From the extension, on Keycloak's own metrics endpoint (the scraped `keycloak:9000`, Micrometer):
  **`rpg_name_tags_total{realm, result}`**, `result` = `assigned` (first tag), `kept`, `rekeyed` (rename), `lengthened` (a
  clash made it longer than 6, F1, F2), `failed` (no tag, E7), `orphans_purged`. **(verify that an extension can register
  meters in Keycloak's registry on 26.8.2; fallback: log lines, and no alert.)** No name, tag or user id as a label.
- Alert `NameTagAssignFailing`: `increase(rpg_name_tags_total{result="failed"}[1h]) > 0`, warning, in `alerts.yml`, tested
  by promtool like the others.
- Nothing new in the .NET services.

## 6. Test plan

Keycloak extension (Maven, run in the build image by `tools/keycloak_extension.sh test`):
- `NameTagsTest` (JUnit, no Keycloak): the key (F6); `hex` against **a golden vector shared with the .NET suite** (three
  ids and their tags, including `lib.test.ts`'s existing `86B49B` case, so the dashboard's old tags and auth's agree).
- `NameTagsIT` (JUnit + Testcontainers, the pinned Keycloak image with the JAR, on its dev database and on Postgres): F1-F5,
  F7, F9.

.NET:
- `Rpg.Contracts.Tests`: goldens for `PlayerSessionStarted` (with `nameTag`) and the three Analytics DTOs; the regenerated
  schema stays BACKWARD compatible with the committed v1.
- `Rpg.Hosting.Tests`: `PlayerAuthTests`: `display_name` + `name_tag` → `Player`; a token with only `preferred_username` gives
  `""` and null (F7).
- `Rpg.Client.Tests`: `TokenSet` reads both claims; an old token file with `username` still reads.
- `Rpg.GameServerApi.Tests` (real Keycloak, now with the JAR): `KeycloakAuthTests` register with email + display name through
  the themed page; the access token has `display_name`, a 6-character `name_tag` equal to the shared golden's hash of `sub`,
  and `preferred_username` equal to the email; sign-in by email works; a display name with `#`, a leading space or 2 characters
  is refused with the rule's message; `EmailNeverStoredTests` (F8); `KeycloakEmailLoginToolTests` (F13; a dry run changes
  nothing, `--apply` twice is a no-op the second time); `ExtensionVersionTests` (F10).
- `Rpg.EconomyApi.Tests`: the session start copies name and tag onto `accounts` and the fact.
- `Rpg.Analytics.Tests`: the projector stores the tag (F11); the leaderboard, feed and flags answer `nameTag`.

Godot: `test_server_link_save_key_moves_once` (F12); `ServerLink` keeps `display_name` and `name_tag` from the bridge.

Dashboard (Vitest): zod schemas over the updated goldens; `PlayerCell` shows `Steve#86B49B` from the answer, the name alone
when `nameTag` is null, "—" when there is no name; `playerTag.ts` and its test removed.

Alerts: the promtool test for `NameTagAssignFailing`.

Manual: register two accounts named Steve on the local stack, sign in with each, see two `Steve#…` on the dashboard's feed;
screenshots of the register and sign-in pages into `H:\claudeOutShots\2026-12-<dd> email-login\`.

e2e: the scenarios that sign in (targeted, not the full batch).

## 7. Review (user, 2026-12-14)

All four questions decided as proposed:

- **Q1. Renames: no in-game rename screen, and no blocking.** Registration needs the display name editable by the user (E2), so
  Keycloak's account console (`/realms/rpg/account`) can rename too; nothing in the game links to it, and the extension
  handles a rename (E6 b). Turning the console off would cost players their account page. An in-game rename screen is a
  later slice of its own.
- **Q2. The game shows no name this slice.** Keeps the UI as it is; the token already carries the display name and tag, so a
  "Signed in as Steve#86B49B" line in Settings is a small later change with no backend work.
- **Q3. Profanity and reserved names: out of scope.** Names appear only on the staff dashboard today. "Player" stays a
  valid choice: the tag tells those accounts apart. A deny list, when needed, goes into the extension at registration and
  rename.
- **Q4. Java tests join the gate.** A slice counts as done only when `tools/keycloak_extension.sh test` passes beside
  `tools/dotnet_test.sh` and `tools/godot_tests.sh`; it runs through `tools/watch.sh` like every long run. The .NET
  `KeycloakAuthTests` already run against the built JAR end to end; the JUnit suite covers what is hard to force from
  outside (a forced 6-character clash, concurrent registrations, orphan purge).
