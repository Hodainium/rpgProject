using System.Text.Json;
using Rpg.Contracts.Analytics;
using Rpg.Contracts.Serialization;

namespace Rpg.Contracts.Tests;

/// <summary>
/// Spec live-dashboard L15, 6.1: the bridge between the C# records and the dashboard's TypeScript. One example of each record the
/// dashboard reads besides the areas, serialized with <see cref="RpgJson"/>, equals its golden in <c>web-dashboard/src/api/goldens/</c>;
/// the dashboard's own suite parses the same files with its zod schemas, so a renamed or retyped field fails one side. Written with
/// <c>RPG_WRITE_GOLDENS=1</c> when missing (review, then commit).
/// </summary>
public class DashboardContractTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 12, 13, 14, 0, 5, TimeSpan.Zero);
    private static readonly Guid Player = Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a01");
    private static readonly Guid Run = Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a02");

    public static TheoryData<string, object> Goldens() => new()
    {
        { "now.json", new NowResponse(AsOf, 12, 7, 31, 2, 1, AsOf.AddSeconds(-3)) },
        // Spec data-retention DR15: the gifts row with expired gifts, out of the unclaimed totals.
        { "gifts.json", new GiftStat(5, 250, 2, 100, 1, 50, 2, 100) },
        {
            // One item of each kind, newest first; the second player has no name yet (F16).
            "feed.json",
            new FeedResponse(AsOf,
            [
                new FeedItem(Guid.Parse("6f1c3a2e-0b5d-5e8f-9a1b-2c3d4e5f6a01"), FeedKind.ChallengeTier, AsOf.AddSeconds(-1), Player, "vlad",
                    ChallengeId: "slime_slayer", Tier: 2, Daily: false),
                new FeedItem(Guid.Parse("6f1c3a2e-0b5d-5e8f-9a1b-2c3d4e5f6a02"), FeedKind.PackOpened, AsOf.AddSeconds(-2), Player, "vlad",
                    PackId: "descent-pack", Rarity: "epic"),
                new FeedItem(Guid.Parse("6f1c3a2e-0b5d-5e8f-9a1b-2c3d4e5f6a03"), FeedKind.Rollback, AsOf.AddSeconds(-3), Player, "vlad",
                    Reason: "ReplayMismatch", Terminal: false),
                new FeedItem(Guid.Parse("6f1c3a2e-0b5d-5e8f-9a1b-2c3d4e5f6a04"), FeedKind.Battle, AsOf.AddSeconds(-4), Player, "vlad",
                    EncounterId: "encounter.lich", Outcome: "Victory", Floor: 3, Verified: false),
                new FeedItem(Guid.Parse("6f1c3a2e-0b5d-5e8f-9a1b-2c3d4e5f6a05"), FeedKind.RunEnded, AsOf.AddSeconds(-5),
                    Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a09"), null, Status: "Won", Floor: 9),
                new FeedItem(Guid.Parse("6f1c3a2e-0b5d-5e8f-9a1b-2c3d4e5f6a06"), FeedKind.RunStarted, AsOf.AddSeconds(-6), Player, "vlad",
                    RunStructureId: "run.the_descent", CharacterIds: ["warrior", "cleric", "mage", "rogue"]),
            ])
        },
        { "dashboard-config.json", new DashboardConfig("http://127.0.0.1:8080/realms/rpg", "rpg-dashboard", "http://127.0.0.1:3000/d/rpg-overview") },
        {
            "leaderboard.json",
            new LeaderboardResponse("fewest-moves", "all",
            [
                new LeaderboardEntry(1, Player, Run, 212, AsOf, "vlad"),
                new LeaderboardEntry(2, Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a09"), Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a0a"),
                    230, AsOf.AddMinutes(-5)),
            ])
        },
    };

    [Theory]
    [MemberData(nameof(Goldens))]
    public void Dto_MatchesTheDashboardsGolden(string file, object record) =>
        Assert.Equal(ReadGolden(file, record), JsonSerializer.Serialize(record, record.GetType(), RpgJson.Options));

    [Theory]
    [MemberData(nameof(Goldens))]
    public void Dto_RoundTrips(string file, object record)
    {
        var parsed = JsonSerializer.Deserialize(ReadGolden(file, record), record.GetType(), RpgJson.Options)!;
        Assert.Equal(ReadGolden(file, record), JsonSerializer.Serialize(parsed, record.GetType(), RpgJson.Options));
    }

    /// <summary>The feed's kinds are strings on the wire; a rename breaks the dashboard's filter and icons.</summary>
    [Fact]
    public void TheFeedKinds_ArePinned() =>
        Assert.Equal(["RunStarted", "RunEnded", "Battle", "Rollback", "PackOpened", "ChallengeTier"], Enum.GetNames<FeedKind>());

    /// <summary>Every dashboard golden has its record here: a file nobody checks is a contract nobody keeps.</summary>
    [Fact]
    public void EveryDashboardGolden_IsChecked()
    {
        var files = Directory.GetFiles(GoldenDirectory(), "*.json").Select(Path.GetFileName).Order(StringComparer.Ordinal);
        Assert.Equal(Goldens().Select(row => (string)row.Data.Item1).Order(StringComparer.Ordinal), files);
    }

    private static string GoldenDirectory() => Path.Combine(RepoRoot(), "web-dashboard", "src", "api", "goldens");

    private static string ReadGolden(string name, object record)
    {
        var path = Path.Combine(GoldenDirectory(), name);
        if (!File.Exists(path) && Environment.GetEnvironmentVariable("RPG_WRITE_GOLDENS") == "1")
        {
            Directory.CreateDirectory(GoldenDirectory());
            File.WriteAllText(path, JsonSerializer.Serialize(record, record.GetType(), RpgJson.Options));
        }

        return File.ReadAllText(path);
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
