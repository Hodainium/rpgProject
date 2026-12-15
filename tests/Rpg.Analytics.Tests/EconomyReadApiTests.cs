using System.Net;
using System.Net.Http.Json;
using Rpg.Analytics.Tests.Infrastructure;
using Rpg.Contracts.Analytics;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.Analytics.Tests;

/// <summary>
/// Spec analytics-economy 3.2, 3.4, 6.2 "Views and API": a fixed fact set of two players over two UTC days, refreshed, then each of
/// the seven areas' numbers; the window's edges (23:59:59 and 00:00:00 UTC), the limit, verified=false giving the same rows with
/// VerifiedOnly true (AE5), balances ignoring the window (AE8), Players distinct over the window; 403 without the role, and the 404
/// naming the new areas.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class EconomyReadApiTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Day one of the set (three days ago, inside the default 30 days), and the day after it.</summary>
    private static readonly DateOnly Day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-3);
    private static readonly DateOnly Next = Day.AddDays(1);

    private static DateTimeOffset On(DateOnly day, int hour, int minute = 0, int second = 0) =>
        new(day.ToDateTime(new TimeOnly(hour, minute, second)), TimeSpan.Zero);

    private sealed record Seeded(AnalyticsFactory Factory, EconomyStream Stream, Guid A, Guid B);

    private async Task<Seeded> SeededAsync()
    {
        var factory = await AnalyticsFactory.CreateAsync(stack, settings: new Dictionary<string, string?>
        {
            ["Analytics:ConsumerEnabled"] = "false",
            ["Analytics:EconomyConsumerEnabled"] = "false",
            ["Analytics:ChallengesConsumerEnabled"] = "false",
        }, kafkaTopics: false);
        await factory.MigrateAsync();
        var stream = new EconomyStream();
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), gift1 = Guid.NewGuid(), gift3 = Guid.NewGuid();

        stream.Gift(b, 30, gift3, On(Day, 8));                                                                       // expires (DR15)
        stream.Gift(a, 50, gift1, On(Day, 9));
        stream.Credit(a, 500, GemsCreditedReasons.CompletionMark, "boss/lich", characterId: "warrior", at: On(Day, 10));
        stream.Buy(a, "descent-pack", 2, 100, at: On(Day, 11));
        stream.Open(a, "descent-pack",
            [EconomyStream.Card("item.ember_ring", "Rare"), EconomyStream.Card("item.lucky_coin", dust: 5), EconomyStream.Card("hero.lich", "Mythic", pity: true)],
            at: On(Day, 12));
        stream.Completed(a, "slime_slayer", 1, 100, "2026-W40", at: On(Day, 13));
        stream.Grant(a, "slime_slayer", 1, 100, "2026-W40", at: On(Day, 13, 0, 1));
        stream.Open(a, "descent-pack", [EconomyStream.Card("item.lucky_coin", dust: 5)], at: On(Day, 23, 59, 59));   // the day's last second
        stream.Dusted(a, "item.ember_ring", "Rare", 20, at: On(Next, 0));                                               // the next day's first
        stream.Crafted(a, "item.ember_ring", "Rare", 30, at: On(Next, 1));
        stream.Refund(a, "old-pack", 1, 100, at: On(Next, 2));
        stream.Claim(a, gift1, 50, at: On(Next, 3));
        stream.Gift(a, 70, at: On(Next, 4));                                                                         // never claimed
        stream.Completed(a, "slime_slayer", 1, 100, "2026-W41", at: On(Next, 5));                                    // its grant parked
        stream.Completed(b, "slime_slayer", 1, 100, "2026-W41", at: On(Next, 6));
        stream.Grant(b, "slime_slayer", 1, 100, "2026-W41", at: On(Next, 6, 0, 1));
        stream.Credit(b, 10, GemsCreditedReasons.AdminGrant, at: On(Next, 7));
        stream.Session(b, at: On(Next, 8));
        stream.Expired(b, gift3, 30, On(Day, 8), On(Next, 9));

        foreach (var group in stream.Facts.GroupBy(f => f.Topic))
        {
            TableFactProjector projector = group.Key == ChallengeFactTopics.ChallengeFacts ? factory.ChallengeProjector : factory.EconomyProjector;
            await projector.ProjectBatchAsync(group.Select((f, i) => f.Message(i)).ToList(), Ct);
        }

        Assert.True(await factory.RefreshAsync());
        return new Seeded(factory, stream, a, b);
    }

    private static async Task<AnalyticsPage<T>> GetAsync<T>(HttpClient client, string query) =>
        (await client.GetFromJsonAsync<AnalyticsPage<T>>($"/api/v1/analytics/{query}", RpgJson.Options, Ct))!;

    private static string Window(DateOnly from, DateOnly to) => $"from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}";

    [Fact]
    public async Task EachArea_GivesTheFixedSetsNumbers()
    {
        var seeded = await SeededAsync();
        await using var _ = seeded.Factory;
        using var reader = seeded.Factory.ClientWith(PlayerAuth.AnalyticsReaderRole);
        var both = Window(Day, Next);

        var packs = await GetAsync<PackStat>(reader, $"packs?{both}");
        Assert.True(packs.VerifiedOnly);
        Assert.Equal((Day, Next), (packs.From, packs.To));
        Assert.Equal([new PackStat("descent-pack", 2, 200, 2, 0, 0), new PackStat("old-pack", 0, 0, 0, 1, 100)], packs.Rows);

        Assert.Equal(
            [
                new PullStat("descent-pack", "Common", 2, 2, 0), new PullStat("descent-pack", "Mythic", 1, 0, 1),
                new PullStat("descent-pack", "Rare", 1, 0, 0),
            ], (await GetAsync<PullStat>(reader, $"pulls?{both}")).Rows);

        Assert.Equal(
            [
                new CardStat("item.lucky_coin", "Common", 2, 2, 0, 0, 10, 0), new CardStat("item.ember_ring", "Rare", 1, 0, 1, 1, 20, 30),
                new CardStat("hero.lich", "Mythic", 1, 0, 0, 0, 0, 0),
            ], (await GetAsync<CardStat>(reader, $"cards?{both}")).Rows);

        // A refund's gems are counted once, as their own credit; a gift's when it is claimed; a session not at all (AE9).
        Assert.Equal(
            [
                new CurrencyFlowStat("gems", "in", "completion_mark", 500, 1), new CurrencyFlowStat("gems", "in", "challenge_grant", 200, 2),
                new CurrencyFlowStat("gems", "out", "pack_buy", 200, 1), new CurrencyFlowStat("gems", "in", "refund", 100, 1),
                new CurrencyFlowStat("gems", "in", "gift_claim", 50, 1), new CurrencyFlowStat("dust", "out", "craft", 30, 1),
                new CurrencyFlowStat("dust", "in", "dust", 20, 1), new CurrencyFlowStat("dust", "in", "auto_dust", 10, 2),
                new CurrencyFlowStat("gems", "in", "admin_grant", 10, 1),
            ], (await GetAsync<CurrencyFlowStat>(reader, $"currency?{both}")).Rows);

        // Three completions by two players (A twice, in two cycles): distinct over the window, not summed per day; A's second grant
        // is parked in Economy (F8).
        Assert.Equal([new ChallengeStat("slime_slayer", 1, 3, 2, 300, 200)], (await GetAsync<ChallengeStat>(reader, $"challenges?{both}")).Rows);

        // A: 500 - 200 + 100 (grant) + 100 (refund) + 50 (gift) = 550; B: 100 + 10. Dust: A only (B never had a dust change).
        Assert.Equal((550L, 110L, 0L), (seeded.Stream.Gems(seeded.A), seeded.Stream.Gems(seeded.B), seeded.Stream.Dust(seeded.A)));
        Assert.Equal([new BalanceStat("gems", 2, 660, 330, 506, 550), new BalanceStat("dust", 1, 0, 0, 0, 0)],
            (await GetAsync<BalanceStat>(reader, $"balances?{both}")).Rows);

        // Spec data-retention DR15: the expired gift counts by its day of expiry and is no longer unclaimed.
        Assert.Equal([new GiftStat(3, 150, 1, 50, 1, 30, 1, 70)], (await GetAsync<GiftStat>(reader, $"gifts?{both}")).Rows);
    }

    /// <summary>A fact at 23:59:59 UTC is its day's; one at 00:00:00 is the next day's. The unclaimed gifts are as of now, any window.</summary>
    [Fact]
    public async Task TheWindowEdges_AreUtcDays()
    {
        var seeded = await SeededAsync();
        await using var _ = seeded.Factory;
        using var reader = seeded.Factory.ClientWith(PlayerAuth.AnalyticsReaderRole);

        Assert.Equal([new PackStat("descent-pack", 2, 200, 2, 0, 0)], (await GetAsync<PackStat>(reader, $"packs?{Window(Day, Day)}")).Rows);
        Assert.Equal([new PackStat("old-pack", 0, 0, 0, 1, 100)], (await GetAsync<PackStat>(reader, $"packs?{Window(Next, Next)}")).Rows);
        Assert.Equal([new CardStat("item.ember_ring", "Rare", 0, 0, 1, 1, 20, 30)],
            (await GetAsync<CardStat>(reader, $"cards?{Window(Next, Next)}")).Rows);
        Assert.Equal([new ChallengeStat("slime_slayer", 1, 1, 1, 100, 100)],
            (await GetAsync<ChallengeStat>(reader, $"challenges?{Window(Day, Day)}")).Rows);
        Assert.Equal([new GiftStat(2, 80, 0, 0, 0, 0, 1, 70)], (await GetAsync<GiftStat>(reader, $"gifts?{Window(Day, Day)}")).Rows);
        Assert.Equal([new GiftStat(1, 70, 1, 50, 1, 30, 1, 70)], (await GetAsync<GiftStat>(reader, $"gifts?{Window(Next, Next)}")).Rows);
        Assert.Equal([new GiftStat(0, 0, 0, 0, 0, 0, 1, 70)], (await GetAsync<GiftStat>(reader, "gifts?from=2025-01-01&to=2025-01-31")).Rows);
        Assert.Empty((await GetAsync<PackStat>(reader, "packs?from=2025-01-01&to=2025-01-31")).Rows);
    }

    /// <summary>AE5: verified=false gives the same rows, still VerifiedOnly true; AE8: balances ignore the window and echo it; the limit.</summary>
    [Fact]
    public async Task NoVerifiedSplit_BalancesIgnoreTheWindow_AndTheLimitHolds()
    {
        var seeded = await SeededAsync();
        await using var _ = seeded.Factory;
        using var reader = seeded.Factory.ClientWith(PlayerAuth.AnalyticsReaderRole);
        var both = Window(Day, Next);

        foreach (var area in new[] { "packs", "pulls", "cards", "currency", "challenges", "balances", "gifts" })
        {
            var verified = await reader.GetStringAsync($"/api/v1/analytics/{area}?{both}", Ct);
            var all = await reader.GetStringAsync($"/api/v1/analytics/{area}?{both}&verified=false", Ct);
            Assert.Equal(verified, all);
            Assert.Contains("\"verifiedOnly\":true", all, StringComparison.Ordinal);
        }

        var old = await GetAsync<BalanceStat>(reader, "balances?from=2025-01-01&to=2025-01-31");
        Assert.Equal((new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31)), (old.From, old.To));
        Assert.Equal((await GetAsync<BalanceStat>(reader, $"balances?{both}")).Rows, old.Rows);

        Assert.Equal([new PackStat("descent-pack", 2, 200, 2, 0, 0)], (await GetAsync<PackStat>(reader, $"packs?{both}&limit=1")).Rows);
        Assert.Single((await GetAsync<BalanceStat>(reader, "balances?limit=1")).Rows);
    }

    /// <summary>The same role as every area (analytics-reader or ops-admin); an unknown area's 404 lists the new ones.</summary>
    [Fact]
    public async Task TheNewAreas_NeedTheReaderRole_AndTheUnknownAreaListsThem()
    {
        await using var factory = await AnalyticsFactory.CreateAsync(stack, settings: new Dictionary<string, string?>
        {
            ["Analytics:ConsumerEnabled"] = "false",
            ["Analytics:EconomyConsumerEnabled"] = "false",
            ["Analytics:ChallengesConsumerEnabled"] = "false",
        }, kafkaTopics: false);
        await factory.MigrateAsync();

        using var player = factory.ClientWith();
        using (var refused = await player.GetAsync("/api/v1/analytics/currency", Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        using var ops = factory.ClientWith(PlayerAuth.OpsAdminRole);
        Assert.Empty((await GetAsync<BalanceStat>(ops, "balances")).Rows);   // nothing projected yet
        Assert.Equal([new GiftStat(0, 0, 0, 0, 0, 0, 0, 0)], (await GetAsync<GiftStat>(ops, "gifts")).Rows);

        using var unknown = await ops.GetAsync("/api/v1/analytics/wallets", Ct);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        var detail = await unknown.Content.ReadAsStringAsync(Ct);
        Assert.All(new[] { "packs", "pulls", "cards", "currency", "challenges", "balances", "gifts" },
            area => Assert.Contains(area, detail, StringComparison.Ordinal));
    }
}
