using System.Text.Json.Serialization;

namespace Rpg.Contracts.Challenges;

// Spec challenges 3.2 (slice 4j): the Challenges service's read and admin API, reached through the API's ChallengesProxy. Wire
// shapes only: a challenge is a criterion (what to count, by ids) plus tiers (thresholds). No game rule: Godot reports facts, the
// service matches ids and adds numbers (J3). Names and icons are content keys the client resolves (player-inbox I6).

/// <summary>The screen's tabs (spec 3.3, user 2026-12-06): a small fixed set.</summary>
public static class ChallengeTabs
{
    /// <summary>Spec daily-challenges DC9: the day's set, the screen's first tab.</summary>
    public const string Daily = "daily";
    public const string Weekly = "weekly";
    public const string Kills = "kills";
    public const string Bosses = "bosses";
    public const string Completions = "completions";

    public static readonly IReadOnlyList<string> All = [Daily, Weekly, Kills, Bosses, Completions];
}

/// <summary>A challenge's cycle (J7): once ever, once per ISO week (Monday 00:00 UTC), or once per UTC day (spec daily-challenges DC4).</summary>
public static class ChallengeCycles
{
    public const string Once = "once";
    public const string Weekly = "weekly";

    /// <summary>The UTC day, key <c>2026-12-13</c>, ends 00:00 UTC (spec daily-challenges DC4).</summary>
    public const string Daily = "daily";

    public static readonly IReadOnlyList<string> All = [Once, Weekly, Daily];
}

/// <summary>What a criterion counts (J3): a small fixed set, so it is also a metric label.</summary>
public static class CriterionTypes
{
    /// <summary>A verified battle's kills of the given enemy ids (+count).</summary>
    public const string Kill = "kill";

    /// <summary>A verified Won run whose party and route match the filters (+1).</summary>
    public const string RunWon = "run_won";

    /// <summary>The deepest floor a verified run reached (max).</summary>
    public const string FloorReached = "floor_reached";

    /// <summary>A content milestone held during a verified action (+1).</summary>
    public const string Milestone = "milestone";

    /// <summary>A verified run ended, whatever its status (+1).</summary>
    public const string RunEnded = "run_ended";

    /// <summary>A verified Won run (+1), no filters.</summary>
    public const string Clears = "clears";

    /// <summary>Spec daily-challenges DC2: run stats (<c>Stat.*</c> ids, any of, summed) an action added, as the replay counted them.</summary>
    public const string Stat = "stat";

    public static readonly IReadOnlyList<string> All = [Kill, RunWon, FloorReached, Milestone, RunEnded, Clears, Stat];
}

/// <summary>One criterion: what is counted. Every filter is optional; all given filters must match. Ids only, never rules.</summary>
/// <param name="Subjects">kill: enemy ids (any of); milestone: milestone ids (any of); stat: stat ids (any of, summed).</param>
/// <param name="PartyIncludes">run_won: every id is in the winning party.</param>
/// <param name="PartySize">run_won: the party has exactly this many characters.</param>
/// <param name="Chapters">run_won / floor_reached: the route went through all of these.</param>
/// <param name="RunStructureId">run_won / floor_reached: the run structure (e.g. <c>run.the_descent</c>), as
/// <c>RunVerified.RunStructureId</c> carries it.</param>
/// <param name="WeeklyParty">run_won: the party is exactly this week's drawn party (J9).</param>
public sealed record ChallengeCriterion(string Type,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Subjects = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? PartyIncludes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PartySize = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Chapters = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RunStructureId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool WeeklyParty = false);

/// <summary>One catalog entry (a challenge): a criterion and its ascending tier thresholds on one counter (J5).</summary>
/// <param name="Cycle"><see cref="ChallengeCycles"/>.</param>
/// <param name="Tiers">Ascending thresholds; <c>[1]</c> for a one-shot.</param>
/// <param name="RewardRule">A <c>challenge_reward_rules</c> id (J6): what each tier pays.</param>
/// <param name="Group">The screen's section header key ("The Cellar", "Party").</param>
/// <param name="TitleKey">Resolved by the client from content; the id when unknown.</param>
/// <param name="WeeklyPool">One of the weekly pool the week's set is drawn from (J8).</param>
/// <param name="Always">In every week's set (The Week's Party, J8).</param>
/// <param name="DailyPool">Spec daily-challenges DC5: one of the daily pool the day's set is drawn from (only, and every, daily entry).</param>
public sealed record ChallengeEntry(string Id, string Tab, string Cycle, ChallengeCriterion Criterion, IReadOnlyList<long> Tiers,
    string RewardRule = "standard",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Group = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TitleKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? IconKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool WeeklyPool = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Always = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DailyPool = false);

