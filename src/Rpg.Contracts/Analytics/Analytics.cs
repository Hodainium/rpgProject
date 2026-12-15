namespace Rpg.Contracts.Analytics;

// Spec game-analytics 3.6: the read API of Rpg.Analytics. Wire shapes only; every number is a count or a sum, so rates
// (win rate, average floor) are computed by the reader and every row adds up across days.

/// <summary>The areas of <c>GET /api/v1/analytics/{area}</c> (game-design 10). A rename breaks the dashboard: pinned by a test.</summary>
public static class AnalyticsAreas
{
    public const string Characters = "characters";
    public const string Parties = "parties";
    public const string Moves = "moves";
    public const string Items = "items";
    public const string Events = "events";
    public const string Runs = "runs";
    public const string Encounters = "encounters";

    // Spec analytics-economy AE7 (slice 4k): the economy and challenge areas. Every fact behind them is final (AE5): these areas
    // have no verified split, answer VerifiedOnly true and give the same rows for verified=false.
    public const string Packs = "packs";
    public const string Pulls = "pulls";
    public const string Cards = "cards";
    public const string Currency = "currency";
    public const string Challenges = "challenges";

    /// <summary>A snapshot as of the last refresh: the window does not apply (AE8).</summary>
    public const string Balances = "balances";

    public const string Gifts = "gifts";

    public static readonly IReadOnlyList<string> All =
        [Characters, Parties, Moves, Items, Events, Runs, Encounters, Packs, Pulls, Cards, Currency, Challenges, Balances, Gifts];
}

/// <summary>One page of an area.</summary>
/// <param name="AsOf">When the views were last refreshed (G7); the minimum value when they never were.</param>
/// <param name="VerifiedOnly">Rows count only what the replay verified (G14); false: everything accepted, verified or not.</param>
/// <param name="From">First UTC day included.</param>
/// <param name="To">Last UTC day included.</param>
public sealed record AnalyticsPage<TRow>(DateTimeOffset AsOf, bool VerifiedOnly, DateOnly From, DateOnly To,
    IReadOnlyList<TRow> Rows);

/// <param name="EndedRuns">Runs no longer Active (Won, Lost, Abandoned, Rejected).</param>
/// <param name="FloorsReachedSum">The ended runs' floors reached (0-based, as RunEnded), summed.</param>
public sealed record CharacterStat(string CharacterId, long Runs, long Wins, long EndedRuns, long FloorsReachedSum);

/// <param name="CharacterIds">The party, sorted by ordinal string order (one row per set of characters, any slot order).</param>
public sealed record PartyStat(IReadOnlyList<string> CharacterIds, long Runs, long Wins, long FloorsReachedSum);

/// <param name="UnitId">The acting party member's unit definition id.</param>
/// <param name="Ability">The ability tag.</param>
/// <param name="Extra">Of the uses, One More actions.</param>
/// <param name="Interrupts">Of the uses, ult interrupts.</param>
public sealed record MoveStat(string UnitId, string Ability, long Uses, long Extra, long Interrupts);

/// <param name="Kind">Item, Equipment or Keys.</param>
/// <param name="Source">Where it was on offer (<c>OfferSource</c>); a take with no earlier offer of the item counts as Other,
/// a buy as Shop.</param>
/// <param name="CharacterId">Who received it, on take and buy rows; null on the offered counts (and for armor and keys).</param>
/// <param name="CoinsSpent">Coins paid on buys.</param>
public sealed record ItemStat(string ItemId, string Kind, string Source, string? CharacterId, long Offered, long Taken,
    long Bought, long CoinsSpent);

/// <param name="EventId">The event of the room the choice was made in, from the verified floor digest (G15); <c>unknown</c>
/// when the floor is not verified yet or the choice was not in a room (the rest stop).</param>
public sealed record EventDecisionStat(string EventId, int Page, int Choice, long Chosen);

