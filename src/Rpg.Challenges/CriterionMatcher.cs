using Rpg.Contracts.Challenges;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;

namespace Rpg.Challenges;

/// <summary>How a counter changes: add (most criteria) or keep the max (floor_reached).</summary>
public enum CounterOp { Add, Max }

/// <summary>One counter change a fact makes (spec challenges 2.2).</summary>
public sealed record Increment(ChallengeEntry Entry, CounterOp Op, long Amount);

/// <summary>What the matcher needs about the week (J8, J9) and the day (spec daily-challenges DC5) the fact falls in.</summary>
/// <param name="WeekSet">The week's set: drawn or pinned, plus the <c>always</c> entries.</param>
/// <param name="Party">The week's drawn party.</param>
public sealed record WeekContext(string WeekKey, IReadOnlySet<string> WeekSet, IReadOnlySet<string> Party)
{
    /// <summary>The week's set in its order (drawn or pinned, then the <c>always</c> entries): the read API shows it so.</summary>
    public IReadOnlyList<string> Ordered { get; init; } = [];

    /// <summary>The week's party in draw order.</summary>
    public IReadOnlyList<string> PartyOrdered { get; init; } = [];

    /// <summary>The UTC day (spec daily-challenges DC4); empty when not given.</summary>
    public string DayKey { get; init; } = "";

    /// <summary>The day's set, drawn or pinned, in its order: the daily entries that count (DC5).</summary>
    public IReadOnlyList<string> DayOrdered { get; init; } = [];

    /// <summary>The day's set as a lookup.</summary>
    public IReadOnlySet<string> DaySet => _daySet ??= DayOrdered.ToHashSet(StringComparer.Ordinal);

    private IReadOnlySet<string>? _daySet;
}

/// <summary>
/// Spec challenges J3, 2.2: matches one verified fact against the catalog in force at its time. Ids and numbers only: Godot
/// reported the facts (kills, milestones, the party, the route), this matches ids in fact fields and adds numbers; no game rule
/// runs here. A weekly entry counts only when it is in the fact's week's set. Pure: no I/O, so it is tested on its own.
/// </summary>
public static class CriterionMatcher
{
    /// <summary>
    /// A battle's kills (each <c>kill</c> entry naming the enemy adds its count) and the action's milestones (+1 each), also in a run
    /// later rejected (J1, F27).
    /// </summary>
    public static IReadOnlyList<Increment> Match(CatalogVersion catalog, WeekContext week, ActionVerified fact)
    {
        var increments = new List<Increment>();
        var kills = (fact.Facts?.Kills ?? []).Where(k => k is { Count: > 0 } && !string.IsNullOrEmpty(k.EnemyId))
            .GroupBy(k => k.EnemyId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Sum(k => (long)k.Count), StringComparer.Ordinal);
        var milestones = (fact.Milestones ?? []).Where(m => !string.IsNullOrEmpty(m)).ToHashSet(StringComparer.Ordinal);
        // Spec daily-challenges DC2, DC10: absent stats (none, or a verifier from before the field) count nothing.
        var stats = (fact.Stats ?? []).Where(s => s is { Count: > 0 } && !string.IsNullOrEmpty(s.Stat))
            .GroupBy(s => s.Stat, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Sum(s => (long)s.Count), StringComparer.Ordinal);
        foreach (var entry in Counting(catalog, week))
        {
            var subjects = entry.Criterion.Subjects ?? [];
            switch (entry.Criterion.Type)
            {
                case CriterionTypes.Kill when kills.Count > 0:
                    var n = subjects.Distinct(StringComparer.Ordinal).Sum(s => kills.GetValueOrDefault(s));
                    if (n > 0)
                    {
                        increments.Add(new Increment(entry, CounterOp.Add, n));
                    }

                    break;
                case CriterionTypes.Milestone when milestones.Count > 0:
                    if (subjects.Any(milestones.Contains))
                    {
                        increments.Add(new Increment(entry, CounterOp.Add, 1));
                    }

                    break;
                // Any of the subjects, summed (DC2); each subject once, so a catalog naming one twice does not count it twice.
                case CriterionTypes.Stat when stats.Count > 0:
                    var added = subjects.Distinct(StringComparer.Ordinal).Sum(s => stats.GetValueOrDefault(s));
                    if (added > 0)
                    {
                        increments.Add(new Increment(entry, CounterOp.Add, added));
                    }

                    break;
            }
        }

        return increments;
    }