/// <summary>
/// PUT /api/v1/admin/challenges/catalog (<c>economy-admin</c>): a new catalog version, the Godot export
/// (<c>infra/challenges/challenge_catalog.json</c>). In force from now; facts match the version in force at their time (F15).
/// </summary>
/// <param name="WeeklyPartyPool">The class ids the week's party is drawn from (J9).</param>
public sealed record ChallengeCatalogRequest(IReadOnlyList<ChallengeEntry> Entries, IReadOnlyList<string> WeeklyPartyPool);

public sealed record ChallengeCatalogResponse(int Version, DateTimeOffset EffectiveFrom, int Entries, string CreatedBy);

/// <summary>PUT /api/v1/admin/challenges/rewards/{ruleId}: a new version of a reward rule. <c>Amount</c> 0 retires it (F16).</summary>
public sealed record ChallengeRewardRuleRequest(string Currency, [property: JsonRequired] int Amount);

public sealed record ChallengeRewardRuleResponse(string RuleId, string Currency, int Amount, int Version, DateTimeOffset EffectiveFrom,
    string CreatedBy);

/// <summary>PUT /api/v1/admin/challenges/weeks/{weekKey}: pins a week's set by hand (an event); DELETE unpins (J8).</summary>
public sealed record ChallengeWeekRequest(IReadOnlyList<string> EntryIds);

/// <summary>
/// PUT /api/v1/admin/challenges/days/{dayKey} (<c>economy-admin</c>): pins a day's set by hand; DELETE unpins (spec
/// daily-challenges DC5, as <see cref="ChallengeWeekRequest"/>).
/// </summary>
public sealed record ChallengeDayRequest(IReadOnlyList<string> EntryIds);

/// <summary>GET /api/v1/challenges: this week's set, the week's party and every catalog entry with the player's progress (J15).</summary>
/// <param name="WeekKey">The ISO week, <c>2026-W49</c>.</param>
/// <param name="WeekEndsAt">The next Monday 00:00 UTC.</param>
/// <param name="WeekParty">This week's drawn party (J9), sorted as the draw ranks them.</param>
/// <param name="Weekly">This week's set (drawn or pinned), with progress in this week's cycle.</param>
/// <param name="Challenges">Every once entry, by id.</param>
/// <param name="DayKey">Spec daily-challenges 3.1 (additive): the UTC day, <c>2026-12-13</c>.</param>
/// <param name="DayEndsAt">The next 00:00 UTC.</param>
/// <param name="Daily">The day's set (drawn or pinned), with progress in the day's cycle; empty when the catalog has no daily pool.</param>
public sealed record ChallengesResponse(string WeekKey, DateTimeOffset WeekEndsAt, IReadOnlyList<string> WeekParty,
    IReadOnlyList<ChallengeProgressDto> Weekly, IReadOnlyList<ChallengeProgressDto> Challenges,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DayKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? DayEndsAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ChallengeProgressDto>? Daily = null);

/// <summary>One entry and the player's counter in its current cycle.</summary>
/// <param name="TiersDone">Tiers whose threshold the counter reached.</param>
/// <param name="NextThreshold">The next tier's threshold; null when every tier is done.</param>
/// <param name="RewardPerTier">What a tier pays now (the entry's reward rule in force; 0 when retired).</param>
/// <param name="LastCompletedAt">When the player last completed a tier of it in this cycle (the client's NEW marker).</param>
public sealed record ChallengeProgressDto(ChallengeEntry Entry, long Value, int TiersDone, long? NextThreshold, int RewardPerTier,
    string Currency, DateTimeOffset? LastCompletedAt);

/// <summary>POST /api/v1/admin/challenges/redrive (<c>ops-admin</c>): every parked fact, or one by its event id.</summary>
public sealed record ChallengeRedriveRequest(Guid? EventId = null);

/// <summary>How many parked facts were handled, and how many are still parked (they failed again).</summary>
public sealed record ChallengeRedriveResponse(int Rows, int StillParked);
