using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Rpg.Contracts.Challenges;

namespace Rpg.Challenges;

/// <summary>One stored catalog version (spec challenges 3.4): immutable once written.</summary>
public sealed class CatalogVersion
{
    public CatalogVersion(int version, DateTimeOffset effectiveFrom, IReadOnlyList<ChallengeEntry> entries,
        IReadOnlyList<string> weeklyPartyPool)
    {
        Version = version;
        EffectiveFrom = effectiveFrom;
        Entries = entries;
        WeeklyPartyPool = weeklyPartyPool;
        ById = entries.ToDictionary(e => e.Id, StringComparer.Ordinal);
    }

    public int Version { get; }
    public DateTimeOffset EffectiveFrom { get; }
    public IReadOnlyList<ChallengeEntry> Entries { get; }
    public IReadOnlyList<string> WeeklyPartyPool { get; }
    public IReadOnlyDictionary<string, ChallengeEntry> ById { get; }

    /// <summary>The weekly pool the week's set is drawn from (J8), and the entries in every week's set.</summary>
    public IEnumerable<ChallengeEntry> Pool => Entries.Where(e => e.WeeklyPool);

    public IEnumerable<ChallengeEntry> AlwaysWeekly => Entries.Where(e => e.Always);

    /// <summary>Spec daily-challenges DC5: the daily pool the day's set is drawn from.</summary>
    public IEnumerable<ChallengeEntry> DailyPool => Entries.Where(e => e.DailyPool);
}

/// <summary>
/// Spec challenges J7, J8, J9: the cycle keys and the week's draws. Deterministic and the same for every player, no stored schedule
/// and no RNG stream: a hash order over ids (a live-ops choice, never a game rule). Vectors: <c>challenge-week-vectors.json</c>.
/// </summary>
public static partial class ChallengeWeeks
{
    /// <summary>The ISO 8601 week in UTC, as 4d's cycle keys (<c>2026-W49</c>); the Inbox reads it as "WEEKLY COMPLETED!".</summary>
    public static string WeekKey(DateTimeOffset at)
    {
        var utc = at.UtcDateTime;
        return string.Create(CultureInfo.InvariantCulture, $"{ISOWeek.GetYear(utc):D4}-W{ISOWeek.GetWeekOfYear(utc):D2}");
    }

    /// <summary>When the week of <paramref name="at"/> ends: the next Monday 00:00 UTC.</summary>
    public static DateTimeOffset WeekEndsAt(DateTimeOffset at)
    {
        var utc = at.UtcDateTime;
        var monday = utc.Date.AddDays(-(((int)utc.DayOfWeek + 6) % 7));
        return new DateTimeOffset(monday.AddDays(7), TimeSpan.Zero);
    }

    /// <summary>A valid week key (the admin pin's path).</summary>
    public static bool IsWeekKey(string key)
    {
        if (!WeekKeyPattern().IsMatch(key))
        {
            return false;
        }

        var year = int.Parse(key[..4], CultureInfo.InvariantCulture);
        var week = int.Parse(key[6..], CultureInfo.InvariantCulture);
        return year is >= 2000 and <= 9998 && week >= 1 && week <= ISOWeek.GetWeeksInYear(year);
    }

