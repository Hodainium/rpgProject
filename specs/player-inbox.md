# Spec: player-inbox (slice 4e): the Inbox service: challenge prompts on the main menu, mail with claimable gifts

Status: **rewritten 2026-12-09, all questions answered (section 8), UI approved from the demo** (replaces the 2026-11-21 spec, which wrote messages in Runs' database inside the
settlement transaction and published no events; the design history is in section 9). Roadmap **4e**, built **after 4h
`economy-split` (done) and before 4j `challenges`** (user, 2026-12-09). The UI is shown in the browser demo
"Player Inbox UI demo (4e)" (https://claude.ai/artifact/Q7Po3YNZqKkB1S1caYrTQw).

## 0. Decisions

| # | Decision | Chosen | Why |
|---|---|---|---|
| I1 | Service shape | **Its own service `src/Rpg.Inbox` on :5500** (consumers, read API, admin send, redrive) with **its own Postgres 16 container `inbox-postgres`** (:5436), database `rpg_inbox`. It never connects to another service's database. **It publishes nothing** (no outbox) and **calls no other service** | The target architecture's Inbox ("What the player should be told"). 4b's and 4h's service template is reused through `Rpg.Hosting` (consumer host, parking, redrive, migration runner, `PlayerAuth`, `UseServiceTokenGuard()`), not copied. |
| I2 | Two channels, one service | **Prompts** and **mail** (user, 2026-12-09). A *prompt* is a challenge reward: shown on the main menu one at a time, Isaac style, **never in the mailbox**; OK acknowledges it and it is gone. *Mail* is a message from the developers or support: it waits in the **mailbox** (the Honkai-style screen) and may carry gems to **claim**. Nothing else becomes a prompt; nothing else goes to the mailbox | One pipeline for every main-menu prompt (decided 2026-12-09, so 4j builds none of its own), and a mailbox that only holds what the player has to read or claim. |
| I3 | Where they come from | **Facts from the service that owns them.** 4e: one consumer group **`rpg-inbox-economy` on `economy.facts`**: a boss's completion marks (`GemsCredited`, reason `completion_mark`) become a prompt; a gift sent by an operator (`GiftSent`, new) becomes mail; a claimed gift (`GemsCredited`, reason `gift_claim`, new) marks its mail claimed. 4j adds **`rpg-inbox-challenges` on `challenge.facts`** (`ChallengeCompleted` → a prompt). Text-only mail comes from the Inbox's own admin endpoint | Only Economy knows what was paid or held; only Challenges knows a tier was completed (target architecture rule "each fact comes from the service that owns it"). |
| I4 | Challenge rewards are granted, mail is claimed | **A challenge's gems are in the wallet before its prompt exists** (paid by Economy from verified facts, 4h; 4j's grants). **A gift's gems are held by Economy until the player claims them** (user, 2026-12-09): Economy records an unclaimed gift when an operator sends it; **Claim** (one message) or **Claim all** asks Economy to pay it; the claim is exactly once in Economy's database | The money decision stays in the service that owns the money: the amount is fixed in Economy when the gift is sent, so neither the client nor the Inbox can name or change it; the Inbox only shows it. |
| I5 | The claim path | **The client claims at Economy, through the API's `EconomyProxy`:** `POST /api/v1/economy/gifts/claim {giftIds}`. Economy pays each unclaimed gift of the caller in one transaction (ledger reason `gift_claim`, wallet, `GemsCredited` with the new `GiftId`) and answers the new balance at once. **The Inbox learns it from that `GemsCredited`** and marks the mail claimed (about a second later); the client shows it claimed from Economy's answer meanwhile | The player gets an immediate answer from the owner of the money; the Inbox stays a consumer (no service-to-service call, no new service role). **Considered:** the Inbox calling Economy's internal endpoint (a synchronous hop and a service role for the Inbox, with the Inbox able to ask for payments); the Inbox holding the amount (the Inbox could then mint gems). |
| I6 | What a prompt says | **Only the challenge completed, whether it is weekly, and the reward** (user, 2026-12-09): the headline **"WEEKLY COMPLETED!"** for a weekly challenge (the fact's cycle key is an ISO week, `2026-W49`), otherwise **"CHALLENGE COMPLETED!"**; the challenge's display name from content (a boss's mark `boss/lich` → "Defeat The Lich"; a 4j tier → "Slime Slayer · Tier III"); "You were rewarded ◆ N gems"; "1 of N" top right and **nothing top left**. No "your run was verified", no summary of who did what, no "Boss defeated" | Verification is a system detail, not player-facing. The client words prompts from ids, so the text lives in content; the server stores ids and amounts, never prose, for prompts. |
| I7 | Grouping | A boss battle pays one completion mark per party character (one `GemsCredited` each). **One prompt per (battle, challenge)**: the first fact creates it, the next ones of the same battle and challenge add their gems (`source_key` `mark:{battleId}:{challengeId}`) | One prompt "Defeat The Lich · 75 gems", not three of 25. Economy writes a battle's marks in one transaction and publishes them in order on one partition (keyed by player), so they almost always land in one batch; a late one adds to the prompt and un-acknowledges it (it shows again with the new total, F7). |
| I8 | Counting starts with the slice | **`inbox_cutover` row written by the first migration**; a fact that occurred before it makes nothing (`before_cutover`) | The new groups read `economy.facts` from the earliest offset (kept forever); without the cutover every player would get every reward since 4h as a prompt. |
| I9 | When the game reads | On every main-menu activation online, **and every 15 s while the main menu stays active online** (`GET /api/v1/inbox/summary`: the waiting prompts and the mail count). Polling, as everywhere (SignalR dropped, user 2026-11-28) | A reward is paid seconds after a battle is verified; a player back on the menu sees its prompt when it lands, without a "Verifying the run…" wait (Q2). |
| I10 | The Inbox button | **"Inbox (n)"** while n mail messages are unread or unclaimed, "Inbox" otherwise, **styled exactly like "Open packs (n)"**: the theme's button text, no colour, no glow, no outline, no badge (take D, plain, user 2026-12-09) | Chosen from five takes in the demo. Prompts are not counted: they show by themselves. |
| I11 | How the game reaches it | **Through the API, as Economy and Challenges: `InboxProxy`**, 4b's per-path forwarder: the listed paths only, never `/internal/**`; the API's auth and rate limits first; the service validates the token too and refuses service tokens (`UseServiceTokenGuard()`, 403 1304). Down: **503 1501** with a Retry-After on these paths only | One base URL and one token in the client; the inbox can be down without touching runs or the economy. |
| I12 | Size and deletion | **100 mail messages per player** (`Inbox:MaxMail`; the screen shows "n / 100"). A new message beyond it deletes the oldest read **and claimed** one; unread or unclaimed mail is never removed by the cap. **Delete** works only on read, claimed mail (Delete read deletes all of them). Deleting is soft (`deleted_at`), so a redelivered fact never brings mail back. Acknowledged prompts are kept 30 days (`Inbox:PromptRetention`), then deleted by a sweep | Bounded storage; nothing the player has not read or claimed is lost. |
| I13 | Redis | **None.** One indexed read per menu visit and poll | The roadmap's Redis plan has no row for the inbox; nothing here is hot. |

**Not in this slice:** prompts or mail from run facts (a rollback, an operator reject: later, Q3); broadcasts to all players
(the web dashboard, slice 7); expiry of unclaimed gifts (Q4); attachments other than gems; push. Pack refunds and the
Development-only gem grant make no message (the refund is shown on Open packs). The 2026-11-21 spec's run-end pieces (wait
for verification before the menu, upload a finished run when back online, Go offline on every wait) are not part of 4e (Q2).

## 1. Purpose & enterprise mapping

**What it does.**
- **Prompts:** when a challenge is completed (a boss's weekly completion mark today, 4j's tiers later), the player sees
  "CHALLENGE COMPLETED!" or "WEEKLY COMPLETED!" on the main menu, one window at a time, with the gems already in the wallet.
  OK, or "OK to all" when more than three wait. Prompts never appear in the mailbox.
- **Mail:** a **mailbox** styled after the Honkai: Star Rail mailbox on our theme: the list on the left (a tile with the
  attached gems, title, sender, age, a red dot while unread or unclaimed), the open message on the right (title, sender and
  date bar, text, attachment tiles, **Claim**), **Delete read** and **Claim all** under the list. Mail comes from the
  developers or support, with or without gems; gems are paid when claimed.
- An **Inbox** button on the main menu, after Open packs: "Inbox (n)" while mail waits, like "Open packs (n)".

**Backend components used:**
- **`Rpg.Inbox` (new service, :5500):** the fact consumer(s), the read API, the admin text-mail send, the redrive.
- **Postgres `inbox-postgres` (new container), database `rpg_inbox`:** prompts, mail and their read, claim and delete state,
  processed and parked events, the cutover.
- **Kafka (Redpanda):** consumes `economy.facts` with the new group `rpg-inbox-economy`; parks poison to `inbox.dlq` (new). 4j
  adds `rpg-inbox-challenges` on `challenge.facts`.
- **Economy service (`Rpg.EconomyApi`):** gifts (new table `gifts`, migration `0004_gifts.sql`): the admin send that holds
  them, the player's claim that pays them, the facts `GiftSent` (new) and `GemsCredited.GiftId` (additive).
- **API (`Rpg.GameServerApi`):** `InboxProxy` (I11); `EconomyProxy` gains the claim path.
- **Not used:** Redis (I13); the Runs database; the verifier.

**Enterprise mapping:** a notification service fed by domain facts from several owning services (choreography, no
orchestrator); a held-funds pattern (an amount reserved by the ledger's owner, released once on the customer's action);
idempotent consumers with parking and redrive; per-player read models; an operator path for support messages; an API
gateway in front of internal services.

## 2. Sequence flow

### 2.1 Facts become prompts and mail (`rpg-inbox-economy`, in `rpg_inbox`)
```
Economy (4h, unchanged path): one transaction pays a battle's completion marks → economy_outbox: GemsCredited × n
Economy relay → economy.facts (keyed by player)
Inbox consumer (FactConsumerHost<InboxFactsHandler>, batches ≤ 500 or 100 ms), one Postgres transaction:
  for each message:
    INSERT inbox_processed_events (event_id, group_name) ON CONFLICT DO NOTHING → 0 rows: duplicate, skip
    OccurredAt < inbox_cutover → skip (before_cutover)
    by the table below:
      prompt → UPSERT inbox_prompts ON (player_id, source_key): new → INSERT; exists → gems += amount, acked_at = NULL (I7)
      mail   → INSERT inbox_mail ON CONFLICT (player_id, source_key) DO NOTHING; then the cap (I12)
      claimed → UPDATE inbox_mail SET claimed_at = OccurredAt, read_at = COALESCE(read_at, OccurredAt)
                WHERE player_id = … AND gift_id = … AND claimed_at IS NULL
      nothing → skip (ignored)
commit → commit offsets
```

| Fact (topic) | Reason | Becomes | `source_key` |
|---|---|---|---|
| `GemsCredited` (`economy.facts`) | `completion_mark` | **prompt** `challenge_reward`: `ChallengeId`, weekly from `CycleKey`, gems | `mark:{battleId}:{challengeId}` |
| | `gift_claim` (new) | **claimed**: the mail with that `GiftId` | |
| | `refund`, `admin_grant`, `challenge_grant` (4j) | nothing (ignored; a 4j grant's prompt comes from `ChallengeCompleted`) | |
| `GiftSent` (`economy.facts`, new) | | **mail** `gift`: title, body, sender, gems, `GiftId` | `gift:{giftId}` |
| other economy facts | | nothing (ignored) | |
| `ChallengeCompleted` (`challenge.facts`, **4j**) | | **prompt** `challenge_reward`: `ChallengeId`, `Tier`, `TierCount`, weekly from `CycleKey`, gems = `Amount` | `challenge:{eventId}` |

Both facts of a gift are keyed by the same player, so `GiftSent` comes before its `gift_claim` on the partition; only a
redrive of a parked `GiftSent` can reverse them. So the `gift_claim` branch also writes `inbox_gift_claims` (gift id, time),
and the `GiftSent` branch inserts its mail already claimed when that row exists (F14).

### 2.2 An operator sends a gift (Economy, held until claimed)
```
console `server gift …` / later the web dashboard
  POST /api/v1/admin/economy/gifts {requestKey, playerIds[1..100], gems, title, body, sender}       (economy-admin)
  → API EconomyProxy → Economy, one transaction for the call:
       per player: INSERT gifts (gift_id, player_id, gems, request_key, title, body, sender)
                   ON CONFLICT (request_key, player_id) DO NOTHING → 0 rows: alreadySent
                   economy_outbox GiftSent{GiftId, Gems, Title, Body, Sender}   (no wallet change: the gems are held)
  → 200 {sent, alreadySent}
Inbox consumes GiftSent (2.1) → mail with the gift, unread, unclaimed
```
Text-only mail: `POST /api/v1/admin/inbox/mail {requestKey, playerIds[1..100], title, body, sender}` (`ops-admin`) → the
Inbox inserts one mail per player (`source_key` `admin:{requestKey}`; a repeat is `alreadySent`).

### 2.3 The player claims (client → Economy, I5)
```
Inbox screen: Claim (the open mail) or Claim all (every unclaimed mail shown)
  CardAccount.run("claim", …) → POST /api/v1/economy/gifts/claim {requestKey, giftIds[1..100], session}
  → API EconomyProxy → Economy, under the account lock (acct:<id>), the session fenced (1412) as the card actions;
  a known requestKey answers its stored response; otherwise one transaction:
     for each gift id: UPDATE gifts SET claimed_at = now() WHERE gift_id = … AND player_id = caller AND claimed_at IS NULL
                       RETURNING gems → 0 rows: already claimed or not the caller's (alreadyClaimed / unknown)
                       INSERT wallet_ledger (reason gift_claim, idempotency gift:{giftId})
                       UPDATE wallets gems += gems, account_version + 1
                       economy_outbox GemsCredited(reason gift_claim, GiftId, BalanceAfter, AccountVersion)
     commit → delete economy:wallet:{player} (as the payouts)
  → 200 {claimed: [giftIds], alreadyClaimed: [giftIds], gems, balance}
the client marks those mail claimed (and read) on screen, plays the gem count-up, updates the gems
Inbox consumes GemsCredited(gift_claim) (2.1) → claimed_at in its table (the next read agrees)
```
- Settlement paused (`Settlement:Enabled` false): 409 **1704 ClaimsPaused**, nothing claimed; the screen says "Claiming is
  paused right now." (the one money switch, as 4h's payouts and 4j's grants).
- Economy down or no answer: `CardAccount` keeps the connecting pop-up up ("Reconnecting…", Go offline) and re-sends the
  same request key until Economy answers, as a buy in the Shop; nothing is paid twice.

### 2.4 The main menu: prompts and the Inbox button (client)
```
main menu becomes active (server mode, signed in), then every 15 s while it stays active
  GET /api/v1/inbox/summary → {prompts (unacknowledged, oldest first, ≤ 20), mailWaiting (unread or unclaimed), mailTotal}
  prompts waiting and no modal open:
     UINoticeQueue shows the first (challenge_notice) → OK → POST /api/v1/inbox/prompts/ack {ids:[id]} → 204 → the next … none left
     "OK to all (n)" when more than three wait: one ack with every waiting id
     then GET /api/v1/wallet once (the gems on the menu)
  the Inbox button reads "Inbox (mailWaiting)", or "Inbox" (as "Open packs (n)")
offline / local mode: no reads; the Inbox button shows the offline text ("You must be online to read your inbox.")
service down (503 1501): no prompts, a plain "Inbox"; tried again at the next poll
```
- Never during a run. A failed ack is retried in the background with backoff; the ids are remembered for the session so a
  prompt is not shown twice (at least once across sessions).

### 2.5 The mailbox (client)
```
main menu → Inbox
  GET /api/v1/inbox/mail?limit=100 → {mail (newest first), waiting, total, max}
  the newest is opened; opening a mail marks it read: POST /api/v1/inbox/mail/read {ids:[id]}
  Claim / Claim all → 2.3
  Delete (a read, claimed mail) → POST /api/v1/inbox/mail/delete {ids:[id]}; Delete read → {allReadAndClaimed: true}
  Back → the main menu (its summary is read again)
service down: "The inbox is unavailable right now." and Back
```
- **The Inbox screen blocks on the server** (user, 2026-12-09): opening it online shows the connecting pop-up until the mail
  arrives (with Go offline, which closes it); offline or in local mode the button shows the offline text and nothing opens,
  like the Shop. **Prompts never block:** they appear when the summary arrives and are skipped while offline.

## 3. Data contracts

### 3.1 Inbox (`src/Rpg.Contracts/Inbox/`)
```csharp
namespace Rpg.Contracts.Inbox;

/// <summary>A main-menu prompt: a completed challenge. Ids and amounts only; the client words it (I6).</summary>
public sealed record InboxPromptDto(long Id, string ChallengeId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Tier,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TierCount,
    bool Weekly, int Gems, DateTimeOffset CreatedAt);

/// <summary>A mail message. GiftId and Gems only when gems are attached; ClaimedAt once Economy paid them.</summary>
public sealed record InboxMailDto(long Id, string Sender, string Title, string Body, int Gems,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? GiftId,
    DateTimeOffset CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ReadAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ClaimedAt);

/// <summary>GET /api/v1/inbox/summary (2.4).</summary>
public sealed record InboxSummaryResponse(IReadOnlyList<InboxPromptDto> Prompts, int MailWaiting, int MailTotal);
/// <summary>GET /api/v1/inbox/mail?limit= (1..100, default 100): newest first, deleted never.</summary>
public sealed record InboxMailResponse(IReadOnlyList<InboxMailDto> Mail, int Waiting, int Total, int Max);

/// <summary>POST /api/v1/inbox/prompts/ack, POST /api/v1/inbox/mail/read: 1..100 ids; foreign or done ids are ignored (204).</summary>
public sealed record InboxIdsRequest(IReadOnlyList<long> Ids);
/// <summary>POST /api/v1/inbox/mail/delete: read and claimed ids (others ignored), or every such mail.</summary>
public sealed record InboxDeleteRequest(IReadOnlyList<long>? Ids = null, bool AllReadAndClaimed = false);

/// <summary>POST /api/v1/admin/inbox/mail (ops-admin): text-only mail (gifts with gems go through Economy, 2.2).</summary>
public sealed record InboxMailSendRequest(string RequestKey, IReadOnlyList<Guid> PlayerIds, string Title, string Body,
    string Sender = "developers");
public sealed record InboxSendResponse(int Sent, int AlreadySent);
```

### 3.2 Economy (additive; `src/Rpg.Contracts/Facts/EconomyFacts.cs`, `src/Rpg.Contracts/Economy/`)
```csharp
// GemsCreditedReasons gains: public const string GiftClaim = "gift_claim";
// GemsCredited gains, last and optional (omitted when null; schema v1 stays, BACKWARD compatible, G11): Guid? GiftId = null
// EconomyFactTypes gains GiftSent (and All lists it).
/// <summary>v1. An operator sent a player a gift; its gems are held until claimed (spec player-inbox 2.2).</summary>
public sealed record GiftSent(Guid GiftId, int Gems, string Title, string Body, string Sender);

/// POST /api/v1/admin/economy/gifts (economy-admin)
public sealed record GiftSendRequest(string RequestKey, IReadOnlyList<Guid> PlayerIds, int Gems, string Title, string Body,
    string Sender = "developers");
public sealed record GiftSendResponse(int Sent, int AlreadySent);

/// POST /api/v1/economy/gifts/claim (player)
/// An account action like the card actions (spec card-ui 2.5, account-session): the request key replays a stored answer, the
/// session is fenced (1412), the account lock is held.
public sealed record GiftClaimRequest(Guid RequestKey, IReadOnlyList<Guid> GiftIds, long? Session);
public sealed record GiftClaimResponse(IReadOnlyList<Guid> Claimed, IReadOnlyList<Guid> AlreadyClaimed, int Gems, long Balance);
```
Consumer names: `InboxConsumers { EconomyGroup = "rpg-inbox-economy", ChallengesGroup = "rpg-inbox-challenges" (4j),
DeadLetter = "inbox.dlq" }` in `src/Rpg.Contracts/Facts/InboxConsumers.cs`.

**Error codes (17xx, new range; 16xx is 4j's):** **1701 InboxRequestInvalid** (400: a limit out of range, no ids or more than
100), **1702 InboxSendInvalid** (400: no players or more than 100, a title over `Inbox:MaxTitle` or a body over
`Inbox:MaxBody`, an unknown sender), **1703 GiftInvalid** (400, Economy: gems ≤ 0 or above `EconomyGrants:MaxAmount`, the
same text limits, no gift ids or more than 100), **1704 ClaimsPaused** (409, Economy: settlement is paused). Roles: **403
1302** as the other admin paths. Down: **503 1501**. A gift id that is not the caller's is reported as `alreadyClaimed`
(never revealed as someone else's).

### 3.3 Inbox database (`rpg_inbox`, migrations embedded in `Rpg.Inbox`, runner lock key `rpg-inbox`)
```sql
CREATE TABLE inbox_prompts (
  id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, player_id uuid NOT NULL,
  kind text NOT NULL,                              -- challenge_reward
  challenge_id text NOT NULL, tier int, tier_count int, weekly boolean NOT NULL,
  gems int NOT NULL CHECK (gems >= 0), source_key text NOT NULL,
  created_at timestamptz NOT NULL, acked_at timestamptz,
  UNIQUE (player_id, source_key));
CREATE INDEX inbox_prompts_waiting ON inbox_prompts (player_id, id) WHERE acked_at IS NULL;

CREATE TABLE inbox_mail (
  id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, player_id uuid NOT NULL,
  kind text NOT NULL,                              -- gift | message
  sender text NOT NULL, title text NOT NULL, body text NOT NULL,
  gems int NOT NULL DEFAULT 0 CHECK (gems >= 0), gift_id uuid UNIQUE,
  source_key text NOT NULL,
  created_at timestamptz NOT NULL, read_at timestamptz, claimed_at timestamptz, deleted_at timestamptz,
  UNIQUE (player_id, source_key));
CREATE INDEX inbox_mail_live ON inbox_mail (player_id, id DESC) WHERE deleted_at IS NULL;

CREATE TABLE inbox_gift_claims (gift_id uuid PRIMARY KEY, claimed_at timestamptz NOT NULL);   -- 2.1, order-proof
CREATE TABLE inbox_processed_events (event_id uuid PRIMARY KEY, group_name text NOT NULL, processed_at timestamptz NOT NULL DEFAULT now());
-- inbox_parked_events: the shape of Economy's economy_parked_events (FactParking<T>, FactRedrive<T>)
CREATE TABLE inbox_cutover (id int PRIMARY KEY CHECK (id = 1), enabled_at timestamptz NOT NULL DEFAULT now());
INSERT INTO inbox_cutover (id) VALUES (1);
```

### 3.4 Economy database (`Rpg.EconomyApi` migration `0004_gifts.sql`; 4j's grants then take 0005)
```sql
CREATE TABLE gifts (
  gift_id uuid PRIMARY KEY, player_id uuid NOT NULL, gems int NOT NULL CHECK (gems > 0),
  request_key text NOT NULL, title text NOT NULL, body text NOT NULL, sender text NOT NULL,
  created_by text NOT NULL, created_at timestamptz NOT NULL DEFAULT now(), claimed_at timestamptz,
  UNIQUE (request_key, player_id));
CREATE INDEX gifts_unclaimed ON gifts (player_id) WHERE claimed_at IS NULL;
```
The ledger row of a claim: reason `gift_claim`, idempotency `gift:{giftId}` (its unique key is the second guard).

### 3.5 Kafka
| Topic | Producer → consumer | Key | Notes |
|---|---|---|---|
| `economy.facts` | Economy (exists; gains `GiftSent`) → `rpg-inbox-economy` (new group, earliest, manual commit after the transaction) | player | facts before the cutover are skipped (I8) |
| `challenge.facts` | Challenges (4j) → `rpg-inbox-challenges` (**added in 4j**, mapping 2.1) | player | |
| `inbox.dlq` | parked copies from both groups | player | 1 partition, 30 days, as `economy.dlq` |

`GiftSent` gets its committed JSON Schema; `GemsCredited`'s is regenerated; the registry check (G11) proves both BACKWARD
compatible. Analytics (4k) reads `GiftSent` later.

### 3.6 HTTP
| Endpoint | Service (proxy) | Auth | Answer | Rate limit |
|---|---|---|---|---|
| `GET /api/v1/inbox/summary` | Inbox (`InboxProxy`) | player | 200 `InboxSummaryResponse`; 503 1501 | none (polled, I9) |
| `GET /api/v1/inbox/mail?limit=` | Inbox | player | 200 `InboxMailResponse`; 400 1701 | none |
| `POST /api/v1/inbox/prompts/ack` | Inbox | player | 204; 400 1701 | `actions` |
| `POST /api/v1/inbox/mail/read` | Inbox | player | 204; 400 1701 | `actions` |
| `POST /api/v1/inbox/mail/delete` | Inbox | player | 204; 400 1701 | `actions` |
| `POST /api/v1/admin/inbox/mail` | Inbox | `ops-admin` | 200 `InboxSendResponse`; 400 1702 | none |
| `POST /api/v1/admin/inbox/redrive` | Inbox | `ops-admin` | 202 | none |
| `POST /api/v1/economy/gifts/claim` | Economy (`EconomyProxy`) | player | 200 `GiftClaimResponse`; 400 1703; 409 1704 | `actions` |
| `POST /api/v1/admin/economy/gifts` | Economy (`EconomyProxy`) | `economy-admin` | 200 `GiftSendResponse`; 400 1703 | none |

### 3.7 Configuration and infrastructure
- `Rpg.Inbox`: `ConnectionStrings:Inbox`, `Kafka:*`, `Inbox:MaxMail` (100), `Inbox:PromptRetention` (30 days),
  `Inbox:MaxTitle` (80), `Inbox:MaxBody` (2,000), `Inbox:Senders` (`developers`, `support`), `Inbox:MaxBatch` / `BatchWait` /
  `MaxAttempts` (as 4b), readiness (Postgres), Postgres unreachable → 503 1501 (Economy's `PostgresUnavailableHandler`), its
  own lag monitor. Economy uses the same text limits for gifts (`EconomyGifts:MaxTitle`, `MaxBody`, `Senders`).
- API: section `Inbox` (`BaseUrl` `http://localhost:5500`, `ProxyTimeout` 10 s), validated on start.
- `infra/docker-compose.yml`: `inbox-postgres` (:5436) and `inbox` (:5500, `infra/inbox/Dockerfile`) under an **`inbox`**
  profile, `INBOX_POSTGRES_PASSWORD`; `tools/dev_stack.sh` runs it after Economy; Prometheus scrapes `rpg-inbox`.
- `tools/e2e.sh`: opt-in with a `#! inbox` line (as 4j's `#! challenges`): its own Inbox on port 5500 + index, its own
  database, the scenario's topic prefix; `.inbox-sql` checks; `e2e inbox-stop` / `inbox-start`.

### 3.8 Godot
- **Bridge:** `ServerBridge.cs` / `GameServerClient`: `GetInboxSummary`, `GetInboxMail`, `AckInboxPrompts`, `MarkMailRead`,
  `DeleteMail`, `ClaimGifts`; admin `SendInboxMail`, `SendGift` inside `#if DEBUG`. `ServerLink`: the menu poll (I9), the ack
  and read retries.
- **Wording** (`game/inbox/inbox_words.gd`, pure): a prompt → headline ("WEEKLY COMPLETED!" / "CHALLENGE COMPLETED!") and
  title: the challenge's display name from content (a boss mark `boss/<id>` → "Defeat <boss name>"; a 4j id → its catalog
  name, plus " · Tier <roman>" when `TierCount` > 1); the id itself when unknown.
- **UI: composed from our shared components (spec `ff7-ui` 2.12, F15; `ui-framework`), never one-off panels.** Screens
  set data on components; they do not restyle them; every look is in the theme (`UIWindowStyle` variations), not in
  overrides. Rules kept: Back top left, the description window at the top, hover previews and click selects.

  **Reused as they are:**
  | Component | Where |
  |---|---|
  | `menu_frame.tscn` (`DemoMenuFrame`: `UIBackButton` top left, the description window on top, `%Content`) | `InboxScreen` inherits it, as the Shop, Collection and Open packs do |
  | `description_window.tscn` | hovering a mail row previews it there (sender, title, "N gems to claim" or "Claimed") |
  | the list window (a PanelContainer with a title and a `UIList`) and its entry contract `set_item(item, ctx)` | the mail list, with `MailRow` as the entry scene |
  | `action_button.tscn` | Claim, Claim all, Delete, Delete read (disabled states from the theme) |
  | `UIPushButton` (`needs_online`, `offline_text`, `same_layer`) | the main menu's Inbox button; its text follows the existing "Open packs (n)" pattern in `main_menu.gd` (`inbox_text`, `inbox_count_text` exports) |
  | `UICountUp` (`ui_count_up.gd`) | the header's gem total after a claim, as the Shop, Collection and Open packs |
  | `CardAccount` (one account action in flight, the same request key re-sent, the connecting pop-up "Reconnecting…", Go offline, Back waits) | **Claim and Claim all are an account action**: a new kind `claim` beside buy, open, dust and craft, so a double click or a lost answer pays once and the player sees the same waits as the Shop |
  | `connecting_popup.tscn`, `UISpinner` | the screen's first load (blocks, with Go offline, 2.5); the claim's reconnect |
  | `UIConfirm` | not used: a claim needs no question (nothing is spent) |

  **New, built once as reusable components** (system base in `game/ui/` where it has behaviour, the look in
  `presentation/demo/ui/`):
  | Component | What it is | Reused by |
  |---|---|---|
  | `UINoticeQueue` (`game/ui/ui_notice_queue.gd`, system) + `notice_window.tscn` (look) | a queue of modal notices on the Modal layer, shown one at a time, oldest first: "1 of N" top right, OK, "OK to all (n)" past three; emits `acknowledged(ids)`; holds nothing about inboxes or challenges. Each notice is a small content scene filled with `set_item(item, ctx)` | the inbox prompts now; 5k `run-completion`'s "Run completed!" on the main menu later; any future main-menu notice |
  | `challenge_notice.tscn` (content for the queue) | the headline ("WEEKLY COMPLETED!" / "CHALLENGE COMPLETED!"), the challenge's name, "You were rewarded" + `RewardTile` | 4j's completions (same content, same queue) |
  | `RewardTile` (`reward_tile.tscn`, `set_item({currency, amount, claimed})`) | a currency icon with its amount; dimmed with a check when claimed; sizes from the theme | the notice, mail attachments, the mail row's tile; later 4j's challenge rows and the Shop's prices |
  | `MailRow` (`mail_row.tscn`, entry scene) | the sender tile (with a `RewardTile`), title (ellipsized), sender and age, the unread-or-unclaimed dot, the hover and selected states of the list entries | the mailbox |
  | `MessageView` (`message_view.tscn`) | a read pane: title, sender and date bar, scrolling text, an attachment row of `RewardTile`s, an action row | the mailbox; later any long text with rewards (patch notes, an event's results) |
  | `InboxScreen` (`inbox_screen.tscn`, inherits `menu_frame`) | composition only: the header (title, "n / 100 · m to claim", gems), the list window of `MailRow`s with Delete read and Claim all, a `MessageView` | |

  The browser demo is the visual reference; numbers (sizes, colours) go in the theme, not in the scenes. `UINoticeQueue`,
  `RewardTile` and `MessageView` get their own tests (`test_ui_notice_queue`, `test_reward_tile`, `test_message_view`).
- **Icons** from our pack (`H:\assets\game-icons\ffffff\transparent\1x1\`), copied to `presentation/demo/cards/icons/<author>/`
  and credited: screen header `delapouite/mailbox`, mail `delapouite/scroll-quill`, gems `lorc/cut-diamond`, delete
  `delapouite/trash-can`, claimed `delapouite/check-mark`.
- **Console (tool parity):** `inbox` (the summary), `inbox prompts`, `inbox ack <id|all>`, `inbox mail`, `inbox read
  <id|all>`, `inbox claim <id|all>`, `inbox delete <id|read>`, `open inbox`, `server inbox mail <player|me> "<title>"
  "<body>"`, `server gift <player|me> <gems> "<title>" "<body>"`, `wait inbox prompts <n> [s]`, `wait inbox claimed <id> [s]`.

## 4. Failure modes

| # | Situation | Behaviour | Test |
|---|---|---|---|
| F1 | The same fact delivered twice (relay republish, rebalance) (**acceptance 1**) | the processed-event row drops it; one prompt or mail, gems counted once | `DuplicateFact_OnePromptOrMail` |
| F2 | The Inbox killed after its commit, before the offset commit (**acceptance 2**) | the batch is redelivered; every event is processed already | `KilledAfterCommit_NothingTwice` (Testcontainers + Redpanda) |
| F3 | Claim pressed twice, or Claim all racing Claim, or the answer lost and pressed again (**acceptance 1**) | `UPDATE … WHERE claimed_at IS NULL` and the ledger key: paid once; the second answer lists it in `alreadyClaimed` | `ClaimTwice_PaysOnce`, `ConcurrentClaims_PayOnce` |
| F4 | Kafka down while rewards are paid or gifts claimed (**acceptance 3**) | facts wait in Economy's outbox; once it is back each prompt appears once and each claimed mail turns claimed | e2e `inbox_kafka_down` |
| F5 | Redis flushed (**acceptance 4**) | the Inbox has none; Economy's wallet cache rebuilds from Postgres (4h F22) | none new |
| F6 | A tampered battle (**acceptance 5**) | rejected 2002 as today; never verified, never paid, no prompt | e2e `inbox_rewards` checks no prompt for it |
| F7 | A battle's marks split across two batches, the first prompt already acknowledged | the second adds its gems and un-acknowledges it: it shows again with the total | `LateMark_AddsAndShowsAgain` |
| F8 | The Inbox database down | the consumer pauses and retries, never parks (4b G8); the read API answers 503 1501; claims still work (Economy) | `DatabaseDown_IsNeverParked` |
| F9 | The Inbox service down | 503 1501 on its paths only: no prompts, plain "Inbox"; facts wait on `economy.facts` (lag, the alert) | `ProxyAnswers503_WhenInboxDown`, client `test_inbox_unavailable` |
| F10 | Economy down when Claim is pressed | 503 1501; nothing claimed; press again | `ClaimWhileEconomyDown_ChangesNothing` |
| F11 | Settlement paused | claims answer 409 1704; gifts stay held | `SettlementPaused_ClaimIs409` |
| F12 | A poison message | parked (row + `inbox.dlq`), offset committed; redrive replays it | `Poison_IsParked_AndRedriveApplies` |
| F13 | A fact from before the cutover | skipped | `BeforeCutover_MakesNothing` |
| F14 | A `gift_claim` fact before its `GiftSent` (after a redrive) | `inbox_gift_claims` remembers it; the mail is inserted claimed | `ClaimBeforeMail_MailArrivesClaimed` |
| F15 | Another player's gift id in a claim | `alreadyClaimed`, nothing paid, nothing revealed | `ForeignGift_IsNeverPaid` |
| F16 | Another player's prompt or mail ids in ack, read, delete | ignored, 204 | `ForeignIds_AreIgnored` |
| F17 | Delete of unread or unclaimed mail | ignored; Delete read skips them | `UnclaimedMail_IsNeverDeleted` |
| F18 | More than 100 mail | the oldest read and claimed one is deleted; unread or unclaimed kept | `Cap_KeepsWhatWaits` |
| F19 | An admin send or gift repeated (same `requestKey`) | `alreadySent`; no second mail or gift | `SendRepeated_IsIdempotent`, `GiftRepeated_HeldOnce` |
| F20 | A gift above `EconomyGrants:MaxAmount` | 400 1703, nothing held | `GiftOverCap_Is400` |
| F21 | A prompt ack lost | retried; at most shown again in a later session | client `test_inbox_prompts` |
| F22 | A service client's token on a player path | 403 1304 | `AServiceClientsToken_IsRefused` |

Acceptance 1 (F1, F3), 2 (F2), 3 (F4), 5 (F6); 4 not applicable; 6 and 7 not touched.

## 5. Observability

| Metric | Service | Type | Labels |
|---|---|---|---|
| `rpg_inbox_facts_total` | Inbox | counter | `type`, `result` = `prompt` \| `added` \| `mail` \| `claimed` \| `duplicate` \| `before_cutover` \| `ignored` \| `parked` |
| `rpg_inbox_fact_delay_seconds` | Inbox | histogram | none (fact `OccurredAt` → committed) |
| `rpg_inbox_prompts_acked_total`, `rpg_inbox_mail_read_total`, `rpg_inbox_mail_deleted_total` | Inbox | counter | none |
| `rpg_inbox_reads_total` | Inbox | counter | `endpoint` = `summary` \| `mail`, `result` |
| `rpg_inbox_admin_sends_total` | Inbox | counter | `result` |
| `rpg_inbox_consumer_*` | Inbox | as `rpg_economy_consumer_*` (`IFactConsumerMetrics`) | `type`, `topic` |
| `rpg_inbox_consumer_lag{group}` | Inbox | gauge | its own lag monitor |
| `rpg_economy_gifts_sent_total` | Economy | counter | `result` = `sent` \| `duplicate` |
| `rpg_economy_gift_claims_total` | Economy | counter | `result` = `paid` \| `already` \| `paused` |
| `rpg_economy_gifts_held_gems` | Economy | gauge | none (sum of unclaimed gifts) |
| `rpg_economy_gems_paid_total` (exists) | Economy | counter | claims add to it |
| `rpg_proxy_requests_total` (API) | API | counter | `route` gains `inbox`, `inbox-admin` |

Never a player, message, gift, challenge or event id as a label. Grafana: an "Inbox" row (lag, fact-to-prompt delay p95,
prompts and mail per minute, held gems, parked). Alerts with unit tests in `infra/prometheus/alerts.test.yml`: `InboxLagging`,
`InboxDown` (`up{job="rpg-inbox"}`), `InboxParked` (any parked row).

## 6. Test plan

- **Contracts (pure):** goldens for every new record; `GemsCredited` without `GiftId` byte-identical to today's golden; the
  `GiftSent` schema and the regenerated `GemsCredited` schema BACKWARD compatible (G11); the new error codes unique.
- **UI components:** `test_ui_notice_queue` (order, "1 of N", OK to all past three, `acknowledged`), `test_reward_tile`,
  `test_message_view`, `test_mail_row` (states), and the screens built only from them (a scene check: `InboxScreen`
  inherits `menu_frame`).
- **Inbox (`tests/Rpg.Inbox.Tests`, new; Testcontainers Postgres + Redpanda):** the mapping table row by row; grouping (I7);
  F1, F2, F7-F9, F12-F14, F16-F19, F21, F22; the summary (prompts oldest first, ≤ 20; mail waiting counts unread or
  unclaimed; prompts never in the mail list); the mail list (newest first, deleted never, `max`); ack, read, delete.
- **Economy (`tests/Rpg.EconomyApi.Tests`):** the gift send (held, `GiftSent` in the same transaction, idempotent, cap, roles);
  the claim (wallet, ledger, account version and `GemsCredited` with `GiftId` in one transaction; F3, F10, F11, F15; the
  wallet cache deleted); migration 0004.
- **API:** `InboxProxy` (the listed paths only, `/internal/**` never, auth, the `actions` bucket, F9); `EconomyProxy` routes
  the claim and the admin gift.
- **Godot** (fake bridge, fixtures): `test_inbox_words` (headlines, titles, unknown ids), `test_inbox_prompts` (on activation
  and on the poll, one at a time, OK, OK to all, the ack retry, never in a run or in local mode), `test_inbox_screen` (list,
  open marks read, Claim and Claim all with the count-up and the gems, Claims paused, Delete only read and claimed, Delete
  read, unavailable), `test_main_menu` (the Inbox button: "Inbox (n)" and "Inbox" in the theme's button style, offline text), the console commands.
- **e2e (`tools/e2e.sh`, `#! inbox`):** `inbox_rewards` (a bot run beats a paid boss: one prompt with the party's gems
  summed; `inbox ack all` clears it; it never shows in the mail list; a tampered battle adds none), `inbox_gift` (`server gift
  me 50 …`: mail with 50 to claim, the wallet unchanged; `inbox claim all`: the wallet + 50, the mail claimed; claim again:
  nothing more), `inbox_kafka_down` (F4), `inbox_down` (runs, the economy and claims go on; prompts appear after restart).
- **Window check:** shots of the main menu with "Inbox (n)", a prompt, the mailbox before and after a claim, to
  `H:\claudeOutShots\<date> player inbox\`, then a live playtest on the dev stack.
- **No golden changes in Godot:** nothing touches combat, the run log, a hash or a snapshot.

## 7. Delivery

- **Part A, backend (`feat/inbox-backend`):** (1) contracts, Economy's gifts (migration 0004, send, claim, `GiftSent`,
  `GemsCredited.GiftId`); (2) the `Rpg.Inbox` service, its database, compose profile and Dockerfile, the consumer, read and
  admin API; (3) `InboxProxy` and the claim path in `EconomyProxy`, the console server commands, e2e.
- **Part B, UI (`feat/inbox-ui`):** the Godot components and screens as the approved demo, then a playtest.
- With Part A: `specs/design/target-architecture.md` (the Inbox built, `GiftSent`, `inbox.dlq`), the system map, the root
  `CLAUDE.md` row for `src/Rpg.Inbox`, `specs/roadmap.md`.
- **Then 4j** adds `rpg-inbox-challenges` and the `ChallengeCompleted` row (spec `challenges` 2.5); its Economy migration
  becomes 0005.

## 8. Questions (all answered 2026-12-09)

| # | Question | Proposal |
|---|---|---|
| Q1 | The Inbox button's indicator | **Decided (user, 2026-12-09): D, plain**: "Inbox (n)" styled like "Open packs (n)"; no gold, glow or outline |
| Q2 | The 2026-11-21 run-end pieces (wait for verification before the menu, upload a finished run when back online, Go offline on every wait) | **Decided (user, 2026-12-09): out of 4e, into the new slice 5k `run-completion`** (roadmap): the run's end waits for the server like the stairs, then a "Run completed!" screen; an offline-finished run is uploaded later and its screen appears on the main menu; Go offline on every wait except a hard block in a run. The menu poll (I9) shows prompts when they land |
| Q3 | Prompts or mail from run facts (a rollback, an operator reject) | **Decided (user, 2026-12-09): not now**; a later row of the mapping table |
| Q4 | Do unclaimed gifts expire (Honkai mail does)? | **Decided (user, 2026-12-09): not now**: held until claimed; `rpg_economy_gifts_held_gems` shows what is outstanding |

## 9. Design history

- 2026-11-20/21: a run-rewards pop-up became a server inbox written by the verifier in the paying transaction, with admin
  messages and gifts, notices Isaac style, the run verified before the menu (questions Q1-Q7 of that spec).
- 2026-11-29 (user): the inbox becomes its own service consuming run and economy facts (target architecture).
- 2026-12-05/06 (user): built after 4j; challenge prompts move to the inbox.
- **2026-12-09 (user): order 4h → 4e → 4j; one pipeline for main-menu prompts; first producer Economy's `GemsCredited`; 4j's
  prompt design moves here; a Honkai-style mailbox on our theme with an Inbox button. Then, reviewing the demo: a prompt
  names only the challenge, whether it is weekly, and the reward (no "verified", no summary, no "Boss defeated"); the
  headline is "WEEKLY COMPLETED!" or "CHALLENGE COMPLETED!" with nothing top left; only challenge rewards are prompts, and
  they never appear in the mailbox; challenges grant their gems automatically, **mail gems must be claimed**; the Inbox
  button reads "Inbox (n)" exactly like "Open packs (n)" (no gold, glow or outline).** This rewrite.
