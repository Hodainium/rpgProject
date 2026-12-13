using System.Text.Json;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Challenges;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;

namespace Rpg.Contracts.Tests;

/// <summary>
/// Spec challenges 3.1, 3.2, 6 (slice 4j): a golden for every new record and for the additive fact fields, the committed schema of
/// <c>ChallengeCompleted</c>, and the names pinned. An old golden without the new fields stays byte-identical (the goldens of
/// <see cref="FactContractTests"/> and <see cref="BattleGoldenTests"/> are unchanged). Goldens are written from the records with
/// <c>RPG_WRITE_GOLDENS=1</c> when missing (review, then commit).
/// </summary>
public class ChallengeContractTests
{
    private static readonly Guid Player = Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a01");
    private static readonly Guid RunId = Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a3b");
    private static readonly DateTimeOffset At = new(2026, 12, 9, 18, 4, 5, 250, TimeSpan.Zero);

    private static ChallengeEntry KillEntry => new("slime_slayer", ChallengeTabs.Kills, ChallengeCycles.Once,
        new ChallengeCriterion(CriterionTypes.Kill, Subjects: ["enemy.slime", "enemy.big_slime"]), [10, 50, 200],
        Group: "The Cellar", TitleKey: "challenge.slime_slayer", IconKey: "slime");

    private static ChallengeEntry WeeklyEntry => new("week_party_win", ChallengeTabs.Weekly, ChallengeCycles.Weekly,
        new ChallengeCriterion(CriterionTypes.RunWon, PartySize: 4, RunStructureId: "run.the_descent", WeeklyParty: true), [1],
        Always: true);

    private static ChallengeEntry RouteEntry => new("cellar_route", ChallengeTabs.Completions, ChallengeCycles.Once,
        new ChallengeCriterion(CriterionTypes.FloorReached, Chapters: ["chapter.cellar"]), [3, 6, 10], RewardRule: "big");

    private static ChallengeEntry PoolEntry => new("weekly_kills", ChallengeTabs.Weekly, ChallengeCycles.Weekly,
        new ChallengeCriterion(CriterionTypes.Kill, Subjects: ["enemy.slime"]), [25], WeeklyPool: true);

    private static ChallengeEntry DailyEntry => new("daily.keys_found", ChallengeTabs.Daily, ChallengeCycles.Daily,
        new ChallengeCriterion(CriterionTypes.Stat, Subjects: ["Stat.Keys.Found"]), [10], TitleKey: "challenge.daily.keys_found",
        DailyPool: true);

    private static ChallengeProgressDto Progress => new(KillEntry, 57, 2, 200, 100, "gems", At);

