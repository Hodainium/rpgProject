using System.Text.Json;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Challenges;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.Verification;

namespace Rpg.Challenges.Tests;

/// <summary>
/// Spec challenges 6 (slice 4j), the pure parts: <see cref="CriterionMatcher"/> per criterion type and filter, the tiers crossed (F7),
/// the week keys and the week draw against vectors computed elsewhere (J8, J9, F17), and the catalog validator (F21).
/// </summary>
public class ChallengeRulesTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private static ChallengeEntry Once(string id, ChallengeCriterion criterion, params long[] tiers) =>
        new(id, ChallengeTabs.Kills, ChallengeCycles.Once, criterion, tiers.Length == 0 ? [1] : tiers);

    private static ChallengeEntry Weekly(string id, ChallengeCriterion criterion, bool always = false) =>
        new(id, ChallengeTabs.Weekly, ChallengeCycles.Weekly, criterion, [1], WeeklyPool: !always, Always: always);

    private static ChallengeEntry Daily(string id, ChallengeCriterion criterion, params long[] tiers) =>
        new(id, ChallengeTabs.Daily, ChallengeCycles.Daily, criterion, tiers.Length == 0 ? [1] : tiers, DailyPool: true);

    private static ChallengeEntry StatDaily(string id, params string[] stats) =>
        Daily(id, new ChallengeCriterion(CriterionTypes.Stat, Subjects: stats), 10);

    private static WeekContext Day(params string[] set) => Week() with { DayKey = "2026-12-09", DayOrdered = set };

    private static ActionVerified Stats(params (string Stat, int Count)[] stats) =>
        new(0, 5, 1, new RunAction(RunActionTypes.Battle, 1), At, At, At, RunStartedAt: At,
            Stats: [.. stats.Select(s => new StatCount(s.Stat, s.Count))]);

    private static CatalogVersion Catalog(params ChallengeEntry[] entries) => new(1, At, entries, ["warrior", "cleric", "rogue", "mage", "lich"]);

    private static WeekContext Week(IEnumerable<string>? set = null, IEnumerable<string>? party = null) =>
        new("2026-W50", (set ?? []).ToHashSet(), (party ?? []).ToHashSet());

    private static ActionVerified Battle(params (string Enemy, int Count)[] kills) =>
        new(0, 5, 1, new RunAction(RunActionTypes.Battle, 1), At, At, At,
            new BattleFacts("e", [], ["warrior"], null, [.. kills.Select(k => new KillCount(k.Enemy, k.Count))]), BattleOutcome.Victory,
            RunStartedAt: At);

    private static RunVerified Run(RunStatus status, IReadOnlyList<string> party, int floor = 5, IReadOnlyList<string>? chapters = null,
        string? structure = "run.the_descent") =>
        new(status, "r", party, 100, floor, 10, At, At, chapters ?? [], At, structure);

    // ---- kill / milestone (ActionVerified) ----------------------------------------------------------------------------------

    [Fact]
    public void Kill_SumsTheNamedEnemies_AndIgnoresTheOthers()
    {
        var slimes = Once("slimes", new ChallengeCriterion(CriterionTypes.Kill, Subjects: ["enemy.slime", "enemy.big_slime"]));
        var bats = Once("bats", new ChallengeCriterion(CriterionTypes.Kill, Subjects: ["enemy.bat"]));
        var increments = CriterionMatcher.Match(Catalog(slimes, bats), Week(), Battle(("enemy.slime", 3), ("enemy.big_slime", 1), ("enemy.rat", 9)));

        var one = Assert.Single(increments);
        Assert.Equal((slimes, CounterOp.Add, 4L), (one.Entry, one.Op, one.Amount));
    }

    [Fact]
    public void Kill_IgnoresZeroAndNegativeCounts_AndNoKills()
    {
        var slimes = Once("slimes", new ChallengeCriterion(CriterionTypes.Kill, Subjects: ["enemy.slime"]));
        Assert.Empty(CriterionMatcher.Match(Catalog(slimes), Week(), Battle(("enemy.slime", 0), ("enemy.slime", -2))));
        Assert.Empty(CriterionMatcher.Match(Catalog(slimes), Week(), Battle() with { Facts = null }));
    }

    [Fact]
    public void Milestone_CountsOnePerAction_WhicheverOfItsSubjectsHeld()
    {
        var entry = Once("flawless", new ChallengeCriterion(CriterionTypes.Milestone, Subjects: ["milestone.no_damage", "milestone.no_items"]));
        var fact = Battle() with { Facts = null, Milestones = ["milestone.no_damage", "milestone.no_items", "milestone.other"] };

        var one = Assert.Single(CriterionMatcher.Match(Catalog(entry), Week(), fact));
        Assert.Equal(1, one.Amount);
        Assert.Empty(CriterionMatcher.Match(Catalog(entry), Week(), fact with { Milestones = ["milestone.other"] }));
    }

    /// <summary>A weekly entry counts only in a week whose set holds it.</summary>
    [Fact]
    public void AWeeklyEntry_CountsOnlyInItsWeek()
    {
        var entry = Weekly("weekly_slimes", new ChallengeCriterion(CriterionTypes.Kill, Subjects: ["enemy.slime"]));
        Assert.Empty(CriterionMatcher.Match(Catalog(entry), Week(), Battle(("enemy.slime", 2))));
        Assert.Single(CriterionMatcher.Match(Catalog(entry), Week(["weekly_slimes"]), Battle(("enemy.slime", 2))));
    }

    // ---- stat and dailies (spec daily-challenges) -----------------------------------------------------------------------------

    /// <summary>DC2: a stat entry adds its subjects' counts, summed; zero, negative and unnamed stats add nothing.</summary>
    [Fact]
    public void Stat_SumsItsSubjects_AndIgnoresTheOthers()
    {
        var keys = StatDaily("daily.keys", "Stat.Keys.Found", "Stat.Keys.Used", "Stat.Keys.Found");
        var fact = Stats(("Stat.Keys.Found", 2), ("Stat.Keys.Used", 1), ("Stat.Keys.Found", 1), ("Stat.Coins.Gained", 9),
            ("Stat.Keys.Used", 0), ("Stat.Keys.Used", -4), ("", 3));

        var one = Assert.Single(CriterionMatcher.Match(Catalog(keys), Day("daily.keys"), fact));
        Assert.Equal((keys, CounterOp.Add, 4L), (one.Entry, one.Op, one.Amount));
        Assert.Empty(CriterionMatcher.Match(Catalog(keys), Day("daily.keys"), Stats(("Stat.Coins.Gained", 9))));
    }

    /// <summary>D7, DC10: an action without stats (an older verifier, or nothing happened) counts nothing for a stat entry.</summary>
    [Fact]
    public void NoStats_CountsNothing()
    {
        var keys = StatDaily("daily.keys", "Stat.Keys.Found");
        Assert.Empty(CriterionMatcher.Match(Catalog(keys), Day("daily.keys"), Stats() with { Stats = null }));
        Assert.Empty(CriterionMatcher.Match(Catalog(keys), Day("daily.keys"), Stats()));
    }

    /// <summary>D8: one stat in two dailies drawn the same day counts for both.</summary>
    [Fact]
    public void OneStat_TwoDailies_BothCount()
    {
        var a = StatDaily("daily.a", "Stat.Battles.Won");
        var b = StatDaily("daily.b", "Stat.Battles.Won", "Stat.Battles.Flawless");
        var increments = CriterionMatcher.Match(Catalog(a, b), Day("daily.a", "daily.b"), Stats(("Stat.Battles.Won", 1), ("Stat.Battles.Flawless", 1)));
        Assert.Equal([("daily.a", 1L), ("daily.b", 2L)], increments.Select(i => (i.Entry.Id, i.Amount)));
    }

    /// <summary>D9: a daily counts only on a day whose set holds it; a stat entry may also be once (the cycle only keys the counter).</summary>
    [Fact]
    public void Daily_OnlyTheDaysSetCounts()
    {
        var keys = StatDaily("daily.keys", "Stat.Keys.Found");
        var lifetime = Once("keys_ever", new ChallengeCriterion(CriterionTypes.Stat, Subjects: ["Stat.Keys.Found"]));
        Assert.Equal(["keys_ever"], CriterionMatcher.Match(Catalog(keys, lifetime), Day("daily.other"), Stats(("Stat.Keys.Found", 1))).Select(i => i.Entry.Id));
        Assert.Equal(["daily.keys", "keys_ever"],
            CriterionMatcher.Match(Catalog(keys, lifetime), Day("daily.keys"), Stats(("Stat.Keys.Found", 1))).Select(i => i.Entry.Id));
        // In the week's set does not make a daily count.
        Assert.Empty(CriterionMatcher.Match(Catalog(keys), Week(["daily.keys"]), Stats(("Stat.Keys.Found", 1))));
    }

    /// <summary>DC2: the existing criteria work on a daily ("Win a run today", "Reach floor 5", "Win with a party of 2").</summary>
    [Fact]
    public void ADaily_TakesTheExistingRunCriteria()
    {
        var win = Daily("daily.win", new ChallengeCriterion(CriterionTypes.Clears));
        var floor = Daily("daily.floor5", new ChallengeCriterion(CriterionTypes.FloorReached), 5);
        var duo = Daily("daily.party2", new ChallengeCriterion(CriterionTypes.RunWon, PartySize: 2));
        var catalog = Catalog(win, floor, duo);
        Assert.Equal(["daily.win", "daily.floor5", "daily.party2"],
            CriterionMatcher.Match(catalog, Day("daily.win", "daily.floor5", "daily.party2"), Run(RunStatus.Won, ["lich", "mage"])).Select(i => i.Entry.Id));
        Assert.Empty(CriterionMatcher.Match(catalog, Day(), Run(RunStatus.Won, ["lich", "mage"])));
    }

    [Theory]
    [InlineData("2026-12-13T23:59:59.999Z", "2026-12-13", "2026-12-14T00:00:00Z")]
    [InlineData("2026-12-14T00:00:00Z", "2026-12-14", "2026-12-15T00:00:00Z")]
    [InlineData("2026-12-31T23:00:00Z", "2026-12-31", "2027-01-01T00:00:00Z")]
    [InlineData("2028-02-29T12:00:00Z", "2028-02-29", "2028-03-01T00:00:00Z")]
    [InlineData("2026-12-14T01:00:00+05:00", "2026-12-13", "2026-12-14T00:00:00Z")]   // UTC decides, not the offset
    public void DayKey_IsTheUtcDate(string at, string key, string endsAt)
    {
        var time = DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(key, ChallengeWeeks.DayKey(time));
        Assert.Equal(key, ChallengeWeeks.CycleKey(ChallengeCycles.Daily, time));
        Assert.Equal(DateTimeOffset.Parse(endsAt, System.Globalization.CultureInfo.InvariantCulture), ChallengeWeeks.DayEndsAt(time));
        Assert.True(ChallengeWeeks.IsDayKey(key));
    }

    [Theory]
    [InlineData("2026-02-29")]   // not a leap year
    [InlineData("2026-13-01")]
    [InlineData("2026-12-32")]
    [InlineData("2026-12-1")]
    [InlineData("26-12-13")]
    [InlineData("2026/12/13")]
    [InlineData("2026-W50")]
    [InlineData("1999-12-31")]
    [InlineData("2026-12-13 ")]
    public void IsDayKey_RefusesWhatIsNotADay(string key) => Assert.False(ChallengeWeeks.IsDayKey(key));

    private sealed record DayVector(string DayKey, IReadOnlyList<string> Pool, int Count, IReadOnlyList<string> Expected);

    private sealed record DayVectors(IReadOnlyList<DayVector> Days);

    /// <summary>D9, DC5: the day draw matches vectors computed with Python's hashlib, an implementation independent of ours.</summary>
    [Fact]
    public void DailyDraw_Vectors()
    {
        var vectors = JsonSerializer.Deserialize<DayVectors>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "challenge-day-vectors.json")),
            RpgJson.Options)!;
        Assert.NotEmpty(vectors.Days);
        foreach (var v in vectors.Days)
        {
            var catalog = Catalog([.. v.Pool.Select(id => StatDaily(id, "Stat.Keys.Found"))]);
            Assert.Equal(v.Expected, ChallengeWeeks.DaySet(catalog, v.DayKey, null, v.Count));
            Assert.Equal(v.Expected, ChallengeWeeks.DrawEntries(v.DayKey, v.Pool.Reverse(), v.Count));   // the pool's order never matters
        }
    }

    [Fact]
    public void DaySet_IsThePinOrTheDraw()
    {
        var pool = Enumerable.Range(1, 6).Select(i => StatDaily($"d{i}", "Stat.Keys.Found")).ToArray();
        var catalog = Catalog([.. pool, Weekly("w1", new ChallengeCriterion(CriterionTypes.Clears)), Once("once", new ChallengeCriterion(CriterionTypes.Clears))]);
        Assert.Equal(ChallengeWeeks.DrawEntries("2026-12-13", pool.Select(e => e.Id), 3), ChallengeWeeks.DaySet(catalog, "2026-12-13", null, 3));
        // A pin replaces the draw; an id no longer in the daily pool (or not a daily entry) is dropped.
        Assert.Equal(["d5", "d2"], ChallengeWeeks.DaySet(catalog, "2026-12-13", ["d5", "gone", "w1", "once", "d2", "d5"], 3));
        Assert.Empty(ChallengeWeeks.DaySet(Catalog(Once("once", new ChallengeCriterion(CriterionTypes.Clears))), "2026-12-13", null, 3));
    }

    // ---- run facts (RunVerified) --------------------------------------------------------------------------------------------

    [Fact]
    public void FloorReached_TakesTheMax_OnItsRoute()
    {
        var any = Once("deep", new ChallengeCriterion(CriterionTypes.FloorReached), 3, 6);
        var crypt = Once("crypt", new ChallengeCriterion(CriterionTypes.FloorReached, Chapters: ["chapter.crypt"]), 3);
        var lost = Run(RunStatus.Lost, ["warrior"], floor: 7, chapters: ["chapter.cellar"]);

        var increments = CriterionMatcher.Match(Catalog(any, crypt), Week(), lost);
        var one = Assert.Single(increments);
        Assert.Equal((any, CounterOp.Max, 8L), (one.Entry, one.Op, one.Amount));   // the player's floor number: 7 stairs taken
        Assert.Equal(2, CriterionMatcher.Match(Catalog(any, crypt), Week(), lost with { Chapters = ["chapter.cellar", "chapter.crypt"] }).Count);
        Assert.Equal(1L, Assert.Single(CriterionMatcher.Match(Catalog(any), Week(), lost with { FloorReached = 0 })).Amount);   // floor 1
    }

    [Fact]
    public void RunEnded_CountsAWinOrALoss_OfItsStructure_NeverAnAbandon()
    {
        var descent = Once("descents", new ChallengeCriterion(CriterionTypes.RunEnded, RunStructureId: "run.the_descent"));
        var anyRun = Once("runs", new ChallengeCriterion(CriterionTypes.RunEnded));
        Assert.Equal(2, CriterionMatcher.Match(Catalog(descent, anyRun), Week(), Run(RunStatus.Lost, ["warrior"])).Count);
        Assert.Empty(CriterionMatcher.Match(Catalog(descent, anyRun), Week(), Run(RunStatus.Abandoned, ["warrior"])));
        var other = Assert.Single(CriterionMatcher.Match(Catalog(descent, anyRun), Week(), Run(RunStatus.Won, ["warrior"], structure: "run.other")));
        Assert.Same(anyRun, other.Entry);
    }

    [Fact]
    public void Clears_CountOnlyAWin()
    {
        var clears = Once("clears", new ChallengeCriterion(CriterionTypes.Clears));
        Assert.Single(CriterionMatcher.Match(Catalog(clears), Week(), Run(RunStatus.Won, ["warrior"])));
        Assert.Empty(CriterionMatcher.Match(Catalog(clears), Week(), Run(RunStatus.Lost, ["warrior"])));
    }

    [Fact]
    public void RunWon_ChecksThePartyAndTheRoute()
    {
        var withLich = Once("lich_win", new ChallengeCriterion(CriterionTypes.RunWon, PartyIncludes: ["lich"]));
        var duo = Once("duo", new ChallengeCriterion(CriterionTypes.RunWon, PartySize: 2));
        var crypt = Once("crypt_win", new ChallengeCriterion(CriterionTypes.RunWon, Chapters: ["chapter.crypt"], RunStructureId: "run.the_descent"));
        var catalog = Catalog(withLich, duo, crypt);

        Assert.Equal(["lich_win", "duo"], CriterionMatcher.Match(catalog, Week(), Run(RunStatus.Won, ["lich", "mage"])).Select(i => i.Entry.Id));
        Assert.Equal(["crypt_win"], CriterionMatcher.Match(catalog, Week(),
            Run(RunStatus.Won, ["warrior", "cleric", "rogue"], chapters: ["chapter.cellar", "chapter.crypt"])).Select(i => i.Entry.Id));
        Assert.Empty(CriterionMatcher.Match(catalog, Week(), Run(RunStatus.Lost, ["lich", "mage"], chapters: ["chapter.crypt"])));
    }

    /// <summary>F17, J9: the week's party counts only as the exact set (any order); a subset or a superset is no match.</summary>
    [Fact]
    public void WeeklyParty_IsTheExactSet()
    {
        var entry = Weekly("week_party", new ChallengeCriterion(CriterionTypes.RunWon, WeeklyParty: true), always: true);
        var week = Week(["week_party"], ["warrior", "cleric", "rogue", "mage"]);

        Assert.Single(CriterionMatcher.Match(Catalog(entry), week, Run(RunStatus.Won, ["mage", "rogue", "cleric", "warrior"])));
        Assert.Empty(CriterionMatcher.Match(Catalog(entry), week, Run(RunStatus.Won, ["warrior", "cleric", "rogue"])));
        Assert.Empty(CriterionMatcher.Match(Catalog(entry), week, Run(RunStatus.Won, ["warrior", "cleric", "rogue", "lich"])));
        Assert.Empty(CriterionMatcher.Match(Catalog(entry), week, Run(RunStatus.Won, ["warrior", "cleric", "rogue", "mage", "lich"])));
        Assert.Empty(CriterionMatcher.Match(Catalog(entry), Week(["week_party"]), Run(RunStatus.Won, [])));   // no party drawn: nothing
    }

    // ---- tiers (F7) ---------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(0, 9, new int[0])]
    [InlineData(0, 10, new[] { 1 })]
    [InlineData(9, 250, new[] { 1, 2, 3 })]
    [InlineData(10, 49, new int[0])]
    [InlineData(49, 50, new[] { 2 })]
    [InlineData(250, 260, new int[0])]
    public void Crossed_IsEveryTierPassed_LowestFirst(long before, long after, int[] expected) =>
        Assert.Equal(expected, CriterionMatcher.Crossed([10, 50, 200], before, after));

    // ---- weeks (J7, J8, J9) -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("2026-12-13T23:59:59Z", "2026-W50", "2026-12-14T00:00:00Z")]
    [InlineData("2026-12-14T00:00:00Z", "2026-W51", "2026-12-21T00:00:00Z")]
    [InlineData("2026-12-31T12:00:00Z", "2026-W53", "2027-01-04T00:00:00Z")]
    [InlineData("2027-01-03T23:00:00Z", "2026-W53", "2027-01-04T00:00:00Z")]
    [InlineData("2027-01-04T01:00:00+05:00", "2026-W53", "2027-01-04T00:00:00Z")]   // UTC decides, not the offset
    public void WeekKey_IsTheIsoWeekInUtc(string at, string key, string endsAt)
    {
        var time = DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(key, ChallengeWeeks.WeekKey(time));
        Assert.Equal(DateTimeOffset.Parse(endsAt, System.Globalization.CultureInfo.InvariantCulture), ChallengeWeeks.WeekEndsAt(time));
        Assert.True(ChallengeWeeks.IsWeekKey(key));
    }

    [Theory]
    [InlineData("2026-W54")]   // 2026 has 53 ISO weeks; W54 never exists
    [InlineData("2027-W53")]
    [InlineData("2026-W00")]
    [InlineData("2026-W5")]
    [InlineData("26-W50")]
    [InlineData("2026W50")]
    [InlineData("2026-w50")]
    public void IsWeekKey_RefusesWhatIsNotAWeek(string key) => Assert.False(ChallengeWeeks.IsWeekKey(key));

    private sealed record EntryVector(string WeekKey, IReadOnlyList<string> Pool, int Count, IReadOnlyList<string> Expected);

    private sealed record PartyVector(string WeekKey, IReadOnlyList<string> Pool, int Size, IReadOnlyList<string> Expected);

    private sealed record Vectors(IReadOnlyList<EntryVector> Entries, IReadOnlyList<PartyVector> Party);

    /// <summary>J8, J9, F17: the draw matches vectors computed with Python's hashlib, an implementation independent of ours.</summary>
    [Fact]
    public void WeeklyPartyDraw_Vectors()
    {
        var vectors = JsonSerializer.Deserialize<Vectors>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "challenge-week-vectors.json")),
            RpgJson.Options)!;
        Assert.NotEmpty(vectors.Entries);
        Assert.NotEmpty(vectors.Party);
        foreach (var v in vectors.Entries)
        {
            Assert.Equal(v.Expected, ChallengeWeeks.DrawEntries(v.WeekKey, v.Pool, v.Count));
            Assert.Equal(v.Expected, ChallengeWeeks.DrawEntries(v.WeekKey, v.Pool.Reverse(), v.Count));   // the pool's order never matters
        }

        foreach (var v in vectors.Party)
        {
            Assert.Equal(v.Expected, ChallengeWeeks.DrawParty(v.WeekKey, v.Pool, v.Size));
        }
    }

    [Fact]
    public void WeekSet_IsThePinOrTheDraw_ThenTheAlwaysEntries()
    {
        var always = Weekly("week_party", new ChallengeCriterion(CriterionTypes.RunWon, WeeklyParty: true), always: true);
        var pool = Enumerable.Range(1, 6).Select(i => Weekly($"w{i}", new ChallengeCriterion(CriterionTypes.Clears))).ToArray();
        var catalog = Catalog([.. pool, always, Once("once", new ChallengeCriterion(CriterionTypes.Clears))]);

        var drawn = ChallengeWeeks.WeekSet(catalog, "2026-W50", null, 3);
        Assert.Equal([.. ChallengeWeeks.DrawEntries("2026-W50", pool.Select(e => e.Id), 3), "week_party"], drawn);
        // A pin replaces the draw; an id no longer in the pool (or not a pool entry) is dropped; the always entry stays.
        Assert.Equal(["w5", "w2", "week_party"], ChallengeWeeks.WeekSet(catalog, "2026-W50", ["w5", "gone", "once", "w2", "w5"], 3));
    }

    [Fact]
    public void CompletionId_IsAUuid5OfItsKey()
    {
        var player = Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a01");
        Assert.Equal(FactIds.Of("challenge:019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a01:slime_slayer/t2:once"),
            ChallengeFactsHandler.CompletionId(player, "slime_slayer", 2, "once"));
        Assert.NotEqual(ChallengeFactsHandler.CompletionId(player, "a", 1, "2026-W50"), ChallengeFactsHandler.CompletionId(player, "a", 1, "2026-W51"));
    }

    // ---- the validator (F21) ------------------------------------------------------------------------------------------------

    private static readonly IReadOnlySet<string> Rules = new HashSet<string> { "standard" };

    /// <summary>
    /// Spec challenges 3.3: the committed Godot export (console <c>challenges export</c>, the service's seed) passes the service's
    /// own validator with the seeded reward rule, and holds the list's tabs. Re-export after a content change, or this fails.
    /// </summary>
    [Fact]
    public void TheCommittedExport_IsAValidCatalog()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Rpg.slnx")))
        {
            dir = dir.Parent;
        }

        var path = Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Rpg.slnx not found"), "infra", "challenges",
            "challenge_catalog.json");
        var request = System.Text.Json.JsonSerializer.Deserialize<ChallengeCatalogRequest>(File.ReadAllText(path),
            Rpg.Contracts.Serialization.RpgJson.Options)!;
        Assert.Null(ChallengeValidator.Validate(request, Rules, 4));
        Assert.Equal(ChallengeTabs.All.Order(StringComparer.Ordinal),
            request.Entries.Select(e => e.Tab).Distinct().Order(StringComparer.Ordinal));
        Assert.Single(request.Entries, e => e.Always && e.Criterion.WeeklyParty);
    }

    private static string? Validate(params ChallengeEntry[] entries) =>
        ChallengeValidator.Validate(new ChallengeCatalogRequest(entries, ["warrior", "cleric", "rogue", "mage"]), Rules, 4);

    [Fact]
    public void AValidCatalog_Passes() =>
        Assert.Null(Validate(
            Once("slimes", new ChallengeCriterion(CriterionTypes.Kill, Subjects: ["enemy.slime"]), 10, 50),
            Once("crypt", new ChallengeCriterion(CriterionTypes.RunWon, PartySize: 4, Chapters: ["chapter.crypt"], RunStructureId: "run.the_descent")),
            Once("deep", new ChallengeCriterion(CriterionTypes.FloorReached, Chapters: ["chapter.crypt"]), 3, 6, 9),
            Once("ends", new ChallengeCriterion(CriterionTypes.RunEnded, RunStructureId: "run.the_descent")),
            Once("clears", new ChallengeCriterion(CriterionTypes.Clears)),
            Weekly("w1", new ChallengeCriterion(CriterionTypes.Milestone, Subjects: ["milestone.x"])),
            Weekly("week_party", new ChallengeCriterion(CriterionTypes.RunWon, WeeklyParty: true), always: true),
            StatDaily("daily.keys", "Stat.Keys.Found"),
            Daily("daily.win", new ChallengeCriterion(CriterionTypes.Clears)),
            Daily("daily.duo", new ChallengeCriterion(CriterionTypes.RunWon, PartySize: 2)),
            Once("keys_ever", new ChallengeCriterion(CriterionTypes.Stat, Subjects: ["Stat.Keys.Found", "Stat.Keys.Used"]), 100)));

    public static TheoryData<ChallengeEntry> BadEntries() => new()
    {
        Once("boss/lich", new ChallengeCriterion(CriterionTypes.Clears)),                              // the 4d marks' namespace
        Once("", new ChallengeCriterion(CriterionTypes.Clears)),
        Once("a", new ChallengeCriterion("dance")),
        Once("a", new ChallengeCriterion(CriterionTypes.Kill)),                                       // kill needs subjects
        Once("a", new ChallengeCriterion(CriterionTypes.Kill, Subjects: [])),
        Once("a", new ChallengeCriterion(CriterionTypes.Kill, Subjects: ["enemy/slime"])),
        Once("a", new ChallengeCriterion(CriterionTypes.Clears, Chapters: ["chapter.crypt"])),        // a filter clears does not take
        Once("a", new ChallengeCriterion(CriterionTypes.FloorReached, PartySize: 4)),
        Once("a", new ChallengeCriterion(CriterionTypes.RunEnded, Chapters: ["chapter.crypt"])),
        Once("a", new ChallengeCriterion(CriterionTypes.Kill, Subjects: ["e"], RunStructureId: "run.x")),
        Once("a", new ChallengeCriterion(CriterionTypes.RunWon, PartySize: 9)),
        Once("a", new ChallengeCriterion(CriterionTypes.RunWon, WeeklyParty: true)),                  // weekly party on a once entry
        Once("a", new ChallengeCriterion(CriterionTypes.Clears), 0),
        Once("a", new ChallengeCriterion(CriterionTypes.Clears), 5, 5),
        Once("a", new ChallengeCriterion(CriterionTypes.Clears), 5, 3),
        Once("a", new ChallengeCriterion(CriterionTypes.Clears), [.. Enumerable.Range(1, 21).Select(i => (long)i)]),
        Once("a", new ChallengeCriterion(CriterionTypes.Clears)) with { RewardRule = "unknown" },
        Once("a", new ChallengeCriterion(CriterionTypes.Clears)) with { Tab = "misc" },
        Once("a", new ChallengeCriterion(CriterionTypes.Clears)) with { Cycle = "daily" },
        Once("a", new ChallengeCriterion(CriterionTypes.Clears)) with { WeeklyPool = true },          // a once entry in the weekly pool
        Weekly("a", new ChallengeCriterion(CriterionTypes.Clears)) with { WeeklyPool = false },       // a weekly entry in no set
        Weekly("a", new ChallengeCriterion(CriterionTypes.Clears)) with { Always = true },            // drawn and always
        Once("a", new ChallengeCriterion(CriterionTypes.Clears)) with { TitleKey = new string('x', 101) },
        Once("a", null!),
        // Spec daily-challenges D13: invalid daily entries.
        Once("a", new ChallengeCriterion(CriterionTypes.Stat)),                                       // stat needs subjects
        Once("a", new ChallengeCriterion(CriterionTypes.Stat, Subjects: ["Keys.Found"])),             // not a Stat.* tag
        Once("a", new ChallengeCriterion(CriterionTypes.Stat, Subjects: ["Stat"])),
        Once("a", new ChallengeCriterion(CriterionTypes.Stat, Subjects: ["Stat.Keys-Found"])),
        Once("a", new ChallengeCriterion(CriterionTypes.Stat, Subjects: ["Stat.Keys."])),
        Once("a", new ChallengeCriterion(CriterionTypes.Stat, Subjects: ["Stat.Keys.Found"], PartySize: 2)),   // a filter stat does not take
        Once("a", new ChallengeCriterion(CriterionTypes.Stat, Subjects: ["Stat.Keys.Found"], RunStructureId: "run.x")),
        StatDaily("a", "Stat.Keys.Found") with { DailyPool = false },                                // a daily entry outside the pool
        Once("a", new ChallengeCriterion(CriterionTypes.Clears)) with { DailyPool = true },           // the pool holds only dailies
        Weekly("a", new ChallengeCriterion(CriterionTypes.Clears)) with { DailyPool = true },
        StatDaily("a", "Stat.Keys.Found") with { Always = true },                                    // no always on a daily
        StatDaily("a", "Stat.Keys.Found") with { WeeklyPool = true },
        Daily("a", new ChallengeCriterion(CriterionTypes.RunWon, WeeklyParty: true)),                 // the week's party is weekly
        StatDaily("a", "Stat.Keys.Found") with { Tab = ChallengeTabs.Weekly },                       // a daily on another tab
        Once("a", new ChallengeCriterion(CriterionTypes.Clears)) with { Tab = ChallengeTabs.Daily },  // the daily tab holds only dailies
    };

    [Theory]
    [MemberData(nameof(BadEntries))]
    public void ABadEntry_IsRefused(ChallengeEntry entry) => Assert.NotNull(Validate(entry));

    [Fact]
    public void ACatalog_IsRefused_ForItsWholeShape()
    {
        var ok = Once("a", new ChallengeCriterion(CriterionTypes.Clears));
        Assert.NotNull(ChallengeValidator.Validate(null, Rules, 4));
        Assert.NotNull(Validate());                                                                    // no entries
        Assert.NotNull(Validate(ok, ok));                                                              // an id twice
        Assert.NotNull(ChallengeValidator.Validate(new ChallengeCatalogRequest([ok], ["warrior", "warrior"]), Rules, 4));
        Assert.NotNull(ChallengeValidator.Validate(new ChallengeCatalogRequest(
            [Weekly("p", new ChallengeCriterion(CriterionTypes.RunWon, WeeklyParty: true), always: true)], ["warrior", "cleric"]), Rules, 4));
        Assert.NotNull(ChallengeValidator.Validate(new ChallengeCatalogRequest([ok], null!), Rules, 4));
    }

    [Theory]
    [InlineData("standard", "gems", 100, true)]
    [InlineData("standard", "gems", 0, true)]                       // F16: retires the rule
    [InlineData("standard", "gems", 1_000_000, true)]
    [InlineData("standard", "gems", 1_000_001, false)]
    [InlineData("standard", "gems", -1, false)]
    [InlineData("standard", "dust", 10, false)]
    [InlineData("bad/rule", "gems", 10, false)]
    public void ARewardRule_IsChecked(string ruleId, string currency, int amount, bool valid) =>
        Assert.Equal(valid, ChallengeValidator.ValidateRule(ruleId, new ChallengeRewardRuleRequest(currency, amount)) is null);
}
