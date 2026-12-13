# Spec: keycloak-theme (slice 6b): the game's look on every Keycloak page a player sees

Status: **🔨 Built 2026-12-13 on `spec/keycloak-theme` (section 8); the deviations approved by the user and the 6.3 checks run the same day; the look approved by the user on the live pages (2026-12-13); spec reviewed the same day (section 7).** A small slice after 6 `observability` (user,
2026-12-13). The look was approved on a four-page demo canvas the same day:
https://claude.ai/artifact/23dQyP4bZ2g3nhVSweRaCP (blue buttons, the "rpgDemo" header, gold links, the window gradient,
Chakra Petch). No game code, no wire contract, no table, no new service.

## 0. Decisions

What exists (surveyed 2026-12-13):
- Keycloak **26.8.2** (`infra/docker-compose.yml`, `start-dev --import-realm`), realms `rpg` (players) and `rpg-test`
  (test accounts, dev tools) from `infra/keycloak/realms/*.json`, mounted read-only at `/opt/keycloak/data/import`. Neither
  realm sets `loginTheme`, so every page is Keycloak's default `keycloak.v2` (PatternFly 5) under the header "RPG"
  (`displayName`).
- The player reaches Keycloak only through the system browser (spec `player-auth` A4): sign in, Register, Forgot password,
  the verify-email and reset links from the mails (Mailpit locally), the pages those links lead to, and Keycloak's error and
  "page expired" pages. `player-auth` section 9 left "a game-styled login theme" open; this slice answers it.
- After Keycloak, the browser lands on `Rpg.Client`'s loopback listener (`NativeSignIn.RespondAsync`), which answers a
  plain unstyled HTML line ("Signed in. You can return to the game."). That page is ours, not Keycloak's (Q2).
- `KeycloakAuthTests` (API suite, Testcontainers, the pinned image) drive the real pages with `TestBrowser`, which parses
  `<form action=…>`, `<input name=…>` and `href`: sign-in, registration with the email link, password reset, brute-force
  lockout. They are the regression test that the theme leaves the forms working.
- The game's look: `UIWindowStyle` (`client-godot/game/ui/ui_window_style.gd`) and `ui_theme.tres`; the main menu's title
  "rpgDemo" (`main_menu.tscn`, `HeaderLarge`, Chakra Petch Bold); fonts in `client-godot/presentation/demo/ui/fonts/`
  (Chakra Petch Medium / SemiBold / Bold, `OFL.txt`).

