using System.Net;
using System.Net.Http.Json;
using Microsoft.IdentityModel.Tokens;
using Rpg.Challenges.Tests.Infrastructure;
using Rpg.Client;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Challenges;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Tests.Infrastructure;
using static Rpg.Challenges.Tests.Infrastructure.RunFacts;

namespace Rpg.Challenges.Tests;

/// <summary>
/// Spec challenges 3.7 (slice 4j): the Challenges API on its own: the player's read (J15), the admin writes and their checks (F21),
/// the token validated by the service itself (F22) and service tokens refused (F24).
/// </summary>
[Collection(StackCollection.Name)]
public class ChallengeApiTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Name() => "p-" + Guid.NewGuid().ToString("N")[..12];

    private static readonly ChallengeEntry Slimes = new("slime_slayer", ChallengeTabs.Kills, ChallengeCycles.Once,
        new ChallengeCriterion(CriterionTypes.Kill, Subjects: ["enemy.slime"]), [10, 50, 200], Group: "The Cellar");

    private static readonly ChallengeEntry Clears = new("clears", ChallengeTabs.Completions, ChallengeCycles.Once,
        new ChallengeCriterion(CriterionTypes.Clears), [1]);

    private static readonly ChallengeEntry[] Pool = [.. Enumerable.Range(1, 5).Select(i => new ChallengeEntry($"weekly_{i}", ChallengeTabs.Weekly,
        ChallengeCycles.Weekly, new ChallengeCriterion(CriterionTypes.Kill, Subjects: ["enemy.slime"]), [5], WeeklyPool: true))];

    private static readonly ChallengeEntry WeekParty = new("week_party", ChallengeTabs.Weekly, ChallengeCycles.Weekly,
        new ChallengeCriterion(CriterionTypes.RunWon, WeeklyParty: true), [1], Always: true);

    private static ChallengeEntry[] Entries => [Slimes, Clears, .. Pool, WeekParty];

    private async Task<ChallengesFactory> ReadyAsync()
    {
        var factory = await ChallengesFactory.CreateAsync(stack);
        await factory.ReadyAsync(Entries);
        return factory;
    }

    private static GameServerClient Admin(ChallengesFactory factory) => factory.Player("admin-" + Guid.NewGuid(), PlayerAuth.EconomyAdminRole).Client;

    [Fact]
    public async Task TheRead_RequiresAToken()
    {
        await using var factory = await ReadyAsync();
        using var http = factory.CreateClient();

        using var read = await http.GetAsync("/api/v1/challenges", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, read.StatusCode);
    }

    /// <summary>J15: the week's set (drawn, then the always entry) and party, every other entry by id, and the player's own progress.</summary>
    [Fact]
    public async Task TheRead_IsTheWeekAndThePlayersProgress()
    {
        await using var factory = await ReadyAsync();
        var (client, player) = factory.Player(Name());
        var (_, other) = factory.Player(Name());
        var now = DateTimeOffset.UtcNow;
        await factory.HandleAsync(Kills(player, Guid.NewGuid(), 1, [("enemy.slime", 57)], now), Kills(other, Guid.NewGuid(), 1, [("enemy.slime", 3)], now));

        var read = await client.GetChallengesAsync(Ct);

        var weekKey = ChallengeWeeks.WeekKey(now);
        Assert.Equal((weekKey, ChallengeWeeks.WeekEndsAt(now)), (read.WeekKey, read.WeekEndsAt));
        Assert.Equal(ChallengeWeeks.DrawParty(weekKey, ChallengesFactory.Classes, 4), read.WeekParty);
        Assert.Equal([.. ChallengeWeeks.DrawEntries(weekKey, Pool.Select(e => e.Id), 3), "week_party"], read.Weekly.Select(p => p.Entry.Id));
        Assert.Equal(["clears", "slime_slayer"], read.Challenges.Select(p => p.Entry.Id));
        var slimes = read.Challenges.Single(p => p.Entry.Id == Slimes.Id);
        Assert.Equal((57L, 2, 200L, 100, "gems", "The Cellar"),
            (slimes.Value, slimes.TiersDone, slimes.NextThreshold, slimes.RewardPerTier, slimes.Currency, slimes.Entry.Group));
        Assert.NotNull(slimes.LastCompletedAt);
        var clears = read.Challenges.Single(p => p.Entry.Id == Clears.Id);
        Assert.Equal((0L, 0, 1L, (DateTimeOffset?)null), (clears.Value, clears.TiersDone, clears.NextThreshold, clears.LastCompletedAt));
        // A weekly entry's progress is this week's: the drawn ones all count the same slime kills.
        Assert.All(read.Weekly.Where(p => p.Entry.WeeklyPool), p => Assert.Equal((57L, 1, (long?)null), (p.Value, p.TiersDone, p.NextThreshold)));
    }

    /// <summary>No catalog yet: an empty read, never an error.</summary>
    [Fact]
    public async Task NoCatalog_IsAnEmptyRead()
    {
        await using var factory = await ChallengesFactory.CreateAsync(stack);
        var (client, _) = factory.Player(Name());

        var read = await client.GetChallengesAsync(Ct);

        Assert.Equal((0, 0, 0), (read.WeekParty.Count, read.Weekly.Count, read.Challenges.Count));
    }

    /// <summary>3.7: a catalog PUT is a new version, in force from now; the GET returns it; reward rules are versioned per rule.</summary>
    [Fact]
    public async Task TheAdminWrites_AreVersioned()
    {
        await using var factory = await ReadyAsync();
        var admin = Admin(factory);

        var rule = await admin.PutChallengeRewardRuleAsync("big", new ChallengeRewardRuleRequest("gems", 300), Ct);
        var again = await admin.PutChallengeRewardRuleAsync("big", new ChallengeRewardRuleRequest("gems", 0), Ct);
        var catalog = await admin.PutChallengeCatalogAsync(new ChallengeCatalogRequest(
            [Slimes with { RewardRule = "big" }, Clears], ["warrior", "cleric", "rogue", "mage"]), Ct);

        Assert.Equal((1, 300, 2, 0), (rule.Version, rule.Amount, again.Version, again.Amount));
        Assert.Equal((2, 2), (catalog.Version, catalog.Entries));
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.Issue("admin-get", [PlayerAuth.EconomyAdminRole]).AccessToken);
        var current = (await http.GetFromJsonAsync<ChallengeCatalogRequest>("/api/v1/admin/challenges/catalog", RpgJson.Options, Ct))!;
        Assert.Equal(["clears", "slime_slayer"], current.Entries.Select(e => e.Id));
        var (client, _) = factory.Player(Name());
        Assert.Equal(0, (await client.GetChallengesAsync(Ct)).Challenges.Single(p => p.Entry.Id == Slimes.Id).RewardPerTier);   // retired
    }

    /// <summary>F21: an invalid catalog or reward rule is 400 1601 and writes nothing.</summary>
    [Fact]
    public async Task InvalidCatalog_Is400_1601()
    {
        await using var factory = await ReadyAsync();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.Issue("admin-bad", [PlayerAuth.EconomyAdminRole]).AccessToken);

        HttpResponseMessage[] responses =
        [
            await http.PutAsJsonAsync("/api/v1/admin/challenges/catalog",
                new ChallengeCatalogRequest([Slimes with { Id = "boss/lich" }], ["warrior"]), RpgJson.Options, Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/catalog",
                new ChallengeCatalogRequest([Slimes with { RewardRule = "missing" }], ["warrior"]), RpgJson.Options, Ct),
            await http.PutAsync("/api/v1/admin/challenges/catalog", JsonContent.Create(new { entries = (object?)null }), Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/rewards/standard", new ChallengeRewardRuleRequest("gems", 2_000_000), RpgJson.Options, Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/rewards/standard", new ChallengeRewardRuleRequest("dust", 5), RpgJson.Options, Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/weeks/2026-W54", new ChallengeWeekRequest(["weekly_1"]), RpgJson.Options, Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/weeks/2026-W50", new ChallengeWeekRequest(["slime_slayer"]), RpgJson.Options, Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/weeks/2026-W50", new ChallengeWeekRequest(["weekly_1", "weekly_1"]), RpgJson.Options, Ct),
        ];

        foreach (var response in responses)
        {
            using (response)
            {
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Contains($"\"errorCode\":{ApiErrors.ChallengeCatalogInvalid}", await response.Content.ReadAsStringAsync(Ct));
            }
        }

        Assert.Equal(1, await factory.CountAsync("SELECT count(*) FROM challenge_catalogs"));
        Assert.Equal(1, await factory.CountAsync("SELECT count(*) FROM challenge_reward_rules"));
        Assert.Equal(0, await factory.CountAsync("SELECT count(*) FROM challenge_weeks"));
    }

    /// <summary>J8: a pinned week replaces the draw (the always entry stays); unpinned, the draw is back.</summary>
    [Fact]
    public async Task APinnedWeek_ReplacesTheDraw()
    {
        await using var factory = await ReadyAsync();
        var admin = Admin(factory);
        var (client, _) = factory.Player(Name());
        var weekKey = ChallengeWeeks.WeekKey(DateTimeOffset.UtcNow);
        var drawn = (await client.GetChallengesAsync(Ct)).Weekly.Select(p => p.Entry.Id).ToList();

        var pinned = await admin.PinChallengeWeekAsync(weekKey, new ChallengeWeekRequest(["weekly_5", "weekly_4"]), Ct);
        Assert.Equal(["weekly_5", "weekly_4"], pinned.EntryIds);
        Assert.Equal(["weekly_5", "weekly_4", "week_party"], (await client.GetChallengesAsync(Ct)).Weekly.Select(p => p.Entry.Id));

        await admin.UnpinChallengeWeekAsync(weekKey, Ct);
        Assert.Equal(drawn, (await client.GetChallengesAsync(Ct)).Weekly.Select(p => p.Entry.Id));
    }

    /// <summary>The admin paths need economy-admin (403 1302); a player cannot write, whatever the path.</summary>
    [Fact]
    public async Task TheAdminPaths_NeedTheirRole()
    {
        await using var factory = await ReadyAsync();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.Issue(Name(), [PlayerAuth.OpsAdminRole]).AccessToken);

        HttpResponseMessage[] responses =
        [
            await http.GetAsync("/api/v1/admin/challenges/catalog", Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/catalog", new ChallengeCatalogRequest([Clears], []), RpgJson.Options, Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/rewards/standard", new ChallengeRewardRuleRequest("gems", 999), RpgJson.Options, Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/weeks/2026-W50", new ChallengeWeekRequest(["weekly_1"]), RpgJson.Options, Ct),
            await http.DeleteAsync("/api/v1/admin/challenges/weeks/2026-W50", Ct),
        ];

        foreach (var response in responses)
        {
            using (response)
            {
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                Assert.Contains($"\"errorCode\":{ApiErrors.AdminRequired}", await response.Content.ReadAsStringAsync(Ct));
            }
        }

        Assert.Equal(1, await factory.CountAsync("SELECT count(*) FROM challenge_reward_rules"));
    }

    /// <summary>F22, J13: a token forged (another key), of another issuer or expired, sent straight to :5300, is refused by the service itself.</summary>
    [Fact]
    public async Task DirectCall_ValidatesToken()
    {
        await using var factory = await ReadyAsync();
        var forged = TestTokens.Create(Guid.NewGuid().ToString("D"), "forger", [PlayerAuth.EconomyAdminRole],
            signing: new SigningCredentials(TestTokens.OtherKey, SecurityAlgorithms.RsaSha256));
        var otherRealm = TestTokens.Create(Guid.NewGuid().ToString("D"), "other", [PlayerAuth.EconomyAdminRole], issuer: "http://elsewhere/realms/rpg");
        var expired = TestTokens.Create(Guid.NewGuid().ToString("D"), "late", [], expires: DateTime.UtcNow.AddMinutes(-10),
            notBefore: DateTime.UtcNow.AddMinutes(-40));

        foreach (var token in new[] { forged, otherRealm, expired })
        {
            using var http = factory.CreateClient();
            http.DefaultRequestHeaders.Authorization = new("Bearer", token);
            using var read = await http.GetAsync("/api/v1/challenges", Ct);
            using var put = await http.PutAsJsonAsync("/api/v1/admin/challenges/rewards/standard", new ChallengeRewardRuleRequest("gems", 999),
                RpgJson.Options, Ct);
            Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), (read.StatusCode, put.StatusCode));
        }

        Assert.Equal(1, await factory.CountAsync("SELECT count(*) FROM challenge_reward_rules"));
    }

    /// <summary>F24: a service client's token (the verifier's, Runs', Economy's) is no player's here (403 1304), whatever its roles.</summary>
    [Theory]
    [InlineData("rpg-verifier")]
    [InlineData("rpg-runs")]
    [InlineData("rpg-economy")]
    public async Task AServiceClientsToken_IsRefusedEverywhere(string client)
    {
        await using var factory = await ReadyAsync();
        using var http = factory.Service(client, PlayerAuth.EconomyAdminRole, PlayerAuth.OpsAdminRole);

        using var read = await http.GetAsync("/api/v1/challenges", Ct);
        using var put = await http.PutAsJsonAsync("/api/v1/admin/challenges/rewards/standard", new ChallengeRewardRuleRequest("gems", 999),
            RpgJson.Options, Ct);
        using var redrive = await http.PostAsJsonAsync("/api/v1/admin/challenges/redrive", new ChallengeRedriveRequest(), RpgJson.Options, Ct);

        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden), (read.StatusCode, put.StatusCode, redrive.StatusCode));
        Assert.Contains($"\"errorCode\":{ApiErrors.ServiceAccountNotAPlayer}", await read.Content.ReadAsStringAsync(Ct));
        Assert.Equal(1, await factory.CountAsync("SELECT count(*) FROM challenge_reward_rules"));
    }
}
