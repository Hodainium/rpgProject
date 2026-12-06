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

    public static readonly IReadOnlyList<string> All = [Characters, Parties, Moves, Items, Events, Runs, Encounters];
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

/// <summary>G16: hints for a person to review, never evidence. Over the runs the player started in the last 7 days.</summary>
/// <param name="FastGapActions">Live actions played less than <c>Analytics:FastGapMs</c> after the previous one (client clock).</param>
public sealed record ReviewFlagRow(Guid PlayerId, long Runs, long Abandoned, long Rollbacks, long FastGapActions);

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
public sealed record LeaderboardEntry(int Rank, Guid PlayerId, Guid RunId, long Value, DateTimeOffset AchievedAt);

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

/// <param name="Processed">Parked events projected (or found already processed) and removed from <c>parked_events</c>.</param>
/// <param name="StillParked">Parked events left after the call (all of them, not only those it tried).</param>
public sealed record RedriveResponse(int Processed, int StillParked);