| # | Decision | Chosen | Why |
|---|---|---|---|
| K1 | Which pages | **Every player-facing login-theme page** (user, 2026-12-13): sign in, register, forgot password, update password (from the reset link), verify email ("check your inbox"), the info page after a link ("Your email address has been verified"), error, page expired, logout confirm, and any other `login` template the two realms can show. **Not themed:** emails (user), the account console and the admin console (no player link to either). | The player should never see a page that looks like another product mid-sign-in. |
| K2 | How | **A CSS-only login theme extending `keycloak.v2`**: `infra/keycloak/themes/rpg/login/theme.properties` (`parent=keycloak.v2`, its own stylesheet added after the parent's), `resources/css/rpg.css`, `resources/fonts/`. **No FreeMarker template is copied.** | Every page shares the parent's `template.ftl`, so one stylesheet themes them all, including pages added by a later Keycloak. A copied `.ftl` would have to be re-merged on every Keycloak upgrade and could break the form names `TestBrowser` and the flows rely on. **(verify)** that listing the parent's `css/styles.css` plus ours in `styles=` resolves the first from the parent (theme resource lookup falls back to the parent). |
| K3 | The look | The approved canvas, from `UIWindowStyle`'s defaults: **the card** = gradient #3a4fb8 → #1b2577 at 55% → #121a5a, 1px border #d8dbe6, inner ring #4b5276, radius 7, a drop shadow; **text** white; **links** gold #ffe28a; **buttons** blue like the game's toggle style (user, 2026-12-13): #1b2577 fill, 1px #9aa2d4 border, #2c3a9e on hover, white text with a black outline (`text-shadow` on four sides); **inputs** dark fill, light border, white text; **errors** keep PatternFly's red icon with white text on the card; page background a dark navy so the card reads as a game window. | The user approved this on the canvas. Values are copied once into `rpg.css`; the Godot resources stay the source of the game's look (no drift guard: Q6). |
| K4 | The name | **The realms are renamed "rpgDemo"** (user, 2026-12-13): `displayName` "RPG" → "rpgDemo" and `smtpServer.fromDisplayName` "RPG" → "rpgDemo" in both realm files. Keycloak then prints the name everywhere it uses it: the page header (styled in Chakra Petch Bold by `rpg.css`, like the main menu's title), the browser tab ("Sign in to rpgDemo"), the mails' text and their sender. No message override in the theme. **(verify)** that keycloak.v2's header shows `displayName` when `displayNameHtml` is unset. | One name on the pages and in the mails; nothing in our code or tests reads the display name (checked 2026-12-13). |
| K5 | The font | **A copy of Chakra Petch** (SemiBold for body and buttons, Bold for the header) as `.ttf` with its `OFL.txt` in `resources/fonts/`, loaded by `@font-face` from the theme itself. **No external font URL**: the pages must work offline and leak nothing to a font CDN. The source files are in `presentation/`, the user's folder: **copying them needs the user's OK (Q1).** | Same font as the game (user). OFL allows redistribution with the licence beside it. |
| K6 | Which realms | **Both**: `"loginTheme": "rpg"` in `rpg.json` and `rpg-test.json`. | `rpg-test` is what dev builds and `KeycloakAuthTests` use: theming it too means the tests run through the themed pages, and a dev playtest looks like the real thing. |
| K7 | Dark mode | The theme **forces its look** whatever the browser prefers: `darkMode=false` in `theme.properties` **(verify the property on 26.8.2)**, and the stylesheet sets every colour it uses. | The game has one look; PatternFly's dark class would fight the card colours. |
| K8 | Serving the theme | Compose mounts `./keycloak/themes/rpg:/opt/keycloak/themes/rpg:ro`; `KeycloakFixture` maps the same folder into its container. `start-dev` already turns the theme cache off, so a CSS change shows on reload **(verify; if not, `KC_SPI_THEME__CACHE_THEMES=false` and `..._CACHE_TEMPLATES=false` on the dev container only)**. | No image build, no JAR: a folder the container reads. A production deploy (stretch goal `deploy`) would bake it into the image. |
| K9 | An existing local Keycloak | `--import-realm` keeps a realm that exists, so the new settings reach a fresh volume only. **`tools/keycloak_reimport.sh --settings [realm ...]`** (user, 2026-12-13): reads the realm file's top-level settings that are plain values (strings, numbers, booleans: here `loginTheme` and `displayName`) plus `smtpServer`, compares them with the running realm, PUTs only the ones that differ through the admin API and prints each change ("rpg: displayName RPG → rpgDemo"); accounts, clients, flows and roles are untouched. Env placeholders (`${KC_SMTP_HOST:mailpit}`) are resolved the way Keycloak's import resolves them **(verify)**, or `smtpServer` is skipped when it holds one. Rejected: the full reimport (deletes local accounts), the admin console by hand (not repeatable), wiping the volume. | Local and playtest accounts survive; reusable for the next realm-setting change. |

Out of scope: the email theme (stretch goal `deploy`), the account and admin consoles, localisation beyond English, any
change to the flows, fields or texts Keycloak shows (other than the header), 2FA pages that no realm enables today.

## 1. Purpose and enterprise mapping

The sign-in is the first thing a new player sees, and today it is a stock identity-provider page in the middle of a game.
This slice dresses every page of that flow in the game's window style, so the hand-off from the game to the browser and
back feels like one product.

Backend components used: **Keycloak only** (its theme SPI, the two realm files, the compose service), plus the test
fixture. No API endpoint, no store, no broker, no service of ours changes (besides the loopback page in `Rpg.Client`, Q2).
Enterprise mapping: branding a vendor identity provider through its supported extension point (a theme that extends the
vendor's, no fork of its templates), shipped as configuration beside the realm-as-code files, covered by the same
integration tests as the flows.

## 2. Sequence flow

```
Godot ── OS.shell_open(authorize URL) ──▶ system browser
browser ── GET /realms/rpg/protocol/openid-connect/auth ──▶ Keycloak
Keycloak: realm rpg has loginTheme=rpg → renders keycloak.v2's login.ftl,
          <link> to …/resources/{ver}/login/rpg/css/rpg.css (after the parent's PatternFly CSS)
browser ── GET rpg.css, fonts/ChakraPetch-*.ttf ──▶ Keycloak (static, from /opt/keycloak/themes/rpg, read-only mount)
player: Sign in │ Register │ Forgot password ──▶ more pages, same template, same stylesheet
        mail link (Mailpit) ──▶ update password / info page, same theme
Keycloak ── 302 http://127.0.0.1:{port}/callback?code=… ──▶ Rpg.Client loopback page (same card, inline CSS, Q2)
```

Nothing new is stored. The theme is read from disk by Keycloak; the only state is the realm attribute `loginTheme`.

## 3. Data contracts

N/A: no DTO, topic, queue or Redis key. The files are:

| File | Content |
|---|---|
| `infra/keycloak/themes/rpg/login/theme.properties` | `parent=keycloak.v2`, `styles=` the parent's stylesheet then `css/rpg.css`, `darkMode=false` |
| `infra/keycloak/themes/rpg/login/resources/css/rpg.css` | `@font-face` (relative URLs to `../fonts/`), the K3 look on PatternFly's v2 classes and `#kc-header-wrapper`; no `url(http…)` |
| `infra/keycloak/themes/rpg/login/resources/fonts/` | `ChakraPetch-SemiBold.ttf`, `ChakraPetch-Bold.ttf`, `OFL.txt` (copied, Q1) |
| `infra/keycloak/realms/rpg.json`, `rpg-test.json` | `"loginTheme": "rpg"`, `displayName` and `smtpServer.fromDisplayName` "rpgDemo" |
| `infra/docker-compose.yml` | the theme mount on `keycloak` |
| `tests/Rpg.GameServerApi.Tests/Infrastructure/KeycloakFixture.cs` | the theme mapped into the test container |
| `src/Rpg.Client/Auth/NativeSignIn.cs` | `RespondAsync`'s page: the card, colours and header inline (Q2) |
| `tools/keycloak_reimport.sh` | `--settings` (K9) |
| `CREDITS.md` | Chakra Petch is already credited for the game; one line that the Keycloak theme ships a copy |

## 4. Failure modes

| # | What goes wrong | Behaviour | Test |
|---|---|---|---|
| F1 | The theme folder is missing or not mounted while a realm names `rpg` | Keycloak falls back to its default login theme and logs a warning **(verify on 26.8.2)**; sign-in still works, unstyled. The tests below fail, since the fixture mounts the committed folder | `ThemedPagesTests` (`login page links rpg.css`) |
| F2 | A Keycloak upgrade renames PatternFly classes | Pages render, partly in the stock look; the forms work (no template is copied). Caught at the upgrade by the manual look check (6.3) | manual, 6.3 |
| F3 | The theme breaks a form (a hidden field, a button text the browser flow keys on) | Impossible by construction: CSS cannot remove a field from a request. The existing browser flows prove it end to end | `KeycloakAuthTests` (sign-in, register + email link, reset + email link, lockout) now on the themed pages |
| F4 | A font or stylesheet 404s | The page falls back to the system font / PatternFly look, still usable | `ThemedPagesTests` (each resource 200 with the right content type) |
| F5 | The theme loads something from outside Keycloak | Not allowed: offline use and no third-party request from the sign-in page | `KeycloakThemeFileTests` (no `http://` / `https://` / `//` URL in `rpg.css`) |
| F6 | An existing local Keycloak still shows the stock look after pulling | Expected until `tools/keycloak_reimport.sh --settings` runs; documented in the compose comment and `specs/dev-tools.md` | `tools` run by hand, 6.3 |

Idempotency, retries, dead letters: N/A (no message, no write). Root `CLAUDE.md` acceptance scenarios 1-7: **none
applies** (no battle, job, reward or store). Error contract: unchanged; no 2002 path.

## 5. Observability

N/A: no new metric. Keycloak's own metrics (`KC_METRICS_ENABLED`, the Identity dashboard of slice 6) are unchanged; a
theme cannot fail a login without the existing login-error panels showing it.

## 6. Test plan

### 6.1 Repo-file tests (`tests/Rpg.Contracts.Tests`, no Docker)
- `RealmFileTests`: both realms set `loginTheme` to `rpg`, `displayName` and `smtpServer.fromDisplayName` to `rpgDemo`; neither sets `emailTheme` or `accountTheme` (K1).
- `KeycloakThemeFileTests` (new): `theme.properties` names `parent=keycloak.v2` and lists `css/rpg.css` last in `styles`;
  every file `rpg.css` references exists under `resources/`; no absolute or protocol-relative URL in `rpg.css` (F5);
  `OFL.txt` sits beside the fonts; the theme folder holds **no `.ftl`** (K2: CSS only); the theme folder has no
  `messages/` (K4: the name comes from the realm); compose mounts the folder read-only.

### 6.2 Against the pinned Keycloak (`tests/Rpg.GameServerApi.Tests`, Testcontainers, Docker)
- `KeycloakFixture` maps `infra/keycloak/themes/rpg`. Every existing `KeycloakAuthTests` browser flow now runs through the
  themed pages and must still pass (F3).
- `ThemedPagesTests` (new, in the `KeycloakAuthTests` class so it shares the container): for the sign-in page, the
  registration page, the reset-credentials page and the error page (an authorize call with an unknown `client_id`): 200,
  the HTML links `/login/rpg/css/rpg.css` and contains "rpgDemo", and no FreeMarker error text; `rpg.css` is 200
  `text/css`, each font 200 (F1, F4).

### 6.3 Manual gate (Claude's colour check, then the user)
- Claude's colour comparison, game window against the themed page (Q6).
- Screenshots of each K1 page from the local stack (sign in, register with a field error, forgot password, check your
  inbox, update password from the Mailpit link, email verified, page expired, error, logout confirm), at desktop width
  and a narrow phone width, into `H:\claudeOutShots\2026-12-<dd> keycloak-theme\`, compared side by side with the approved
  canvas. The user approves the look before the PR.
- `tools/keycloak_reimport.sh --settings` on the user's existing Keycloak: prints the three changes per realm, keeps the
  accounts (one signs in afterwards), turns the theme on; a second run prints nothing to change. A verification mail in
  Mailpit says "rpgDemo" in its sender and text.

No golden vectors: nothing deterministic or hashed changes.

## 7. Review (user, 2026-12-13)

- **Q1. Yes:** copy `ChakraPetch-SemiBold.ttf`, `ChakraPetch-Bold.ttf` and `OFL.txt` from
  `client-godot/presentation/demo/ui/fonts/` into the theme (K5). Nothing in `presentation/` changes.
- **Q2. Yes:** the loopback page (`NativeSignIn.RespondAsync`: "Signed in. You can return to the game." and its siblings)
  gets the same card, colours and "rpgDemo" header in inline CSS, the system font (no cross-origin request to Keycloak),
  texts unchanged. Test: `Rpg.Client.Tests` checks the body still carries the HTML-encoded message and loads nothing from
  outside (no `http` URL, no `<link>`, no `<script>`).
- **Q3. Yes:** both realms (K6).
- **Q4. `--settings`** (K9): a new option of `tools/keycloak_reimport.sh` that updates the running realms' plain
  settings from the files and keeps accounts.
- **Q5. Rename the realms** (K4): `displayName` and the mails' sender name become "rpgDemo"; no theme message override.
- **Q6. Yes, by Claude:** no automated colour test; in the gate (6.3) Claude takes a screenshot of a game window (the main
  menu, from a headless `dev_run` capture) and of the themed sign-in page, samples the card gradient stops, border, button
  fill and border, link and text colours in both, and reports the pairs; any difference beyond rounding is fixed before
  the user's look check.

## 8. Implementation notes (2026-12-13)

Verified on the pinned 26.8.2 (a throwaway container with the realms and the theme mounted, and the theme jar read from
the image):
- **K2:** `styles=css/styles.css css/rpg.css` serves the first from `keycloak.v2` (the page links
  `/resources/{ver}/login/rpg/css/styles.css`, answered 200); `stylesCommon` (PatternFly v5) is inherited unchanged.
- **K4:** keycloak.v2's header prints `msg("loginTitleHtml", realm.displayNameHtml)`, and the realm bean falls back to
  `displayName` when `displayNameHtml` is unset: the header and the tab ("Sign in to rpgDemo") show the new name.
  `RealmFileTests` now also pins that neither realm sets `displayNameHtml`.
- **K7:** `darkMode=false` is read on 26.8.2: the page's `color-scheme` is `light` and the dark-mode script is not rendered.
- **K8:** `start-dev` serves theme files uncached (a CSS edit shows on the next request); no extra env.
- **K9:** `--settings` printed the three changes per realm on a realm set back to the old values, kept its accounts, and
  a second run printed `nothing to change`. Env placeholders in `smtpServer` are handled per key: a key whose file
  value holds `${...}` keeps the running value (Keycloak resolved it from its own env at import), the others are compared.
- **F1, F4:** the error page (unknown `client_id`) is themed too but answers **400**, not 200; `ThemedPagesTests` expects
  that. Fonts are served as `application/octet-stream` (browsers load them; the test checks 200 and a body).

Built: the theme folder (`theme.properties`, `rpg.css`, the two fonts and `OFL.txt`), `loginTheme` / `displayName` /
`fromDisplayName` in both realm files, the compose mount, the fixture mapping, the loopback page (`NativeSignIn.Page`:
inline CSS, system font), `--settings`, the `CREDITS.md` line, the note in `specs/dev-tools.md`. Tests: `RealmFileTests.
Realm_UsesTheGamesLoginThemeAndName`, `KeycloakThemeFileTests` (6 tests), `KeycloakAuthTests.ThemedPages_LinkTheGames
Stylesheet_AndItsFilesAreServed` (in the class, not a class of its own, so it shares the container), `NativeSignInTests.
Pages_AreThemedInline_AndLoadNothing`.

The look, beyond the canvas: every PatternFly message box (error, warning, info, success) is a dark tint of its colour
with white text and its coloured icon, since the stock warning box (cream) made white text unreadable. The card's border
and ring are 2px, as `UIWindowStyle` and the canvas have them (K3 said 1px). Colours compared value by value with
`ui_theme.tres` and `UIWindowStyle` (window stops, `middle_at` 0.55, border, ring, radius 7; the toggle button's fill,
border, hover and radius 4; gold): all equal. Screenshots of every K1 page at desktop and phone width (390 px, rendered
in an iframe because headless Edge will not lay out below about 500 px) are in `H:\claudeOutShots\2026-12-13 keycloak-theme\`.

Approved by the user (2026-12-13), beyond the spec: **both** realms are named "rpgDemo" (`rpg-test` was "RPG (test)", which
the survey missed); every message box is a dark tint of its colour; the card's border and ring are 2px; the error page's
400.

Gate 6.3, run 2026-12-13:
- **`--settings` on the user's Keycloak:** printed `displayName`, `loginTheme` and `smtpServer.fromDisplayName` for each
  realm; a second run printed `nothing to change` for both; the 116 `rpg-test` accounts were all kept (counted in
  Keycloak's Postgres before and after), and a test-tools account signed in afterwards; the `rpg` realm's sign-in page
  reads "Sign in to rpgDemo" and links `rpg.css`.
- **Q6 colour check** (the main menu from `dev_run --window`, the `rpg` realm's sign-in page from headless Edge, sampled
  down each card's centre): border #d8dbe6, ring #4b5276, gradient top #3a4fb8, 55% #1b2577, bottom #121a5a, equal in
  both; on the page the button fill #1b2577, its border #9aa2d4, the links #ffe28a and the text #ffffff, the values of
  `ui_theme.tres`. One fix came out of it: the CSS gradient ran under the inner ring, so its stops now sit 2px in
  (`#3a4fb8 2px … #121a5a calc(100% - 2px)`), in `rpg.css` and the loopback page, as `UIWindowStyle` starts its fill
  inside the ring. The game draws its border and ring 1px at a 1280x720 window (its UI scales); the page keeps 2px.