    /// <summary>Spec daily-challenges DC4: the UTC day, <c>2026-12-13</c>; the Inbox reads it as "DAILY COMPLETED!".</summary>
    public static string DayKey(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>When the day of <paramref name="at"/> ends: the next 00:00 UTC.</summary>
    public static DateTimeOffset DayEndsAt(DateTimeOffset at) => new(at.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);

    /// <summary>A valid day key (the admin pin's path): an ISO date that exists, years 2000 to 9998 as the week's.</summary>
    public static bool IsDayKey(string key) =>
        DayKeyPattern().IsMatch(key)
        && DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
        && day.Year is >= 2000 and <= 9998;

    /// <summary>
    /// Spec data-retention DR7: when the cycle of <paramref name="cycle"/> at <paramref name="at"/> closes (the next Monday or the next
    /// midnight, UTC); <see cref="DateTimeOffset.MaxValue"/> for <c>once</c>, which never closes.
    /// </summary>
    public static DateTimeOffset CycleEndsAt(string cycle, DateTimeOffset at) => cycle switch
    {
        ChallengeCycles.Weekly => WeekEndsAt(at),
        ChallengeCycles.Daily => DayEndsAt(at),
        _ => DateTimeOffset.MaxValue,
    };

    /// <summary>The cycle key of <paramref name="cycle"/> at <paramref name="at"/>: <c>once</c>, the ISO week or the UTC day.</summary>
    public static string CycleKey(string cycle, DateTimeOffset at) => cycle switch
    {
        ChallengeCycles.Weekly => WeekKey(at),
        ChallengeCycles.Daily => DayKey(at),
        _ => ChallengeCycles.Once,
    };

    /// <summary>J8: the pool sorted on <c>SHA-256(weekKey + ":" + entryId)</c>, the first <paramref name="count"/>.</summary>
    public static IReadOnlyList<string> DrawEntries(string weekKey, IEnumerable<string> pool, int count) =>
        Draw(pool, id => weekKey + ":" + id, count);

    /// <summary>J9: the party pool sorted on <c>SHA-256(weekKey + ":party:" + classId)</c>, the first <paramref name="size"/>.</summary>
    public static IReadOnlyList<string> DrawParty(string weekKey, IEnumerable<string> pool, int size) =>
        Draw(pool, id => weekKey + ":party:" + id, size);

    private static IReadOnlyList<string> Draw(IEnumerable<string> pool, Func<string, string> name, int count) =>
        [.. pool.Distinct(StringComparer.Ordinal)
            .Select(id => (Id: id, Rank: Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name(id))))))
            .OrderBy(x => x.Rank, StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal)
            .Take(Math.Max(0, count)).Select(x => x.Id)];

    /// <summary>
    /// The week's set: the pinned ids when an operator pinned the week (only those still in the catalog's pool), else the draw; then
    /// every <c>always</c> entry. In that order.
    /// </summary>
    public static IReadOnlyList<string> WeekSet(CatalogVersion catalog, string weekKey, IReadOnlyList<string>? pinned, int count)
    {
        var pool = catalog.Pool.Select(e => e.Id).ToList();
        var chosen = pinned is not null
            ? pinned.Where(id => catalog.ById.TryGetValue(id, out var e) && e.WeeklyPool).Distinct(StringComparer.Ordinal).ToList()
            : DrawEntries(weekKey, pool, count);
        return [.. chosen, .. catalog.AlwaysWeekly.Select(e => e.Id).Where(id => !chosen.Contains(id, StringComparer.Ordinal))];
    }

    /// <summary>
    /// Spec daily-challenges DC5: the day's set, the pinned ids when an operator pinned the day (only those still in the catalog's
    /// daily pool), else the daily pool drawn by J8's hash on the day key (<c>SHA-256(dayKey + ":" + entryId)</c>, first N).
    /// </summary>
    public static IReadOnlyList<string> DaySet(CatalogVersion catalog, string dayKey, IReadOnlyList<string>? pinned, int count) =>
        pinned is not null
            ? [.. pinned.Where(id => catalog.ById.TryGetValue(id, out var e) && e.DailyPool).Distinct(StringComparer.Ordinal)]
            : DrawEntries(dayKey, catalog.DailyPool.Select(e => e.Id), count);

    [GeneratedRegex(@"^\d{4}-W\d{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex WeekKeyPattern();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex DayKeyPattern();
}

/// <summary>Spec challenges 3.2, F21: what a catalog or reward rule PUT must hold (400 1601 otherwise, nothing written).</summary>
public static partial class ChallengeValidator
{
    public const int MaxEntries = 2000;
    public const int MaxTiers = 20;
    public const int MaxListItems = 100;
    public const int MaxAmount = 1_000_000;

    /// <summary>The one currency a challenge pays in 4j (rewards other than gems are not in the slice).</summary>
    public const string Gems = "gems";

    /// <summary>
    /// Key-safe ids: letters, digits, <c>.</c>, <c>_</c> and <c>-</c> (no <c>/</c>: the ledger's reward id is <c>&lt;id&gt;/t&lt;n&gt;</c>,
    /// and 4d's boss marks are <c>boss/…</c>, F21).
    /// </summary>
    public static bool IsId(string? id) => id is not null && IdPattern().IsMatch(id);

    /// <summary>Null when <paramref name="request"/> is a valid catalog given the reward rules that exist, else why not.</summary>
    public static string? Validate(ChallengeCatalogRequest? request, IReadOnlySet<string> rewardRules, int weeklyPartySize)
    {
        if (request?.Entries is not { } entries || request.WeeklyPartyPool is not { } party)
        {
            return "A body with entries and weeklyPartyPool is required.";
        }

        if (entries.Count is 0 or > MaxEntries)
        {
            return $"1 to {MaxEntries} entries are required.";
        }

        if (party.Count > MaxListItems || party.Any(id => !IsId(id)) || party.Distinct(StringComparer.Ordinal).Count() != party.Count)
        {
            return $"weeklyPartyPool must hold at most {MaxListItems} distinct ids.";
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry is null)
            {
                return "An entry is null.";
            }

            if (Entry(entry, rewardRules) is { } problem)
            {
                return $"{entry.Id}: {problem}";
            }

            if (!ids.Add(entry.Id))
            {
                return $"{entry.Id}: the id is used twice.";
            }
        }

        if (entries.Any(e => e.Criterion.WeeklyParty) && party.Count < weeklyPartySize)
        {
            return $"A weekly-party entry needs a weeklyPartyPool of at least {weeklyPartySize} classes.";
        }

        return null;
    }

    private static string? Entry(ChallengeEntry entry, IReadOnlySet<string> rewardRules)
    {
        if (!IsId(entry.Id))
        {
            return "a bad id (letters, digits, '.', '_' and '-', up to 100).";
        }

        if (!ChallengeTabs.All.Contains(entry.Tab))
        {
            return $"an unknown tab '{entry.Tab}'.";
        }

        if (!ChallengeCycles.All.Contains(entry.Cycle))
        {
            return $"an unknown cycle '{entry.Cycle}'.";
        }

        if (entry.Tiers is not { Count: >= 1 and <= MaxTiers } tiers || tiers[0] < 1 || tiers.Zip(tiers.Skip(1)).Any(p => p.Second <= p.First))
        {
            return $"1 to {MaxTiers} tiers are required, each at least 1 and ascending.";
        }

        if (!IsId(entry.RewardRule) || !rewardRules.Contains(entry.RewardRule))
        {
            return $"an unknown reward rule '{entry.RewardRule}'.";
        }

        if ((entry.WeeklyPool || entry.Always) != (entry.Cycle == ChallengeCycles.Weekly))
        {
            return "a weekly entry is in the weekly pool or always in the set, and only a weekly entry is.";
        }

        if (entry.WeeklyPool && entry.Always)
        {
            return "an entry is either drawn (weeklyPool) or always in the set, not both.";
        }

        // Spec daily-challenges DC5, DC9: every daily entry is in the daily pool and on the Daily tab, and only a daily entry is.
        if (entry.DailyPool != (entry.Cycle == ChallengeCycles.Daily))
        {
            return "a daily entry is in the daily pool (dailyPool), and only a daily entry is.";
        }

        if ((entry.Tab == ChallengeTabs.Daily) != (entry.Cycle == ChallengeCycles.Daily))
        {
            return "a daily entry is on the daily tab, and only a daily entry is.";
        }

        if ((entry.Group ?? "").Length > 100 || (entry.TitleKey ?? "").Length > 100 || (entry.IconKey ?? "").Length > 200)
        {
            return "group and titleKey take at most 100 characters, iconKey 200.";
        }

        return entry.Criterion is { } criterion ? Criterion(criterion, entry.Cycle) : "a criterion is required.";
    }

    private static string? Criterion(ChallengeCriterion c, string cycle)
    {
        if (!CriterionTypes.All.Contains(c.Type))
        {
            return $"an unknown criterion type '{c.Type}'.";
        }

        foreach (var (name, list) in new[] { ("subjects", c.Subjects), ("partyIncludes", c.PartyIncludes), ("chapters", c.Chapters) })
        {
            if (list is not null && (list.Count is 0 or > MaxListItems || list.Any(id => !IsId(id))))
            {
                return $"{name} holds 1 to {MaxListItems} ids when given.";
            }
        }

        if (c.RunStructureId is not null && !IsId(c.RunStructureId))
        {
            return "a bad runStructureId.";
        }

        if (c.PartySize is < 1 or > 8)
        {
            return "partySize is 1 to 8 when given.";
        }

        // Which filters each type takes (J3): a filter a type does not take is a catalog mistake, never ignored.
        var takes = c.Type switch
        {
            CriterionTypes.Kill or CriterionTypes.Milestone or CriterionTypes.Stat => Filters.Subjects,
            CriterionTypes.RunWon => Filters.Party | Filters.Route,
            CriterionTypes.FloorReached => Filters.Route,
            CriterionTypes.RunEnded => Filters.Structure,
            _ => Filters.None,   // clears
        };
        var given = (c.Subjects is null ? Filters.None : Filters.Subjects)
                    | (c.PartyIncludes is null && c.PartySize is null && !c.WeeklyParty ? Filters.None : Filters.Party)
                    | (c.Chapters is null ? Filters.None : Filters.Chapters)
                    | (c.RunStructureId is null ? Filters.None : Filters.Structure);
        if ((given & ~takes) != Filters.None)
        {
            return $"a filter that '{c.Type}' does not take.";
        }

        if ((takes & Filters.Subjects) != 0 && c.Subjects is null)
        {
            return $"'{c.Type}' needs subjects.";
        }

        if (c.WeeklyParty && cycle != ChallengeCycles.Weekly)
        {
            return "a weekly-party criterion is a weekly entry.";
        }

        // Spec daily-challenges 3.1: a stat is a run stat tag (Stat.*, Godot's RunStats); the catalog check in Godot names the list.
        if (c.Type == CriterionTypes.Stat && c.Subjects!.Any(s => !StatPattern().IsMatch(s)))
        {
            return "a stat subject is a Stat.* tag (e.g. Stat.Keys.Found).";
        }

        return null;
    }

    /// <summary>Null when the rule is valid (F21).</summary>
    public static string? ValidateRule(string ruleId, ChallengeRewardRuleRequest? request)
    {
        if (!IsId(ruleId))
        {
            return "A bad rule id.";
        }

        if (request is null || request.Currency != Gems)
        {
            return "The currency must be gems.";
        }

        return request.Amount is < 0 or > MaxAmount ? $"The amount must be 0 to {MaxAmount} (0 retires the rule)." : null;
    }

    [Flags]
    private enum Filters
    {
        None = 0,
        Subjects = 1,
        Party = 2,
        Chapters = 4,
        Structure = 8,
        Route = Chapters | Structure,
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^Stat(\.[A-Za-z0-9_]+)+$", RegexOptions.CultureInvariant)]
    private static partial Regex StatPattern();
}