/// <param name="Status">Active, Won, Lost, Abandoned or Rejected (a win still verifying is Active, G19).</param>
/// <param name="FloorReached">The run's end floor; for an Active run, the highest floor of its live actions (-1: none yet).</param>
public sealed record RunDepthStat(string RunStructureId, string Status, int FloorReached, long Runs);

/// <param name="Outcome">The battle log's claimed outcome; on verified rows, the outcome the replay proved (G14).</param>
public sealed record EncounterStat(string EncounterId, string Outcome, long Battles);

/// <summary>Packs of one type in the window (spec analytics-economy AE7).</summary>
/// <param name="Bought">Packs bought (a buy of several counts each).</param>
/// <param name="GemsSpent">Their price: count × price each.</param>
/// <param name="Refunded">Unopened packs taken back with a refund (their gems also appear as a <c>refund</c> currency flow).</param>
public sealed record PackStat(string PackId, long Bought, long GemsSpent, long Opened, long Refunded, long GemsRefunded);

/// <summary>What came out of one pack type, by rarity: game-design 10 "what comes out".</summary>
/// <param name="AutoDusted">Of the pulls, duplicates turned into dust.</param>
/// <param name="Pity">Of the pulls, forced by a pity timer.</param>
public sealed record PullStat(string PackId, string Rarity, long Pulled, long AutoDusted, long Pity);

/// <summary>One card's life: pulled (packs), auto-dusted, dusted by hand, crafted, and the dust each way.</summary>
/// <param name="DustGained">Dust its duplicates and its dusting by hand made.</param>
/// <param name="DustSpent">Dust its crafts cost.</param>
public sealed record CardStat(string CardId, string Rarity, long Pulled, long AutoDusted, long Dusted, long Crafted,
    long DustGained, long DustSpent);

/// <summary>A currency flow (spec analytics-economy 3.3).</summary>
/// <param name="Currency"><c>gems</c> or <c>dust</c>.</param>
/// <param name="Direction"><c>in</c> or <c>out</c>.</param>
/// <param name="Reason">Gems in: a <c>GemsCredited</c> reason; gems out: <c>pack_buy</c>; dust in: <c>auto_dust</c> or <c>dust</c>;
/// dust out: <c>craft</c>.</param>
/// <param name="Changes">The wallet changes that made the flow.</param>
public sealed record CurrencyFlowStat(string Currency, string Direction, string Reason, long Amount, long Changes);

/// <summary>One challenge tier in the window: completions (challenge.facts), the amount they were worth, and the gems
/// Economy actually credited for it (GemsCredited challenge_grant; less only while a grant is parked).</summary>
/// <param name="Players">Distinct players over the whole window (not summed per day).</param>
public sealed record ChallengeStat(string ChallengeId, int Tier, long Completions, long Players, long Amount, long Granted);

/// <summary>AE8: a snapshot at AsOf; the window does not apply.</summary>
/// <param name="Accounts">Accounts whose balance in the currency is known.</param>
/// <param name="Held">Their balances, summed.</param>
public sealed record BalanceStat(string Currency, long Accounts, long Held, long P50, long P90, long Max);

/// <summary>Operator gifts (spec player-inbox): sent, claimed and expired in the window (by the day of each; expiry spec
/// data-retention DR15), and, as of AsOf, the gifts neither claimed nor expired and their gems (sent - claimed - expired over all
/// time). One row.</summary>
public sealed record GiftStat(long Sent, long GemsSent, long Claimed, long GemsClaimed, long Expired, long GemsExpired,
    long UnclaimedNow, long GemsUnclaimedNow);

/// <summary>G16: hints for a person to review, never evidence. Over the runs the player started in the last 7 days.</summary>
/// <param name="FastGapActions">Live actions played less than <c>Analytics:FastGapMs</c> after the previous one (client clock).</param>
/// <param name="DisplayName">The player's name (spec live-dashboard L10, L17); null while Analytics has none.</param>
public sealed record ReviewFlagRow(Guid PlayerId, long Runs, long Abandoned, long Rollbacks, long FastGapActions,
    string? DisplayName = null);

