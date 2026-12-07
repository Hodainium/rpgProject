# Spec: player-auth: real player accounts on Keycloak

Status: **built 2026-12-05 (`/implement`), not yet committed.** Approved and committed 2026-12-04 (5dc5627); section 0b lists where the build differs from the draft. Roadmap slice 4f. Design intent: `specs/design/target-architecture.md`
sections 4, 5 ("Who is this?"), 7 ("Login and the login reward") and 9 ("Keycloak down"); the roadmap entry "4f
`player-auth`" (user, 2026-11-28 and 2026-11-29). Replaces the dev token of `specs/server-authority.md` 3.2 (decision 13)
and the `Auth:DevAdmins` roles of `specs/economy-rewards.md` 3.6. Leaves `specs/account-session.md` unchanged: the account
session is still started right after sign-in, and a refreshed token keeps it.

Facts marked **(verify)** are from documentation or memory, not yet tried on the pinned build; `/implement` checks each one
first and raises any that turn out false before designing on it.

## 0. Decisions for review

| # | Decision | Recommendation | Why |
|---|---|---|---|
| A1 | Identity provider | **Keycloak** (`quay.io/keycloak/keycloak`, the current 26.x pinned at implement time), one container in `infra/docker-compose.yml`, realms imported from JSON in `infra/keycloak/realms/` at start (`start-dev --import-realm` locally) | The user's decision (2026-11-29). Accounts, password hashing, email verification, resets, brute-force protection and roles are Keycloak's; we write none of it. |
| A2 | Keycloak's database | **Its own Postgres server: a `keycloak-postgres` container** with its own volume, user and password (user, 2026-12-04) | Target architecture: each service is owned by a separate team, with its own database. Its own server, not only its own database on the game's server: its own Postgres version and upgrades, its own failures, nothing shared but the host; the official image creates the database from env vars, so no init step. Not the embedded dev H2: accounts would vanish with the container, and dev would differ from any real deployment. |
| A3 | Realms | **Two realms for the game, `rpg`** (players; the production shape) **and `rpg-test`** (the same plus the tooling of A6): two realm files (no `mock-idp`: Google sign-in was removed, 0b). **One issuer per API environment:** `Auth:Authority` is `rpg-test` in Development and in tests, `rpg` anywhere else. A contract test keeps the shared parts of the two files identical (3.4) | The roadmap's "a test realm with a direct grant". The production realm never has a password-grant client. One issuer per environment keeps the API's validation a single plain `AddJwtBearer` (no policy scheme choosing by `iss`). Locally the stack imports both, so a playtest can sign in to either. **Guard:** outside Development and Testing the API refuses to start when the authority's realm is `rpg-test`. |
| A4 | The game's sign-in | **OAuth 2.0 authorization code with PKCE (S256) through the system browser and a loopback redirect** (RFC 8252): the public client `rpg-game`, redirect `http://127.0.0.1:{port}/callback` on a port picked at sign-in. Keycloak's own pages show email and password, Register and Forgot password. **The loopback listener, PKCE and the token calls live in `Rpg.Client`** (a raw `TcpListener` on 127.0.0.1, no Godot); Godot only opens the browser (`OS.shell_open`) | The user's decision. The game never sees a password, so there is nothing to phish in-game and every Keycloak feature (verification, reset, a later 2FA, a later Google login) works with no client change. `TcpListener` and not `HttpListener`: on Windows `HttpListener` needs a URL ACL for `127.0.0.1` without admin rights **(verify)**. Loopback with any port: Keycloak accepts a redirect URI of `http://127.0.0.1/callback` for any port on a loopback address **(verify first in `/implement`; fallback: a fixed range of 10 registered ports, `http://127.0.0.1:{49200-49209}/callback`, the listener trying them in turn)**. **If the fallback is used**, these change with it: 3.4's `rpg-game` redirect URIs (the ten ports), `RealmFileTests` (checks the ten), F9 (all ten taken → "Can't start sign-in, close other programs using ports 49200-49209"), and `NativeSignInTests` (a taken port skipped, all taken reported). Not a `*` wildcard: Keycloak only allows `*` at the end of a URI, as a prefix match, so `http://127.0.0.1:*` would also accept any path on any port. |
| A5 | Staying signed in | **Access token 5 min; the game asks for `offline_access`** and keeps the offline refresh token (offline session idle 30 days, Keycloak's default) in `user://auth.dat`, encrypted (AES-GCM in `TokenStore`) with a key derived from `OS.get_unique_id()`, which Godot passes in. Refreshed 60 s before expiry and once on a 401, single-flight. **Refresh-token rotation on, with `refreshTokenMaxReuse=1`** (user, 2026-12-04: one reuse for now). **A new refresh token is written to the file before it is used** (temp file, then rename over `auth.dat`), and **the refresh is done under an exclusive OS lock on `user://auth.lock`** (`Rpg.Client.TokenStore`, 3.2: released by the OS when the process dies, so there is no stale lock; acquiring it gives up after 15 s and the game goes to its offline state; the refresh call inside it has a 10 s **total** timeout, connect through the last byte of the response body, so the hold is bounded), re-reading the file after taking it, so two game instances never refresh the same token. **Every access to `auth.dat` takes the lock** (the startup check, refresh, save, sign out), so the read just after taking it always sees the newest token: that read is what "retry from the file" asks for, and no separate retry after an `invalid_grant` is needed (with the lock held from that read to the write, a second read could only find the same token). The worst-case hold is one refresh (10 s), below the other instance's 15 s acquire timeout. **Sign out** revokes it (`/revoke`) and deletes the file | A game stays signed in across restarts (like Honkai) without an SSO session cookie. Short access tokens bound the damage of a leaked one, since they cannot be revoked (F7). Rotation because RFC 9700 asks public clients to rotate (or sender-constrain) refresh tokens; the atomic write and the lock close the two ways rotation signs a player out (a crash before the write, a second instance, F15); the causes are fixed first and the one reuse covers only what they cannot: Keycloak rotated the token but its answer never arrived (a dropped connection), so no file holds the new one; at the cost of a weaker reuse detection (a stolen token works once more). The file encryption is obfuscation against casual copying, not protection from malware on the machine; stated, not oversold. **Considered:** Windows DPAPI (stronger, but Windows only and a native call; possible later). |
| A6 | Tools, tests and e2e (replacing `POST /auth/dev-token`) | **The endpoint is deleted.** `rpg-test` gets a confidential client **`rpg-dev-tools`** with the password grant and a service account allowed to manage users **in `rpg-test` only**. `Rpg.Client.Testing.TestAccounts.SignInAsync(name, roles)`, **in its own assembly `Rpg.Client.Testing`**, creates the user `name` if missing (verified email, a fixed test password, the given realm roles) and signs in with the password grant. Its secret is a fixed dev value committed in `rpg-test.json` (a test realm, never imported in production: A3's guard); `Rpg.Client.Testing` reads the secret and the test password from the environment (`RPG_TEST_REALM_SECRET`, `RPG_TEST_PASSWORD`), defaulting to the dev values. **The player build does not contain it:** `rpgDemo.csproj` references `Rpg.Client.Testing` only when `$(Configuration)` is not `ExportRelease`, and Godot reaches it only through `ServerBridge` inside `#if DEBUG` **(verify that `ExportDebug` defines `DEBUG`)**; `tools/release_check.py` fails if the player export holds `Rpg.Client.Testing.dll` or the string `rpg-dev-tools` | The roadmap's "a test realm with a direct grant replaces the dev-token endpoint". The API then issues no tokens at all and holds no Keycloak admin credentials. Debug-only, like today's admin calls, and in an assembly the player build does not ship, so neither the call nor the secret is in it. **Considered: keep `/auth/dev-token` as a Development-only proxy to the test realm** (fewer client changes); rejected because it keeps an API path that exists only for tools and gives the API Keycloak admin rights. **Changed by spec economy-split E11 (user, 2026-12-06):** the player realm `rpg` now holds one confidential client too, the verifier's **`rpg-verifier`** (client credentials only, no secret in the committed file) and its service account, the only holder of the realm role `runs-internal`. Conditions: only a token issued to a player client is a player's (`azp`: `rpg-game`, and in `rpg-test` also `rpg-dev-tools`; `AuthOptions.PlayerClients`). Every other token is refused 403 (code 1304) outside `/internal/**` by `Rpg.Hosting`'s `UseServiceTokenGuard()`, in the API and in Analytics, so a service account never gets or creates a players row. It is an allowlist because every player token comes from one of these fixed clients, so a new service client is refused by default (user, 2026-12-06). Known gap: `rpg-dev-tools`' own service account, which manages users in `rpg-test` and holds no realm role, carries that client's `azp` and passes; it exists only in the test realm, never trusted outside Development. `runs-internal` is in no default role, composite or group (`RealmFileTests`); the secret reaches the worker as 3.4 says. |
| A7 | Player id and name | **`player_id` = the token's `sub`** (Keycloak user ids are UUIDs); the display name is **`preferred_username`**. The realm makes the username required, 3-20 letters, digits, `-`, `_`, `.` (today's name rule, shortened), unique, not editable (`editUsernameAllowed=false`). **Usernames are lowercase** (Keycloak normalizes them; accepted, user 2026-12-04: no separate display name) | Every table keys on `player_id` already; only its source changes. Usernames, not emails, are shown in game, so emails never reach game tables, logs or analytics. Not editable, so `players.display_name` (written once, `ON CONFLICT DO NOTHING`) stays true. **No migration:** existing dev players keep their hash ids and are simply never signed in again (dev data only). |
| A8 | Roles | **Realm roles `economy-admin` and `ops-admin`**, emitted as a flat **`roles`** claim by a realm-roles mapper on the clients `rpg-game` and `rpg-dev-tools` (0b) (in place of Keycloak's nested `realm_access.roles`). The API's `IsEconomyAdmin` / `IsOpsAdmin` read `roles`; the 403 `1302` answers are unchanged. In `rpg` an operator grants them in the Keycloak admin console; in `rpg-test` `TestAccounts` grants them (`e2e-*` admins as today) | The target architecture's realm roles. A flat claim keeps the API's checks one line and the same in every service. `Auth:DevAdmins` goes. |
| A9 | Token validation in the API | `AddJwtBearer` with `Authority` = the realm URL, **audience `rpg-api`** (an audience mapper on the clients `rpg-game` and `rpg-dev-tools`, 0b), `ValidAlgorithms = [RS256]`, `MapInboundClaims = false`, clock skew 30 s, `RequireHttpsMetadata` false only in Development and Testing. Keys come from the realm's JWKS, cached by the standard `ConfigurationManager` (refreshed every 12 h, and on an unknown `kid` at most every 5 min) | "Checked locally against its JWKS" (target architecture). `RS256` only, so an `HS256` token signed with the public key, or `alg: none`, is refused (algorithm confusion). The audience stops a token minted for another client of the realm (the account console, `admin-cli`) from calling the API. |
| A10 | How the game finds Keycloak | **`GET /api/v1/auth/config`** (anonymous): the issuer, the client id `rpg-game` and the scopes. The game still knows only the server URL | One setting for the player, as today; the server decides which realm its players use (A3). Cached by the client for the session. |
| A11 | Email in development | **Mailpit** (an SMTP sink with a web inbox on `127.0.0.1:8025`) in the compose file; both realms send through it locally. Production SMTP is configuration (`KC_SPI_*` / realm `smtpServer` from env), not built | Verification and reset mails become visible and testable (the e2e reads Mailpit's API). Settles the target architecture's open question. |
| A12 | ~~Google in development~~ | **Removed (user, 2026-12-05).** Username and password only: no identity provider in either realm, no `mock-idp` realm, no `googleEnabled` in `/auth/config`, no Google button | The cost (Google credentials, a third realm, first-login username rules and their tests) outweighed a demo login button. |
| A13 | Fast API tests | **Most API tests mint tokens with an in-process RSA test key** (`ApiFactory` sets the signing key and issuer on the JWT options, the same validation path otherwise); **one collection, `KeycloakAuthTests`, runs a real Keycloak container** with `rpg-test.json` (plus Mailpit) and proves the real thing (6.2). Testcontainers.Keycloak (4.16.0, the version in use) | A Keycloak container per test class would add ~10-20 s each to ~680 tests. The validation code is the same; only where keys come from differs, and that part is proven against the real Keycloak. Not a test dodge: the real integration has its own tests. |

**Not in this slice:** a production deployment of Keycloak (deliberately deferred: `start` instead of `start-dev`, a
public hostname, TLS, proxy headers behind a reverse proxy, an optimized image; locally everything is `start-dev` on
127.0.0.1), a custom Keycloak login theme (the default theme now; a game-styled theme can come later), 2FA,
account deletion and data export (GDPR), Keycloak in a cluster, services other than today's API (Economy, Inbox, Analytics
adopt the same validation when they are split out, 4b/4e/4h), the web dashboard's sign-in, rate limits on Keycloak itself
beyond its brute-force protection.

## 0b. As built (2026-12-05), where it differs from the draft

- **Google sign-in removed** (user, 2026-12-05): A12, F11, the `google` provider, the `mock-idp` realm, `googleEnabled` and the
  Google button are gone; username (or email) and password only.
- **No `rpg-api` client scope:** the audience and `roles` mappers sit on the clients `rpg-game` and `rpg-dev-tools`; the
  game asks for `openid offline_access`. The access token's `aud` is still `rpg-api`.
- **`rpg.players`** is an observable gauge over the `players` table, not a `rpg.players_created` counter.
- **`OidcClient`** holds discovery, code exchange, refresh, revoke and the test-realm grants (the draft's `TokenRefresher`).
- Realm files use Keycloak's `${VAR:default}` placeholders; the API tests' fake issuer is `https://keycloak.test/realms/rpg`.
- **Security review (2026-12-05):** the token file stores the issuer with the refresh token and the bridge sends it back
  only to that issuer; discovery refuses endpoints that are neither https nor loopback http.
- **Godot:** `ServerLink` counts the access token's life in seconds on `Time.get_ticks_msec()`; a 401 for a token already
  replaced does not refresh again (F6); an early refresh that can't reach Keycloak keeps the still-valid token and retries
  after 5 s; Sign out clears the file **before** the revoke (2.4 had revoke first), so a sign-out that can't delete the file
  fails with the player still signed in and says so; a successful one forgets the account's session, run in memory and save
  folder on the link. Keycloak's own refusals during a refresh are retried like no answer (never a game-server 4xx), and
  identity calls never change the link's connection state (Go online proves the game server with a real call). Cancel
  stops a sign-in still starting.
- **A sign-in needed during a run (user, 2026-12-05):** the run plays on offline (the floor, its battles; uploads queue),
  so nothing pops up mid-battle. When the run waits on the server (the next floor's seed, a won run's verdict) the
  connecting pop-up says "Sign in to continue" with a **Sign in** button that opens the sign-in screen (the pop-up waits
  behind it). On the main menu the screen opens at once. During a run only the run's own account may sign in:
  `CompleteSignIn` gets the run's `sub`, and another account is refused (`WrongAccount`, "This run belongs to X: sign in
  as X, or abandon the run"); its token is revoked and never stored.
- **Bridge records (user, 2026-12-05):** the sign-in calls exchange `Rpg.Client` records (`Auth/BridgeRecords.cs`:
  `OpenTokenStoreRequest`, `TestAccountRequest`, `CompleteSignInRequest`, `AuthorizeStart`, `StoredAccount`,
  `SignedInSession`) as JSON, not `Rpg.Contracts` ones: they never reach the server. `BridgeRecordsTests` pins the names
  `server_link.gd` reads; `client-godot/CLAUDE.md` §1 says so. Debug test accounts: `dev_run
  --player <name> [--roles a,b]`, the console's `server <url> <name> [admin]` (no name: the player's own account), Settings'
  Player field (debug builds only). Local mode's offline Continue finds a signed-in account's save through the last
  link's username (`GameMain.last_server_player`).
- **e2e:** `tools/e2e.sh` needs a healthy Keycloak (`tools/dev_stack.sh`), points every server at `rpg-test` and signs each
  scenario's player in as a test account with `economy-admin, ops-admin`; `full_run.metrics` checks `rpg_players`.
  `tools/release_check.sh player` fails when the player build holds `Rpg.Client.Testing` or `rpg-dev-tools`.
- **Closed 2026-12-05 (user: "lets fix these"):**
  - `KeycloakAuthTests` (12): `Registration_NeedsTheMailedLink_ThenSignsIn`, `PasswordReset_ByMail_ReplacesThePassword`,
    `DisabledUser_RefreshFails` (F7), `BruteForce_LocksAccount` (F10). `KeycloakFixture` runs a Mailpit beside Keycloak (alias
    `mailpit`, the realms' SMTP host) and reads the mailed links from its API.
  - e2e `auth_keycloak_down`: `tools/e2e.sh` gained `keycloak-stop` / `keycloak-start` (run alone, like `kafka-stop`; the
    harness restarts Keycloak if a scenario leaves it down) and `.metrics` lines `! <regex>` that must not match
    (`! rpg_auth_rejected_total`: no request was refused while Keycloak was down).
  - `tools/load_baseline.sh` creates every bot's account before the timer (`tools/test_accounts.cs`), and its bots run with
    `RPG_TEST_ACCOUNTS_READY=1` (`TestAccounts` then only does the password grant: no Keycloak admin call in the measured
    window). Bot names became `l<MMDDhhmmss><profile><pass>-<n>`: the old `load-<stamp>-…` names were longer than the
    realm's 20-character usernames, so `TestAccounts` hashed them and the report's `display_name LIKE` found no players.
  - A debug build's test account name is saved under the Settings key `test_account`, no longer `player`: an older
    build's `player=dev` is never read, so it can't sign an install in as the test account `dev`. Local mode offers the
    server save of that test account, else of the session's last server account (`GameMain.offline_player_name`).
- **Fourth review (user-requested, 2026-12-05; code-review high + security-review):** security review found nothing.
  Code review, fixed:
  - The authorize URL asks `prompt=login`, so the browser's Keycloak session never signs the previous account straight back
    in after Sign out or a refused `WrongAccount`.
  - The loopback listener reads each connection on its own task: a browser's idle preconnect socket no longer delays the
    callback by 10 s.
  - Cancel also stops the code exchange, and a sign-in cancelled after the exchange is revoked and refused.
  - Discovery: a 4xx or a non-JSON answer is `Rejected` (a configuration error), not `IdentityUnreachable`.
  - `TokenStore` also deletes `auth.dat.tmp` on sign-out and after a failed rename.
  - The connecting pop-up connects `sign_in_needed` after its null check.
  - Root CLAUDE.md rows for `Rpg.Client` / `Rpg.Client.Testing` / `tests/`.
  - `tools/e2e.sh` comment placement, and line continuations lost in earlier edits.
  
  Partly valid: the load bot names can't overflow for the profiles the script accepts (A, B, C, C2), but a check now stops
  a pass whose names would exceed 20 characters.
- **Sign-up page (user, 2026-12-05):** the sign-in page reads "Username or email / Password / Forgot Password? / Sign In
  / Create new account"; "Create new account" opens one page with username, password, confirm and email. Keycloak 26.8
  otherwise asks the password only after the verification link when `verifyEmail` is on (found while testing): both
  realms use the flow `registration with password`, a copy of the built-in registration flow whose Password Validation
  has `always_set_password_on_register_form` = true. Keycloak recommends the later password and marks this switch
  deprecated; accepted (the account still can't sign in before its email is verified). The texts are realm
  `localizationTexts` (`doRegister`, `registerTitle`, `noAccount`). Pinned by `RealmFileTests`; an upgrade that drops
  the switch fails `KeycloakAuthTests.Registration_NeedsTheMailedLink_ThenSignsIn`. A running dev Keycloak keeps its
  imported realm: `tools/keycloak_reimport.sh` picks the change up.

## 1. Purpose & enterprise mapping

**What.** Players get real accounts: sign up with email and password (with email verification), sign in, reset a
forgotten password. The game shows a sign-in screen before the main menu in server mode and stays
signed in across restarts. Every API call carries a Keycloak access token, which the API checks locally. The
Development-only dev token and the HMAC signing key `Auth:SigningKey` are gone; tools, tests and e2e use the test realm.

**What stays the same.** Every endpoint, the bearer header, the account session and its fence (1412), presence, rate
limits per player, runs, cards, the wallet and verification: they read the player id from `sub` as before. The verifier
worker has no player-facing HTTP and is unaffected.

**Components used** (`README.md`, `specs/design/target-architecture.md`):

| Component | Role here |
|---|---|
| **Keycloak** (new) | The identity service: accounts, credentials, email verification and resets, realm roles, token issuing and key rotation |
| **PostgreSQL** | A second Postgres server, `keycloak-postgres`, for Keycloak alone (A2); the game's `rpg_db` unchanged (no migration) |
| **Mailpit** (new, dev only) | Catches verification and reset mails locally (A11) |
| `Rpg.GameServerApi` | Validates tokens against the JWKS (A9), serves `/auth/config` (A10), reads roles from `roles` (A8) |
| `Rpg.Client` | The native sign-in: PKCE, loopback listener, token exchange, refresh, revoke (A4); `TokenStore`, the locked and encrypted refresh-token file (A5) |
| `Rpg.Client.Testing` (new assembly) | `TestAccounts` (A6); never in the player build |
| `client-godot` | The sign-in screen, the stored refresh token, Sign out in Settings, `ServerLink`'s refresh path |
| Prometheus / Grafana | Keycloak's own metrics plus the API's rejected-token counter (5) |
| Redis, Kafka | **Not used.** No new keys or topics: tokens are self-contained and checked locally |

**Enterprise mapping.** Centralised identity (one IdP, OIDC, many services trusting its tokens locally), PKCE for a
native public client, the separation of authentication (Keycloak) from authorization (roles checked by each service),
asymmetric keys with rotation, and failure isolation (the IdP down does not stop players already signed in).

## 2. Sequence flow

### 2.1 First sign-in (username or email, and password)

```
Game (Godot)            Rpg.Client (C#)              Keycloak (realm rpg)               Rpg.GameServerApi
 │ server mode, no stored refresh token → sign-in screen
 │ GET /api/v1/auth/config ─────────────────────────────────────────────────────────────▶ { issuer, clientId, scopes }
 │ "Sign in" ─▶ BeginSignIn() (the config from GetAuthConfig)
 │               verifier = 32 random bytes, base64url; challenge = S256(verifier); state, nonce random
 │               TcpListener 127.0.0.1:0 (an OS-picked port)
 │ ◀─ authorize URL
 │ OS.shell_open(url) ──── system browser ──▶ /protocol/openid-connect/auth?response_type=code&client_id=rpg-game
 │                                              &redirect_uri=http://127.0.0.1:{port}/callback&scope=openid offline_access
 │                                              &code_challenge=…&code_challenge_method=S256&state=…&nonce=…
 │                                            login page: email + password │ Register │ Forgot password 
  │                                            (register → verify email by mail → back)
 │                                             always shown, pick a username over the pre-filled player-xxxxxxxx)
 │                         browser ◀── 302 http://127.0.0.1:{port}/callback?code=…&state=…
 │               listener reads one request; checks state; answers a small "You can return to the game" page; closes
 │               POST /token grant_type=authorization_code, code, redirect_uri, client_id, code_verifier ─▶
 │               ◀─ { access_token (5 min), refresh_token (offline), id_token, expires_in }
 │               checks the id_token's nonce; reads sub and preferred_username from the access token (display only)
 │ ◀─ signed in: tokens
 │ TokenStore.Save(refresh token) under the lock (temp file + rename, A5), then ServerBridge.SetToken(access)
 │ POST /api/v1/account/session (Bearer) ───────────────────────────────────────────────▶ JWKS check (cached keys):
 │                                                                                        iss, aud rpg-api, exp, RS256
 │                                                                                        player = sub; players row on first use
 │ ◀─ account session (spec account-session 2.1) ─────────────────────────────────────────
 │ main menu
```

The bridge returns `{expiresInSeconds, subject, username}` to GDScript (seconds, counted on Godot's monotonic clock); the tokens stay in C#. Each stored refresh token keeps the issuer that gave it and is sent back only to that issuer (security review 2026-12-05): a server naming another realm gets the sign-in screen, not the token. Discovery accepts only https endpoints, or http on the loopback.
Cancel on the waiting screen stops the listener; a browser that comes back later finds the port closed.

### 2.2 Starting the game when already signed in

1. Take the exclusive lock `user://auth.lock` (`TokenStore`), then read `auth.dat` (another instance may have refreshed
   meanwhile). No file, or one that does not decrypt → no stored token: the sign-in screen (3.2). Else
   `RefreshAsync(refreshToken)` (`grant_type=refresh_token`).
2. OK → new access and refresh tokens (Keycloak rotates the refresh token **(verify for offline tokens)**); the new
   refresh token is written (temp file, rename over `auth.dat`) **before** the access token is used, the lock released,
   then the account session as in 2.1. Every later refresh (2.3) follows the same lock-read-refresh-write order.
3. `invalid_grant` (revoked, expired, user disabled, password reset with "sign out everywhere") → the file is deleted
   (still under the lock) and the sign-in screen shows "Please sign in again".
4. No answer (Keycloak or the network down) → **not signed out**: the game shows the main menu's offline state (Continue
   offline, Go offline: `specs/main-menu.md` M12) and retries on the next server action.

### 2.3 Every API call

1. `ServerLink` refreshes when the access token has under 60 s left (single-flight: concurrent callers wait for the one
   refresh, as today's `_sign_in`).
2. The API's `JwtBearer` checks the signature against the cached JWKS (no call to Keycloak in the request path), `iss`,
   `aud` = `rpg-api`, `exp`/`nbf` with 30 s skew, `alg` = `RS256`. Fails → 401 and the `rpg.auth_rejected` counter (5).
3. On a 401 the game refreshes once and repeats the call (today's path, now with a refresh instead of a new dev token); a
   second 401 is surfaced as an error.
4. Admin endpoints read `roles`; missing → 403 with `errorCode` 1302 (unchanged).

### 2.4 Sign out

Settings → Account → Sign out: `TokenStore.Load` (lock, read, release), `POST /protocol/openid-connect/revoke` with that
refresh token **outside the lock** (best effort, 10 s total timeout; a failure is ignored, the token then dies at its
idle expiry), `TokenStore.Clear` (lock again, delete), `ServerBridge.SetToken("")`, back to the sign-in screen. The local save of a run in progress stays
(it belongs to the player id; Continue offers it only to the same `sub`).

### 2.5 Tools, tests and e2e (A6)

```
dev_run / e2e / load tool ─▶ Rpg.Client.Testing.TestAccounts.SignInAsync("e2e-full_run", roles: [economy-admin, ops-admin])
  1. POST rpg-test /token grant_type=client_credentials (rpg-dev-tools)            → a service-account token
  2. GET  /admin/realms/rpg-test/users?username=…&exact=true; if none, POST the user (emailVerified, enabled,
     credential = the fixed test password), then add the requested realm roles
  3. POST rpg-test /token grant_type=password, username, password, scope=openid offline_access → the player's access token
```

Godot debug builds reach this through `ServerBridge.SignInTestAccount(name, rolesJson)` (inside `#if DEBUG`); the
console's `server <url> <name>` uses it in place of the dev token, so headless `dev_run` and e2e keep working by name.
Steps 1-2 are cached per process (a user is created once).

### 2.6 Key rotation

An operator adds a new RSA key in the realm (or Keycloak's key provider rotates it) and later disables the old one. New
tokens carry the new `kid`; the API's `ConfigurationManager` sees an unknown `kid`, refetches the JWKS (at most every
5 min) and validates. Tokens signed by the old key keep validating while the old key is still published, at most 5 min
after it is disabled.

## 3. Data contracts

### 3.1 C# records (`src/Rpg.Contracts/Auth/`)

```csharp
namespace Rpg.Contracts.Auth;

/// <summary>GET /api/v1/auth/config (anonymous): where and how the game signs in (spec player-auth A10).</summary>
/// <param name="Issuer">The realm URL, e.g. http://127.0.0.1:8080/realms/rpg; the client reads its
/// /.well-known/openid-configuration for the authorize, token and revoke endpoints.</param>
/// <param name="ClientId">The public client, "rpg-game".</param>
/// <param name="Scopes">"openid", "offline_access".</param>

public sealed record AuthConfigResponse(string Issuer, string ClientId, IReadOnlyList<string> Scopes);
```

**Removed:** `DevTokenRequest`, `DevTokenResponse` (and `GameServerClient.GetDevTokenAsync`, `ServerBridge.GetDevToken`).

The OAuth token, error and discovery responses are Keycloak's standard formats (RFC 6749, OpenID Connect Discovery), not
our contracts: `Rpg.Client` reads them with internal records (`TokenResponse(access_token, refresh_token, id_token,
expires_in, refresh_expires_in)`, `OAuthError(error, error_description)`).

### 3.2 `Rpg.Client` additions (no Godot, no game logic)

| Type | What |
|---|---|
| `NativeSignIn` | `Begin(OidcClient, scopes) → PendingSignIn` (authorize URL, port); `PendingSignIn.CompleteAsync(timeout, ct) → TokenSet` (listens for callbacks, skips foreign or reset connections, checks `state`, exchanges the code with the verifier, checks the id token's `nonce`); `Cancel()` |
| `TokenSet` | `AccessToken`, `RefreshToken`, `AccessExpiresAt`, `Subject`, `Username` (read from the access token's payload for display; never trusted by the server) |
| `OidcClient` (draft name `TokenRefresher`) | `DiscoverAsync` (checks the document names the issuer it was fetched for, and that every endpoint is https or loopback http), `ExchangeCodeAsync`, `RefreshAsync(refreshToken) → TokenSet`, `RevokeAsync`, `PasswordAsync`/`ClientCredentialsAsync` (test realm); 10 s **total** timeout per call; distinguishes `SignInExpired` (`invalid_grant`) from `IdentityUnreachable` (no answer, 5xx, timeout) |
| `TokenStore` | The stored refresh token (A5): `new TokenStore(directory, machineId)`; every method is async. **In-process first:** a `SemaphoreSlim(1)` in front of the file lock, so a caller that arrives **while a refresh is in flight** waits and **reuses that refresh's result** (the refreshed `TokenSet` or its error) instead of refreshing again with the newly rotated token; a caller arriving after it finished starts its own call as normal; the file lock then only arbitrates between processes. `RefreshUnderLockAsync(refresher)` opens `auth.lock` with `FileShare.None` (retrying every 100 ms, giving up after 15 s with `StoreBusy`), reads `auth.dat`, refreshes, writes the new token (temp + `File.Move` overwrite) and only then returns it; on `SignInExpired` deletes the file. **`Load`, `Save` and `Clear` take the same lock** (with the same 15 s limit), so no `File.Move` ever races another instance's read on Windows. The lock is the OS's, so it dies with the process. **File format:** a version byte (`1`), a fresh random 12-byte nonce per write, then AES-GCM ciphertext and its 16-byte tag over the UTF-8 JSON `{ refreshToken, subject, username }`; the key is 32 bytes, HKDF-SHA256 with input the machine id Godot passes in, a fixed salt `rpg-auth-salt-v1` and info `rpg auth.dat v1`; **the version byte is the AES-GCM associated data**, so a file whose version byte was changed fails to decrypt. A new nonce on every write, because GCM is broken by a nonce reused under one key. **A file that does not decrypt** (wrong key, e.g. copied from another machine; truncated or corrupt) **counts as no stored token:** it is deleted and the sign-in screen is shown, never an error dialog. **A higher version byte** (written by a newer game build) is left in place and the sign-in screen is shown; signing in then overwrites it. **A failed `Save`** (disk full, file in use beyond the lock, permissions) after a successful sign-in or refresh **does not end the session:** the tokens stay in memory and are used, the save is retried at the next refresh and on quit, and a warning is logged; if the game exits before a save succeeds, the next start shows the sign-in screen (or, after a refresh, finds the previous token, still accepted once by `refreshTokenMaxReuse=1`) |
| `Pkce` | `NewVerifier()`, `Challenge(verifier)` (S256, base64url without padding) |
| `TestAccounts` | **In the separate assembly `Rpg.Client.Testing`** (referenced by the tests, the tools and, outside `ExportRelease`, the Godot project; A6): `SignInAsync(name, roles)` (2.5); secret and password from the environment with dev defaults |

### 3.3 API configuration (`Auth` section)

| Key | Development / tests | Production | Notes |
|---|---|---|---|
| `Auth:Authority` | `http://127.0.0.1:8080/realms/rpg-test` | `https://<host>/realms/rpg` | The issuer; must equal the tokens' `iss` exactly. The API runs on the host in development today; a containerized service still uses this URL, because Keycloak's hostname is fixed (3.5) |
| `Auth:Audience` | `rpg-api` | `rpg-api` | |
| `Auth:ClientId` | `rpg-game` | `rpg-game` | Served by `/auth/config` |
| `Auth:MetadataAddress` | unset (from `Authority`) | unset | Set only for a service in a container: `http://keycloak:8080/realms/…/.well-known/openid-configuration`, the backchannel (3.5) |
| `Auth:RequireHttpsMetadata` | false | true (the default) | |
| **Removed** | `Auth:SigningKey`, `Auth:DevTokens`, `Auth:DevAdmins`, `Auth:TokenLifetime` | | Token lifetime is the realm's |

Startup validation: `Authority` is an absolute URL; outside Development and Testing it is `https` and its realm is not
`rpg-test` (A3); else the API refuses to start.

### 3.4 Realm files (`infra/keycloak/realms/`)

Two files: `rpg.json` and `rpg-test.json`. **Settings shared by both** (checked equal by `RealmFileTests`, 6.1):

| Setting | Value |
|---|---|
| Registration | on; `verifyEmail` on; `resetPasswordAllowed` on; `loginWithEmailAllowed` on; `duplicateEmailsAllowed` off; `editUsernameAllowed` off |
| User profile | `username` required, 3-20 of `[a-z0-9._-]` (lowercase, A7); `email` required; first and last name not asked |
| Password policy | `length(8) and notUsername and notEmail` |
| Brute force | on (Keycloak defaults: temporary lockout after 30 failures **(verify)**, tuned in review if wanted) |
| Tokens | access 5 min; SSO session idle 30 min, max 10 h; offline session idle 30 days; refresh token rotation on (`revokeRefreshToken`), `refreshTokenMaxReuse` 1 (A5) **(verify its behaviour with offline tokens)** |
| Keys | RS256 (`rsa-generated`), no HMAC key used for access tokens |
| Client `rpg-game` | public; standard flow only (no implicit, no password grant, no service account); PKCE `S256` required; redirect URIs only `http://127.0.0.1/callback` (A4); web origins none; default scopes `openid profile`, optional `offline_access`, `rpg-api` |
| Mappers on the clients (no `rpg-api` client scope, 0b) | audience mapper → `aud: rpg-api`; realm-roles mapper → flat claim `roles` (multivalued, access token only); the game asks for `openid offline_access` |
| Realm roles | `economy-admin`, `ops-admin`, `analytics-reader`, `runs-internal` (default role: none of them; `runs-internal` is held by the `rpg-verifier` service account alone, spec economy-split E11) |
| Client `rpg-verifier` (spec economy-split E11) | confidential; client credentials only (no standard flow, no password grant); audience mapper `rpg-api` and the realm-roles mapper; its service account has `runs-internal`. **No secret in `rpg.json`:** Keycloak generates one at import. At deploy the operator reads it (admin console, Clients → `rpg-verifier` → Credentials, or `kcadm.sh get clients/<id>/client-secret -r rpg`) and gives it to the worker as `VERIFIER_CLIENT_SECRET` (`Runs__ClientSecret`) from the deployment's secret store, never a committed file; `VERIFIER_TOKEN_ENDPOINT` names the `rpg` realm. Rotation: regenerate the secret in Keycloak, update the store, restart the workers (tokens already issued live 5 min). `rpg-test.json` commits a fixed non-production secret for tests, compose and e2e |
| ~~Identity provider `google`~~ | Removed with A12. |
| SMTP | host and port from env (Mailpit locally) |
| Events | login and admin events on, kept 7 days (for the metrics and debugging; no event listener of ours) |

**Only in `rpg-test.json`:** the confidential client `rpg-dev-tools` (password and client-credentials grants, scope
`rpg-api` mappers, service-account roles `realm-management: manage-users, view-users` of `rpg-test` only), Mailpit
fixed as SMTP. Placeholders use Keycloak's `${VAR:default}` form.


### 3.5 Infrastructure

`infra/docker-compose.yml`:
- **`keycloak`**: `start-dev --import-realm` locally, port `127.0.0.1:8080`, management port `127.0.0.1:9000` (health and
  metrics, `KC_HEALTH_ENABLED`, `KC_METRICS_ENABLED`, user event metrics on), `KC_DB=postgres` to `keycloak-postgres`,
  admin bootstrap user from `infra/.env`, `depends_on` `keycloak-postgres` healthy. **Fixed hostname:**
  `KC_HOSTNAME=http://127.0.0.1:8080`, so every token's `iss` is the same whichever address a request came in on, and
  `KC_HOSTNAME_BACKCHANNEL_DYNAMIC=true`, so a service in a container fetches discovery and keys from
  `http://keycloak:8080` while still validating `iss` against `127.0.0.1:8080` (needed once services run in compose, 4h).
  Healthcheck on `/health/ready`. Import skips realms that already exist, so a realm-file change needs
  `tools/keycloak_reimport.sh` (deletes and re-imports the named realms, default `rpg rpg-test`, with their accounts: local only, since it may
  hold the user's real test accounts).
- **`keycloak-postgres`**: `postgres:16-alpine` (the same version as the game's, upgraded independently), its own volume
  `keycloakdata`, database, user and password from `infra/.env`, not published to the host (only Keycloak reaches it).
- **`mailpit`**: `127.0.0.1:1025` SMTP, `127.0.0.1:8025` web.
- `.env.example`: `KEYCLOAK_ADMIN`, `KEYCLOAK_ADMIN_PASSWORD`, `KEYCLOAK_DB_PASSWORD`, `GOOGLE_CLIENT_ID`,
  `GOOGLE_CLIENT_SECRET` (empty by default).
- Prometheus scrapes `keycloak:9000/metrics`.

`tools/dev_stack.sh` waits for Keycloak's readiness; `tools/e2e.sh` and `tools/load_baseline.sh` sign their players in
through `TestAccounts` (via the Godot debug bridge or a small `dotnet` tool, decided at implement time by which is
simpler); `tools/verifier_image_check.sh` unaffected.

### 3.6 Godot (`client-godot/`)

| Piece | What |
|---|---|
| `net/ServerBridge.cs` | **Every call is async** (returns a request id and completes through the `completed` signal, as today), so `TokenStore`'s waits (up to 15 s for the lock, 10 s for a refresh) never block Godot's main thread or the loading screen. `OpenTokenStore(dir, machineId)`, `GetAuthConfig()`, `LoadStoredAccount()` (who the file holds, read before the config so the player's save is found with the server down), `BeginSignIn()` → authorize URL, `CompleteSignIn()` (saves, then sets the bearer), `CancelSignIn()` (also stops a start still in discovery), `Refresh()` (through `TokenStore`; refused for a token of another issuer), `SignOut()` (bearer dropped first, revoke only to the token's own issuer, `TokenStore.Clear`), `FlushTokenStore()`; `_ExitTree` flushes a token kept in memory (3 s); `#if DEBUG`: `SignInTestAccount(name, rolesJson)`. `GetDevToken` removed |
| `game/server_link.gd` | `_sign_in` becomes: stored refresh → `Refresh`; none → the sign-in screen (player) or `SignInTestAccount(player)` (debug, a name given); refresh before expiry; 401 → one refresh; `invalid_grant` → signed out signal |
| Token storage | **Not in GDScript** (it has no cross-process lock): `Rpg.Client.TokenStore` via `ServerBridge`; Godot passes `ProjectSettings.globalize_path("user://")` and the machine id `OS.get_unique_id()` (`TokenStore` derives the key) |
| Sign-in screen | `presentation/demo/ui/sign_in.tscn`, a Menu-layer screen: on the main menu it opens when the link needs a sign-in (and from the menu's **Sign in** button, the Go online button's text then); during a run it opens from the connecting pop-up's **Sign in** button once the run waits on the server (0b). Title, **Sign in**, the waiting state "Finish signing in in your browser" with Cancel, **Go offline** (in a run: closes the screen), Back; errors "Can't reach the sign-in service", "Please sign in again", "The sign-in took too long", "This run belongs to X…" |
| Settings, Server section | Shows "Signed in as `<username>`" and **Sign out**; the player-name field stays only in debug builds (it names a test account) |
| Main menu mode line | "Server mode: `<url>` as `<username>`" (M4, the name now from the token) |

## 4. Failure modes

| # | What fails | What happens | Test |
|---|---|---|---|
| F1 | **Keycloak down** while players are signed in | API calls keep working (keys cached, checked locally) until each access token expires; refreshes then fail as `IdentityUnreachable` → the game goes to its offline state, **not** signed out, and retries; new sign-ins fail with "Can't reach the sign-in service" | `KeycloakAuthTests.KeycloakStopped_CachedKeysStillValidate`; Godot `test_auth: unreachable refresh keeps the account` |
| F2 | Keycloak down when the **API starts** | The API starts (the JWKS is fetched lazily on the first token); requests fail 401 until it can fetch the keys; `rpg.auth_rejected{reason="keys_unavailable"}` counts them | `KeycloakAuthTests.ApiStartsWithoutKeycloak` |
| F3 | Expired, not-yet-valid, wrong-issuer, wrong-audience, `HS256`, `alg: none`, tampered-payload or unknown-`kid` token | 401, a reason counted, nothing else happens (a forged token is a malformed request: 401, not a 2002 verdict, which is for replays) | `TokenValidationTests` (one per case, RSA test key) |
| F4 | A token from `rpg-test` sent to a production-configured API, or the reverse | 401 (wrong issuer) | `KeycloakAuthTests.OtherRealmRejected` |
| F5 | Refresh rejected (`invalid_grant`: revoked, expired, user disabled, password reset) | Stored token deleted, the sign-in screen with "Please sign in again"; a run in progress stays in the local save for that `sub` | `TokenRefresherTests`, Godot `test_auth` |
| F6 | Two calls refresh at once | Single-flight: one refresh, both wait for it (refresh-token rotation would otherwise make the second fail with `invalid_grant` and sign the player out) | Godot `test_auth: concurrent 401s refresh once` |
| F7 | A leaked access token | Valid until it expires (at most 5 min); not revocable by design (local validation). A leaked refresh token: revoked by Sign out when the revoke call succeeds (if it fails, e.g. Keycloak down, the token stays valid until its 30-day offline idle expiry, 2.4), by the user's "sign out everywhere" in the account console, or by an admin disabling the user | Documented tradeoff; `KeycloakAuthTests.DisabledUser_RefreshFails` |
| F8 | Loopback callback with a wrong or missing `state`, an `error=` parameter, or nothing within 5 min | `state` wrong → refused, the listener keeps waiting for the real callback until the timeout; `error=access_denied` → "Sign-in cancelled"; timeout → back to the sign-in screen. The listener answers exactly one valid request and closes | `NativeSignInTests` |
| F9 | The port is taken between pick and listen | Bound to port 0 first, then the URL is built from the bound port, so this cannot happen (with the A4 fallback it can: see the note under A4) | — |
| F10 | Brute-force password guessing | Keycloak's brute-force detection locks the account temporarily; counted in Keycloak's login-error metrics | `KeycloakAuthTests.BruteForce_LocksAccount` |
| F11 | ~~The same email signs up with a password, then uses Google~~ | Removed with A12 | — |
| F12 | Key rotation | Unknown `kid` → JWKS refetched → new tokens validate; old tokens valid until the old key is removed | `KeycloakAuthTests.RotatedKey_NewTokensValidate` |
| F13 | The test realm imported where it must not be | The API refuses to start (A3 guard); `rpg.json` has no password-grant client (contract test) | `AuthOptionsTests`, `RealmFileTests` |
| F14 | First request of a new player | `players` row inserted on first use (`ON CONFLICT DO NOTHING`, as today) from `sub` and `preferred_username`; two parallel first requests are harmless | Existing tests, now with a Keycloak `sub` |
| F15 | **The game crashes between receiving a new refresh token and storing it**, or **two game instances** share `auth.dat` | The new token is stored (temp + rename) before it is used, so a crash leaves either the old token (still accepted once, `refreshTokenMaxReuse=1`) or the new one, never a torn file; the second instance waits on `auth.lock` (at most 15 s, then offline), re-reads the file and refreshes with the current token | `TokenStoreTests` (rename atomicity, crash between write and use, two processes); `KeycloakAuthTests.RefreshTokenReusedOnce_ThenRejected` |

**Root `CLAUDE.md` acceptance scenarios:** this slice covers **none of 1-7 directly**; it changes how their tests sign in
(every e2e scenario and every API test), so all of them must still pass on the new path. Scenario 4 (Redis flushed) and
3 (Kafka down) gain no auth dependency: auth uses neither. Replay mismatches stay verdicts with `errorCode` 2002; nothing
here touches them.

**Idempotency and retries:** no state of ours changes on sign-in, so there is nothing to make idempotent beyond the
`players` insert (already `ON CONFLICT DO NOTHING`) and the account session (its own spec). Refresh retries are the
client's (F1, F6). No queues, so no dead letters.

## 5. Observability

**API (`rpg` meter):**

| Metric | Type | Labels | What |
|---|---|---|---|
| `rpg.auth_rejected` | counter | `reason` = `missing`, `expired`, `bad_signature`, `bad_issuer`, `bad_audience`, `bad_algorithm`, `keys_unavailable`, `other` | Requests refused 401 (from `JwtBearerEvents.OnAuthenticationFailed` / `OnChallenge`) |
| `rpg.auth_forbidden` | counter | `role` = `economy-admin`, `ops-admin` | 403 1302 answers |
| `rpg.players` | observable gauge | — | Rows in `players` (accounts that reached the game); a gauge over the table instead of a counter of first-use inserts, so it survives restarts (0b) |
| **Removed** | `rpg.dev_tokens_issued` | | `client-godot/tests/e2e/full_run.metrics` switches to `rpg_players` |

**Keycloak** (its own Prometheus endpoint, management port): logins, login errors, registrations, code-to-token
exchanges, refreshes by realm and client (`keycloak_user_events_total` and friends, **(verify names on the pinned
version)**), JVM and HTTP metrics. **No user or email labels anywhere** (the root rule on unbounded cardinality).

**Grafana:** an "Identity" row: sign-ins and failed sign-ins per minute, registrations, token refreshes, `rpg.auth_rejected`
by reason, Keycloak up. **Alerts:** Keycloak down for 2 min; `rpg.auth_rejected{reason="keys_unavailable"}` above zero for
5 min; failed sign-ins over 10x their hourly median (a credential-stuffing signal).

**Traces:** the JWT check is in-process, so no span; Keycloak's own tracing is not wired (not needed now).

## 6. Test plan

### 6.1 Unit and contract tests (`tests/Rpg.Contracts.Tests`, a new `tests/Rpg.Client.Tests`)

- **PKCE golden vector:** RFC 7636 Appendix B: verifier `dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk` → challenge
  `E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbkRGQqhG_Uc`; `NewVerifier` is 43 base64url characters from 32 random bytes.
- **`AuthConfigResponse`** JSON golden (camelCase, as every contract); `DevToken*` types gone (purity test list updated).
- **`RealmFileTests`:** the three realm files parse; the shared settings of 3.4 are equal; `rpg.json` has no client with the
  password grant or implicit flow, and no service account except Keycloak's built-ins and `rpg-verifier`'s (economy-split
  E11: its only role `runs-internal`, held by no other user, default role, composite or group); `rpg-game` is public with S256
  required and only the loopback redirect; access tokens 5 min; `rpg-api` emits `aud` and `roles`.
- **`NativeSignInTests`** (a fake token endpoint on a local `HttpListener`/`TestServer`): the authorize URL carries every
  parameter; callback with the right `state` → code exchanged with the verifier; wrong `state` ignored; `error=` reported;
  timeout; a second request after completion refused; the listener bound to 127.0.0.1 only.
- **`TokenRefresherTests`:** `invalid_grant` → `SignInExpired`; connection refused / 5xx / timeout → `IdentityUnreachable`.
- **`TokenStoreTests`** (`Rpg.Client.Tests`): the write is temp file + rename; a crash between write and use leaves a readable
  file; the lock is exclusive across processes (a second process waits, then reads the new token); a killed holder frees
  it; the acquire timeout gives `StoreBusy`; `Load`/`Save`/`Clear` wait on a held lock; `SignInExpired` deletes the file; a
  file encrypted under another key, a changed version byte (AAD), a truncated or bit-flipped file → `Load` returns none
  and deletes it; a higher version byte → none, file kept; a call arriving while a refresh is in flight → one refresh, both
  get its result (the semaphore), a call after it finished refreshes anew; a failed `Save` keeps the in-memory tokens and
  is retried at the next refresh; revoke runs outside the lock; two writes of the same token never share a nonce; the format golden (version byte, nonce, tag lengths).
- **`ReleaseCheck`** (`tools/release_check.py`): the player export has no `Rpg.Client.Testing.dll`, and none of its files
  contains `rpg-dev-tools`, the dev client secret or the dev test password (as UTF-8 and UTF-16, so a string inlined into
  any assembly is caught; the values are read from `rpg-test.json` and `Rpg.Client.Testing`, not repeated in the script).
  **The DLL-name check is the primary one; the string scan is a backstop** (a compressed pack could hide a string). On a
  match the script names the file and which value matched ("dev client secret"), **never prints the value itself**.
- **`AuthOptionsTests`:** startup validation (A3 guard, https outside Development).

### 6.2 API tests (`tests/Rpg.GameServerApi.Tests`)

- **`ApiFactory`** mints RS256 tokens with an in-process test key (A13); every existing test moves from
  `GetDevTokenAsync` / `DevTokenIssuer` to `factory.TokenFor(name, roles)`; tests that relied on name-derived ids
  (`FloorSeedTests`, `RunTests`, `RunVerifyTests`, the worker's settlement tests) use the id the factory returns.
- **`TokenValidationTests`:** each case of F3 → 401 and its `reason`; a good token → 200 and the `players` row keyed by
  `sub` with `preferred_username`; roles → admin endpoints 200, without → 403 1302.
- **`AuthConfigTests`:** `/auth/config` anonymous, values from configuration (no `googleEnabled`).
- **`KeycloakAuthTests`** (one collection, a real Keycloak container with `rpg-test.json`, plus
  Mailpit): `TestAccounts` creates and signs in a user, the API accepts the token; **the full PKCE flow end to end** (an
  `HttpClient` acting as the browser fills Keycloak's login form, follows the redirect into `NativeSignIn`'s listener);
  registration sends a verification mail (read from Mailpit's API) and the unverified user cannot finish signing in until
  the link is followed; password reset by mail; refresh and rotation; Sign out's revoke makes the refresh fail;
  disabled user (F7); brute-force lockout (F10); key rotation (F12);
  **`RefreshTokenReusedOnce_ThenRejected`**: token A refreshed to B, A reused once (accepted, gives C), A a third time
  (rejected), **then B or C still refreshes**: asserts whether Keycloak keeps the session after an over-reuse or revokes it,
  and the observed behaviour on the pinned version is recorded in this spec (A5). If it revokes the session, a stray old
  token would sign the player out; the lock and re-read keep a second instance from sending one, and that is recorded as
  the reason they are required, not optional;
  Keycloak stopped with cached keys (F1); API started without Keycloak (F2); another realm's token (F4).

### 6.3 Godot tests (`client-godot/tests/`, FakeBridge)

- `test_auth.gd`: stored token → refresh → account session → main menu; **how `server_link.gd` reacts to each bridge answer** (the lock itself is C#, tested in `TokenStoreTests`): `StoreBusy` → the offline state, account kept, retried on the next server action; `SignInExpired` → "Please sign in again"; unreachable → offline, account kept; no stored token (incl. one that did not decrypt) → the sign-in screen with no error; no token → sign-in screen; Sign in → browser
  opened with the bridge's URL, waiting state, Cancel; success → token stored, mode line shows the username; refresh 60 s before expiry; concurrent 401s refresh once (F6); `invalid_grant` → token
  cleared, "Please sign in again" (F5); unreachable → offline state, token kept (F1); Sign out → revoke called, file
  deleted, sign-in screen; debug `server <url> <name>` uses `SignInTestAccount`.
- The existing tests counting `GetDevToken` (`test_account_session`, `test_card_ui`, `test_run_authority`,
  `test_main_menu`) move to the refresh / test-account calls with the same intent (a 401 refreshes once, Go online signs
  in again, a 503 retries).

### 6.4 e2e and suites

- Every `tests/e2e` scenario signs in through the test realm; `tools/e2e.sh` starts Keycloak and Mailpit (or reuses the
  dev stack's) and passes the authority; `full_run.metrics` checks `rpg_players`.
- New scenario **`auth_keycloak_down`**: players signed in, Keycloak stopped, a floor played and uploaded and verified
  (cached keys), Keycloak back; asserts no 401 while the tokens were valid.
- `tools/load_baseline.sh` signs its players in through `TestAccounts` before the timed window (sign-in excluded from the
  measured numbers, so the kafka-jobs 5.4 baseline stays comparable).
- `dotnet build`, `dotnet test` and `tools/godot_tests.sh` pass; the 600-seed balance gate is not affected (local mode,
  no auth) and is not run for this slice.

## 7. Open questions

- The facts marked **(verify)**: loopback redirect with any port (A4; first in `/implement`, else the 10-port range), `DEBUG` defined in `ExportDebug` (A6), Keycloak's behaviour after a refresh token is reused too often (6.2, recorded in A5), env placeholders in realm import (A12),
  refresh-token rotation with offline tokens (3.4), brute-force defaults, Keycloak metric names (5), `HttpListener`'s
  URL ACL on Windows (A4).
- A game-styled Keycloak login theme: later, its own small slice, or never (the browser page is acceptable for a demo)?
- Whether the web dashboard (when built) signs in through the same realm with its own public client (expected: yes).
