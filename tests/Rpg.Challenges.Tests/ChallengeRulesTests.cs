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
            Weekly("week_party", new ChallengeCriterion(CriterionTypes.RunWon, WeeklyParty: true), always: true)));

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