/// <summary><c>GET /api/v1/analytics/live?hours=</c> (G9): the hourly tiles, newest first.</summary>
public sealed record LiveTilesResponse(DateTimeOffset AsOf, IReadOnlyList<LiveBucket> Hours);

/// <param name="Hour">The UTC hour the bucket starts at.</param>
public sealed record LiveBucket(DateTimeOffset Hour, long RunsStarted, long RunsWon, long Battles, long ItemsTaken);

/// <summary>
/// The boards of <c>GET /api/v1/analytics/leaderboards/{board}</c> (G17). Every board is built from what the replay verified.
/// A rename breaks the dashboard: pinned by a test.
/// </summary>
public static class LeaderboardBoards
{
    /// <summary>A verified win's party moves (party decisions only, One More and interrupts included); lower is better.</summary>
    public const string FewestMoves = "fewest-moves";

    /// <summary>The floor reached by a verified ended run (Won, Lost or Abandoned); higher is better.</summary>
    public const string DeepestFloor = "deepest-floor";

    /// <summary>Per player: verified wins; higher is better.</summary>
    public const string Clears = "clears";

    /// <summary>Per player: the best run of consecutive verified wins ever; higher is better.</summary>
    public const string Streak = "streak";

    /// <summary>The scope of every player's runs; any other scope is a character id (a character in the run's party).</summary>
    public const string AllScope = "all";

    public static readonly IReadOnlyList<string> All = [FewestMoves, DeepestFloor, Clears, Streak];
}

/// <summary>One board, best first.</summary>
/// <param name="Scope"><c>all</c> or a character id.</param>
public sealed record LeaderboardResponse(string Board, string Scope, IReadOnlyList<LeaderboardEntry> Entries);

/// <param name="Rank">1 for the best entry; ties are broken by <paramref name="AchievedAt"/>, earlier first.</param>
/// <param name="Value">fewest-moves: party moves; deepest-floor: the floor reached (0-based, as RunEnded); clears: verified
/// wins; streak: the best streak.</param>
/// <param name="RunId">The run that set the value; for clears, the player's latest verified win; for streak, the last win of
/// the best streak.</param>
/// <param name="AchievedAt">When that run was verified.</param>
/// <param name="DisplayName">The player's name (spec live-dashboard L10, L17); null while Analytics has none.</param>
public sealed record LeaderboardEntry(int Rank, Guid PlayerId, Guid RunId, long Value, DateTimeOffset AchievedAt,
    string? DisplayName = null);

// Spec live-dashboard (slice 7) 3.1: what the dashboard reads besides the areas, the live tiles, the boards and the flags.

/// <summary>
/// <c>GET /api/v1/analytics/now</c> (<c>analytics-reader</c> or <c>ops-admin</c>, L7): counts of the projection tables, facts as
/// received (not yet verified). The windows are configuration; the dashboard's labels name them.
/// </summary>
/// <param name="AsOf">When this snapshot was built (one per Analytics process at most every <c>Analytics:NowSnapshotTtl</c>).</param>
/// <param name="ActivePlayers">Distinct players with an action received or a run started in the last 5 min.</param>
/// <param name="RunsInProgress">Active runs with a start or an action received in the last 15 min.</param>
/// <param name="BattlesLast5Min">Battles whose upload was received in the last 5 min.</param>
/// <param name="RollbacksLastHour">Rollbacks in the last hour.</param>
/// <param name="TerminalRollbacksLastHour">Of those, the terminal ones.</param>
/// <param name="LatestFactAt">The newest action's receipt time (null before any): how fresh the data is (F1).</param>
public sealed record NowResponse(DateTimeOffset AsOf, long ActivePlayers, long RunsInProgress, long BattlesLast5Min,
    long RollbacksLastHour, long TerminalRollbacksLastHour, DateTimeOffset? LatestFactAt);

