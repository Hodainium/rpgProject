using System.Text.Json;
using Rpg.Contracts.Analytics;
using Rpg.Contracts.Serialization;

namespace Rpg.Contracts.Tests;

/// <summary>
/// Spec game-analytics 6.1: golden JSON for each read DTO of the analytics API (3.6), and the area names the dashboard
/// calls. Goldens are written from the records with <c>RPG_WRITE_GOLDENS=1</c> when missing (review, then commit).
/// </summary>
public class AnalyticsContractTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 12, 5, 14, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly From = new(2026, 11, 6);
    private static readonly DateOnly To = new(2026, 12, 5);
    private static readonly Guid Player = Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a01");

    private static AnalyticsPage<T> Page<T>(params T[] rows) => new(AsOf, true, From, To, rows);

    public static TheoryData<string, object> Goldens() => new()
    {
        { "analytics-characters.json", Page(new CharacterStat("warrior", 12, 3, 10, 41)) },
        { "analytics-parties.json", Page(new PartyStat(["cleric", "mage", "rogue", "warrior"], 7, 2, 30)) },
        { "analytics-moves.json", Page(new MoveStat("unit.warrior", "Ability.Skill.Cleave", 140, 6, 2)) },
        {
            "analytics-items.json",
            Page(new ItemStat("item.lucky_coin", "Item", "Shop", null, 9, 0, 0, 0),
                new ItemStat("item.lucky_coin", "Item", "Shop", "warrior", 0, 3, 3, 15))
        },
        { "analytics-events.json", Page(new EventDecisionStat("event.altar", 0, 1, 5)) },
        { "analytics-runs.json", Page(new RunDepthStat("run.the_descent", "Lost", 4, 6)) },
        { "analytics-encounters.json", Page(new EncounterStat("encounter.lich", "Victory", 8)) },
        // Spec analytics-economy 3.2 (slice 4k).
        { "analytics-packs.json", Page(new PackStat("descent-pack", 12, 1200, 10, 2, 200)) },
        { "analytics-pulls.json", Page(new PullStat("descent-pack", "Rare", 30, 4, 1)) },
        { "analytics-cards.json", Page(new CardStat("item.ember_ring", "Rare", 6, 2, 1, 1, 60, 80)) },
        { "analytics-currency.json", Page(new CurrencyFlowStat("gems", "in", "challenge_grant", 450, 3)) },
        { "analytics-challenges.json", Page(new ChallengeStat("slime_slayer", 2, 9, 7, 1350, 1200)) },
        { "analytics-balances.json", Page(new BalanceStat("dust", 40, 5200, 90, 310, 900)) },
        { "analytics-gifts.json", Page(new GiftStat(5, 250, 2, 100, 1, 50, 2, 100)) },
        { "analytics-flags.json", Page(new ReviewFlagRow(Player, 9, 3, 1, 42, "vlad")) },
        {
            "analytics-live.json",
            new LiveTilesResponse(AsOf, [new LiveBucket(new DateTimeOffset(2026, 12, 5, 13, 0, 0, TimeSpan.Zero), 4, 1, 37, 22)])
        },
        { "analytics-redrive-request.json", new RedriveRequest(Guid.Parse("1c0c829a-29ed-5a8e-890b-393e3f434b9d")) },
        { "analytics-redrive-response.json", new RedriveResponse(3, 1) },
        {
            "analytics-leaderboard.json",
            new LeaderboardResponse("fewest-moves", "warrior",
                [new LeaderboardEntry(1, Player, Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a02"), 212, AsOf, "vlad")])
        },
        {
            "analytics-backfill.json",
            new BackfillStatus("running", AsOf.AddMinutes(10), Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a02"), 40, 312, false,
                AsOf, null)
        },
    };

    [Theory]
    [MemberData(nameof(Goldens))]
    public void Dto_MatchesGoldenVector_ByteForByte(string file, object record) =>
        Assert.Equal(ReadGolden(file, record), JsonSerializer.Serialize(record, record.GetType(), RpgJson.Options));

    [Theory]
    [MemberData(nameof(Goldens))]
    public void Dto_RoundTrips(string file, object record)
    {
        var parsed = JsonSerializer.Deserialize(ReadGolden(file, record), record.GetType(), RpgJson.Options)!;
        Assert.Equal(ReadGolden(file, record), JsonSerializer.Serialize(parsed, record.GetType(), RpgJson.Options));
    }

    [Fact]
    public void TheAreas_ArePinned() =>
        Assert.Equal(["characters", "parties", "moves", "items", "events", "runs", "encounters", "packs", "pulls", "cards", "currency",
            "challenges", "balances", "gifts"], AnalyticsAreas.All);

    /// <summary>Spec analytics-economy 3.1: a rename moves a deployed group back to the start of its topic.</summary>
    [Fact]
    public void TheConsumerGroups_ArePinned() =>
        Assert.Equal(("rpg-analytics-economy", "rpg-analytics-challenges"),
            (Rpg.Contracts.Facts.AnalyticsConsumers.EconomyGroup, Rpg.Contracts.Facts.AnalyticsConsumers.ChallengesGroup));

    [Fact]
    public void TheBoards_ArePinned()
    {
        Assert.Equal(["fewest-moves", "deepest-floor", "clears", "streak"], LeaderboardBoards.All);
        Assert.Equal("all", LeaderboardBoards.AllScope);
        Assert.Equal(["idle", "running", "done"], [BackfillStates.Idle, BackfillStates.Running, BackfillStates.Done]);
    }

    private static string ReadGolden(string name, object record)
    {
        var built = Path.Combine(AppContext.BaseDirectory, "golden", name);
        if (!File.Exists(built) && Environment.GetEnvironmentVariable("RPG_WRITE_GOLDENS") == "1")
        {
            var source = Path.Combine(RepoRoot(), "tests", "Rpg.Contracts.Tests", "golden", name);
            if (!File.Exists(source))
            {
                File.WriteAllText(source, JsonSerializer.Serialize(record, record.GetType(), RpgJson.Options));
            }

            return File.ReadAllText(source);
        }

        return File.ReadAllText(built);
    }

    /// <summary>
    /// Spec game-analytics G15, 6.1: the golden floor digest the Godot test writes (`test_floor_digest`) reads the way
    /// FactProjector.Floor reads it: a chapter, and rooms with a numeric cell, a kind, and an encounter or event where they
    /// have one. A rename on the Godot side fails here, not as silently empty analytics.
    /// </summary>
    [Fact]
    public void TheGodotFloorDigest_HasTheKeysAnalyticsReads()
    {
        var path = Path.Combine(RepoRoot(), "client-godot", "tests", "fixtures", "golden", "game", "floor_digest.json");
        using var digest = JsonDocument.Parse(File.ReadAllText(path));
        var root = digest.RootElement;

        Assert.Equal(JsonValueKind.String, root.GetProperty("chapter").ValueKind);
        var rooms = root.GetProperty("rooms").EnumerateArray().ToList();
        Assert.NotEmpty(rooms);
        Assert.All(rooms, room =>
        {
            Assert.Equal(JsonValueKind.Number, room.GetProperty("cell").ValueKind);
            Assert.True(room.GetProperty("cell").TryGetInt32(out _));
            Assert.Equal(JsonValueKind.String, room.GetProperty("kind").ValueKind);
        });
        Assert.Contains(rooms, room => room.TryGetProperty("encounter", out var e) && e.ValueKind == JsonValueKind.String);
        Assert.Contains(rooms, room => room.TryGetProperty("event", out var e) && e.ValueKind == JsonValueKind.String);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Rpg.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Rpg.slnx not found above the test output.");
    }
}