    public static TheoryData<string, object> Goldens() => new()
    {
        { "challenge-entry-kill.json", KillEntry },
        { "challenge-entry-weekly-party.json", WeeklyEntry },
        { "challenge-entry-route.json", RouteEntry },
        { "challenge-entry-pool.json", PoolEntry },
        { "challenge-catalog-request.json", new ChallengeCatalogRequest([KillEntry, WeeklyEntry, PoolEntry], ["warrior", "cleric", "rogue", "mage", "lich"]) },
        { "challenge-catalog-response.json", new ChallengeCatalogResponse(3, At, 41, "ops-alice") },
        { "challenge-reward-rule-request.json", new ChallengeRewardRuleRequest("gems", 100) },
        { "challenge-reward-rule-response.json", new ChallengeRewardRuleResponse("standard", "gems", 100, 2, At, "ops-alice") },
        { "challenge-week-request.json", new ChallengeWeekRequest(["weekly_kills", "weekly_floors", "weekly_bosses"]) },
        {
            "challenges-response.json",
            new ChallengesResponse("2026-W50", new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero), ["warrior", "cleric", "rogue", "mage"],
                [new ChallengeProgressDto(PoolEntry, 3, 0, 25, 100, "gems", null)], [Progress])
        },
        // Spec daily-challenges 3.1 (slice 4l).
        { "challenge-entry-daily.json", DailyEntry },
        { "challenge-day-request.json", new ChallengeDayRequest(["daily.keys_found", "daily.shop", "daily.battles"]) },
        {
            "challenges-response-daily.json",
            new ChallengesResponse("2026-W50", new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero), ["warrior", "cleric", "rogue", "mage"],
                [new ChallengeProgressDto(PoolEntry, 3, 0, 25, 100, "gems", null)], [Progress], "2026-12-13",
                new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero), [new ChallengeProgressDto(DailyEntry, 4, 0, 10, 100, "gems", null)])
        },
        { "challenge-stat-fact.json", new StatFact(41, "Stat.Keys.Found", 2) },
        { "challenge-stat-count.json", new StatCount("Stat.Keys.Found", 2) },
        {
            "challenge-action-verified-stats.v1.json",
            new FactEnvelope<ActionVerified>(Guid.Parse("1821bba2-8028-5d96-9115-a281a74e06e4"), FactTypes.ActionVerified, 1, At, Player, RunId,
                new ActionVerified(0, 41, 2, new RunAction("buy", 2, Cell: 13, ItemId: "item.lucky_coin", Price: 5, CoinsAfter: 4), At, At, At,
                    RunStartedAt: At.AddMinutes(-20),
                    Stats: [new StatCount("Stat.Coins.Spent", 5), new StatCount("Stat.Items.Obtained", 1), new StatCount("Stat.Shop.Bought", 1)]))
        },
        {
            "challenge-fact-challenge-completed-daily.v1.json",
            new FactEnvelope<ChallengeCompleted>(Guid.Parse("6b3f4e5d-7c8b-5d9e-8fb0-2b3c4d5e6f70"), ChallengeFactTypes.ChallengeCompleted, 1,
                At, Player, RunId, new ChallengeCompleted("daily.keys_found", 1, 1, "2026-12-09", "gems", 100, "standard", 1, At))
        },
        { "challenge-progress-done.json", Progress with { Value = 230, TiersDone = 3, NextThreshold = null } },
        { "challenge-redrive-request.json", new ChallengeRedriveRequest(Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a90")) },
        { "challenge-redrive-response.json", new ChallengeRedriveResponse(2, 1) },
        {
            "challenge-fact-challenge-completed.v1.json",
            new FactEnvelope<ChallengeCompleted>(Guid.Parse("4f1d2c3b-5a69-5b7c-8d9e-0f1a2b3c4d5e"), ChallengeFactTypes.ChallengeCompleted, 1,
                At, Player, RunId, new ChallengeCompleted("slime_slayer", 2, 3, "once", "gems", 100, "standard", 1, At))
        },
        {
            "challenge-fact-challenge-completed-weekly.v1.json",
            new FactEnvelope<ChallengeCompleted>(Guid.Parse("5a2e3d4c-6b7a-5c8d-9eaf-1a2b3c4d5e6f"), ChallengeFactTypes.ChallengeCompleted, 1,
                At, Player, RunId, new ChallengeCompleted("weekly_kills", 1, 1, "2026-W50", "gems", 150, "big", 3, At))
        },
        // Spec challenges 3.1: the additive fields of Runs' facts and the verifier's verdict.
        {
            "challenge-battle-facts-kills.json",
            new BattleFacts("encounter.cellar_1", [], ["warrior", "cleric"], null, [new KillCount("enemy.big_slime", 1), new KillCount("enemy.slime", 3)])
        },
        { "challenge-milestone-fact.json", new MilestoneFact("milestone.no_damage_floor", 41) },
        {
            "challenge-action-verified.v1.json",
            new FactEnvelope<ActionVerified>(Guid.Parse("1821bba2-8028-5d96-9115-a281a74e06e4"), FactTypes.ActionVerified, 1, At, Player, RunId,
                new ActionVerified(0, 41, 2, new RunAction("buy", 2, Cell: 13, ItemId: "item.lucky_coin", Price: 5, CoinsAfter: 4), At, At, At,
                    Milestones: ["milestone.no_damage_floor"], RunStartedAt: At.AddMinutes(-20)))
        },
        {
            "challenge-run-verified.v1.json",
            new FactEnvelope<RunVerified>(Guid.Parse("1c0c829a-29ed-5a8e-890b-393e3f434b9d"), FactTypes.RunVerified, 1, At, Player, RunId,
                new RunVerified(RunStatus.Won, "4.7.2.stable.mono+0123456789abcdef", ["warrior", "cleric", "rogue", "mage"], 412, 9, 1873,
                    At.AddMinutes(-40), At, ["chapter.cellar", "chapter.crypt"], At.AddMinutes(-1), "run.the_descent"))
        },
    };

    [Theory]
    [MemberData(nameof(Goldens))]
    public void Record_MatchesGoldenVector_ByteForByte(string file, object record) =>
        Assert.Equal(FactContractTests.ReadGolden(file, record), JsonSerializer.Serialize(record, record.GetType(), RpgJson.Options));

    [Theory]
    [MemberData(nameof(Goldens))]
    public void Record_GoldenVector_RoundTrips(string file, object record)
    {
        var golden = FactContractTests.ReadGolden(file, record);
        var parsed = JsonSerializer.Deserialize(golden, record.GetType(), RpgJson.Options)!;
        Assert.Equal(golden, JsonSerializer.Serialize(parsed, record.GetType(), RpgJson.Options));
    }

    /// <summary>3.1: the new fields are left out when null, so every earlier fact and verdict is byte-identical.</summary>
    [Fact]
    public void TheAdditiveFields_AreLeftOutWhenNull()
    {
        var facts = JsonSerializer.Serialize(new BattleFacts("e", [], ["warrior"]), RpgJson.Options);
        Assert.DoesNotContain("kills", facts, StringComparison.Ordinal);
        var verified = JsonSerializer.Serialize(new ActionVerified(0, 1, 0, new RunAction("buy", 0), At, At, At), RpgJson.Options);
        Assert.DoesNotContain("milestones", verified, StringComparison.Ordinal);
        Assert.DoesNotContain("runStartedAt", verified, StringComparison.Ordinal);
        Assert.DoesNotContain("stats", verified, StringComparison.Ordinal);   // daily-challenges DC10
        var read = JsonSerializer.Serialize(new ChallengesResponse("2026-W50", At, [], [], []), RpgJson.Options);
        Assert.DoesNotContain("day", read, StringComparison.Ordinal);
        var run = JsonSerializer.Serialize(new RunVerified(RunStatus.Won, "r", [], 1, 1, 1, At, At), RpgJson.Options);
        Assert.DoesNotContain("chapters", run, StringComparison.Ordinal);
        Assert.DoesNotContain("endedAt", run, StringComparison.Ordinal);
        Assert.DoesNotContain("runStructureId", run, StringComparison.Ordinal);
    }

    /// <summary>3.2: an entry's defaults (the standard rule, no flags, no filters) are not written.</summary>
    [Fact]
    public void AnEntry_WritesOnlyWhatIsSet()
    {
        var json = JsonSerializer.Serialize(new ChallengeEntry("a", ChallengeTabs.Kills, ChallengeCycles.Once,
            new ChallengeCriterion(CriterionTypes.Clears), [1]), RpgJson.Options);
        Assert.Equal("""{"id":"a","tab":"kills","cycle":"once","criterion":{"type":"clears"},"tiers":[1],"rewardRule":"standard"}""", json);
    }

    /// <summary>A reward rule's amount is required: a body without it is malformed, never a retired rule (F16 is an explicit 0).</summary>
    [Fact]
    public void ARewardRule_WithoutAnAmount_DoesNotRead() =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ChallengeRewardRuleRequest>("""{"currency":"gems"}""", RpgJson.Options));

    [Fact]
    public void TheNames_ArePinned()
    {
        Assert.Equal("challenge.facts", ChallengeFactTopics.ChallengeFacts);
        Assert.Equal(["ChallengeCompleted"], ChallengeFactTypes.All);
        Assert.Equal(("rpg-challenges", "challenges.dlq", "rpg-economy-grants", "economy-grants.dlq"),
            (ChallengeConsumers.Group, ChallengeConsumers.DeadLetter, ChallengeConsumers.GrantsGroup, ChallengeConsumers.GrantsDeadLetter));
        Assert.Equal(["daily", "weekly", "kills", "bosses", "completions"], ChallengeTabs.All);
        Assert.Equal(["once", "weekly", "daily"], ChallengeCycles.All);
        Assert.Equal(["kill", "run_won", "floor_reached", "milestone", "run_ended", "clears", "stat"], CriterionTypes.All);
        Assert.Equal(1601, Api.V1.ApiErrors.ChallengeCatalogInvalid);
        // One label space for every fact counter (the shared consumer metrics count by type).
        Assert.Empty(ChallengeFactTypes.All.Intersect(FactTypes.All.Concat(EconomyFactTypes.All)));
    }

    [Fact]
    public void TheGeneratedSchema_IsTheCommittedOne()
    {
        var path = Path.Combine(FactContractTests.SchemaDirectory(), $"{ChallengeFactTypes.ChallengeCompleted}.v1.json");
        var generated = FactContractTests.GenerateSchema(typeof(FactEnvelope<ChallengeCompleted>));
        if (!File.Exists(path) && Environment.GetEnvironmentVariable("RPG_WRITE_GOLDENS") == "1")
        {
            File.WriteAllText(path, generated);
        }

        Assert.True(File.Exists(path), $"{path} is missing: generate it with RPG_WRITE_GOLDENS=1, review it, commit it");
        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), generated);
    }
}