    /// <summary>
    /// A verified run: <c>floor_reached</c> (max) whatever its status, <c>run_ended</c> (+1) when Won or Lost (never an abandon); when Won, <c>run_won</c> for each entry
    /// whose filters all match (+1) and <c>clears</c> (+1).
    /// </summary>
    public static IReadOnlyList<Increment> Match(CatalogVersion catalog, WeekContext week, RunVerified fact)
    {
        var increments = new List<Increment>();
        var party = (fact.CharacterIds ?? []).ToList();
        var chapters = (fact.Chapters ?? []).ToHashSet(StringComparer.Ordinal);
        var won = fact.Status == RunStatus.Won;
        foreach (var entry in Counting(catalog, week))
        {
            var c = entry.Criterion;
            var structure = c.RunStructureId is null || c.RunStructureId == fact.RunStructureId;
            var route = structure && (c.Chapters ?? []).All(chapters.Contains);
            switch (c.Type)
            {
                // The floor as the player numbers it (Godot review 2026-12-09): Runs counts the stairs taken (the first floor is 0),
                // so "reach floor 10" of a ten-floor run is FloorReached 9 + 1. Every verified run reached at least floor 1.
                case CriterionTypes.FloorReached when route:
                    increments.Add(new Increment(entry, CounterOp.Max, fact.FloorReached + 1));
                    break;
                // Won or Lost only (user 2026-12-09): an abandon ends a run for free, so starting and abandoning would farm the ladder.
                case CriterionTypes.RunEnded when structure && fact.Status is (RunStatus.Won or RunStatus.Lost):
                    increments.Add(new Increment(entry, CounterOp.Add, 1));
                    break;
                case CriterionTypes.Clears when won:
                    increments.Add(new Increment(entry, CounterOp.Add, 1));
                    break;
                case CriterionTypes.RunWon when won && route && PartyMatches(c, party, week.Party):
                    increments.Add(new Increment(entry, CounterOp.Add, 1));
                    break;
            }
        }

        return increments;
    }

    /// <summary>J9: the weekly party is the exact set (any order, owned or not: the start already refused what the player lacks).</summary>
    private static bool PartyMatches(ChallengeCriterion c, IReadOnlyList<string> party, IReadOnlySet<string> weekParty)
    {
        var members = party.ToHashSet(StringComparer.Ordinal);
        if ((c.PartyIncludes ?? []).Any(id => !members.Contains(id)))
        {
            return false;
        }

        if (c.PartySize is { } size && party.Count != size)
        {
            return false;
        }

        return !c.WeeklyParty || (weekParty.Count > 0 && party.Count == weekParty.Count && members.SetEquals(weekParty));
    }

    /// <summary>
    /// The entries that count at the fact's time: every once entry, the weekly ones in the week's set and the daily ones in the
    /// day's set (spec daily-challenges D9).
    /// </summary>
    private static IEnumerable<ChallengeEntry> Counting(CatalogVersion catalog, WeekContext week) =>
        catalog.Entries.Where(e => e.Cycle switch
        {
            ChallengeCycles.Weekly => week.WeekSet.Contains(e.Id),
            ChallengeCycles.Daily => week.DaySet.Contains(e.Id),
            _ => true,
        });

    /// <summary>The tiers crossed by a counter going from <paramref name="before"/> to <paramref name="after"/> (1-based, lowest first, F7).</summary>
    public static IReadOnlyList<int> Crossed(IReadOnlyList<long> tiers, long before, long after) =>
        [.. tiers.Select((threshold, i) => (threshold, tier: i + 1)).Where(t => before < t.threshold && t.threshold <= after).Select(t => t.tier)];
}