/// <summary>
/// <c>GET /api/v1/analytics/feed?limit=1-200&amp;kinds=</c> (<c>analytics-reader</c> or <c>ops-admin</c>, L9): the newest facts of
/// the projection tables, newest first. No cursor: the reader merges by <see cref="FeedItem.Id"/>.
/// </summary>
public sealed record FeedResponse(DateTimeOffset AsOf, IReadOnlyList<FeedItem> Items);

/// <summary>
/// One fact of the feed. <paramref name="Id"/> is stable per fact (derived from the source row's key), so a repeated poll returns
/// the same id. Detail fields by kind (the others null): RunStarted: RunStructureId, CharacterIds. RunEnded: Status (Won, Lost,
/// Abandoned, Rejected), Floor. Battle: EncounterId, Outcome (claimed), Floor, Verified. Rollback: Reason, Terminal. PackOpened:
/// PackId, Rarity (the best card of the opening). ChallengeTier: ChallengeId, Tier, Daily.
/// </summary>
/// <param name="At">When it happened: the run's start or end, the battle's receipt, the rollback, the opening, the completion.</param>
/// <param name="DisplayName">The player's name (L10, L17); null while Analytics has none.</param>
public sealed record FeedItem(
    Guid Id, FeedKind Kind, DateTimeOffset At, Guid PlayerId, string? DisplayName,
    string? RunStructureId = null, IReadOnlyList<string>? CharacterIds = null, string? Status = null, int? Floor = null,
    string? EncounterId = null, string? Outcome = null, bool? Verified = null,
    string? Reason = null, bool? Terminal = null,
    string? PackId = null, string? Rarity = null,
    string? ChallengeId = null, int? Tier = null, bool? Daily = null);

/// <summary>The kinds of <see cref="FeedItem"/> (strings on the wire). A rename breaks the dashboard: pinned by a test.</summary>
public enum FeedKind { RunStarted, RunEnded, Battle, Rollback, PackOpened, ChallengeTier }

/// <summary>
/// <c>GET /api/v1/analytics/dashboard-config</c> (anonymous, L18): what the dashboard needs before it can sign in. No secret: a
/// public client id and two URLs.
/// </summary>
/// <param name="Authority">The Keycloak realm URL the dashboard signs in at.</param>
/// <param name="GrafanaUrl">The header's "Open Grafana" link; null hides it.</param>
public sealed record DashboardConfig(string Authority, string ClientId, string? GrafanaUrl);

/// <summary>
/// <c>GET</c> and <c>POST /api/v1/admin/analytics/backfill</c> on the game server API (G12, 3.2a, <c>ops-admin</c>): the one-time
/// backfill of the run facts of the history before the cutover.
/// </summary>
/// <param name="State"><c>idle</c> (never started), <c>running</c> or <c>done</c>.</param>
/// <param name="Cutoff">The cutover plus its margin: runs started and actions received before it are sent.</param>
/// <param name="LastRunId">The last run finished (runs go in run id order); a restart resumes after it.</param>
/// <param name="RunsDone">Runs finished so far.</param>
/// <param name="RowsWritten">Outbox rows written so far (rows skipped as already written are not counted).</param>
/// <param name="Paused">The job is waiting for the outbox to catch up (the throttle: verification goes first).</param>
public sealed record BackfillStatus(string State, DateTimeOffset Cutoff, Guid? LastRunId, long RunsDone, long RowsWritten,
    bool Paused, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt);

/// <summary>The states of <see cref="BackfillStatus.State"/>.</summary>
public static class BackfillStates
{
    public const string Idle = "idle";
    public const string Running = "running";
    public const string Done = "done";
}

/// <summary>Body of <c>POST /api/v1/analytics/admin/redrive</c>: one parked event, or every one (null).</summary>
public sealed record RedriveRequest(Guid? EventId = null);

/// <param name="Processed">Parked events projected (or found already processed) and removed from their parked table
/// (<c>parked_events</c>, <c>economy_parked_events</c>, <c>challenge_parked_events</c>; spec analytics-economy AE3).</param>
/// <param name="StillParked">Parked events left after the call in the three tables (all of them, not only those it tried).</param>
public sealed record RedriveResponse(int Processed, int StillParked);
